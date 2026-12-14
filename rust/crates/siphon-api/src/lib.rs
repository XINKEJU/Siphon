//! Siphon 本地服务：aria2 JSON-RPC 兼容面。
//!
//! 让 AriaNg / Motrix 等第三方工具按 aria2 协议接入 Siphon，无需安装 aria2。
//! 24 个方法的语义固化在 `shared/contracts/aria2-rpc.v1.md`，本 crate 的
//! [`aria2`] 模块由契约回归测试绑定 —— 契约一改，测试即失败。
//!
//! # 结构
//!
//! - [`aria2`]：纯映射 + 方法分发 + JSON-RPC 2.0 协议处理。
//! - [`store`]：兼容层依赖的存储抽象与内存实现。
//! - [`control`]：回环控制面的路由表（`/ping` `/recent` `/rules` `/act`
//!   `/add` `/browser/*` `/tasks`），与 [`control_server`] 的 socket 层分开
//!   —— 路由可以完全离线测试。
//!
//! # 端口与鉴权
//!
//! 回环 `127.0.0.1:18801`（Rust 版错位端口，见 DEVELOPMENT.md §4.4），
//! `POST /jsonrpc`，Bearer token 复用 `siphon-core::local_auth`。

pub mod aria2;
pub mod control;
pub mod control_server;
pub mod http_io;
pub mod idempotency;
pub mod mcp;
pub mod mcp_server;
pub mod openapi;
pub mod schema;
pub mod server;
pub mod store;

pub use control::{
    ActOutcome, AddRequest, ConfigOutcome, ConfigView, ControlBackend, KNOWN_ACTS, MediaView,
    QueueOutcome, QueuePatch, QueueView, Reply, TaskView, TorrentDetail, TorrentFileView,
    TorrentPeerView, TorrentTrackerView, TorrentView, dispatch,
};
pub use control_server::{ControlConfig, ControlServer};
pub use idempotency::{Idempotency, Lookup as IdempotencyLookup};
pub use mcp::Reply as McpReply;
pub use mcp::{
    MCP_PORT, MCP_PROTOCOL_VERSION, handle_request as handle_mcp, server_card, tool_list,
};
pub use mcp_server::{MCP_PATH, McpConfig, McpServer, SERVER_CARD_PATH};

/// 回环 REST / JSON-RPC 端口（Swift 版 17801，Rust 版 +1000 错位）。
pub const LOOPBACK_PORT: u16 = 18801;
