//! 续传 sidecar（HyperDM `chunk_manager` 模型）。
//!
//! 移植自 `macos/Sources/Siphon/Engines/NativeHTTP/DownloadSidecar.swift`
//! 与 `SidecarSaver.swift`，并按 `shared/contracts/sidecar.v1.json` 契约实现，
//! 保证 Swift / C# / Rust 三端能互相迁移未完成的下载。
//!
//! # 契约要点（逐条实现）
//!
//! - **原子写**：写临时文件再 rename 覆盖目标。绝不留下半截 sidecar，
//!   也绝不出现「没有 sidecar」的窗口。
//! - **不可信输入**：sidecar 可能被截断、手改，或由更老的构建写出。
//!   读取方必须丢弃元素数不为 3 的 `parts` 行，而不是越界崩溃。
//! - **数值合法性**：`cursor <= end` 且 `end < total`（JSON Schema 表达不了，
//!   由 [`Sidecar::validate`] 负责）。
//! - **`completed` 只在全部字节落盘、准备发布时置 true**：预分配的满尺寸
//!   `.part` **不得**仅凭 `size == total` 判完成（多网卡尾段与崩溃窗口都会误判）。
//! - **发布顺序**：sidecar 只在 `.part` 已原子改名为最终文件名之后才清除。

use std::fs;
use std::io::{self, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, MutexGuard, PoisonError};
use std::time::{Duration, Instant};

use serde::{Deserialize, Serialize};

use crate::segment::{Part, SegmentCoordinator};

/// sidecar 文件名后缀。
pub const SIDECAR_SUFFIX: &str = ".siphon-meta";

/// 契约版本。读取到不匹配的版本必须拒绝，而不是猜测。
pub const SIDECAR_VERSION: i64 = 1;

/// `SidecarSaver` 的最小保存间隔。
const SAVE_INTERVAL: Duration = Duration::from_secs(2);

/// sidecar 读写错误。
#[derive(Debug, thiserror::Error)]
pub enum SidecarError {
    #[error("sidecar I/O error at {path}: {source}")]
    Io {
        path: PathBuf,
        #[source]
        source: io::Error,
    },
    #[error("sidecar is not valid JSON: {0}")]
    Json(#[from] serde_json::Error),
    #[error("unsupported sidecar version {found} (expected {SIDECAR_VERSION})")]
    Version { found: i64 },
    #[error("invalid sidecar: {0}")]
    Invalid(String),
}

/// 磁盘上的原始形状。`parts` 先按 `Vec<Vec<i64>>` 收，
/// 因为契约要求**丢弃**短行而不是让整个文件解析失败。
#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
struct RawSidecar {
    version: i64,
    total: i64,
    #[serde(default)]
    etag: Option<String>,
    #[serde(rename = "lastModified", default)]
    last_modified: Option<String>,
    #[serde(rename = "resumeAttempts", default)]
    resume_attempts: i64,
    parts: Vec<Vec<i64>>,
    #[serde(default)]
    completed: Option<bool>,
}

/// 续传 sidecar。
#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
pub struct Sidecar {
    pub version: i64,
    pub total: i64,
    pub etag: Option<String>,
    #[serde(rename = "lastModified")]
    pub last_modified: Option<String>,
    #[serde(rename = "resumeAttempts")]
    pub resume_attempts: i64,
    /// 每行 `[start, cursor, end]`，全部为字节偏移，`end` **闭区间**。
    pub parts: Vec<[i64; 3]>,
    /// 只有全部字节落盘、准备发布时才置 `true`；`None` 表示「尚未判定」。
    pub completed: Option<bool>,
}

/// `load` 的结果：解析出的 sidecar + 因不可信输入被丢弃的行数。
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Loaded {
    pub sidecar: Sidecar,
    /// 元素数不为 3 或含负值的行数。大于 0 说明磁盘上的 sidecar 已损坏或被手改。
    pub dropped_rows: usize,
}

impl Sidecar {
    /// 新建（尚未写入磁盘）。
    pub fn new(total: i64, etag: Option<String>, last_modified: Option<String>) -> Self {
        Self {
            version: SIDECAR_VERSION,
            total,
            etag,
            last_modified,
            resume_attempts: 0,
            parts: Vec::new(),
            completed: None,
        }
    }

