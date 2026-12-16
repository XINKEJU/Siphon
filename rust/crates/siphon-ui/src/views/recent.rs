//! 内容区的「最近下载」视图。
//!
//! 早先这是一扇独立弹窗，用户反馈「为什么要单独开一个窗口」——历史记录是
//! 主列表的另一种读法，嵌在内容区里才符合直觉。侧栏或视图菜单切进来，切回
//! 任一分类即退出。
//!
//! 数据来自 `/recent`（`DownloadInfo`），与 `TaskView` 是两套契约：前者刻意
//! 不含本地路径。所以这里自己画表，不复用任务表；点行不做动作，避免误导
//! 用户以为能操作历史项。

use egui::{Align, Layout, RichText, Sense, Stroke, Ui, vec2};

use crate::model::UiState;
use crate::theme;

/// Unix 毫秒 → `YYYY-MM-DD`（UTC）。只用于「最近下载」的时间列，避免为一个
/// 日期显示引入 chrono。days→Y/M/D 用 Howard Hinnant 的 civil_from_days 算法。
pub fn format_day(millis: i64) -> String {
    if millis <= 0 {
        return "—".to_string();
    }
    let days = millis.div_euclid(86_400_000);
    let z = days + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let doe = z - era * 146_097;
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let mut year = yoe + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let day = doy - (153 * mp + 2) / 5 + 1;
    let month = mp + if mp < 10 { 3 } else { -9 };
    if month <= 2 {
        year += 1;
    }
    format!("{year:04}-{month:02}-{day:02}")
}

/// 列宽（像素）。文件名吃掉剩余宽度。
const SIZE_W: f32 = 92.0;
const STATE_W: f32 = 76.0;
const DATE_W: f32 = 104.0;

pub fn show(ui: &mut Ui, state: &mut UiState) {
    let p = theme::pal(ui);
    // 表头：与任务表同一节奏（表头高度 + 一条分隔线），切视图时不跳。
    let (header, _) =
        ui.allocate_exact_size(vec2(ui.available_width(), theme::HEADER_H), Sense::hover());
    ui.painter().hline(
        header.x_range(),
        header.bottom(),
        Stroke::new(1.0, p.border),
    );
    let mut x = header.left() + 14.0;
    let center_y = header.center().y;
    for (title, width) in [
        ("文件名", header.width() - SIZE_W - STATE_W - DATE_W - 28.0),
        (crate::i18n::ts("大小"), SIZE_W),
        (crate::i18n::ts("状态"), STATE_W),
        ("完成日期", DATE_W),
    ] {
        ui.painter().galley(
            egui::pos2(x, center_y - 8.0),
            ui.painter()
                .layout_no_wrap(title.to_string(), theme::small(), p.faint),
            p.faint,
        );
        x += width;
    }

    if state.recent.is_empty() {
        ui.vertical_centered(|ui| {
            ui.add_space(64.0);
            ui.label(RichText::new("还没有下载记录").color(p.muted));
            ui.label(
                RichText::new("完成的任务会出现在这里")
                    .small()
                    .color(p.faint),
            );
        });
        return;
    }

    egui::ScrollArea::vertical()
        .auto_shrink([false, false])
        .show(ui, |ui| {
            for (index, info) in state.recent.iter().enumerate() {
                let (row, _) = ui
                    .allocate_exact_size(vec2(ui.available_width(), theme::ROW_H), Sense::hover());
                if index % 2 == 1 {
                    ui.painter().rect_filled(row, 0, p.zebra);
                }
                let name_width = row.width() - SIZE_W - STATE_W - DATE_W - 28.0;
                let name = elide_name(ui, &info.file_name, name_width);
                ui.painter().galley(
                    egui::pos2(row.left() + 14.0, row.center().y - 8.0),
                    ui.painter().layout_no_wrap(name, theme::body(), p.text),
                    p.text,
                );

                let mut right = row.right() - 14.0;
                let date = format_day(info.finished.unwrap_or(info.added));
                let date_galley = ui.painter().layout_no_wrap(date, theme::number(), p.muted);
                right -= DATE_W;
                ui.painter().galley(
                    egui::pos2(right, row.center().y - date_galley.size().y * 0.5),
                    date_galley,
                    p.muted,
                );

                let state_color = if info.status == "complete" {
                    p.success
                } else {
                    p.muted
                };
                let label = crate::format::state_label(&info.status);
                let state_galley =
                    ui.painter()
                        .layout_no_wrap(label.to_string(), theme::small(), state_color);
                right -= STATE_W;
                ui.painter().galley(
                    egui::pos2(right, row.center().y - state_galley.size().y * 0.5),
                    state_galley,
                    state_color,
                );

                let size = crate::format::bytes(info.size);
                let size_galley = ui.painter().layout_no_wrap(size, theme::number(), p.muted);
                right -= SIZE_W;
                ui.painter().galley(
                    egui::pos2(right, row.center().y - size_galley.size().y * 0.5),
                    size_galley,
                    p.muted,
                );
            }
        });
}

/// 标题栏右上角的出口：明确告诉用户怎么离开这个视图。
///
/// **不能**直接 `ui.with_layout(right_to_left)`：`with_layout` 会把**整块剩余
/// 区域**交给子 Ui，子 Ui 再按 `Align::Center` 把内容垂直居中，父 Ui 的光标
/// 于是被推进到半屏 —— 后面的表格就只剩 0 高度可用了。必须先显式分配一行。
pub fn hint(ui: &mut Ui, state: &mut UiState) {
    let p = theme::pal(ui);
    let width = ui.available_width();
    ui.allocate_ui_with_layout(
        vec2(width, 28.0),
        Layout::right_to_left(Align::Center),
        |ui| {
            if ui
                .add(
                    egui::Button::new(RichText::new("返回任务列表").font(theme::small()))
                        .frame(false),
                )
                .clicked()
            {
                state.recent_view = false;
            }
            ui.label(
                RichText::new(format!("共 {} 条记录", state.recent.len()))
                    .font(theme::small())
                    .color(p.faint),
            );
        },
    );
}

fn elide_name(ui: &Ui, name: &str, max_width: f32) -> String {
    let galley = ui
        .painter()
        .layout_no_wrap(name.to_string(), theme::body(), theme::pal(ui).text);
    if galley.size().x <= max_width {
        return name.to_string();
    }
    let mut trimmed = name.to_string();
    while trimmed.len() > 4
        && ui
            .painter()
            .layout_no_wrap(format!("{trimmed}…"), theme::body(), theme::pal(ui).text)
            .size()
            .x
            > max_width
    {
        trimmed.pop();
    }
    format!("{trimmed}…")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn format_day_handles_epoch_and_known_dates() {
        assert_eq!(format_day(0), "—");
        assert_eq!(format_day(-1), "—");
        // 2026-01-01 00:00:00 UTC
        assert_eq!(format_day(1_767_225_600_000), "2026-01-01");
        // 2000-02-29（闰日）
        assert_eq!(format_day(951_782_400_000), "2000-02-29");
    }
}
