//! 流媒体引擎错误。

/// HLS / DASH 下载过程中的失败。
#[derive(Debug, thiserror::Error)]
pub enum StreamError {
    #[error("HTTP {0}")]
    Status(u16),
    #[error("network: {0}")]
    Network(String),
    #[error("I/O: {0}")]
    Io(#[from] std::io::Error),
    #[error("parse: {0}")]
    Parse(String),
    /// 播放列表声明了本引擎无法解密的 DRM。
    #[error("DRM not supported: {0}")]
    Drm(String),
    #[error("crypto: {0}")]
    Crypto(String),
    #[error("disk: {0}")]
    Disk(String),
    #[error("cancelled")]
    Cancelled,
    #[error("internal: {0}")]
    Internal(String),
}