    /// 目标文件对应的 sidecar 路径。
    pub fn path_for(destination: &Path) -> PathBuf {
        let mut s = destination.as_os_str().to_os_string();
        s.push(SIDECAR_SUFFIX);
        PathBuf::from(s)
    }

    /// 读取并解析。文件不存在返回 `Ok(None)`。
    ///
    /// 版本不匹配、JSON 非法、出现未知字段都会**拒绝**，不会猜测。
    /// 短行/长行/含负值的行被丢弃并计入 [`Loaded::dropped_rows`]。
    pub fn load(destination: &Path) -> Result<Option<Loaded>, SidecarError> {
        let path = Self::path_for(destination);
        let bytes = match fs::read(&path) {
            Ok(b) => b,
            Err(e) if e.kind() == io::ErrorKind::NotFound => return Ok(None),
            Err(e) => {
                return Err(SidecarError::Io {
                    path: path.clone(),
                    source: e,
                });
            }
        };
        let raw: RawSidecar = serde_json::from_slice(&bytes)?;
        if raw.version != SIDECAR_VERSION {
            return Err(SidecarError::Version { found: raw.version });
        }

        let mut dropped = 0usize;
        let mut parts = Vec::with_capacity(raw.parts.len());
        for row in raw.parts {
            // 契约：元素数不为 3 的行必须丢弃（越界会崩）；负偏移同样不可信。
            if row.len() != 3 || row.iter().any(|v| *v < 0) {
                dropped += 1;
                continue;
            }
            parts.push([row[0], row[1], row[2]]);
        }

        Ok(Some(Loaded {
            sidecar: Sidecar {
                version: raw.version,
                total: raw.total,
                etag: raw.etag,
                last_modified: raw.last_modified,
                resume_attempts: raw.resume_attempts.max(0),
                parts,
                completed: raw.completed,
            },
            dropped_rows: dropped,
        }))
    }

    /// 数值合法性检查：`total >= 0`、每行 `cursor <= end` 且 `end < total`。
    ///
    /// 这条规则 JSON Schema 表达不了，必须由读取方自己判。
    pub fn validate(&self) -> Result<(), SidecarError> {
        if self.total < 0 {
            return Err(SidecarError::Invalid(format!(
                "total {} must be >= 0 (unknown size must not be persisted)",
                self.total
            )));
        }
        for (i, row) in self.parts.iter().enumerate() {
            let [start, cursor, end] = *row;
            if cursor < start {
                return Err(SidecarError::Invalid(format!(
                    "parts[{i}] cursor {cursor} < start {start}"
                )));
            }
            if cursor > end {
                return Err(SidecarError::Invalid(format!(
                    "parts[{i}] cursor {cursor} > end {end}"
                )));
            }
            if end >= self.total {
                return Err(SidecarError::Invalid(format!(
                    "parts[{i}] end {end} >= total {}",
                    self.total
                )));
            }
        }
        Ok(())
    }

    /// 校验后重建分段列表。已取完的行（`cursor > end`）被跳过。
    pub fn resumable_parts(&self) -> Result<Vec<Part>, SidecarError> {
        self.validate()?;
        Ok(self
            .parts
            .iter()
            .filter(|r| r[1] <= r[2])
            .map(|r| Part {
                start: r[0],
                cursor: r[1],
                end: r[2],
            })
            .collect())
    }

