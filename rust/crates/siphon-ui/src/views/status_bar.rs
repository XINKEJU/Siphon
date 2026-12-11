//! 底部状态栏：任务计数、活动数、总速度与回环地址（供 CLI / 浏览器桥复用）。

use egui::Ui;

use crate::format;
use crate::model::UiState;

pub fn show(ui: &mut Ui, state: &UiState, rest: &str, mcp: Option<&str>) {
    ui.horizontal(|ui| {
        let active = state
            .tasks
            .iter()
            .filter(|task| task.state == "active")
            .count();
        let finished = state
            .tasks
            .iter()
            .filter(|task| task.state == "completed")
            .count();
        let total_speed: i64 = state
            .tasks
            .iter()
            .filter(|task| task.state == "active")
            .map(|task| task.speed)
            .sum();
        ui.label(format!(
            "共 {} 项 · 下载中 {} · 已完成 {} · {}",
            state.tasks.len(),
            active,
            finished,
            format::speed(total_speed)
        ));
        if !state.notice.is_empty() {
            ui.separator();
            ui.label(&state.notice);
        }
        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
            if let Some(addr) = mcp {
                ui.label(format!("MCP {addr}"))
                    .on_hover_text("供 AI 客户端连接");
            }
            ui.label(format!("REST {rest}"))
                .on_hover_text("CLI / 浏览器扩展连接地址");
        });
    });
}
