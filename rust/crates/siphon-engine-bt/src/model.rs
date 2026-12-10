//! 面向界面的 BT 快照模型。
//!
//! 结构对齐 `macos/Sources/Siphon/Engines/Torrent/TorrentBackend.swift` 的
//! `TorrentSnapshot`，让 UI 与自动化层不直接接触 librqbit 的内部类型。
//!
//! # 与 Swift 版的差异
//!
//! - **没有分块位图**（Swift 的 `Piece` 列表）：librqbit 只在 HTTP API 的调试端点
//!   暴露位图，库层没有公开访问器。进度以文件级 `completed` 呈现。
//! - **tracker 只有 URL**：librqbit 不公开每个 tracker 的 announce 状态与
//!   seeder/leecher 数，`status` 固定为 `unknown`。
//! - Swift 的 `isSequential`、`seedRatioTarget`、`seedTimeTarget`、`uploadLimit`
//!   在 librqbit 公开 API 中没有对应开关，不纳入模型。
//! - 没有「按任务上传限速」「blocklist」「远程文件重命名」能力，见 crate 文档。

use std::path::PathBuf;

/// 种子的整体状态。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum TorrentState {
    /// 正在校验已有数据或解析磁力元数据。
    Initializing,
    /// 正在传输（下载或做种）。
    Live,
    /// 已暂停。
    Paused,
    /// 因错误停止。
    Error,
}

impl TorrentState {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Initializing => "initializing",
            Self::Live => "live",
            Self::Paused => "paused",
            Self::Error => "error",
        }
    }
}

/// 种子内的单个文件。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct TorrentFile {
    pub index: usize,
    /// 相对种子根目录的路径，统一用 `/` 分隔。
    pub path: String,
    pub length: u64,
    pub completed: u64,
    /// `false` 表示用户在添加时没有选中该文件。
    pub selected: bool,
}

impl TorrentFile {
    /// 路径最后一段，供列表直接显示。
    pub fn display_name(&self) -> &str {
        self.path.rsplit('/').next().unwrap_or(&self.path)
    }

    /// `0.0..=1.0`；空文件视为已完成。
    pub fn progress(&self) -> f64 {
        if self.length == 0 {
            1.0
        } else {
            (self.completed as f64 / self.length as f64).clamp(0.0, 1.0)
        }
    }
}

/// 一个已连接或曾连接的对端。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct TorrentPeer {
    /// 目前用 `address` 充当稳定 id。
    pub id: String,
    pub address: String,
    /// 对端客户端名，未知时为空串。
    pub client: String,
    /// 从该对端取回的字节数。
    pub downloaded: u64,
    /// 发送给该对端的字节数。
    pub uploaded: u64,
    /// librqbit 的内部状态名（`live` / `queued` / `dead` 等）。
    pub state: String,
}

/// 种子声明的一个 tracker。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct TorrentTracker {
    pub url: String,
    /// librqbit 不公开 announce 状态，固定为 `unknown`。
    pub status: String,
}

/// 一次快照：界面刷新时整体替换，不做增量。
#[derive(Debug, Clone, PartialEq)]
pub struct TorrentSnapshot {
    /// 会话内的自增 id；进程重启后失效。
    pub id: usize,
    /// 40 位十六进制 info hash。
    pub info_hash: String,
    pub name: String,
    /// 实际落盘目录。
    pub output_folder: PathBuf,
    pub state: TorrentState,
    pub error: Option<String>,
    /// 所有选中文件都已就绪。
    pub finished: bool,
    pub total_size: u64,
    pub downloaded: u64,
    pub uploaded: u64,
    /// 字节/秒；未在传输时为 0。
    pub download_speed: u64,
    /// 字节/秒；未在传输时为 0。
    pub upload_speed: u64,
    /// `0.0..=1.0`。
    pub progress: f64,
    pub files: Vec<TorrentFile>,
    pub peers: Vec<TorrentPeer>,
    pub trackers: Vec<TorrentTracker>,
}

impl TorrentSnapshot {
    /// 进度按已下载字节 / 总大小计算；总大小为 0 时返回 0。
    pub fn progress_of(downloaded: u64, total: u64) -> f64 {
        if total == 0 {
            0.0
        } else {
            (downloaded as f64 / total as f64).clamp(0.0, 1.0)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn file_display_name_and_progress() {
        let file = TorrentFile {
            index: 2,
            path: "videos/episode-01.mkv".into(),
            length: 200,
            completed: 50,
            selected: true,
        };
        assert_eq!(file.display_name(), "episode-01.mkv");
        assert!((file.progress() - 0.25).abs() < f64::EPSILON);

        let empty = TorrentFile {
            index: 0,
            path: "empty.txt".into(),
            length: 0,
            completed: 0,
            selected: true,
        };
        assert_eq!(empty.progress(), 1.0);
    }

    #[test]
    fn progress_is_clamped_and_handles_zero_total() {
        assert_eq!(TorrentSnapshot::progress_of(0, 0), 0.0);
        assert_eq!(TorrentSnapshot::progress_of(50, 100), 0.5);
        // 极端情况下 completed 超过 total 也不越界。
        assert_eq!(TorrentSnapshot::progress_of(150, 100), 1.0);
    }

    #[test]
    fn state_names_match_swift_strings() {
        assert_eq!(TorrentState::Initializing.as_str(), "initializing");
        assert_eq!(TorrentState::Live.as_str(), "live");
        assert_eq!(TorrentState::Paused.as_str(), "paused");
        assert_eq!(TorrentState::Error.as_str(), "error");
    }
}
