//! 外部 `curl` 子进程引擎。
//!
//! 移植自 `macos/Sources/Siphon/Engines/External/CurlEngine.swift`：用一个真正
//! 的子进程承接系统 curl 才能说的协议（FTPS / SMB / TFTP / Gopher / RTSP 等），
//! 不打包 libcurl，直接继承系统信任库、Kerberos 与钥匙串。
//!
//! Swift 版同时提供 `SystemTransferEngine`（基于 `URLSession`），那是 Apple 平台
//! 专属实现；Rust 版不移植，跨平台统一走 curl（Windows 10+ 自带 `curl.exe`）。
//!
//! # 保留的 Swift 行为
//!
//! - `--continue-at -` 续传；已存文件即使未显式 resume 也自动续传；
//! - `--limit-rate` 限速（进程启动时生效，变化需重启进程）；
//! - 源 URL 不含凭据且 `~/.netrc` 存在时追加 `--netrc`；
//! - 完成判定必须有过关的独立证据（本次 `%{size_download}` + 续传前大小），
//!   不把「磁盘上有文件」当成功；
//! - `dir` / `out` 是内部选项，不作为请求头发给服务器。
//!
//! # 差异
//!
//! - 不移植 DNSConfig（Rust 版尚无 DNS 覆盖层）；
//! - 进度来自定时轮询目标文件大小（Swift `ExternalRunner` 同样轮询）。

mod engine;
mod error;

pub use engine::{Cancel, CurlEngine, CurlRequest, Outcome, Progress};
pub use error::CurlError;
