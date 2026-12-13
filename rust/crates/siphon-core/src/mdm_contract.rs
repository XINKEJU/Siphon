//! MDM 统一命令契约：浏览器扩展、Native Messaging 宿主、CLI、本地自动化 API、
//! MCP 与远程控制共用同一套词汇。
//!
//! 移植自 `macos/Sources/Siphon/MDM/ProductContract.swift`。
//!
//! 敏感字段（cookies）**故意不参与序列化**：MDM 从不在 list/recent 应答里持久化
//! 或回显它们。Swift 版用「`CodingKeys` 里不列 cookies」实现；这里用
//! `#[serde(skip)]`。
//!
//! 时间字段用 **Unix 毫秒**（`i64`）而不是 `Date`：Swift 的默认
//! `JSONEncoder` 日期策略是 `deferredToDate`（自 2001 起的秒数），跨端极易读错；
//! 显式毫秒让契约自解释。

use crate::model::TaskRecord;
use crate::product::{Category, CategorySet};
use crate::state::{DownloadState, MdmStatus};
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;

/// 所有入口共用的命令形状。所有字段可选。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Command {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub url: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub dir: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub name: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub description: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub checksum: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub later: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub silent: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub start_queue: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub referer: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub page_url: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub user_agent: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub final_url: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub size: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub mime: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub post: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub post_type: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub private_window: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub browser_handoff: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub proxy: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub proxy_pac: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub query: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub action: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub ids: Option<Vec<String>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub category: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub queue: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub remote: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub torrent_file: Option<String>,

    /// **永不**编码进跨越进程边界的命令。
    #[serde(skip)]
    pub cookies: Option<BTreeMap<String, String>>,
}

/// API / MCP / 远程客户端看到的一行任务。
///
/// `MDMRecentAnswer` 里刻意没有 `path`：远程页面不得获知本地目录。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DownloadInfo {
    pub id: String,
    pub url: String,
    pub file_name: String,
    pub status: String,
    pub size: i64,
    pub downloaded: i64,
    pub speed: i64,
    pub category: String,
    pub queue: String,
    /// Unix 毫秒。
    pub added: i64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub finished: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub last_try: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
}

impl DownloadInfo {
    /// 从磁盘记录投影。
    ///
    /// `added` / `finished` / `last_try` 由调用方给出（记录里存的是 ISO 字符串，
    /// 解析策略属于 store 层）；`finished` 只在已完成时给出。
    pub fn from_record(
        record: &TaskRecord,
        categories: &CategorySet,
        added_ms: i64,
        last_try_ms: Option<i64>,
        now_ms: i64,
    ) -> Option<Self> {
        let state = DownloadState::parse(&record.state)?;
        let category = record
            .category
            .clone()
            .filter(|c| !c.is_empty())
            .unwrap_or_else(|| {
                categories
                    .category_for_file(&record.name)
                    .map(|c| c.key.clone())
                    .unwrap_or_else(|| Category::General.as_str().to_string())
            });
        Some(Self {
            id: record.id.clone(),
            url: record.source.clone(),
            file_name: record.name.clone(),
            status: MdmStatus::from(state).as_str().to_string(),
            size: record.total,
            downloaded: record.downloaded,
            speed: 0,
            category,
            queue: record.queue_name.clone(),
            added: added_ms,
            finished: (state == DownloadState::Completed).then_some(now_ms),
            last_try: last_try_ms,
            error: record.error.clone(),
        })
    }
}

/// 列表应答。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ListAnswer {
    pub downloads: Vec<DownloadInfo>,
    pub speed: i64,
    pub queues: Vec<String>,
    pub categories: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub free: Option<i64>,
}

/// 远程 / 弹窗应答。**没有 `saveTo`**：远程页面永不暴露本地路径。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RecentAnswer {
    pub recent: Vec<DownloadInfo>,
}

/// 添加任务应答。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AddAnswer {
    pub ok: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub id: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub note: Option<String>,
}

impl AddAnswer {
    pub fn ok(id: impl Into<String>) -> Self {
        Self {
            ok: true,
            id: Some(id.into()),
            note: None,
        }
    }

    pub fn failed(note: impl Into<String>) -> Self {
        Self {
            ok: false,
            id: None,
            note: Some(note.into()),
        }
    }
}

/// MDM 的引擎边界：应用永远看不到内部，只看到快照。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Phase {
    Probing,
    Downloading,
    Verifying,
    Merging,
    Completing,
    Stopping,
    Done,
    Failed,
    Cancelled,
}

impl Phase {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Probing => "probing",
            Self::Downloading => "downloading",
            Self::Verifying => "verifying",
            Self::Merging => "merging",
            Self::Completing => "completing",
            Self::Stopping => "stopping",
            Self::Done => "done",
            Self::Failed => "failed",
            Self::Cancelled => "cancelled",
        }
    }

    /// 由持久化状态投影（与 Swift `MDMEngineSnapshot(task:segments:)` 一致）。
    pub const fn from_state(state: DownloadState) -> Self {
        match state {
            DownloadState::Pending => Self::Probing,
            DownloadState::Active => Self::Downloading,
            DownloadState::Paused => Self::Stopping,
            DownloadState::Completed => Self::Done,
            DownloadState::Error => Self::Failed,
            DownloadState::Removed => Self::Cancelled,
        }
    }
}

/// 一条连接（分段）的进度。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub struct Connection {
    pub index: usize,
    pub start: i64,
    pub end: i64,
    pub cursor: i64,
}

