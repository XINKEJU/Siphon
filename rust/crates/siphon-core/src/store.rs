//! 任务持久化：`tasks.json` 的唯一读写方。
//!
//! 对齐 Swift `TaskRepository` + `TaskPersistenceWriter` 的**磁盘语义**，
//! 但只保留与平台无关的部分（文件定位、编解码、备份轮转、写入闸门）。
//!
//! # 三条硬规则
//!
//! 1. **读不出来的现场绝不被覆盖**。主文件解析失败时先把它归档成
//!    `tasks.json.unreadable-<秒>`；连归档都失败就**整场封笔**
//!    （[`StoreError::WriteBlocked`]）。宁可这次不保存，也不能用空列表
//!    盖掉唯一一份用户数据。
//! 2. **没成功读过就不许写**。`load()` 之前调用 `save()` 一律
//!    [`StoreError::NotLoaded`] —— 否则启动早期的一次空保存会清空任务列表。
//! 3. **空数组可能是异常**。主文件是 `[]`、但上次成功保存过多条（记在
//!    `tasks.json.count`）时，从三代备份里找最近一份非空恢复并给出提示。
//!
//! # 为什么备份是三代
//!
//! 一次坏保存会毁掉主文件；如果同时要轮转备份，就会把唯一的好副本也
//! 挪进坏副本的位置。三代让「主 + 两次历史」互不覆盖，最坏情况仍可回滚。
//!
//! # 合并写入
//!
//! Swift 用专门的写入线程去抖（几千条任务时每次状态变化都编码 + 落盘会卡顿）。
//! 这里**不做线程**：`save()` 是同步原子写，由调度器在每轮 tick 末尾统一调用
//! 一次。同样把 N 次变化折叠成一次写，且没有跨线程状态。

use std::fs;
use std::io;
use std::path::{Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};

use crate::model::TaskRecord;
use crate::state::DownloadState;

/// 主文件名。跨端契约 `task-record.v1.json` 描述的是**行**，文件名由 Swift 版定。
pub const TASKS_FILE: &str = "tasks.json";
/// 一代备份。
pub const BACKUP_1: &str = "tasks.json.bak";
/// 二代备份。
pub const BACKUP_2: &str = "tasks.json.bak2";
/// 三代备份。
pub const BACKUP_3: &str = "tasks.json.bak3";
/// 上次成功保存的条数（判断「主文件被异常写空」的基线）。
pub const COUNT_FILE: &str = "tasks.json.count";

const BACKUPS: [&str; 3] = [BACKUP_1, BACKUP_2, BACKUP_3];

#[derive(Debug, thiserror::Error)]
pub enum StoreError {
    #[error("尚未成功读取过任务文件，拒绝写入以免覆盖唯一现场")]
    NotLoaded,
    #[error("本会话已封笔：读到的现场无法归档，拒绝写入以免覆盖唯一现场")]
    WriteBlocked,
    #[error("I/O 错误：{0}")]
    Io(#[from] io::Error),
    #[error("序列化失败：{0}")]
    Encode(#[from] serde_json::Error),
}

/// 一次加载的结果。`notices` 按发生顺序排列，调用方取最后一条作为启动提示。
#[derive(Debug, Default, Clone, PartialEq, Eq)]
pub struct LoadReport {
    pub notices: Vec<String>,
    pub restored_from_backup: bool,
    /// 解析失败的主文件被归档到哪（`None` 表示主文件可读或不存在）。
    pub archived_unreadable: Option<PathBuf>,
}

impl LoadReport {
    /// 最后一条提示（给启动 banner 用）。
    pub fn last_notice(&self) -> Option<&str> {
        self.notices.last().map(String::as_str)
    }
}

/// 一次保存的结果。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct SaveReport {
    pub written: usize,
    /// 是否轮转了历史（备份被挪动）。
    pub rotated: bool,
}

/// `tasks.json` 的读写方。持有内存表，但**内存表的顺序即显示顺序**。
pub struct TaskStore {
    dir: PathBuf,
    records: Vec<TaskRecord>,
    /// 成功读过（或成功写过）之前禁止落盘。
    has_loaded: bool,
    /// 归档失败后置位：整场不再落盘。
    write_blocked: bool,
    /// 上次成功保存的条数基线；0 表示没有基线（首次升级）。
    baseline: usize,
}

impl TaskStore {
    pub fn new(dir: impl Into<PathBuf>) -> Self {
        Self {
            dir: dir.into(),
            records: Vec::new(),
            has_loaded: false,
            write_blocked: false,
            baseline: 0,
        }
    }

