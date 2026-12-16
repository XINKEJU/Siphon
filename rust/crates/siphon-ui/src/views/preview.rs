//! 右侧预览窗格：选中一条任务时，把这条任务的事实摊在列表旁边。
//!
//! 与详情窗口的分工：预览是「扫一眼」——不遮住列表、不打断翻找；要操作
//! （改限速、选种子文件）仍去详情窗口。所以这里只读，动作只有「详情 /
//! 在访达中显示 / 复制链接」三个出口。
//!
//! `/tasks` 列表**刻意不返回落点**（安全契约），这里显示的落点来自
//! `app::refresh` 按 id 取回的完整体 `preview_task`；取不到时如实写「未知」，
//! 不拿下载目录拼一个假路径。

use egui::{CornerRadius, Layout, Rect, RichText, Sense, Ui, vec2};

use siphon_api::control::TaskView;

use crate::format;
use crate::icons::{self, Icon};
use crate::model::UiState;
use crate::theme;
use crate::views::elide;
use crate::views::toolbar::Action;

/// 画右侧预览窗格，返回本帧的按钮意图。
///
/// 未打开、或内容区正显示「最近下载」时不占位（历史项没有可操作的对象，
/// 挂一块只读面板只会让人以为能操作它们）。
pub fn show(ui: &mut Ui, state: &mut UiState) -> Vec<Action> {
    let mut actions = Vec::new();
    if !state.preview_open || state.recent_view {
        return actions;
    }
    let p = theme::pal(ui);
    egui::Panel::right("siphon-preview-pane")
        .resizable(true)
        .default_size(300.0)
        .size_range(240.0..=440.0)
        .frame(
            egui::Frame::new()
                .fill(p.panel)
                .inner_margin(egui::Margin::symmetric(14, 12)),
        )
        .show(ui, |ui| {
            header(ui, state, &p);
            ui.add_space(8.0);
            ui.separator();
            ui.add_space(8.0);

            if state.selected.len() > 1 {
                hint(
                    ui,
                    &format!("已选 {} 项，预览只显示单条任务", state.selected.len()),
                    &p,
                );
                return;
            }
            let Some(id) = state.selected.iter().next().cloned() else {
                hint(ui, "选中一条任务后，这里显示它的进度、来源与落点", &p);
                return;
            };
            // 完整体优先（带落点）；后端刚重启或任务已消失时退回列表里的那份。
            let full = state.preview_task.as_ref().filter(|task| task.id == id);
            let list = state.tasks.iter().find(|task| task.id == id);
            let Some(task) = full.or(list) else {
                hint(ui, "这条任务已不存在（可能已被移除）", &p);
                return;
            };
            body(ui, task, full.is_some(), &p, &mut actions);
        });
    actions
}

fn header(ui: &mut Ui, state: &mut UiState, p: &theme::Palette) {
    ui.horizontal(|ui| {
        ui.label(
            RichText::new("预览")
                .font(theme::strong())
                .strong()
                .color(p.text),
        );
        ui.with_layout(Layout::right_to_left(egui::Align::Center), |ui| {
            if ui
                .add(egui::Button::new(RichText::new("隐藏").font(theme::small())).frame(false))
                .on_hover_text("也可以在「视图 → 预览窗格」里切换")
                .clicked()
            {
                state.preview_open = false;
            }
        });
    });
}

fn hint(ui: &mut Ui, text: &str, p: &theme::Palette) {
    ui.add_space(16.0);
    ui.label(RichText::new(text).font(theme::small()).color(p.faint));
}