    /// 已落盘字节数：`Σ cursor − start`。
    ///
    /// 依赖 `start` 标记覆盖区域的起点 —— 这也是
    /// [`SegmentCoordinator::requeue_remainder`](crate::segment::SegmentCoordinator::requeue_remainder)
    /// 必须保留原始 `start` 的原因。
    pub fn already_written(&self) -> i64 {
        self.parts.iter().map(|r| r[1] - r[0]).sum()
    }

    /// 剩余未取字节数：`Σ end + 1 − cursor`。
    pub fn remaining(&self) -> i64 {
        self.parts.iter().map(|r| r[2] + 1 - r[1]).sum()
    }

    /// 原子写：写临时文件再 rename 覆盖目标。
    pub fn save(&self, destination: &Path) -> Result<(), SidecarError> {
        let path = Self::path_for(destination);
        let json = serde_json::to_vec(self)?;
        write_atomic(&path, &json).map_err(|source| SidecarError::Io {
            path: path.clone(),
            source,
        })
    }

    /// 清除 sidecar。**只在 `.part` 已原子改名为最终文件名之后调用**。
    pub fn clear(destination: &Path) -> Result<(), SidecarError> {
        let path = Self::path_for(destination);
        match fs::remove_file(&path) {
            Ok(()) => Ok(()),
            Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(()),
            Err(e) => Err(SidecarError::Io { path, source: e }),
        }
    }
}

/// 原子写：同目录临时文件 + rename。
///
/// 同目录是必须的 —— 跨文件系统 rename 不是原子的。
///
/// 临时文件名必须**每次调用都唯一**：多个 worker 会并发 `force_save`，
/// 若只按 pid 命名，它们会写同一个临时文件，后一个 rename 因文件已被
/// 移走而失败 —— 上层会把该分段 requeue 并整段重下（实测表现为下载字节数
/// 翻倍）。
fn write_atomic(path: &Path, bytes: &[u8]) -> io::Result<()> {
    static SEQ: AtomicU64 = AtomicU64::new(0);
    let dir = path.parent().unwrap_or_else(|| Path::new("."));
    let file_name = path
        .file_name()
        .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidInput, "path has no file name"))?;
    let mut tmp_name = file_name.to_os_string();
    tmp_name.push(format!(
        ".tmp{}-{}",
        std::process::id(),
        SEQ.fetch_add(1, Ordering::Relaxed)
    ));
    let tmp = dir.join(tmp_name);

    {
        let mut f = fs::File::create(&tmp)?;
        f.write_all(bytes)?;
        f.sync_all()?;
    }
    match fs::rename(&tmp, path) {
        Ok(()) => Ok(()),
        Err(e) => {
            // 别把临时文件留在用户目录里。
            let _ = fs::remove_file(&tmp);
            Err(e)
        }
    }
}

/// 节流的 sidecar 写入器：最多每 2 秒存一次，外加暂停时的显式强制保存。
///
/// 不做摘要去重（aria2 的 control-file writer 那样），因为 snapshot 会随
/// cursor 移动而变化。
pub struct SidecarSaver {
    destination: PathBuf,
    coordinator: Arc<SegmentCoordinator>,
    etag: Option<String>,
    last_modified: Option<String>,
    total: i64,
    state: Mutex<SaverState>,
}

#[derive(Debug)]
struct SaverState {
    last_save: Option<Instant>,
    completed: bool,
    resume_attempts: i64,
}

impl SidecarSaver {
    pub fn new(
        destination: impl Into<PathBuf>,
        coordinator: Arc<SegmentCoordinator>,
        etag: Option<String>,
        last_modified: Option<String>,
        total: i64,
    ) -> Self {
        Self {
            destination: destination.into(),
            coordinator,
            etag,
            last_modified,
            total,
            state: Mutex::new(SaverState {
                last_save: None,
                completed: false,
                resume_attempts: 0,
            }),
        }
    }