    /// 构造并立即加载。加载失败也算「读过」—— 只要现场被妥善归档。
    pub fn open(dir: impl Into<PathBuf>) -> (Self, LoadReport) {
        let mut store = Self::new(dir);
        let report = store.load();
        (store, report)
    }

    pub fn directory(&self) -> &Path {
        &self.dir
    }

    pub fn primary_path(&self) -> PathBuf {
        self.dir.join(TASKS_FILE)
    }

    pub fn records(&self) -> &[TaskRecord] {
        &self.records
    }

    pub fn is_empty(&self) -> bool {
        self.records.is_empty()
    }

    pub fn len(&self) -> usize {
        self.records.len()
    }

    pub fn get(&self, id: &str) -> Option<&TaskRecord> {
        self.records.iter().find(|r| r.id == id)
    }

    pub fn get_mut(&mut self, id: &str) -> Option<&mut TaskRecord> {
        self.records.iter_mut().find(|r| r.id == id)
    }

    /// 整体替换内存表（导入、重排后调用）。不改磁盘。
    pub fn replace(&mut self, records: Vec<TaskRecord>) {
        self.records = records;
    }

    /// 按 id 覆盖插入；不存在则追加到末尾（保持创建顺序）。
    pub fn upsert(&mut self, record: TaskRecord) {
        match self.records.iter_mut().find(|r| r.id == record.id) {
            Some(slot) => *slot = record,
            None => self.records.push(record),
        }
    }

    pub fn remove(&mut self, id: &str) -> Option<TaskRecord> {
        let index = self.records.iter().position(|r| r.id == id)?;
        Some(self.records.remove(index))
    }

    /// 被上次退出**打断**的任务（不是用户暂停、也不是终态）。
    ///
    /// 这批任务在启动时应当恢复成 `Paused` 并提示「上次未完成」，
    /// 而不是悄悄继续 —— 引擎侧的句柄/GID 不过夜。
    pub fn interrupted(&self) -> Vec<String> {
        self.records
            .iter()
            .filter(|r| r.was_interrupted())
            .map(|r| r.id.clone())
            .collect()
    }

    // ------------------------------------------------------------ 读

