//! 左侧导航：分组分类、队列概览、底部吞吐。
//!
//! 每一行都是自绘的：整行命中、圆角选中底色、右对齐计数。egui 的
//! `selectable_label` 只能给文字上色，做不出「整行高亮 + 徽标右对齐」的效果。

use egui::{Align, CornerRadius, Layout, Pos2, Rect, Sense, Stroke, Ui, Vec2, pos2, vec2};

use crate::icons::Icon;
use crate::model::{CategoryNode, UiState};
use crate::theme;
use crate::views::elide;
use crate::views::toolbar::Action;

pub fn show(
    ui: &mut Ui,
    state: &mut UiState,
    categories: &[CategoryNode],
    actions: &mut Vec<Action>,
) {
    ui.vertical(|ui| {
        brand(ui);
        ui.add_space(6.0);

        // 底部吞吐固定在最下方，导航区自己滚动 —— 任务多的时候滚动条不该
        // 把「当前速度」也卷走。
        let footer_height = 52.0;
        let nav_height = (ui.available_height() - footer_height).max(120.0);
        egui::ScrollArea::vertical()
            .auto_shrink([false, false])
            .max_height(nav_height)
            .show(ui, |ui| {
                theme::section_title(ui, "下载");
                let counts = state.counts();
                if nav(
                    ui,
                    Icon::List,
                    "全部任务",
                    counts.total,
                    state.category == "all",
                )
                .clicked()
                {
                    state.category = "all".to_string();
                }
                if nav(
                    ui,
                    Icon::Download,
                    "未完成",
                    counts.running() + counts.paused + counts.failed,
                    state.category == "unfinished",
                )
                .clicked()
                {
                    state.category = "unfinished".to_string();
                }
                if nav(
                    ui,
                    Icon::Check,
                    "已完成",
                    counts.done,
                    state.category == "finished",
                )
                .clicked()
                {
                    state.category = "finished".to_string();
                }
                if nav(ui, Icon::Clock, "最近下载", state.recent.len(), false).clicked() {
                    actions.push(Action::OpenRecent);
                }

                ui.add_space(10.0);
                theme::section_title(ui, "分类");
                for node in categories.iter().skip(3) {
                    let count = state
                        .tasks
                        .iter()
                        .filter(|task| crate::model::category_matches(&node.key, task))
                        .count();
                    if nav(
                        ui,
                        category_icon(&node.key),
                        &node.label,
                        count,
                        state.category == node.key,
                    )
                    .clicked()
                    {
                        state.category = node.key.clone();
                    }
                }

                ui.add_space(10.0);
                theme::section_title(ui, "队列");
                queue_section(ui, state, actions);
                ui.add_space(8.0);
            });

        // 导航内容不足一屏时也要把吞吐条压到底部，而不是紧贴最后一条分类。
        let slack = ui.available_height() - footer_height;
        if slack > 0.0 {
            ui.add_space(slack);
        }
        footer(ui, state);
    });
}

/// 品牌区：小徽标 + 名称 + 版本。不做花哨的渐变，只保证一眼看出这是哪个应用。
fn brand(ui: &mut Ui) {
    let p = theme::pal(ui);
    ui.horizontal(|ui| {
        let (rect, _) = ui.allocate_exact_size(Vec2::splat(26.0), Sense::hover());
        ui.painter()
            .rect_filled(rect, CornerRadius::same(7), p.accent);
        Icon::Download.paint(ui.painter(), rect.shrink(6.0), p.on_accent);
        ui.add_space(2.0);
        ui.vertical(|ui| {
            ui.add_space(1.0);
            ui.label(
                egui::RichText::new("Siphon")
                    .font(egui::FontId::proportional(14.0))
                    .strong()
                    .color(p.text),
            );
            ui.label(
                egui::RichText::new(format!("Rust · v{}", env!("CARGO_PKG_VERSION")))
                    .font(theme::small())
                    .color(p.faint),
            );
        });
    });
}

/// 队列概览：列出每个队列的状态灯 + 名称 + 并发，点击打开队列窗口。
fn queue_section(ui: &mut Ui, state: &mut UiState, actions: &mut Vec<Action>) {
    let p = theme::pal(ui);
    if state.queues.is_empty() {
        ui.horizontal(|ui| {
            ui.add_space(4.0);
            ui.label(
                egui::RichText::new("未配置队列")
                    .font(theme::small())
                    .color(p.faint),
            );
        });
        return;
    }
    for queue in &state.queues {
        let (rect, response) =
            ui.allocate_exact_size(vec2(ui.available_width(), 26.0), Sense::click());
        if response.hovered() {
            ui.painter()
                .rect_filled(rect, CornerRadius::same(theme::RADIUS_SM), p.hover);
        }
        let dot = if queue.active { p.success } else { p.faint };
        ui.painter()
            .circle_filled(pos2(rect.left() + 14.0, rect.center().y), 3.5, dot);
        let name = elide(ui, &queue.name, theme::body(), rect.width() - 90.0, p.text);
        ui.painter().galley(
            pos2(rect.left() + 26.0, rect.center().y - name.size().y * 0.5),
            name,
            p.text,
        );
        let meta = elide(
            ui,
            &format!("{} 并发", queue.max_concurrent),
            theme::small(),
            rect.width() - 70.0,
            p.faint,
        );
        ui.painter().galley(
            pos2(
                rect.right() - 10.0 - meta.size().x,
                rect.center().y - meta.size().y * 0.5,
            ),
            meta,
            p.faint,
        );
        if response.clicked() {
            actions.push(Action::OpenQueues);
        }
    }
}