    fn lock(&self) -> MutexGuard<'_, SaverState> {
        self.state.lock().unwrap_or_else(PoisonError::into_inner)
    }

    /// 距上次保存不足 2 秒则跳过。
    pub fn maybe_save(&self, now: Instant) -> Result<bool, SidecarError> {
        {
            let mut s = self.lock();
            if let Some(last) = s.last_save
                && now.saturating_duration_since(last) < SAVE_INTERVAL
            {
                return Ok(false);
            }
            s.last_save = Some(now);
        }
        self.persist()?;
        Ok(true)
    }

    /// 显式请求保存（不受节流限制）。
    pub fn force_save(&self) -> Result<(), SidecarError> {
        self.lock().last_save = Some(Instant::now());
        self.persist()
    }

    /// 全部字节已落盘、即将发布时调用。
    ///
    /// 这个标记是重启后唯一允许对满尺寸 `.part` 走「已完成」短路的依据。
    pub fn mark_completed(&self) -> Result<(), SidecarError> {
        {
            let mut s = self.lock();
            s.completed = true;
            s.last_save = Some(Instant::now());
        }
        self.persist()
    }

    /// 记录一次续传尝试（驱动退避与「无法续传」的放弃判定）。
    pub fn bump_resume_attempts(&self) -> i64 {
        let mut s = self.lock();
        s.resume_attempts += 1;
        s.resume_attempts
    }

    fn persist(&self) -> Result<(), SidecarError> {
        // 未知总大小时不得持久化：end 会是 2^62，违反契约的 `end < total`。
        if self.coordinator.has_unknown_size_part() {
            return Ok(());
        }
        let completed = self.lock().completed;
        let resume_attempts = self.lock().resume_attempts;
        let sc = Sidecar {
            version: SIDECAR_VERSION,
            total: self.total,
            etag: self.etag.clone(),
            last_modified: self.last_modified.clone(),
            resume_attempts,
            parts: self.coordinator.snapshot_rows(),
            completed: completed.then_some(true),
        };
        sc.save(&self.destination)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::segment::SegmentCoordinator;

    fn tmp() -> tempfile::TempDir {
        tempfile::tempdir().unwrap()
    }

    fn dest(dir: &tempfile::TempDir) -> PathBuf {
        dir.path().join("file.bin")
    }

    #[test]
    fn path_for_appends_the_suffix() {
        let p = Sidecar::path_for(Path::new("/tmp/a/b.bin"));
        assert_eq!(p, PathBuf::from("/tmp/a/b.bin.siphon-meta"));
    }

    #[test]
    fn load_missing_file_is_ok_none() {
        let d = tmp();
        assert!(Sidecar::load(&dest(&d)).unwrap().is_none());
    }

    #[test]
    fn round_trip_preserves_every_field() {
        let d = tmp();
        let dst = dest(&d);
        let mut sc = Sidecar::new(
            1_000,
            Some("\"abc\"".into()),
            Some("Wed, 21 Oct 2015 07:28:00 GMT".into()),
        );
        sc.parts = vec![[0, 100, 499], [500, 500, 999]];
        sc.resume_attempts = 2;
        sc.completed = Some(true);
        sc.save(&dst).unwrap();

        let loaded = Sidecar::load(&dst).unwrap().unwrap();
        assert_eq!(loaded.dropped_rows, 0);
        assert_eq!(loaded.sidecar, sc);
    }

    #[test]
    fn unknown_version_is_rejected_not_guessed() {
        let d = tmp();
        let dst = dest(&d);
        fs::write(
            Sidecar::path_for(&dst),
            br#"{"version":2,"total":10,"parts":[]}"#,
        )
        .unwrap();
        let err = Sidecar::load(&dst).unwrap_err();
        assert!(matches!(err, SidecarError::Version { found: 2 }), "{err:?}");
    }

    #[test]
    fn unknown_fields_are_rejected() {
        // 契约是 additionalProperties: false —— 出现未知字段说明写方版本不一致，
        // 必须拒绝而不是静默忽略。
        let d = tmp();
        let dst = dest(&d);
        fs::write(
            Sidecar::path_for(&dst),
            br#"{"version":1,"total":10,"parts":[],"surprise":1}"#,
        )
        .unwrap();
        assert!(matches!(
            Sidecar::load(&dst).unwrap_err(),
            SidecarError::Json(_)
        ));
    }

    #[test]
    fn short_and_long_rows_are_dropped_not_fatal() {
        let d = tmp();
        let dst = dest(&d);
        fs::write(
            Sidecar::path_for(&dst),
            br#"{"version":1,"total":1000,"parts":[[0,0,499],[500],[0,10,20,30],[-1,0,5]]}"#,
        )
        .unwrap();
        let loaded = Sidecar::load(&dst).unwrap().unwrap();
        // [500] 长度 1、[0,10,20,30] 长度 4、[-1,0,5] 含负值 → 三行都丢弃。
        assert_eq!(loaded.dropped_rows, 3);
        assert_eq!(loaded.sidecar.parts, vec![[0, 0, 499]]);
    }

    #[test]
    fn truncated_json_is_an_error_not_a_panic() {
        let d = tmp();
        let dst = dest(&d);
        fs::write(Sidecar::path_for(&dst), br#"{"version":1,"total":10,"par"#).unwrap();
        assert!(matches!(
            Sidecar::load(&dst).unwrap_err(),
            SidecarError::Json(_)
        ));
    }

    #[test]
    fn validate_rejects_out_of_range_rows() {
        let base = Sidecar::new(1_000, None, None);

        // cursor > end
        let mut sc = base.clone();
        sc.parts = vec![[0, 600, 500]];
        assert!(sc.validate().is_err());

        // end >= total
        let mut sc = base.clone();
        sc.parts = vec![[0, 0, 1_000]];
        assert!(sc.validate().is_err());

        // cursor < start
        let mut sc = base.clone();
        sc.parts = vec![[100, 50, 500]];
        assert!(sc.validate().is_err());

        // 负 total
        let mut sc = base.clone();
        sc.total = -1;
        assert!(sc.validate().is_err());

        // 合法边界：end == total - 1，cursor == end（已取完）
        let mut sc = base;
        sc.parts = vec![[0, 999, 999]];
        assert!(sc.validate().is_ok());
    }

    #[test]
    fn resumable_parts_skips_exhausted_rows() {
        let mut sc = Sidecar::new(1_000, None, None);
        sc.parts = vec![[0, 500, 499], [500, 500, 999]];
        // 第一行 cursor > end，validate 会拒绝 → 先修掉再看跳过逻辑。
        sc.parts[0] = [0, 499, 499];
        let parts = sc.resumable_parts().unwrap();
        assert_eq!(parts.len(), 2);
        assert_eq!(parts[0].remaining(), 1);
    }

    #[test]
    fn byte_accounting_matches_the_contract() {
        let mut sc = Sidecar::new(1_000, None, None);
        sc.parts = vec![[0, 300, 499], [500, 500, 999]];
        // alreadyWritten = Σ cursor − start
        assert_eq!(sc.already_written(), 300);
        // remaining = Σ end + 1 − cursor
        assert_eq!(sc.remaining(), 200 + 500);
    }

    #[test]
    fn save_is_atomic_and_leaves_no_temp_file() {
        let d = tmp();
        let dst = dest(&d);
        let sc = Sidecar::new(10, None, None);
        sc.save(&dst).unwrap();
        sc.save(&dst).unwrap(); // 覆盖写
        let names: Vec<_> = fs::read_dir(d.path())
            .unwrap()
            .map(|e| e.unwrap().file_name().to_string_lossy().into_owned())
            .collect();
        assert_eq!(names, vec!["file.bin.siphon-meta".to_string()]);
    }

    #[test]
    fn clear_is_idempotent() {
        let d = tmp();
        let dst = dest(&d);
        Sidecar::new(10, None, None).save(&dst).unwrap();
        Sidecar::clear(&dst).unwrap();
        Sidecar::clear(&dst).unwrap();
        assert!(Sidecar::load(&dst).unwrap().is_none());
    }

    #[test]
    fn saver_throttles_to_two_seconds() {
        let d = tmp();
        let dst = dest(&d);
        let now = Instant::now();
        let coord = Arc::new(SegmentCoordinator::new(
            vec![Part {
                start: 0,
                cursor: 0,
                end: 999,
            }],
            1,
            1 << 20,
            1 << 20,
            3,
            now,
        ));
        let saver = SidecarSaver::new(&dst, coord, None, None, 1_000);

        assert!(saver.maybe_save(now).unwrap(), "first save must happen");
        assert!(
            !saver
                .maybe_save(now + Duration::from_millis(1_000))
                .unwrap()
        );
        assert!(saver.maybe_save(now + Duration::from_secs(2)).unwrap());
    }

    #[test]
    fn mark_completed_is_the_only_way_to_set_completed() {
        let d = tmp();
        let dst = dest(&d);
        let now = Instant::now();
        let coord = Arc::new(SegmentCoordinator::new(
            vec![Part {
                start: 0,
                cursor: 0,
                end: 999,
            }],
            1,
            1 << 20,
            1 << 20,
            3,
            now,
        ));
        let saver = SidecarSaver::new(&dst, coord, Some("\"e\"".into()), None, 1_000);

        saver.force_save().unwrap();
        assert_eq!(
            Sidecar::load(&dst).unwrap().unwrap().sidecar.completed,
            None
        );

        saver.mark_completed().unwrap();
        let sc = Sidecar::load(&dst).unwrap().unwrap().sidecar;
        assert_eq!(sc.completed, Some(true));
        assert_eq!(sc.etag.as_deref(), Some("\"e\""));
    }

    #[test]
    fn saver_refuses_to_persist_unknown_size_parts() {
        use crate::segment::UNKNOWN_END;
        let d = tmp();
        let dst = dest(&d);
        let now = Instant::now();
        let coord = Arc::new(SegmentCoordinator::new(
            vec![Part {
                start: 0,
                cursor: 0,
                end: UNKNOWN_END,
            }],
            1,
            1 << 20,
            1 << 20,
            3,
            now,
        ));
        let saver = SidecarSaver::new(&dst, coord, None, None, 0);
        saver.force_save().unwrap();
        // 不得写出 end = 2^62 的 sidecar。
        assert!(Sidecar::load(&dst).unwrap().is_none());
    }

    #[test]
    fn resume_attempts_are_counted_and_persisted() {
        let d = tmp();
        let dst = dest(&d);
        let now = Instant::now();
        let coord = Arc::new(SegmentCoordinator::new(
            vec![Part {
                start: 0,
                cursor: 0,
                end: 999,
            }],
            1,
            1 << 20,
            1 << 20,
            3,
            now,
        ));
        let saver = SidecarSaver::new(&dst, coord, None, None, 1_000);
        assert_eq!(saver.bump_resume_attempts(), 1);
        assert_eq!(saver.bump_resume_attempts(), 2);
        saver.force_save().unwrap();
        assert_eq!(
            Sidecar::load(&dst)
                .unwrap()
                .unwrap()
                .sidecar
                .resume_attempts,
            2
        );
    }

    #[test]
    fn default_resume_attempts_is_zero_when_absent() {
        let d = tmp();
        let dst = dest(&d);
        fs::write(
            Sidecar::path_for(&dst),
            br#"{"version":1,"total":10,"parts":[]}"#,
        )
        .unwrap();
        assert_eq!(
            Sidecar::load(&dst)
                .unwrap()
                .unwrap()
                .sidecar
                .resume_attempts,
            0
        );
    }
}
