//! 类型化的网络失败（借鉴 FluxDown `net_failure.rs` 模型）。
//!
//! 移植自 `macos/Sources/Siphon/Engines/Shared/NetFailure.swift`。
//!
//! 与 Swift 版的差异：Swift 从 `URLError` / `POSIXError` 分类；这里从
//! [`std::io::ErrorKind`] 与 ureq 的错误分类。抖动（jitter）由调用方传入
//! `0.0..=1.0` 的比例，而不是在库内取随机数 —— 这样重试时序可以确定性测试。

use std::error::Error as _;
use std::io;

/// 一次传输失败。
#[derive(Debug, Clone, PartialEq, Eq, thiserror::Error)]
pub enum NetFailure {
    #[error("连接超时")]
    Timeout,
    #[error("无法连接服务器")]
    ConnectFailed,
    #[error("域名解析失败")]
    Dns,
    #[error("连接被重置")]
    ConnectionReset,
    /// 含 403 / 429 / 503 等。
    #[error("服务器返回 HTTP {0}")]
    HttpStatus(u16),
    #[error("服务器返回的 Range 与请求不一致")]
    RangeMismatch,
    #[error("服务器不支持分段下载（忽略 Range）")]
    ServerIgnoredRanges,
    #[error("校验和不匹配：下载内容与预期不符")]
    ChecksumMismatch,
    #[error("不支持的校验算法：{0}")]
    UnsupportedChecksum(String),
    #[error("下载不完整")]
    IncompleteBody,
    #[error("服务器不支持断点续传")]
    ResumeUnsupported,
    #[error("文件大小持续增长，无法完成下载")]
    SizeExpansionExhausted,
    /// 持续低于低速阈值：换源/重试。
    #[error("连接持续低速，已停止并尝试其他来源")]
    LowSpeed,
    #[error("磁盘空间不足：{0}")]
    InsufficientDisk(String),
    #[error("磁盘写入失败：{0}")]
    DiskWrite(String),
    #[error("已取消")]
    Cancelled,
    #[error("网络错误：{0}")]
    Unknown(String),
}

impl NetFailure {
    /// 从 [`io::Error`] 分类。
    pub fn from_io(err: &io::Error) -> Self {
        match err.kind() {
            io::ErrorKind::TimedOut => Self::Timeout,
            io::ErrorKind::ConnectionReset | io::ErrorKind::ConnectionAborted => {
                Self::ConnectionReset
            }
            io::ErrorKind::NotFound | io::ErrorKind::AddrNotAvailable => Self::Dns,
            io::ErrorKind::ConnectionRefused
            | io::ErrorKind::NotConnected
            | io::ErrorKind::BrokenPipe
            | io::ErrorKind::UnexpectedEof => Self::ConnectFailed,
            io::ErrorKind::Interrupted => Self::Cancelled,
            // 本地确定性 I/O 失败（EFBIG / EIO / 只读卷）不该被当成网络问题重试。
            io::ErrorKind::StorageFull
            | io::ErrorKind::ReadOnlyFilesystem
            | io::ErrorKind::PermissionDenied => Self::DiskWrite(err.to_string()),
            _ => Self::Unknown(err.to_string()),
        }
    }

    /// 从 ureq 的错误分类。
    pub fn from_ureq(err: &ureq::Error) -> Self {
        match err {
            ureq::Error::Status(code, _) => Self::HttpStatus(*code),
            ureq::Error::Transport(t) => match t.kind() {
                ureq::ErrorKind::Io => t
                    .source()
                    .and_then(|s| s.downcast_ref::<io::Error>())
                    .map_or_else(|| Self::ConnectFailed, Self::from_io),
                ureq::ErrorKind::Dns => Self::Dns,
                ureq::ErrorKind::ConnectionFailed => Self::ConnectFailed,
                _ => Self::Unknown(t.to_string()),
            },
        }
    }

    /// 重试这一类失败是否毫无意义。
    pub const fn is_fatal(&self) -> bool {
        matches!(
            self,
            Self::ChecksumMismatch
                | Self::UnsupportedChecksum(_)
                | Self::Dns
                | Self::DiskWrite(_)
                | Self::LowSpeed
                | Self::InsufficientDisk(_)
        )
    }

    /// 固定等待只给限流与超时（aria2：只有 503 会等）。
    ///
    /// 返回 `None` 表示「不额外等待」。
    pub const fn base_retry_delay(&self) -> Option<f64> {
        match self {
            Self::Timeout | Self::ConnectionReset => Some(0.5),
            Self::HttpStatus(503) => Some(1.0),
            Self::HttpStatus(429) => Some(2.0),
            _ => None,
        }
    }

    /// 带抖动的重试等待。`jitter` 是 `0.0..=1.0` 的比例，
    /// 实际抖动量 = `base * 0.25 * jitter`（对齐 Swift 的 `0...(d * 0.25)`）。
    pub fn retry_delay(&self, jitter: f64) -> Option<f64> {
        let base = self.base_retry_delay()?;
        let j = jitter.clamp(0.0, 1.0);
        Some(base + base * 0.25 * j)
    }

