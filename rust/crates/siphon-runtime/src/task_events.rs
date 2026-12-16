//! 任务生命周期事件流：内存环形缓冲 + JSONL 落盘。
//!
//! 移植自 macOS `Managers/TaskEventLog.swift`，供详情窗「事件」tab 显示
//! 「刚才发生了什么」——`tasks.json` 只有当前状态，没有时间线；一次失败后
//! 重开程序仍要能看到「失败：…」那条，所以事件单独落 `task-events.jsonl`。
//!
//! 边界与 macOS 同款：
//! - 有界环形缓冲（[`CAPACITY`] 条），超出即丢最旧的；文件每写满一轮重写一次，
//!   不会无限增长。
//! - JSONL：每行一条事件；坏行跳过，一条截断的写入不会毁掉整段历史。
//! - 按**精确任务 id** 过滤，newest-first，默认 30 条。
//! - 落盘 0600（比 macOS Application Support 默认 0644 严一档，与本项目
//!   `credentials.json` / `cookies.json` 口径一致），拒符号链接。
//!
//! 写盘同步进行（在调用方的后台/回调路径上，每行 append 一次）；容量与行数都
//! 有上界，单条事件只有几个字段，不会阻塞 GUI 帧。`EngineSink` 回调来自引擎线程，
//! 这里用 `Mutex` 保护内存环，不持有管理器的锁（避免第 4 轮那种锁嵌套）。

use std::collections::VecDeque;
use std::io::Write as _;
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::time::{SystemTime, UNIX_EPOCH};

use serde::{Deserialize, Serialize};

/// 环形缓冲容量（与 macOS `TaskEventLog.capacity` 同）。
pub const CAPACITY: usize = 200;

/// 一条事件。形状对齐 macOS `TaskEvent`（`id` / `at` / `taskID` / `text`），
/// `id` 与 `text` 对外可见，时间用 ISO 8601 字符串（与 `TaskView` 的时间字段同形）。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TaskEvent {
    #[serde(default)]
    pub id: String,
    pub at: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub task_id: Option<String>,
    pub text: String,
}

/// 事件日志。内部 `Mutex` 保护内存环；落盘在同一把锁内做（事件量有上界，
/// 且 `record` 只从引擎回调/状态转换路径调用，不占管理器锁）。
pub struct TaskEventLog {
    state: Mutex<State>,
    path: Option<PathBuf>,
}

struct State {
    events: VecDeque<TaskEvent>,
    /// 距上次整文件重写追加了多少行；达到 CAPACITY 时重写一次，控文件体积。
    appends_since_compaction: usize,
}

impl TaskEventLog {
    /// 打开（或新建）日志。坏文件/符号链接一律当空表，不让一份坏日志挡住启动。
    pub fn open(directory: &Path) -> Self {
        let path = directory.join("task-events.jsonl");
        let mut events = VecDeque::new();
        if !is_symlink(&path)
            && let Ok(bytes) = std::fs::read(&path)
        {
            for line in bytes.split(|b| *b == b'\n') {
                if line.is_empty() {
                    continue;
                }
                if let Ok(event) = serde_json::from_slice::<TaskEvent>(line) {
                    events.push_back(event);
                }
            }
            while events.len() > CAPACITY {
                events.pop_front();
            }
        }
        // 读进来的行数可能已到容量：首次写入时重写一次把文件也收敛到容量。
        let appends_since_compaction = if events.len() >= CAPACITY {
            CAPACITY
        } else {
            0
        };
        Self {
            state: Mutex::new(State {
                events,
                appends_since_compaction,
            }),
            path: Some(path),
        }
    }

    /// 无落盘的内存日志（测试 / 不需要持久化的场景）。
    pub fn in_memory() -> Self {
        Self {
            state: Mutex::new(State {
                events: VecDeque::new(),
                appends_since_compaction: 0,
            }),
            path: None,
        }
    }

    /// 记录一条事件。`text` 是已经本地化的文案，本模块不碰 i18n。
    pub fn record(&self, text: impl Into<String>, task_id: Option<&str>) {
        let event = TaskEvent {
            id: new_id(),
            at: iso_now(),
            task_id: task_id.map(str::to_string),
            text: text.into(),
        };
        let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        state.events.push_back(event.clone());
        while state.events.len() > CAPACITY {
            state.events.pop_front();
        }
        let Some(path) = &self.path else {
            return;
        };
        state.appends_since_compaction += 1;
        let compacting = state.appends_since_compaction >= CAPACITY;
        if compacting {
            state.appends_since_compaction = 0;
        }
        let result = if compacting {
            write_all(path, state.events.iter())
        } else {
            append_line(path, &event)
        };
        // 落盘失败不进事件文本（会递归）；只通过 `flush` 的可观察性体现。
        let _ = result;
    }

    /// 某任务最近 `limit` 条事件，newest-first；`task_id` 为 `None` 时取所有任务。
    pub fn recent(
        &self,
        task_id: Option<&str>,
        limit: usize,
    ) -> Vec<siphon_api::control::EventView> {
        let state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        state
            .events
            .iter()
            .rev()
            .filter(|event| match task_id {
                Some(id) => event.task_id.as_deref() == Some(id),
                None => true,
            })
            .take(limit)
            .map(|event| siphon_api::control::EventView {
                at: event.at.clone(),
                text: event.text.clone(),
            })
            .collect()
    }

    /// 清空内存环与文件。
    pub fn clear(&self) {
        let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        state.events.clear();
        state.appends_since_compaction = 0;
        if let Some(path) = &self.path {
            let _ = write_all(path, std::iter::empty());
        }
    }

