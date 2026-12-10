//! 外部 curl 引擎错误。

#[derive(Debug, thiserror::Error)]
pub enum CurlError {
    #[error("找不到可用的 curl：{0}")]
    CurlMissing(String),
    #[error("curl 传输失败：{0}")]
    TransferFailed(String),
    #[error("curl 输出无法解析：{0}")]
    BadOutput(String),
    #[error("I/O：{0}")]
    Io(#[from] std::io::Error),
}
