//! 任务表：即时模式下自建的「保留状态」表现——列宽、排序与选中存在 `UiState`，
//! 由 egui 重绘时读取。这是 egui 相对 Swift NSTableView 的主要代价所在。

use egui::{Color32, Ui};

use crate::format;
use crate::model::{SortDir, SortKey, UiState};

const COLUMNS: [(&str, SortKey, f32); 6] = [
    ("文件名", SortKey::Name, 240.0),
    ("状态", SortKey::Added, 72.0),
    ("大小", SortKey::Size, 84.0),
    ("进度", SortKey::Progress, 110.0),
    ("速度", SortKey::Speed, 90.0),
    ("剩余", SortKey::Added, 80.0),
];

/// 返回本帧双击的任务 id（`Some` 表示应打开详情窗口）。
pub fn show(ui: &mut Ui, state: &mut UiState) -> Option<String> {
    let mut opened = None;
    let visible = state.visible();
    egui::ScrollArea::vertical()
        .auto_shrink([false, false])
        .show(ui, |ui| {
            egui::Grid::new("tasks-grid")
                .num_columns(COLUMNS.len())
                .striped(true)
                .spacing([8.0, 4.0])
                .min_col_width(60.0)
                .show(ui, |ui| {
                    for (label, key, width) in COLUMNS {
                        let marker = if state.sort_key == key {
                            if state.sort_dir == SortDir::Asc {
                                " ↑"
                            } else {
                                " ↓"
                            }
                        } else {
                            ""
                        };
                        let header = ui.add(
                            egui::Button::new(format!("{label}{marker}"))
                                .frame(false)
                                .min_size([width, 0.0].into()),
                        );
                        if header.clicked() {
                            state.sort_key = key;
                            state.sort_dir = if state.sort_dir == SortDir::Desc {
                                SortDir::Asc
                            } else {
                                SortDir::Desc
                            };
                        }
                    }
                    ui.end_row();

                    for task in &visible {
                        let selected = state.selected.contains(&task.id);
                        let name = ui
                            .selectable_label(selected, &task.name)
                            .on_hover_text(&task.url);
                        if name.clicked() {
                            let additive =
                                ui.input(|input| input.modifiers.ctrl || input.modifiers.command);
                            state.toggle_select(&task.id, additive);
                        }
                        if name.double_clicked() {
                            opened = Some(task.id.clone());
                        }
                        ui.label(format::state_label(&task.state));
                        ui.label(format::bytes(task.total));
                        let fraction = format::progress(task.downloaded, task.total);
                        ui.add(
                            egui::ProgressBar::new(fraction)
                                .show_percentage()
                                .animate(task.state == "active"),
                        );
                        ui.label(format::speed(task.speed));
                        ui.label(format::eta(task.downloaded, task.total, task.speed));
                        ui.end_row();

                        if let Some(error) = &task.error {
                            ui.colored_label(Color32::from_rgb(200, 60, 60), error);
                            for _ in 1..COLUMNS.len() {
                                ui.label("");
                            }
                            ui.end_row();
                        }
                    }
                });
        });

    if visible.is_empty() {
        ui.vertical_centered(|ui| {
            ui.add_space(40.0);
            ui.label("没有匹配的任务");
        });
    }
    opened
}
