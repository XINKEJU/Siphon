//! eD2K 错误。
//!
//! 对应 Swift 版的 `ED2KTransportError` / `ED2KParseError` / `ED2KError` 三处错误枚举。
//! Rust 版合并为一个 [`Ed2kError`]，避免调用方在解析、传输、校验之间来回转换。

use std::io;

/// eD2K 解析、传输与校验过程中的失败。
#[derive(Debug, thiserror::Error)]
pub enum Ed2kError {
    /// 输入不以 `ed2k://` 开头。
    #[error("不是有效的 ed2k:// 链接")]
    NotAnEd2kLink,
    /// 链接结构合法但字段不合法（例如 `|server|` 链接、文件大小无效）。
    #[error("ed2k 链接格式错误：{0}")]
    MalformedLink(String),
    /// 哈希不是 32 位十六进制。
    #[error("eD2K 哈希必须是 32 位十六进制：{0}")]
    InvalidHash(String),
    #[error("eD2K 报文不完整")]
    TruncatedFrame,
    #[error("eD2K 未知协议标记 0x{0:02X}")]
    InvalidMarker(u8),
    #[error("eD2K 报文过大（{0} 字节）")]
    FrameTooLarge(u32),
    #[error("无法连接 eD2K 节点：{0}")]
    ConnectionFailed(String),
    #[error("eD2K 传输失败：{0}")]
    Io(#[from] io::Error),
    #[error("eD2K 节点拒绝传输：{0}")]
    PeerRejected(String),
    #[error("没有可用的 eD2K 源：{0}")]
    NoSources(String),
    #[error("eD2K 下载不完整：{0}")]
    Incomplete(String),
    /// 完成后的整文件哈希与链接不一致（数据在传输中被破坏）。
    #[error("eD2K 哈希不匹配：期望 {expected}，实际 {actual}")]
    HashMismatch { expected: String, actual: String },
    #[error("eD2K 下载已取消")]
    Cancelled,
}