    /// 读主文件；坏文件归档；空文件按基线从备份恢复。
    pub fn load(&mut self) -> LoadReport {
        let mut report = LoadReport::default();
        let baseline = fs::read_to_string(self.dir.join(COUNT_FILE))
            .ok()
            .and_then(|s| s.trim().parse::<usize>().ok())
            .unwrap_or(0);
        self.baseline = baseline;

        let primary = self.read_one(&self.primary_path(), &mut report);
        let backups: Vec<Option<Vec<TaskRecord>>> = BACKUPS
            .iter()
            .map(|name| {
                let path = self.dir.join(name);
                // 备份坏了不单独提示：它本来只是回滚点，静默跳过即可。
                decode(&path).ok().flatten()
            })
            .collect();

        let chosen = match primary {
            Some(records) if records.is_empty() && baseline > 0 => {
                // 主文件是合法空数组，但上次保存过 N 条：找最近一份非空备份。
                let mut picked = None;
                for (index, backup) in backups.iter().enumerate() {
                    if let Some(records) = backup.as_ref().filter(|r| !r.is_empty()) {
                        report.notices.push(format!(
                            "任务列表主文件为空，已从{}恢复 {} 条任务",
                            backup_label(index),
                            records.len()
                        ));
                        report.restored_from_backup = true;
                        picked = Some(records.clone());
                        break;
                    }
                }
                picked.or(Some(records))
            }
            Some(records) => Some(records),
            None if report.archived_unreadable.is_some() => {
                // 主文件损坏且已归档：从备份恢复。
                let mut picked = None;
                for (index, backup) in backups.iter().enumerate() {
                    if let Some(records) = backup.as_ref().filter(|r| !r.is_empty()) {
                        report.notices.push(format!(
                            "任务列表主文件损坏，已从{}恢复 {} 条任务",
                            backup_label(index),
                            records.len()
                        ));
                        report.restored_from_backup = true;
                        picked = Some(records.clone());
                        break;
                    }
                }
                picked
            }
            None => {
                // 主文件不存在：可能是首次运行，也可能整个目录被搬走了。
                let mut picked = None;
                for (index, backup) in backups.iter().enumerate() {
                    if let Some(records) = backup.as_ref().filter(|r| !r.is_empty()) {
                        report.notices.push(format!(
                            "任务列表主文件缺失，已从{}恢复 {} 条任务",
                            backup_label(index),
                            records.len()
                        ));
                        report.restored_from_backup = true;
                        picked = Some(records.clone());
                        break;
                    }
                }
                picked
            }
        };

        self.records = chosen.unwrap_or_default();
        // 只要没有封笔，就算「读过」—— 即使磁盘上一片空白（首次运行）。
        self.has_loaded = !self.write_blocked;
        report
    }

    /// 读单份文件。`None` 表示不存在或已损坏（损坏时会归档并写提示）。
    fn read_one(&mut self, path: &Path, report: &mut LoadReport) -> Option<Vec<TaskRecord>> {
        match fs::read(path) {
            Ok(bytes) => match serde_json::from_slice::<Vec<TaskRecord>>(&bytes) {
                Ok(records) => Some(records),
                Err(error) => {
                    let archived = self.archive_unreadable(path);
                    match archived {
                        Ok(target) => {
                            report.notices.push(format!(
                                "任务列表无法解析（{error}），已保留现场到 {}",
                                target.display()
                            ));
                            report.archived_unreadable = Some(target);
                        }
                        Err(error) => {
                            // 连现场都存不下来：封笔。宁可这次不保存。
                            self.write_blocked = true;
                            report.notices.push(format!(
                                "任务列表无法解析且现场保留失败（{error}），本次会话不会写盘"
                            ));
                        }
                    }
                    None
                }
            },
            Err(error) if error.kind() == io::ErrorKind::NotFound => None,
            Err(_) => None,
        }
    }

    /// 把坏文件挪到 `tasks.json.unreadable-<秒>`，绝不覆盖已有归档。
    fn archive_unreadable(&self, path: &Path) -> Result<PathBuf, io::Error> {
        fs::create_dir_all(&self.dir)?;
        let stamp = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_secs())
            .unwrap_or(0);
        let mut target = self.dir.join(format!("{TASKS_FILE}.unreadable-{stamp}"));
        let mut suffix = 1;
        while target.exists() {
            target = self
                .dir
                .join(format!("{TASKS_FILE}.unreadable-{stamp}-{suffix}"));
            suffix += 1;
        }
        fs::rename(path, &target)?;
        Ok(target)
    }

    // ------------------------------------------------------------ 写

    /// 保存并轮转备份。写之前把每条记录规范化为磁盘形态（维护 `wasActive`）。
    pub fn save(&mut self) -> Result<SaveReport, StoreError> {
        self.save_with(true)
    }

