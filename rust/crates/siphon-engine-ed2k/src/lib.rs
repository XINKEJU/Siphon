//! Siphon eD2K 引擎（阶段 2）。
//!
//! 移植自 `macos/Sources/Siphon/Engines/ED2K/`（8 个文件 / 1,288 行）：
//!
//! - [`md4`]：RFC 1320 MD4，自写、无第三方依赖；
//! - [`hash`]：9,728,000 字节分块的 eD2K 文件哈希、哈希与大小格式化；
//! - [`link`]：`ed2k://|file|...|/` 与内嵌 `|sources,host:port|` 解析；
//! - [`protocol`]：eDonkey/eMule 帧、LE 读写器、消息构造与解析；
//! - [`client`]：真实 eDonkey/eMule TCP 客户端（握手、寻源、180 KiB 分块下载、
//!   落盘、进度、取消）。
//!
//! # 能力边界（与 Swift 版一致）
//!
//! 已实现客户端 TCP 传输路径；**不**实现 Kad（UDP DHT）引导、协议混淆/加密、
//! AICH hashset、源交换与信用系统。链接没有内嵌源且未配置 eD2K 服务器时，
//! [`Ed2kClient::download`] 返回 [`Ed2kError::NoSources`]，不会挂起或假装成功。
//!
//! # 与 Swift 版的差异
//!
//! 1. 同步 API：用 `std::net` + 调用方线程，不引入 tokio；对应 Swift 的专用
//!    `DispatchQueue`。
//! 2. 取消用 [`Cancel`]（`Arc<AtomicBool>`），而非 Swift 按文件哈希维护的集合。
//! 3. 不移植全局限速器 `SpeedLimitController`；速率只通过 [`Progress::speed`] 暴露。
//! 4. 不移植 `DiskSpaceGuard` 预检；预分配失败以 [`Ed2kError::Io`] 返回。
//! 5. 链接解析的 scheme 大小写不敏感、百分号解码只作用于文件名字段
//!    （修复 Swift `parse(URL)` 先解码后切分的缺陷）；`|server|` 链接与 Swift
//!    一样不支持。
//! 6. 最终文件哈希校验不在本层：调用 [`verify_file`] 或在引擎层完成，与
//!    `ED2KEngine.submit` 的分工一致。

pub mod client;
mod error;
pub mod hash;
pub mod link;
pub mod md4;
pub mod protocol;

pub use client::{Cancel, ClientConfig, Ed2kClient, Outcome, Progress};
pub use error::Ed2kError;
pub use hash::{
    CHUNK_SIZE, format_size, from_hex, hash as ed2k_hash, hash_file, hex as hash_hex, verify_file,
};
pub use link::{Ed2kLink, Source, parse as parse_link};
pub use protocol::{Frame, Part, Reader, Writer};