/// 一条事件。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Event {
    /// Unix 毫秒。
    pub at: i64,
    pub text: String,
}

/// 进度窗口与 API 使用的展示层快照。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct EngineSnapshot {
    pub phase: Phase,
    pub size: i64,
    pub downloaded: i64,
    pub resumable: bool,
    pub connections: Vec<Connection>,
    pub events: Vec<Event>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub server_country: Option<String>,
    /// 往返时延（毫秒）。
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub server_rtt_ms: Option<i64>,
    pub finishing: bool,
}

impl EngineSnapshot {
    /// 由任务事实 + 连接表构造。
    pub fn new(
        state: DownloadState,
        size: i64,
        downloaded: i64,
        connections: Vec<Connection>,
    ) -> Self {
        Self {
            phase: Phase::from_state(state),
            size,
            downloaded,
            resumable: state != DownloadState::Completed,
            connections,
            events: Vec::new(),
            server_country: None,
            server_rtt_ms: None,
            finishing: false,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn record() -> TaskRecord {
        TaskRecord {
            id: "abc".into(),
            name: "movie.mkv".into(),
            source: "https://example.com/movie.mkv".into(),
            destination: "/dl/movie.mkv".into(),
            proto: "https".into(),
            state: "active".into(),
            queue_name: "night".into(),
            downloaded: 100,
            total: 1000,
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
            extra: BTreeMap::new(),
        }
    }

    #[test]
    fn cookies_never_cross_the_wire() {
        let mut cmd = Command {
            url: Some("https://example.com/a.zip".into()),
            ..Command::default()
        };
        cmd.cookies = Some(BTreeMap::from([(
            "session".to_string(),
            "secret".to_string(),
        )]));
        let json = serde_json::to_string(&cmd).unwrap();
        assert!(!json.contains("secret"));
        assert!(!json.contains("cookies"));
        assert!(json.contains("\"url\""));

        let decoded: Command = serde_json::from_str(&json).unwrap();
        assert!(decoded.cookies.is_none());
        assert_eq!(decoded.url.as_deref(), Some("https://example.com/a.zip"));
    }

    #[test]
    fn command_uses_camel_case_keys() {
        let cmd: Command = serde_json::from_str(
            r#"{"pageUrl":"https://p","userAgent":"UA","startQueue":"q","torrentFile":"t"}"#,
        )
        .unwrap();
        assert_eq!(cmd.page_url.as_deref(), Some("https://p"));
        assert_eq!(cmd.user_agent.as_deref(), Some("UA"));
        assert_eq!(cmd.start_queue.as_deref(), Some("q"));
        assert_eq!(cmd.torrent_file.as_deref(), Some("t"));
    }

    #[test]
    fn download_info_derives_status_and_category() {
        let cats = CategorySet::with_builtins();
        let info =
            DownloadInfo::from_record(&record(), &cats, 1_700_000_000_000, None, 1_700_000_100_000)
                .unwrap();
        assert_eq!(info.status, "downloading");
        assert_eq!(info.category, "video");
        assert_eq!(info.queue, "night");
        assert_eq!(info.finished, None);
        assert_eq!(info.size, 1000);

        let mut done = record();
        done.state = "completed".into();
        let info = DownloadInfo::from_record(&done, &cats, 1, None, 2).unwrap();
        assert_eq!(info.status, "complete");
        assert_eq!(info.finished, Some(2));

        // 未知状态必须拒绝，而不是回退。
        let mut bogus = record();
        bogus.state = "wat".into();
        assert!(DownloadInfo::from_record(&bogus, &cats, 1, None, 2).is_none());
    }

    #[test]
    fn explicit_category_wins_over_derivation() {
        let cats = CategorySet::with_builtins();
        let mut rec = record();
        rec.category = Some("music".into());
        let info = DownloadInfo::from_record(&rec, &cats, 0, None, 0).unwrap();
        assert_eq!(info.category, "music");
    }

    #[test]
    fn recent_answer_has_no_local_path() {
        let cats = CategorySet::with_builtins();
        let info = DownloadInfo::from_record(&record(), &cats, 0, None, 0).unwrap();
        let json = serde_json::to_string(&RecentAnswer { recent: vec![info] }).unwrap();
        assert!(!json.contains("/dl/"));
        assert!(!json.contains("destination"));
        assert!(!json.contains("saveTo"));
    }

    #[test]
    fn phase_projection_matches_swift() {
        assert_eq!(Phase::from_state(DownloadState::Pending), Phase::Probing);
        assert_eq!(Phase::from_state(DownloadState::Active), Phase::Downloading);
        assert_eq!(Phase::from_state(DownloadState::Paused), Phase::Stopping);
        assert_eq!(Phase::from_state(DownloadState::Completed), Phase::Done);
        assert_eq!(Phase::from_state(DownloadState::Error), Phase::Failed);
        assert_eq!(Phase::from_state(DownloadState::Removed), Phase::Cancelled);

        let snap = EngineSnapshot::new(DownloadState::Completed, 10, 10, vec![]);
        assert!(!snap.resumable);
        let snap = EngineSnapshot::new(DownloadState::Active, 10, 1, vec![]);
        assert!(snap.resumable);
    }

    #[test]
    fn add_answer_shapes() {
        assert_eq!(
            serde_json::to_string(&AddAnswer::ok("id-1")).unwrap(),
            r#"{"ok":true,"id":"id-1"}"#
        );
        assert_eq!(
            serde_json::to_string(&AddAnswer::failed("bad url")).unwrap(),
            r#"{"ok":false,"note":"bad url"}"#
        );
    }
}
