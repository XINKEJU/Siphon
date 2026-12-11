//! 设置窗口：把后端 `/config` 的四项值呈现为可编辑表单。
//!
//! 绘制层只收集编辑与按钮意图，真正的校验在 `model::build_config_patch`、
//! 写入在 `app::save_settings`（调 `ControlBackend::set_config`）。这样「显示
//! 的值」与「后端真值」永远同源，不会出现界面显示已保存但后端没改的幽灵。

use egui::Ui;

use crate::model::UiState;

/// 本帧用户点了什么。`Reload` / `Save` 由 app 层执行。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SettingsAction {
    Reload,
    Save,
}

/// 返回本帧的动作；窗口未打开或没有按钮被点时为 `None`。
pub fn show(ui: &mut Ui, state: &mut UiState) -> Option<SettingsAction> {
    if !state.settings.open {
        return None;
    }
    let mut action = None;
    let mut close_clicked = false;
    let settings = &mut state.settings;
    let mut window_open = settings.open;
    let response = egui::Window::new("设置")
        .open(&mut window_open)
        .collapsible(false)
        .resizable(false)
        .anchor(egui::Align2::CENTER_CENTER, [0.0, 0.0])
        .show(ui.ctx(), |ui| {
            ui.label("下载目录");
            ui.text_edit_singleline(&mut settings.download_directory);

            ui.add_space(6.0);
            ui.label("全局并发（留空表示不修改）");
            ui.add(egui::TextEdit::singleline(&mut settings.global_concurrent).hint_text("例如 4"));

            ui.add_space(6.0);
            ui.label("全局限速（字节/秒，留空为不限速）");
            ui.add(
                egui::TextEdit::singleline(&mut settings.speed_limit).hint_text("留空 = 不限速"),
            );

            ui.add_space(6.0);
            ui.horizontal(|ui| {
                ui.label("文件名冲突");
                ui.label(&settings.conflict_policy)
                    .on_hover_text("Rust 版固定为自动重命名，不能改成跳过或覆盖");
            });

            if !settings.error.is_empty() {
                ui.add_space(6.0);
                ui.colored_label(egui::Color32::from_rgb(200, 60, 60), &settings.error);
            }
            for note in &settings.notes {
                ui.colored_label(egui::Color32::from_rgb(200, 140, 40), note);
            }

            ui.add_space(10.0);
            ui.horizontal(|ui| {
                if ui.button("保存").clicked() {
                    action = Some(SettingsAction::Save);
                }
                if ui.button("重新读取").clicked() {
                    action = Some(SettingsAction::Reload);
                }
                if ui.button("关闭").clicked() {
                    close_clicked = true;
                }
            });
        });
    let _ = response;
    if close_clicked || !window_open {
        settings.open = false;
    }
    action
}
