//! Siphon BitTorrent 引擎。
//!
//! 把 librqbit 封装成同步 API：内部自带 tokio 运行时，调用方无需接触异步。
//! 模型层（[`model`]）对齐 Swift `TorrentBackend` 的 `TorrentSnapshot`，
//! UI 与自动化层只依赖本 crate 的类型，不直接接触 librqbit 内部类型。
//!
//! # 结构
//!
//! - [`engine`]：`BtEngine` 会话封装，添加（磁力 / 种子文件）、暂停 / 继续、
//!   快照、文件选择、删除。
//! - [`model`]：面向界面的快照类型。
//! - [`error`]：统一错误类型 [`BtError`]。
//!
//! # 与 Swift 版的差异
//!
//! Swift 侧由 aria2 的 JSON-RPC 承接 BT；Rust 侧改由 librqbit 在进程内承接，
//! 不再依赖外部进程。librqbit 未公开分块位图、tracker announce 状态与每任务
//! 上传限速，对应字段在 [`model`] 中降级或省略（见各类型文档）。

pub mod engine;
pub mod error;
pub mod model;

pub use engine::{AddOptions, BtConfig, BtEngine, TorrentHandle};
pub use error::BtError;
pub use model::{TorrentFile, TorrentPeer, TorrentSnapshot, TorrentState, TorrentTracker};