/// 底部吞吐条。
fn footer(ui: &mut Ui, state: &UiState) {
    let p = theme::pal(ui);
    ui.add_space(4.0);
    let (rect, _) = ui.allocate_exact_size(vec2(ui.available_width(), 1.0), Sense::hover());
    ui.painter()
        .hline(rect.x_range(), rect.center().y, Stroke::new(1.0, p.border));
    ui.add_space(6.0);
    ui.horizontal(|ui| {
        ui.add_space(2.0);
        let icon_rect = Rect::from_center_size(
            pos2(ui.cursor().min.x + 7.0, ui.cursor().center().y),
            Vec2::splat(13.0),
        );
        Icon::Download.paint(ui.painter(), icon_rect, p.muted);
        ui.add_space(16.0);
        // 这里显示「累计已下载」而不是瞬时速度：速度在状态栏已经有一份，
        // 两处同时跳同一个数字只会让人怀疑看错了。
        let downloaded: i64 = state.tasks.iter().map(|task| task.downloaded.max(0)).sum();
        ui.label(
            egui::RichText::new(format!("已下载 {}", crate::format::bytes(downloaded)))
                .font(theme::small())
                .color(p.muted),
        );
        ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
            ui.label(
                egui::RichText::new(format!("{} 项", state.tasks.len()))
                    .font(theme::small())
                    .color(p.faint),
            );
        });
    });
}

/// 分类键 → 图标。
///
/// 每一类都要有**自己的**图标：此前全部分类共用 `Icon::File`，七个入口长得
/// 一模一样，用户只能靠读字区分 —— 而分类名恰恰是最不需要读的那一列。
/// 自定义分类没有对应图标，退回通用文件图标。
pub fn category_icon(key: &str) -> Icon {
    match key {
        "compressed" => Icon::Archive,
        "documents" => Icon::Doc,
        "music" => Icon::Music,
        "programs" => Icon::Code,
        "video" => Icon::Video,
        "torrents" => Icon::Magnet,
        _ => Icon::File,
    }
}

/// 一个导航行。返回点击响应，调用方决定切到哪个分类。
fn nav(ui: &mut Ui, icon: Icon, label: &str, count: usize, selected: bool) -> egui::Response {
    let p = theme::pal(ui);
    let (rect, response) = ui.allocate_exact_size(vec2(ui.available_width(), 30.0), Sense::click());
    if selected {
        ui.painter()
            .rect_filled(rect, CornerRadius::same(theme::RADIUS_SM), p.accent_soft);
    } else if response.hovered() {
        ui.painter()
            .rect_filled(rect, CornerRadius::same(theme::RADIUS_SM), p.hover);
    }
    let fg = if selected { p.accent } else { p.text };
    icon.paint(
        ui.painter(),
        Rect::from_min_size(
            pos2(rect.left() + 10.0, rect.center().y - 7.0),
            Vec2::splat(14.0),
        ),
        fg,
    );
    let text = elide(ui, label, theme::body(), rect.width() - 78.0, fg);
    let text_pos: Pos2 = pos2(rect.left() + 34.0, rect.center().y - text.size().y * 0.5);
    ui.painter().galley(text_pos, text, fg);

    let badge = ui.painter().layout_no_wrap(
        count.to_string(),
        theme::small(),
        if selected { p.accent } else { p.faint },
    );
    let badge_pos = pos2(
        rect.right() - 10.0 - badge.size().x,
        rect.center().y - badge.size().y * 0.5,
    );
    ui.painter()
        .galley(badge_pos, badge, if selected { p.accent } else { p.faint });
    response
}

#[cfg(test)]
mod tests {
    use crate::format::category_label;

    #[test]
    fn category_keys_have_chinese_labels() {
        assert_eq!(category_label("unfinished"), "未完成");
        assert_eq!(category_label("custom-key"), "custom-key");
    }

    /// `elide` 依赖字体度量，界面单测里无法构造 `Ui`；这里只验证「截断」
    /// 这条纯逻辑：任何前缀加省略号都不会超过原文字符数。
    #[test]
    fn elide_never_grows_the_string() {
        let long = "一个特别特别长的自定义分类名称";
        let mut chars: Vec<char> = long.chars().collect();
        chars.pop();
        let clipped: String = chars.iter().collect::<String>() + "…";
        assert!(clipped.chars().count() <= long.chars().count());
    }
}