    /// 是否值得换一个镜像重试（与「是否致命」不同：致命失败换源也救不回来）。
    pub const fn should_try_next_mirror(&self) -> bool {
        matches!(
            self,
            Self::Timeout
                | Self::ConnectFailed
                | Self::ConnectionReset
                | Self::HttpStatus(_)
                | Self::LowSpeed
                | Self::IncompleteBody
                | Self::RangeMismatch
                | Self::ServerIgnoredRanges
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn fatal_classes_match_swift() {
        for f in [
            NetFailure::ChecksumMismatch,
            NetFailure::UnsupportedChecksum("crc64".into()),
            NetFailure::Dns,
            NetFailure::DiskWrite("EFBIG".into()),
            NetFailure::LowSpeed,
            NetFailure::InsufficientDisk("need 1 GB".into()),
        ] {
            assert!(f.is_fatal(), "{f:?} 应为致命");
        }
        for f in [
            NetFailure::Timeout,
            NetFailure::ConnectFailed,
            NetFailure::ConnectionReset,
            NetFailure::HttpStatus(503),
            NetFailure::IncompleteBody,
            NetFailure::Cancelled,
            NetFailure::Unknown("x".into()),
        ] {
            assert!(!f.is_fatal(), "{f:?} 不应致命");
        }
    }

    #[test]
    fn retry_delays_match_swift_table() {
        assert_eq!(NetFailure::Timeout.base_retry_delay(), Some(0.5));
        assert_eq!(NetFailure::ConnectionReset.base_retry_delay(), Some(0.5));
        assert_eq!(NetFailure::HttpStatus(503).base_retry_delay(), Some(1.0));
        assert_eq!(NetFailure::HttpStatus(429).base_retry_delay(), Some(2.0));
        assert_eq!(NetFailure::HttpStatus(500).base_retry_delay(), None);
        assert_eq!(NetFailure::Dns.base_retry_delay(), None);
        assert_eq!(NetFailure::Cancelled.base_retry_delay(), None);
    }

    #[test]
    fn jitter_is_bounded_by_quarter_of_base() {
        assert_eq!(NetFailure::Timeout.retry_delay(0.0), Some(0.5));
        assert_eq!(NetFailure::Timeout.retry_delay(1.0), Some(0.625));
        // 越界输入被夹紧。
        assert_eq!(NetFailure::Timeout.retry_delay(9.0), Some(0.625));
        assert_eq!(NetFailure::Timeout.retry_delay(-1.0), Some(0.5));
        assert_eq!(NetFailure::HttpStatus(429).retry_delay(1.0), Some(2.5));
        assert_eq!(NetFailure::Dns.retry_delay(1.0), None);
    }

    #[test]
    fn mirror_failover_decisions() {
        assert!(NetFailure::Timeout.should_try_next_mirror());
        assert!(NetFailure::HttpStatus(403).should_try_next_mirror());
        assert!(NetFailure::LowSpeed.should_try_next_mirror());
        // 换源救不回来。
        assert!(!NetFailure::ChecksumMismatch.should_try_next_mirror());
        assert!(!NetFailure::Dns.should_try_next_mirror());
        assert!(!NetFailure::DiskWrite("EIO".into()).should_try_next_mirror());
        assert!(!NetFailure::Cancelled.should_try_next_mirror());
    }

    #[test]
    fn io_errors_are_classified() {
        assert_eq!(
            NetFailure::from_io(&io::Error::new(io::ErrorKind::TimedOut, "x")),
            NetFailure::Timeout
        );
        assert_eq!(
            NetFailure::from_io(&io::Error::new(io::ErrorKind::ConnectionReset, "x")),
            NetFailure::ConnectionReset
        );
        assert_eq!(
            NetFailure::from_io(&io::Error::new(io::ErrorKind::NotFound, "x")),
            NetFailure::Dns
        );
        assert_eq!(
            NetFailure::from_io(&io::Error::new(io::ErrorKind::ConnectionRefused, "x")),
            NetFailure::ConnectFailed
        );
        assert!(matches!(
            NetFailure::from_io(&io::Error::new(io::ErrorKind::StorageFull, "x")),
            NetFailure::DiskWrite(_)
        ));
        assert!(matches!(
            NetFailure::from_io(&io::Error::other("boom")),
            NetFailure::Unknown(_)
        ));
    }

    #[test]
    fn messages_are_user_facing_chinese() {
        assert_eq!(NetFailure::Timeout.to_string(), "连接超时");
        assert_eq!(
            NetFailure::HttpStatus(429).to_string(),
            "服务器返回 HTTP 429"
        );
        assert_eq!(
            NetFailure::UnsupportedChecksum("crc64".into()).to_string(),
            "不支持的校验算法：crc64"
        );
    }
}
