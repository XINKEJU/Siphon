//! 弹窗：添加任务、移除确认。所有输入直接写入 `UiState::add`，提交由 app 层执行。

use egui::Ui;

use crate::model::UiState;

/// 返回 `Some(())` 表示用户点了「添加」（内容已在 state.add 里）。
pub fn show_add(ui: &mut Ui, state: &mut UiState) -> Option<()> {
    let mut submitted = false;
    let mut cancelled = false;
    let dialog = &mut state.add;
    let response = egui::Window::new("添加任务")
        .open(&mut dialog.open)
        .resizable(false)
        .collapsible(false)
        .anchor(egui::Align2::CENTER_CENTER, [0.0, 0.0])
        .show(ui.ctx(), |ui| {
            ui.label("链接（http / https / ftp / magnet / 本地路径）");
            ui.text_edit_singleline(&mut dialog.url);
            ui.label("文件名（可选）");
            ui.text_edit_singleline(&mut dialog.name);
            ui.horizontal(|ui| {
                ui.label("分类");
                ui.text_edit_singleline(&mut dialog.category);
            });
            ui.horizontal(|ui| {
                ui.label("队列");
                ui.text_edit_singleline(&mut dialog.queue);
            });
            ui.checkbox(&mut dialog.start_paused, "添加后暂停");
            if !dialog.error.is_empty() {
                ui.colored_label(egui::Color32::from_rgb(200, 60, 60), &dialog.error);
            }
            ui.horizontal(|ui| {
                if ui.button("添加").clicked() {
                    submitted = true;
                }
                if ui.button("取消").clicked() {
                    cancelled = true;
                }
            });
        });
    if cancelled {
        dialog.open = false;
        dialog.error.clear();
    }
    let _ = response;
    submitted.then_some(())
}

/// 返回 `true` 表示确认删除，`false` 表示取消；`None` 表示弹窗未开。
pub fn confirm_remove(ui: &mut Ui, state: &mut UiState) -> Option<bool> {
    if !state.confirm_remove {
        return None;
    }
    let mut answer = None;
    egui::Window::new("移除任务")
        .collapsible(false)
        .resizable(false)
        .anchor(egui::Align2::CENTER_CENTER, [0.0, 0.0])
        .show(ui.ctx(), |ui| {
            ui.label(format!(
                "确定移除选中的 {} 项任务？下载中的文件会保留。",
                state.selected.len()
            ));
            ui.horizontal(|ui| {
                if ui.button("确认移除").clicked() {
                    answer = Some(true);
                }
                if ui.button("取消").clicked() {
                    answer = Some(false);
                }
            });
        });
    if answer.is_some() {
        state.confirm_remove = false;
    }
    answer
}
