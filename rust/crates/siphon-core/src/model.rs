//! 任务模型与持久化契约。
//!
//! **关键区分**：`TaskRecord` 是**磁盘形状**，`DownloadTask` 是**内存模型**。
//! 两者故意不同（见 [`task-record.v1.json`](../../../shared/contracts/task-record.v1.json)）：
//! - 协议字段在磁盘上叫 `proto`（`protocol` 在 Objective-C 里是保留字）；
//! - 进度被摊平为 `downloaded` / `total` / `uploaded`；
//! - 单任务限速从 store 的独立 map 折进 `speedLimit`。
//!
//! 跨端迁移任务列表时，只保证 `TaskRecord` 的形状一致。

use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::collections::BTreeMap;

/// 协议族。磁盘上以 raw value 字符串持久化。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum DownloadProtocol {
    // aria2 曾经承接的族
    Http,
    Https,
    Ftp,
    Sftp,
    Bittorrent,
    Metalink,
    Magnet,
    // 原生引擎
    Hls,
    Dash,
    Ed2k,
    // 国内厂商链接包装 -> HTTP(S)
    Thunder,
    Flashget,
    Qqdl,
    // 存储 / 企业前端
    Ftps,
    Webdav,
    Webdavs,
    S3,
    // 局域网 / 分布式
    Smb,
    Smbs,
    Nfs,
    Afp,
    Ipfs,
    Ipns,
    // SSH 族
    Scp,
    Rsync,
    // 本地 / 批量
    File,
    Data,
    Playlist,
    // 其余 libcurl scheme 的兜底
    Curl,
}

/// URI 归一化之后，真正搬运字节的传输实现。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum TransportKind {
    Aria2,
    Hls,
    Dash,
    Ed2k,
    Curl,
    Ssh,
    Mount,
    Local,
    Native,
}

impl DownloadProtocol {
    /// 哪个传输实现承接该协议。
    ///
    /// **Rust 版的差异**：不再有 `Aria2` 传输 —— BT/magnet 由 `siphon-engine-bt`（librqbit）
    /// 承接，SFTP 由 `siphon-engine-ssh`（russh）承接。因此本映射与 Swift 版不同，
    /// 见 `docs/DEVELOPMENT.md` §1.5.3。
    pub const fn transport(self) -> TransportKind {
        match self {
            Self::Ftps | Self::Smb | Self::Smbs | Self::Curl => TransportKind::Curl,
            Self::Hls => TransportKind::Hls,
            Self::Dash => TransportKind::Dash,
            Self::Ed2k => TransportKind::Ed2k,
            Self::Scp | Self::Rsync => TransportKind::Ssh,
            Self::Nfs | Self::Afp => TransportKind::Mount,
            Self::File | Self::Data | Self::Playlist => TransportKind::Local,
            // SFTP 走 russh，不再需要 aria2。
            Self::Sftp => TransportKind::Ssh,
            // BT / Magnet 由 librqbit 承接。
            Self::Bittorrent | Self::Magnet => TransportKind::Native,
            // Metalink 是自写解析器，展开后交给 HTTP 引擎。
            Self::Metalink => TransportKind::Native,
            _ => TransportKind::Native,
        }
    }

