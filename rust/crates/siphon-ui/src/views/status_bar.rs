//! 底部状态栏：任务计数、活动数、总速度、更新提示与回环地址。
//!
//! 发现新版本时不打断操作：只在右下角放一个可点的徽标，点开设置里的「更新」
//! 分节看详情。更新检查失败**不在这里提示** —— 启动检查是静默的，把断网
//! 变成状态栏上的红字只会制造噪音。

use egui::Ui;

use crate::format;
use crate::model::UiState;

/// 状态栏里可点的东西。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum StatusAction {
    OpenSettings,
}

pub fn show(ui: &mut Ui, state: &UiState, rest: &str, mcp: Option<&str>) -> Option<StatusAction> {
    let mut action = None;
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
            if let Some(info) = &state.update.available {
                let label = format!("可更新到 {}", info.version);
                if ui
                    .button(label)
                    .on_hover_text("打开设置的更新分节")
                    .clicked()
                {
                    action = Some(StatusAction::OpenSettings);
                }
            }
        });
    });
    action
}
