//! 绘制层：只负责 egui 布局与事件转发，业务结果由 `app` 层写回状态。

pub mod detail;
pub mod detail_tabs;
pub mod dialogs;
pub mod mini;
pub mod preview;
pub mod queues;
pub mod recent;
pub mod settings;
pub mod sidebar;
pub mod status_bar;
pub mod task_table;
pub mod toolbar;

/// 单行文本按可用宽度截断并加省略号。
///
/// egui 的 `layout_no_wrap` 不会自动裁切，文字会直接画到相邻列上。任务名与
/// 分类名都可能是用户输入的长串，必须在落位前截断。
pub(crate) fn elide(
    ui: &egui::Ui,
    text: &str,
    font: egui::FontId,
    max_width: f32,
    color: egui::Color32,
) -> std::sync::Arc<egui::Galley> {
    let painter = ui.painter();
    let full = painter.layout_no_wrap(text.to_owned(), font.clone(), color);
    if full.size().x <= max_width {
        return full;
    }
    let mut chars: Vec<char> = text.chars().collect();
    while !chars.is_empty() {
        chars.pop();
        let candidate: String = chars.iter().collect::<String>() + "…";
        let galley = painter.layout_no_wrap(candidate, font.clone(), color);
        if galley.size().x <= max_width {
            return galley;
        }
    }
    painter.layout_no_wrap("…".to_string(), font, color)
}