    /// `rotate = false` 用于「刚从一个坏文件恢复」：此时磁盘上那份可能是坏的，
    /// 不能把它轮转进备份位（会挤掉唯一的好副本）。
    pub fn save_with(&mut self, rotate: bool) -> Result<SaveReport, StoreError> {
        if self.write_blocked {
            return Err(StoreError::WriteBlocked);
        }
        if !self.has_loaded {
            return Err(StoreError::NotLoaded);
        }
        fs::create_dir_all(&self.dir)?;

        let rows: Vec<TaskRecord> = self.records.iter().map(prepare_for_disk).collect();
        let bytes = serde_json::to_vec(&rows)?;

        let rotated = rotate && self.rotate_backups()?;
        write_atomic(&self.primary_path(), &bytes)?;
        // 基线只在主文件确实换成这份内容后才更新。
        self.baseline = rows.len();
        let _ = fs::write(self.dir.join(COUNT_FILE), rows.len().to_string());

        Ok(SaveReport {
            written: rows.len(),
            rotated,
        })
    }

    /// 主 → bak → bak2 → bak3。从旧到新挪，避免覆盖。
    fn rotate_backups(&self) -> Result<bool, io::Error> {
        let primary = self.primary_path();
        if !primary.exists() {
            return Ok(false);
        }
        for (from, to) in [
            (BACKUP_2, BACKUP_3),
            (BACKUP_1, BACKUP_2),
            (TASKS_FILE, BACKUP_1),
        ] {
            let from = self.dir.join(from);
            if from.exists() {
                fs::copy(&from, self.dir.join(to))?;
            }
        }
        Ok(true)
    }
}

/// 磁盘形态：`wasActive` 只在 `active`/`pending` 时为真，其余显式清掉。
///
/// 这条规则决定了重启行为：终态与用户暂停的任务**不得**被当成「被打断」
/// 而在下次启动自动重开。
fn prepare_for_disk(record: &TaskRecord) -> TaskRecord {
    let mut out = record.clone();
    let in_flight = matches!(
        DownloadState::parse(&out.state),
        Some(DownloadState::Active) | Some(DownloadState::Pending)
    );
    out.was_active = in_flight.then_some(true);
    out
}

impl TaskRecord {
    /// 上次是被「退出」打断的（而非用户暂停、也不是已经结束）。
    pub fn was_interrupted(&self) -> bool {
        if self.was_active != Some(true) {
            return false;
        }
        matches!(
            DownloadState::parse(&self.state),
            Some(DownloadState::Active) | Some(DownloadState::Pending)
        )
    }

    /// 恢复后的内存状态。
    ///
    /// 非终态一律降为 `Paused`：引擎侧的句柄/GID/分段游标不过夜，
    /// 假装还在下载只会得到一个永远卡在 `Active` 的行。唯一例外是
    /// **尚未到点的定时任务**保持 `Pending`，由调度器到点自动开始。
    pub fn restored_state(&self) -> DownloadState {
        let saved = DownloadState::parse(&self.state).unwrap_or(DownloadState::Paused);
        if saved == DownloadState::Pending && self.start_at.is_some() {
            return DownloadState::Pending;
        }
        if saved.is_terminal() {
            saved
        } else {
            DownloadState::Paused
        }
    }
}

fn backup_label(index: usize) -> &'static str {
    match index {
        0 => "一代备份",
        1 => "二代备份",
        _ => "三代备份",
    }
}

/// 临时文件 + rename：浏览器/其他进程不会读到半截 JSON。
fn write_atomic(path: &Path, bytes: &[u8]) -> io::Result<()> {
    let tmp = path.with_extension("json.tmp");
    fs::write(&tmp, bytes)?;
    // 先落盘再改名：崩溃在两者之间只会留下 tmp，不会损坏主文件。
    if let Ok(file) = fs::File::open(&tmp) {
        let _ = file.sync_all();
    }
    fs::rename(&tmp, path)
}

