//! Siphon Native Messaging 网关。
//!
//! 浏览器扩展与 Siphon 之间的稳定线协议固化在
//! `../../shared/contracts/native-messaging.v1.md`；本 crate 的契约测试用
//! `include_str!` 绑定该文件，帧上限、消息族、路径与应答形状漂移即失败。
//!
//! # 结构
//!
//! - [`framing`]：4 字节小端长度 + UTF-8 JSON 对象，入站 4 MiB / 出站 1 MiB。
//! - [`token`]：从 0600 文件带外读取令牌，401 后失效重读。
//! - [`transport`]：到回环控制面的最小 HTTP/1.1 客户端与可注入 trait。
//! - [`gateway`]：两族消息分发、失败映射、启动与视频并发语义。
//! - [`install`]：12 个浏览器的宿主清单安装 / 卸载 / 状态（macOS 目录、
//!   Linux XDG 目录、Windows HKCU 注册表）。
//!
//! 可执行文件有两个：`siphon-nm`（浏览器拨号的网关本体，无参数）与
//! `siphon-nm-install`（写宿主清单的手工入口）。浏览器不会传任何子命令，
//! 因此把安装动作放在独立二进制里，避免参数判定与协议入口相互污染。

pub mod framing;
pub mod gateway;
pub mod install;
pub mod token;
pub mod transport;

pub use framing::{MAX_INBOUND_BYTES, MAX_OUTBOUND_BYTES};
pub use gateway::{DEFAULT_CONTROL_PORT, Gateway, GatewayConfig};
pub use install::{BrowserFilter, Flavor, Installer, Registration, StatusEntry, VENDORS};
pub use token::{TokenCache, TokenSource};
pub use transport::{ControlClient, ControlResponse, HttpControlClient};
