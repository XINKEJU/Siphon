//! 顶部工具栏：添加任务、任务动作、详情/设置、查询与主题/缩放入口。

use egui::Ui;

use crate::model::UiState;

/// 工具栏动作；由 `app` 层翻译成控制面调用。
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Action {
    Add,
    Pause,
    Resume,
    Start,
    Remove,
    Detail,
    Settings,
    ToggleTheme,
    ZoomIn,
    ZoomOut,
    ZoomReset,
}

pub fn show(ui: &mut Ui, state: &mut UiState) -> Option<Action> {
    let mut action = None;
    ui.horizontal(|ui| {
        if ui.button("添加任务").clicked() {
            state.add.open();
            action = Some(Action::Add);
        }
        ui.separator();
        let has_selection = !state.selected.is_empty();
        if ui.button("暂停").clicked() && has_selection {
            action = Some(Action::Pause);
        }
        if ui.button("继续").clicked() && has_selection {
            action = Some(Action::Resume);
        }
        if ui.button("开始").clicked() && has_selection {
            action = Some(Action::Start);
        }
        if ui.button("移除").clicked() && has_selection {
            state.confirm_remove = true;
        }
        // 详情一次只看一个任务；多选时禁用，避免「到底看哪个」的歧义。
        if ui
            .add_enabled(state.selected.len() == 1, egui::Button::new("详情"))
            .clicked()
        {
            action = Some(Action::Detail);
        }
        if ui.button("设置").clicked() {
            action = Some(Action::Settings);
        }
        ui.separator();
        ui.label("搜索");
        ui.text_edit_singleline(&mut state.query);
    });
    ui.horizontal(|ui| {
        ui.label(format!("缩放 {}%", (state.zoom * 100.0).round() as i32));
        if ui.small_button("-").clicked() {
            action = Some(Action::ZoomOut);
        }
        if ui.small_button("重置").clicked() {
            action = Some(Action::ZoomReset);
        }
        if ui.small_button("+").clicked() {
            action = Some(Action::ZoomIn);
        }
        let theme = if state.dark_mode {
            "切换到浅色"
        } else {
            "切换到深色"
        };
        if ui.button(theme).clicked() {
            action = Some(Action::ToggleTheme);
        }
    });
    action
}