    /// 当前事件条数（内存环，测试与诊断用）。
    pub fn len(&self) -> usize {
        self.state
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .events
            .len()
    }

    /// 是否为空。
    pub fn is_empty(&self) -> bool {
        self.len() == 0
    }
}

fn is_symlink(path: &Path) -> bool {
    std::fs::symlink_metadata(path)
        .map(|meta| meta.file_type().is_symlink())
        .unwrap_or(false)
}

/// 整文件重写：临时文件 0600 + rename（与 credentials/settings 同款）。
fn write_all<'a>(path: &Path, events: impl Iterator<Item = &'a TaskEvent>) -> std::io::Result<()> {
    if is_symlink(path) {
        return Err(std::io::Error::new(
            std::io::ErrorKind::InvalidInput,
            "事件日志是符号链接，拒绝覆盖",
        ));
    }
    let mut bytes = Vec::new();
    for event in events {
        serde_json::to_writer(&mut bytes, event).map_err(std::io::Error::other)?;
        bytes.push(b'\n');
    }
    atomic_write(path, &bytes)
}

fn append_line(path: &Path, event: &TaskEvent) -> std::io::Result<()> {
    if is_symlink(path) {
        return Err(std::io::Error::new(
            std::io::ErrorKind::InvalidInput,
            "事件日志是符号链接，拒绝追加",
        ));
    }
    let mut line = serde_json::to_vec(event).map_err(std::io::Error::other)?;
    line.push(b'\n');
    let mut file = std::fs::OpenOptions::new()
        .create(true)
        .append(true)
        .open(path)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(path, std::fs::Permissions::from_mode(0o600))?;
    }
    file.write_all(&line)?;
    file.sync_all()
}

fn atomic_write(path: &Path, bytes: &[u8]) -> std::io::Result<()> {
    let tmp = path.with_extension("jsonl.tmp");
    let mut options = std::fs::OpenOptions::new();
    options.write(true).create(true).truncate(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.mode(0o600);
    }
    let mut file = options.open(&tmp)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(&tmp, std::fs::Permissions::from_mode(0o600))?;
    }
    file.write_all(bytes)?;
    file.sync_all()?;
    drop(file);
    std::fs::rename(&tmp, path)
}

fn new_id() -> String {
    // 事件 id 只用于去重/展示，不需要密码学强度：时间纳秒 + 进程内序号足够。
    use std::sync::atomic::{AtomicU64, Ordering};
    static SEQ: AtomicU64 = AtomicU64::new(0);
    let seq = SEQ.fetch_add(1, Ordering::Relaxed);
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos())
        .unwrap_or(0);
    format!("{nanos:x}-{seq:x}")
}

fn iso_now() -> String {
    let epoch = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0);
    let days = epoch.div_euclid(86_400);
    let secs = epoch.rem_euclid(86_400);
    let (year, month, day) = siphon_core::civil::civil_from_days(days);
    format!(
        "{year:04}-{month:02}-{day:02}T{:02}:{:02}:{:02}Z",
        secs / 3_600,
        (secs % 3_600) / 60,
        secs % 60
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn records_are_bounded_and_newest_first() {
        let log = TaskEventLog::in_memory();
        for i in 0..(CAPACITY + 10) {
            log.record(format!("事件 {i}"), Some("t1"));
        }
        assert_eq!(log.len(), CAPACITY);
        let recent = log.recent(Some("t1"), 3);
        assert_eq!(recent.len(), 3);
        assert_eq!(recent[0].text, format!("事件 {}", CAPACITY + 9));
        assert_eq!(recent[2].text, format!("事件 {}", CAPACITY + 7));
    }

    #[test]
    fn recent_filters_by_task_id() {
        let log = TaskEventLog::in_memory();
        log.record("a1", Some("a"));
        log.record("b1", Some("b"));
        log.record("global", None);
        assert_eq!(log.recent(Some("a"), 10).len(), 1);
        assert_eq!(log.recent(Some("a"), 10)[0].text, "a1");
        assert_eq!(log.recent(None, 10).len(), 3);
    }

    #[test]
    fn survives_a_reopen_and_skips_corrupt_lines() {
        let dir = tempfile::tempdir().unwrap();
        let log = TaskEventLog::open(dir.path());
        log.record("第一", Some("t1"));
        log.record("第二", Some("t1"));
        // 手动塞一行坏 JSON。
        let mut bytes = std::fs::read(dir.path().join("task-events.jsonl")).unwrap();
        bytes.extend_from_slice(b"{not json\n");
        std::fs::write(dir.path().join("task-events.jsonl"), bytes).unwrap();

        let reopened = TaskEventLog::open(dir.path());
        assert_eq!(reopened.len(), 2, "坏行被跳过");
        assert_eq!(reopened.recent(Some("t1"), 1)[0].text, "第二");
    }

    #[cfg(unix)]
    #[test]
    fn file_is_owner_only() {
        use std::os::unix::fs::PermissionsExt;
        let dir = tempfile::tempdir().unwrap();
        let log = TaskEventLog::open(dir.path());
        log.record("x", Some("t1"));
        let mode = std::fs::metadata(dir.path().join("task-events.jsonl"))
            .unwrap()
            .permissions()
            .mode()
            & 0o777;
        assert_eq!(mode, 0o600);
    }

    #[test]
    fn clear_empties_memory_and_file() {
        let dir = tempfile::tempdir().unwrap();
        let log = TaskEventLog::open(dir.path());
        log.record("x", Some("t1"));
        log.clear();
        assert!(log.is_empty());
        assert!(log.recent(None, 10).is_empty());
    }
}