/// 解码一份文件。不存在与损坏都返回 `Ok(None)` —— 备份不需要区分这个。
fn decode(path: &Path) -> io::Result<Option<Vec<TaskRecord>>> {
    let bytes = match fs::read(path) {
        Ok(b) => b,
        Err(e) if e.kind() == io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(e),
    };
    Ok(serde_json::from_slice(&bytes).ok())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn record(id: &str, state: &str) -> TaskRecord {
        TaskRecord {
            id: id.into(),
            name: format!("{id}.bin"),
            source: format!("https://example.com/{id}.bin"),
            destination: format!("/tmp/{id}.bin"),
            proto: "https".into(),
            state: state.into(),
            queue_name: "main".into(),
            downloaded: 10,
            total: 100,
            error: None,
            last_attempt_at: None,
            completed_at: None,
            uploaded: None,
            origin: None,
            options: None,
            checksum: None,
            mirrors: None,
            piece_hashes: None,
            piece_length: None,
            speed_limit: None,
            priority: None,
            boost: None,
            connections: None,
            ytdlp: None,
            ytdlp_format: None,
            gallerydl: None,
            hls_bandwidth: None,
            category: None,
            note: None,
            start_at: None,
            was_active: None,
            created_at: None,
            extra: Default::default(),
        }
    }

    #[test]
    fn first_run_has_no_records_and_can_save() {
        let dir = tempfile::tempdir().unwrap();
        let (mut store, report) = TaskStore::open(dir.path());
        assert!(store.is_empty());
        assert!(report.notices.is_empty());
        assert!(!report.restored_from_backup);
        // 首次运行可以保存（空列表），因为「读过了」。
        let saved = store.save().expect("首次保存应成功");
        assert_eq!(saved.written, 0);
        assert!(!saved.rotated, "没有主文件时不该轮转");
    }

    #[test]
    fn save_before_load_is_refused() {
        let dir = tempfile::tempdir().unwrap();
        let mut store = TaskStore::new(dir.path());
        assert!(matches!(store.save(), Err(StoreError::NotLoaded)));
        assert!(!store.primary_path().exists());
    }

    #[test]
    fn round_trip_preserves_order_and_fields() {
        let dir = tempfile::tempdir().unwrap();
        let (mut store, _) = TaskStore::open(dir.path());
        store.upsert(record("a", "completed"));
        store.upsert(record("b", "paused"));
        store.upsert(record("c", "error"));
        store.save().unwrap();

        let (reopened, report) = TaskStore::open(dir.path());
        assert!(report.notices.is_empty());
        let ids: Vec<&str> = reopened.records().iter().map(|r| r.id.as_str()).collect();
        assert_eq!(ids, vec!["a", "b", "c"]);
        assert_eq!(reopened.get("b").unwrap().downloaded, 10);
    }

    #[test]
    fn upsert_replaces_in_place() {
        let dir = tempfile::tempdir().unwrap();
        let (mut store, _) = TaskStore::open(dir.path());
        store.upsert(record("a", "pending"));
        store.upsert(record("b", "pending"));
        let mut updated = record("a", "completed");
        updated.downloaded = 100;
        store.upsert(updated);
        assert_eq!(store.len(), 2);
        assert_eq!(store.records()[0].downloaded, 100);
        assert_eq!(store.records()[0].state, "completed");
    }

    #[test]
    fn remove_returns_the_row() {
        let dir = tempfile::tempdir().unwrap();
        let (mut store, _) = TaskStore::open(dir.path());
        store.upsert(record("a", "pending"));
        let removed = store.remove("a").expect("应能删掉");
        assert_eq!(removed.id, "a");
        assert!(store.remove("a").is_none());
        assert!(store.is_empty());
    }

    #[test]
    fn corrupt_primary_is_archived_and_backup_restored() {
        let dir = tempfile::tempdir().unwrap();
        let (mut store, _) = TaskStore::open(dir.path());
        store.upsert(record("a", "completed"));
        store.save().unwrap();
        // 第二次保存会把 a 轮转进 bak。
        store.upsert(record("b", "completed"));
        store.save().unwrap();
        assert!(dir.path().join(BACKUP_1).exists());

        // 把主文件写坏。
        fs::write(store.primary_path(), b"{not json").unwrap();
        let (reopened, report) = TaskStore::open(dir.path());
        assert!(report.archived_unreadable.is_some(), "坏文件必须被归档");
        let archived = report.archived_unreadable.unwrap();
        assert!(archived.exists());
        assert!(!store.primary_path().exists());
        assert!(!reopened.is_empty(), "应从备份恢复出任务");
        assert!(report.notices.iter().any(|n| n.contains("无法解析")));
    }

    #[test]
    fn empty_primary_with_positive_baseline_restores_backup() {
        let dir = tempfile::tempdir().unwrap();
        let (mut store, _) = TaskStore::open(dir.path());
        store.upsert(record("a", "completed"));
        store.save().unwrap();
        store.upsert(record("b", "completed"));
        store.save().unwrap();
        // 模拟旧版本把主文件写空、但基线记着 2 条。
        fs::write(store.primary_path(), b"[]").unwrap();
        fs::write(dir.path().join(COUNT_FILE), "2").unwrap();

        let (reopened, report) = TaskStore::open(dir.path());
        assert_eq!(reopened.len(), 1, "应从一代备份恢复上次那份");
        assert!(report.restored_from_backup);
        assert!(report.notices.iter().any(|n| n.contains("主文件为空")));
    }

    #[test]
    fn genuinely_emptied_list_is_respected() {
        let dir = tempfile::tempdir().unwrap();
        let (store, _) = TaskStore::open(dir.path());
        // 用户真的清空了列表：基线也归零，备份非空也不该"恢复"。
        fs::create_dir_all(dir.path()).unwrap();
        fs::write(
            dir.path().join(BACKUP_1),
            serde_json::to_vec(&[record("old", "completed")]).unwrap(),
        )
        .unwrap();
        fs::write(store.primary_path(), b"[]").unwrap();
        fs::write(dir.path().join(COUNT_FILE), "0").unwrap();

        let (reopened, report) = TaskStore::open(dir.path());
        assert!(reopened.is_empty(), "基线为 0 说明用户自己删空了");
        assert!(!report.restored_from_backup);
    }

    #[test]
    fn missing_primary_restores_from_backup() {
        let dir = tempfile::tempdir().unwrap();
        fs::create_dir_all(dir.path()).unwrap();
        fs::write(
            dir.path().join(BACKUP_2),
            serde_json::to_vec(&[record("a", "paused")]).unwrap(),
        )
        .unwrap();
        let (reopened, report) = TaskStore::open(dir.path());
        assert_eq!(reopened.len(), 1);
        assert!(report.restored_from_backup);
        assert!(report.notices[0].contains("二代备份"));
    }

    #[test]
    fn save_rotates_three_generations() {
        let dir = tempfile::tempdir().unwrap();
        let (mut store, _) = TaskStore::open(dir.path());
        store.upsert(record("a", "completed"));
        store.save().unwrap(); // 无主文件 → 不轮转
        // 每次保存都会把上一份主文件挪进 bak1，再逐级后移；凑满三代共需 4 次。
        for id in ["b", "c", "d"] {
            store.upsert(record(id, "completed"));
            assert!(store.save().unwrap().rotated);
        }

        assert!(dir.path().join(BACKUP_1).exists());
        assert!(dir.path().join(BACKUP_2).exists());
        assert!(dir.path().join(BACKUP_3).exists());
        // 三代各自内容齐整（都能解析），且条数逐代递减。
        let mut counts = Vec::new();
        for name in [BACKUP_1, BACKUP_2, BACKUP_3] {
            let rows: Vec<TaskRecord> =
                serde_json::from_slice(&fs::read(dir.path().join(name)).unwrap()).unwrap();
            assert!(!rows.is_empty(), "{name} 不该是空");
            counts.push(rows.len());
        }
        assert_eq!(counts, vec![3, 2, 1], "bak1/bak2/bak3 应各少一条");
    }

    #[test]
    fn no_rotate_keeps_corrupt_primary_out_of_backup_slot() {
        let dir = tempfile::tempdir().unwrap();
        let (mut store, _) = TaskStore::open(dir.path());
        store.upsert(record("good", "completed"));
        store.save().unwrap();
        fs::write(store.primary_path(), b"{broken").unwrap();
        store.upsert(record("new", "paused"));
        let saved = store.save_with(false).unwrap();
        assert!(!saved.rotated);
        // 一代备份仍应缺失：坏文件没有被挪进去。
        assert!(!dir.path().join(BACKUP_1).exists());
    }

    #[test]
    fn prepare_for_disk_maintains_was_active() {
        let pending = prepare_for_disk(&record("a", "pending"));
        assert_eq!(pending.was_active, Some(true));
        let active = prepare_for_disk(&record("b", "active"));
        assert_eq!(active.was_active, Some(true));
        for state in ["paused", "completed", "error", "removed"] {
            let row = prepare_for_disk(&record("c", state));
            assert_eq!(row.was_active, None, "{state} 不该带 wasActive");
        }
    }

    #[test]
    fn interrupted_detection() {
        let mut row = record("a", "active");
        row.was_active = Some(true);
        assert!(row.was_interrupted());
        // 用户暂停：即使残留旧的 wasActive，也不算被打断。
        let mut paused = record("b", "paused");
        paused.was_active = Some(true);
        assert!(!paused.was_interrupted());
        // 终态同理。
        let mut done = record("c", "completed");
        done.was_active = Some(true);
        assert!(!done.was_interrupted());
        // 没有标记。
        assert!(!record("d", "pending").was_interrupted());
    }

    #[test]
    fn restored_state_degrades_non_terminal_to_paused() {
        assert_eq!(
            record("a", "active").restored_state(),
            DownloadState::Paused
        );
        // 反直觉但必须如此：`error` **不是**终态（契约 §1.2 只认 completed/removed）。
        // 它降为 paused，`error` 文案仍留在行里供界面显示上次失败原因；
        // 写成 error 会让「自动恢复」逻辑去重试一个已失败的任务。
        assert_eq!(record("b", "error").restored_state(), DownloadState::Paused);
        assert_eq!(
            record("c", "completed").restored_state(),
            DownloadState::Completed
        );
        assert_eq!(
            record("d", "removed").restored_state(),
            DownloadState::Removed
        );
    }

    #[test]
    fn scheduled_pending_survives_restore() {
        let mut row = record("a", "pending");
        row.start_at = Some("2030-01-01T09:00:00Z".into());
        assert_eq!(
            row.restored_state(),
            DownloadState::Pending,
            "未到点的定时任务必须保持 pending"
        );
        // 没有 startAt 的 pending 仍然降级（引擎不会替它记着）。
        assert_eq!(
            record("b", "pending").restored_state(),
            DownloadState::Paused
        );
    }

    #[test]
    fn unknown_state_string_degrades_to_paused() {
        assert_eq!(
            record("a", "weird-future-state").restored_state(),
            DownloadState::Paused
        );
    }

    #[test]
    fn writes_are_atomic_no_tmp_left_behind() {
        let dir = tempfile::tempdir().unwrap();
        let (mut store, _) = TaskStore::open(dir.path());
        store.upsert(record("a", "paused"));
        store.save().unwrap();
        assert!(!store.primary_path().with_extension("json.tmp").exists());
        // 内容必须是完整 JSON。
        let bytes = fs::read(store.primary_path()).unwrap();
        let rows: Vec<TaskRecord> = serde_json::from_slice(&bytes).unwrap();
        assert_eq!(rows.len(), 1);
    }

    #[test]
    fn load_is_idempotent() {
        let dir = tempfile::tempdir().unwrap();
        let (mut store, _) = TaskStore::open(dir.path());
        store.upsert(record("a", "paused"));
        store.save().unwrap();
        let report = store.load();
        assert!(report.notices.is_empty());
        assert_eq!(store.len(), 1);
        let again = store.load();
        assert!(again.notices.is_empty());
        assert_eq!(store.len(), 1);
    }
}