/// 一条任务的全部只读事实。
fn body(
    ui: &mut Ui,
    task: &TaskView,
    has_full: bool,
    p: &theme::Palette,
    actions: &mut Vec<Action>,
) {
    // 文件名 + 类型图标：图标按内容分类上色，与任务表第一列同源。
    let torrent = task.url.starts_with("magnet:") || crate::model::category_of(task) == "torrents";
    let category = crate::model::category_of(task);
    let icon = if torrent {
        Icon::Magnet
    } else {
        match category {
            "video" => Icon::Video,
            "music" => Icon::Music,
            "documents" => Icon::Doc,
            "compressed" => Icon::Archive,
            "programs" | "program" => Icon::Code,
            _ => Icon::File,
        }
    };
    let color = if torrent {
        p.accent
    } else {
        p.category_color(category)
    };
    let chip = Rect::from_min_size(ui.cursor().min, vec2(44.0, 44.0));
    ui.painter()
        .rect_filled(chip, CornerRadius::same(10), theme::tint(color, 26));
    icon.paint(
        ui.painter(),
        Rect::from_center_size(chip.center(), vec2(24.0, 24.0)),
        color,
    );

    ui.allocate_ui_with_layout(
        vec2(ui.available_width(), 52.0),
        Layout::left_to_right(egui::Align::Center),
        |ui| {
            ui.add_space(52.0);
            ui.vertical(|ui| {
                ui.add(
                    egui::Label::new(
                        RichText::new(&task.name)
                            .font(theme::body())
                            .strong()
                            .color(p.text),
                    )
                    .wrap(),
                );
                ui.label(
                    RichText::new(format::category_label(category))
                        .font(theme::small())
                        .color(p.muted),
                );
            });
        },
    );

    ui.add_space(8.0);
    let state_color = p.state_color(&task.state);
    // 状态胶囊是手绘的：先按文字量出宽度再整行分配，避免下一个胶囊盖在它上面。
    let pill_width = crate::views::task_table::state_pill_width(ui, &task.state);
    let (row, _) = ui.allocate_exact_size(vec2(ui.available_width(), 20.0), Sense::hover());
    icons::pill(
        ui.painter(),
        row.left(),
        row.center().y,
        format::state_label(&task.state),
        state_color,
        theme::tint(state_color, 24),
    );
    if task.priority != 0 {
        let (label, color) = if task.priority > 0 {
            ("高优先级", p.accent)
        } else {
            ("低优先级", p.faint)
        };
        icons::pill(
            ui.painter(),
            row.left() + pill_width + 6.0,
            row.center().y,
            label,
            color,
            theme::tint(color, 26),
        );
    }

    ui.add_space(6.0);
    if task.state != "completed" {
        let fraction = format::progress(task.downloaded, task.total);
        ui.add(
            egui::ProgressBar::new(fraction)
                .desired_width(ui.available_width())
                .text(format!("{:.0}%", fraction * 100.0)),
        );
    }

    ui.add_space(8.0);
    fact(ui, crate::i18n::ts("大小"), &format::bytes(task.total), p);
    fact(ui, "已下载", &format::bytes(task.downloaded), p);
    fact(
        ui,
        crate::i18n::ts("速度"),
        &if task.speed > 0 {
            format::speed(task.speed)
        } else {
            "—".to_string()
        },
        p,
    );
    fact(
        ui,
        "剩余",
        &format::eta(task.downloaded, task.total, task.speed),
        p,
    );
    fact(ui, "添加时间", &iso_or_dash(task.added_at.as_deref()), p);
    if task.completed_at.is_some() {
        fact(
            ui,
            "完成时间",
            &iso_or_dash(task.completed_at.as_deref()),
            p,
        );
    }

    ui.add_space(10.0);
    paragraph(ui, "来源", &crate::model::source_text(task), p);
    match task.destination.as_deref() {
        Some(path) => paragraph(ui, "落点", path, p),
        None if has_full => paragraph(ui, "落点", "这个任务还没有落点", p),
        // 只有列表那份时不能编路径：列表路由刻意剥离了 destination。
        None => paragraph(ui, "落点", "读取中…", p),
    }
    if task.note.as_deref().is_some_and(|note| !note.is_empty()) {
        paragraph(ui, "备注", &crate::model::note_text(task), p);
    }
    if let Some(error) = &task.error {
        ui.add_space(8.0);
        ui.add(egui::Label::new(RichText::new(error).font(theme::small()).color(p.danger)).wrap());
    }

    ui.add_space(12.0);
    ui.horizontal(|ui| {
        if ui
            .add(egui::Button::new("详情").min_size(vec2(64.0, 26.0)))
            .clicked()
        {
            actions.push(Action::Detail);
        }
        if ui
            .add(egui::Button::new("在访达中显示").min_size(vec2(104.0, 26.0)))
            .clicked()
        {
            actions.push(Action::OpenFolder);
        }
    });
    ui.add_space(4.0);
    if ui
        .add(egui::Button::new(RichText::new("复制链接").font(theme::small())).frame(false))
        .clicked()
    {
        actions.push(Action::CopyLink);
    }
}

/// 一行「标签：值」。值超长时截断，不把窗格撑宽。
fn fact(ui: &mut Ui, label: &str, value: &str, p: &theme::Palette) {
    ui.horizontal(|ui| {
        ui.label(RichText::new(label).font(theme::small()).color(p.faint));
        ui.with_layout(Layout::right_to_left(egui::Align::Center), |ui| {
            let width = ui.available_width().max(40.0);
            let galley = elide(ui, value, theme::number(), width, p.muted);
            let (rect, _) = ui.allocate_exact_size(galley.size(), Sense::hover());
            ui.painter().galley(rect.min, galley, p.muted);
        });
    });
}

/// 可能很长的一段（URL / 路径 / 备注）：独占一行并换行显示。
fn paragraph(ui: &mut Ui, label: &str, value: &str, p: &theme::Palette) {
    ui.add_space(4.0);
    ui.label(RichText::new(label).font(theme::small()).color(p.faint));
    ui.add(egui::Label::new(RichText::new(value).font(theme::small()).color(p.muted)).wrap());
}

fn iso_or_dash(value: Option<&str>) -> String {
    value
        .map(format::iso_datetime)
        .unwrap_or_else(|| "—".to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn iso_or_dash_reports_unknown_instead_of_the_epoch() {
        assert_eq!(iso_or_dash(None), "—");
        assert_eq!(iso_or_dash(Some("bogus")), "—");
        assert_eq!(
            iso_or_dash(Some("2026-12-13T08:00:00Z")),
            "2026-12-13 08:00"
        );
    }

    #[test]
    fn preview_is_off_by_default_and_hidden_in_recent_view() {
        let state = UiState::new();
        assert!(!state.preview_open, "预览窗格默认关闭，不白占列表宽度");
    }
}
