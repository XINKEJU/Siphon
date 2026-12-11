//! 左侧分类树。点击分类更新 `state.category`，随后由 `UiState::visible` 过滤。

use egui::Ui;

use crate::model::{CategoryNode, UiState};

pub fn show(ui: &mut Ui, state: &mut UiState, categories: &[CategoryNode]) {
    ui.heading("分类");
    ui.separator();
    egui::ScrollArea::vertical().show(ui, |ui| {
        for node in categories {
            let selected = state.category == node.key;
            let label = format!("{}  {}", node.label, count_for(state, &node.key));
            if ui.selectable_label(selected, label).clicked() {
                state.category = node.key.clone();
            }
        }
    });
}

fn count_for(state: &UiState, key: &str) -> String {
    let count = state
        .tasks
        .iter()
        .filter(|task| crate::model::category_matches(key, task))
        .count();
    format!("({count})")
}

#[cfg(test)]
mod tests {
    use crate::format::category_label;

    #[test]
    fn category_keys_have_chinese_labels() {
        assert_eq!(category_label("unfinished"), "未完成");
        assert_eq!(category_label("custom-key"), "custom-key");
    }
}
