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
//! 不再依赖外部进程。librqbit 未公开分块位图、tracker announce 状态与「运行中
//! 改单任务上传上限」，对应字段在 [`model`] 中降级或省略（见各类型文档）。
//!
//! 三处曾被当成「做不到」的事项已经落地：
//!
//! - **单任务下载限速** —— `AddTorrentOptions::ratelimits` 本来就有，添加时建桶。
//! - **做种目标**（`setSeedRatio` / `setSeedTime`）—— librqbit 没有这个概念，
//!   本 crate 自己簿记，判定规则在 `siphon_core::seed`，默认行为对齐 Swift 的
//!   「下载完成即停」。
//! - **tracker 列表** —— 与 Swift 的 aria2 后端等价（都是只有 URI、状态未知）。

pub mod engine;
pub mod error;
pub mod model;

pub use engine::{AddOptions, BtConfig, BtEngine, TorrentHandle};
pub use error::BtError;
pub use model::{TorrentFile, TorrentPeer, TorrentSnapshot, TorrentState, TorrentTracker};
pub use siphon_core::seed::{SeedGoal, SeedStop};
