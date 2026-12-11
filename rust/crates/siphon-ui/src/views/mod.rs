//! 绘制层：只负责 egui 布局与事件转发，业务结果由 `app` 层写回状态。

pub mod detail;
pub mod dialogs;
pub mod settings;
pub mod sidebar;
pub mod status_bar;
pub mod task_table;
pub mod toolbar;
