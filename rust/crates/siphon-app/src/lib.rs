//! Siphon Rust 版的**无界面宿主**。
//!
//! 前端（egui）还没开工，但控制面 / CLI / 浏览器桥必须有一个真正能启动的
//! 进程才能端到端验证。本 crate 就是那个进程：它只做组合，不含业务逻辑 ——
//! token 落盘、管理器、REST / MCP 监听、定时落盘都调用既有 crate 的公开 API。
//!
//! 与 macOS 版的差别：
//!
//! - 数据目录是 `SiphonRust`（与 Swift 的 `Siphon` 错位，可同机共存）；
//! - REST 18801 / MCP 18802（Swift 是 17801 / 17802）；
//! - 没有 Dock 图标与设置窗口，启动参数与环境变量代替设置页。

pub mod boot;

pub use boot::{Options, Runtime, bootstrap_token, run, start};
