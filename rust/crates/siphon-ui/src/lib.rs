//! Siphon 跨平台桌面界面（egui / eframe + glow）。
//!
//! 分层原则：**绘制层不含业务规则**。任务状态、分类、限速的语义全部来自
//! `siphon-core` / `siphon-runtime`，本 crate 只做投影、排序、过滤与交互。
//! 这样界面逻辑可以脱离图形上下文单测，也保证 GUI 与 CLI / REST / 浏览器桥
//! 看到的是同一套状态机。

pub mod app;
pub mod format;
pub mod i18n;
pub mod icons;
pub mod model;
pub mod preferences;
pub mod shell;
pub mod theme;
pub mod views;

pub use app::{SiphonApp, launch};