    /// 是否属于 P2P 族（界面分类与做种设置用）。
    pub const fn is_p2p(self) -> bool {
        matches!(
            self,
            Self::Bittorrent | Self::Ed2k | Self::Magnet | Self::Ipfs | Self::Ipns
        )
    }

    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Http => "http",
            Self::Https => "https",
            Self::Ftp => "ftp",
            Self::Sftp => "sftp",
            Self::Bittorrent => "bittorrent",
            Self::Metalink => "metalink",
            Self::Magnet => "magnet",
            Self::Hls => "hls",
            Self::Dash => "dash",
            Self::Ed2k => "ed2k",
            Self::Thunder => "thunder",
            Self::Flashget => "flashget",
            Self::Qqdl => "qqdl",
            Self::Ftps => "ftps",
            Self::Webdav => "webdav",
            Self::Webdavs => "webdavs",
            Self::S3 => "s3",
            Self::Smb => "smb",
            Self::Smbs => "smbs",
            Self::Nfs => "nfs",
            Self::Afp => "afp",
            Self::Ipfs => "ipfs",
            Self::Ipns => "ipns",
            Self::Scp => "scp",
            Self::Rsync => "rsync",
            Self::File => "file",
            Self::Data => "data",
            Self::Playlist => "playlist",
            Self::Curl => "curl",
        }
    }

    pub fn parse(s: &str) -> Option<Self> {
        // 注意：不能在数组字面量里用 `Self::`，所以列出完整路径。
        const ALL: [DownloadProtocol; 29] = [
            DownloadProtocol::Http,
            DownloadProtocol::Https,
            DownloadProtocol::Ftp,
            DownloadProtocol::Sftp,
            DownloadProtocol::Bittorrent,
            DownloadProtocol::Metalink,
            DownloadProtocol::Magnet,
            DownloadProtocol::Hls,
            DownloadProtocol::Dash,
            DownloadProtocol::Ed2k,
            DownloadProtocol::Thunder,
            DownloadProtocol::Flashget,
            DownloadProtocol::Qqdl,
            DownloadProtocol::Ftps,
            DownloadProtocol::Webdav,
            DownloadProtocol::Webdavs,
            DownloadProtocol::S3,
            DownloadProtocol::Smb,
            DownloadProtocol::Smbs,
            DownloadProtocol::Nfs,
            DownloadProtocol::Afp,
            DownloadProtocol::Ipfs,
            DownloadProtocol::Ipns,
            DownloadProtocol::Scp,
            DownloadProtocol::Rsync,
            DownloadProtocol::File,
            DownloadProtocol::Data,
            DownloadProtocol::Playlist,
            DownloadProtocol::Curl,
        ];
        ALL.into_iter().find(|p| p.as_str() == s)
    }
}

/// 实时进度。全部为值类型，可安全跨线程传递。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct DownloadProgress {
    pub downloaded_bytes: i64,
    pub total_bytes: i64,
    pub speed_bytes_per_sec: i64,
    pub connected_peers: i32,
    /// 引擎提供真实上传计数时才有值。
    ///
    /// `None` 让不做种的引擎不必编造零值的 BT 统计。
    pub uploaded_bytes: Option<i64>,
    pub upload_speed_bytes_per_sec: Option<i64>,
}

impl DownloadProgress {
    /// 完成比例 0.0..=1.0。
    ///
    /// **总大小未知时必须返回 0，绝不能是 1.0** —— 一个没有 Content-Length 的
    /// 流式文件会让进度条显示为满格，而列表正确地显示「—」。
    pub fn percent(&self) -> f64 {
        if self.total_bytes <= 0 {
            return 0.0;
        }
        (self.downloaded_bytes as f64 / self.total_bytes as f64).clamp(0.0, 1.0)
    }

    pub const fn is_indeterminate(&self) -> bool {
        self.total_bytes <= 0
    }
}

/// `tasks.json` 的一行 —— **磁盘形状**。
///
/// 字段名与 [`DownloadTask`] 故意不同，这是跨端契约的一部分，不要「修正」成一致。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct TaskRecord {
    pub id: String,
    pub name: String,
    pub source: String,
    pub destination: String,
    /// 协议 raw value。命名为 `proto` 而非 `protocol`。
    pub proto: String,
    /// 状态 raw value，见 [`crate::state::DownloadState`]。
    pub state: String,
    #[serde(rename = "queueName")]
    pub queue_name: String,
    pub downloaded: i64,
    pub total: i64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
    #[serde(
        default,
        rename = "lastAttemptAt",
        skip_serializing_if = "Option::is_none"
    )]
    pub last_attempt_at: Option<String>,
    #[serde(
        default,
        rename = "completedAt",
        skip_serializing_if = "Option::is_none"
    )]
    pub completed_at: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub uploaded: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub origin: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub options: Option<BTreeMap<String, String>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub checksum: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub mirrors: Option<Vec<String>>,
    #[serde(
        default,
        rename = "pieceHashes",
        skip_serializing_if = "Option::is_none"
    )]
    pub piece_hashes: Option<Vec<String>>,
    #[serde(
        default,
        rename = "pieceLength",
        skip_serializing_if = "Option::is_none"
    )]
    pub piece_length: Option<i64>,
    #[serde(
        default,
        rename = "speedLimit",
        skip_serializing_if = "Option::is_none"
    )]
    pub speed_limit: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub priority: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub boost: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub connections: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub ytdlp: Option<bool>,
    #[serde(
        default,
        rename = "ytdlpFormat",
        skip_serializing_if = "Option::is_none"
    )]
    pub ytdlp_format: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub gallerydl: Option<bool>,
    #[serde(
        default,
        rename = "hlsBandwidth",
        skip_serializing_if = "Option::is_none"
    )]
    pub hls_bandwidth: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub category: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub note: Option<String>,
    #[serde(default, rename = "startAt", skip_serializing_if = "Option::is_none")]
    pub start_at: Option<String>,
    #[serde(default, rename = "wasActive", skip_serializing_if = "Option::is_none")]
    pub was_active: Option<bool>,
    /// 任务进入任务库的时间（ISO-8601，秒级）。
    ///
    /// **必须落盘**：此前创建时间只存在管理器的内存映射里，重启后 `/recent`
    /// 只能给 0，客户端再也排不出「最近下载」。旧记录没有这个字段，读盘为
    /// `None`，调用方按「不知道」处理而不是编一个时间。
    #[serde(default, rename = "createdAt", skip_serializing_if = "Option::is_none")]
    pub created_at: Option<String>,
    /// 未来版本新增、本版本尚不认识的字段。
    ///
    /// 契约 `task-record.v1.json` 声明 `additionalProperties: true` 并要求
    /// forward-compat：旧客户端读盘后写回时必须原样保留这些字段，否则降级会
    /// 静默丢数据。此字段不参与任何业务判定，只在序列化时写回。
    #[serde(flatten)]
    pub extra: BTreeMap<String, Value>,
}

impl TaskRecord {
    /// 落盘前必须剥离的敏感 option 键（小写比较）。
    const SENSITIVE_OPTIONS: [&'static str; 2] = ["cookie", "authorization"];

    /// 新建一条**待下载**记录：状态 `pending`、计数清零、可选字段全空。
    ///
    /// 队列名先给 `"main"`（调度器对未知队列会回退到默认队列，但显式给出更利于
    /// 诊断），调用方按需改写。大小、校验和、镜像等由调用方在拿到记录后填。
    pub fn new(
        id: impl Into<String>,
        name: impl Into<String>,
        source: impl Into<String>,
        destination: impl Into<String>,
        proto: DownloadProtocol,
    ) -> Self {
        Self {
            id: id.into(),
            name: name.into(),
            source: source.into(),
            destination: destination.into(),
            proto: proto.as_str().to_string(),
            state: crate::state::DownloadState::Pending.as_str().to_string(),
            queue_name: "main".to_string(),
            downloaded: 0,
            total: 0,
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

    /// 剥离私密窗口的敏感 option。
    ///
    /// 私密窗口下载的 cookie / authorization **永不落盘**，即使该行被保留。
    pub fn strip_sensitive_options(&mut self) {
        if let Some(opts) = self.options.as_mut() {
            opts.retain(|k, _| !Self::SENSITIVE_OPTIONS.contains(&k.to_lowercase().as_str()));
            if opts.is_empty() {
                self.options = None;
            }
        }
    }

    /// 校验记录是否自洽，返回问题列表（空 = 通过）。
    ///
    /// 用于读盘后的防御性检查：磁盘内容可能被截断、手改或由更新版本写入。
    pub fn validate(&self) -> Vec<String> {
        let mut problems = Vec::new();

        if self.id.is_empty() {
            problems.push("id is empty".into());
        }
        if crate::state::DownloadState::parse(&self.state).is_none() {
            problems.push(format!("unknown state {:?}", self.state));
        }
        if DownloadProtocol::parse(&self.proto).is_none() {
            problems.push(format!("unknown proto {:?}", self.proto));
        }
        if self.downloaded < 0 {
            problems.push(format!("negative downloaded {}", self.downloaded));
        }
        if self.total < 0 {
            problems.push(format!("negative total {}", self.total));
        }
        // total == 0 表示大小未知，不是零字节文件，因此只校验上界。
        if self.total > 0 && self.downloaded > self.total {
            problems.push(format!(
                "downloaded {} exceeds total {}",
                self.downloaded, self.total
            ));
        }
        if let Some(c) = self.connections
            && !(1..=128).contains(&c)
        {
            problems.push(format!("connections {c} out of range 1..=128"));
        }
        // pieceLength > 0 当且仅当 pieceHashes 非空。
        let has_hashes = self.piece_hashes.as_ref().is_some_and(|h| !h.is_empty());
        let has_length = self.piece_length.unwrap_or(0) > 0;
        if has_hashes != has_length {
            problems.push("pieceLength > 0 must hold iff pieceHashes is non-empty".into());
        }
        problems
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn minimal_record() -> TaskRecord {
        TaskRecord {
            id: "3F2504E0-4F89-11D3-9A0C-0305E82C3301".into(),
            name: "file.bin".into(),
            source: "https://example.com/file.bin".into(),
            destination: "/tmp/file.bin".into(),
            proto: "https".into(),
            state: "active".into(),
            queue_name: "Default".into(),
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
    fn unknown_total_is_indeterminate_not_complete() {
        let p = DownloadProgress {
            downloaded_bytes: 500,
            total_bytes: 0,
            ..Default::default()
        };
        // 没有 Content-Length 时绝不能显示 100%。
        assert_eq!(p.percent(), 0.0);
        assert!(p.is_indeterminate());
    }

    #[test]
    fn percent_is_clamped() {
        let p = DownloadProgress {
            downloaded_bytes: 1500,
            total_bytes: 1000,
            ..Default::default()
        };
        assert_eq!(p.percent(), 1.0);
    }

    #[test]
    fn rust_transport_differs_from_swift_for_p2p() {
        // Swift 版把 BT/Magnet/SFTP 交给 aria2；Rust 版不再有 Aria2 传输。
        assert_eq!(
            DownloadProtocol::Bittorrent.transport(),
            TransportKind::Native
        );
        assert_eq!(DownloadProtocol::Magnet.transport(), TransportKind::Native);
        assert_eq!(DownloadProtocol::Sftp.transport(), TransportKind::Ssh);
        assert_eq!(
            DownloadProtocol::Metalink.transport(),
            TransportKind::Native
        );
        // 未变的部分。
        assert_eq!(DownloadProtocol::Scp.transport(), TransportKind::Ssh);
        assert_eq!(DownloadProtocol::Hls.transport(), TransportKind::Hls);
        assert_eq!(DownloadProtocol::Smb.transport(), TransportKind::Curl);
    }

    #[test]
    fn record_uses_proto_not_protocol() {
        let json = serde_json::to_string(&minimal_record()).unwrap();
        assert!(json.contains("\"proto\":\"https\""));
        assert!(!json.contains("\"protocol\""));
    }

    #[test]
    fn optional_fields_are_omitted_when_none() {
        let json = serde_json::to_string(&minimal_record()).unwrap();
        assert!(!json.contains("\"error\""));
        assert!(!json.contains("\"wasActive\""));
        assert!(!json.contains("\"pieceHashes\""));
        // 必填字段始终存在。
        assert!(json.contains("\"queueName\":\"Default\""));
    }

    #[test]
    fn unknown_fields_survive_read_write_roundtrip() {
        // 契约 additionalProperties: true：新版本写入的未知字段不仅不能让旧版解析失败，
        // 还必须在读盘→写回时原样保留，否则降级会静默丢数据。
        let json = r#"{
            "id":"x","name":"n","source":"s","destination":"d",
            "proto":"https","state":"active","queueName":"Default",
            "downloaded":1,"total":2,
            "futureField":{"nested":true},
            "futureList":[1,2,3]
        }"#;
        let rec: TaskRecord = serde_json::from_str(json).unwrap();
        assert_eq!(rec.id, "x");
        assert!(rec.validate().is_empty());
        assert_eq!(rec.extra["futureField"]["nested"], Value::Bool(true));

        let written = serde_json::to_value(&rec).unwrap();
        assert_eq!(written["futureField"], serde_json::json!({"nested": true}));
        assert_eq!(written["futureList"], serde_json::json!([1, 2, 3]));
    }

    #[test]
    fn known_fields_do_not_leak_into_extra() {
        // flatten 只收集未知字段：已知字段必须仍走各自的 serde rename，不能重复写回。
        let rec = minimal_record();
        assert!(rec.extra.is_empty());
        let written = serde_json::to_value(&rec).unwrap();
        assert_eq!(
            written.as_object().unwrap().len(),
            9,
            "最小记录只应写出 9 个必填字段"
        );
    }

    #[test]
    fn strips_sensitive_options() {
        let mut rec = minimal_record();
        let mut opts = BTreeMap::new();
        opts.insert("cookie".to_string(), "session=abc".to_string());
        opts.insert("Authorization".to_string(), "Bearer x".to_string());
        opts.insert("user-agent".to_string(), "Siphon".to_string());
        rec.options = Some(opts);

        rec.strip_sensitive_options();

        let opts = rec.options.expect("non-sensitive option must survive");
        assert_eq!(opts.len(), 1);
        assert!(opts.contains_key("user-agent"));
    }

    #[test]
    fn options_become_none_when_only_sensitive() {
        let mut rec = minimal_record();
        let mut opts = BTreeMap::new();
        opts.insert("cookie".to_string(), "session=abc".to_string());
        rec.options = Some(opts);

        rec.strip_sensitive_options();
        assert!(
            rec.options.is_none(),
            "empty options map must be omitted entirely"
        );
    }

    #[test]
    fn validation_catches_inconsistent_records() {
        let mut rec = minimal_record();
        rec.downloaded = 2000;
        assert!(rec.validate().iter().any(|p| p.contains("exceeds total")));

        let mut rec = minimal_record();
        rec.state = "downloading".into();
        assert!(rec.validate().iter().any(|p| p.contains("unknown state")));

        let mut rec = minimal_record();
        rec.connections = Some(500);
        assert!(rec.validate().iter().any(|p| p.contains("out of range")));

        let mut rec = minimal_record();
        rec.piece_hashes = Some(vec!["aa".into()]);
        rec.piece_length = Some(0);
        assert!(rec.validate().iter().any(|p| p.contains("pieceLength")));
    }

    #[test]
    fn zero_total_is_valid_unknown_size() {
        let mut rec = minimal_record();
        rec.total = 0;
        rec.downloaded = 500;
        // total == 0 表示未知大小，不是不一致。
        assert!(rec.validate().is_empty());
    }

    #[test]
    fn new_record_is_a_valid_pending_row() {
        let rec = TaskRecord::new(
            "t1",
            "a.zip",
            "https://example.com/a.zip",
            "/tmp/a.zip",
            DownloadProtocol::Https,
        );
        assert_eq!(rec.state, "pending");
        assert_eq!(rec.queue_name, "main");
        assert_eq!(rec.proto, "https");
        assert_eq!(rec.downloaded, 0);
        assert_eq!(rec.total, 0);
        // 新建行必须能通过读盘的防御性校验（否则一落盘就成了坏行）。
        assert!(rec.validate().is_empty(), "{:?}", rec.validate());
    }
}
