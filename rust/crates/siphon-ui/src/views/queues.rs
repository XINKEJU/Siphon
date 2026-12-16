//! 队列窗口：全局并发 + 每个队列的并发/限速/优先级与启停。
//!
//! 这些字段全部来自 `/queues`，启停走 `/queue`。Rust 端的队列没有时间段
//! （`startHour`/`endHour` 恒为 -1），界面因此**不画**时间轴 —— 画一个永远
//! 空着的区间比不画更容易让人误以为"时间段没生效"。

use egui::{CornerRadius, RichText, Ui, vec2};

use crate::icons::{self, Icon};
use crate::model::UiState;
use crate::theme;
use crate::views::toolbar::Action;

pub fn show(ui: &mut Ui, state: &mut UiState) -> Vec<Action> {
    if !state.queues_open {
        return Vec::new();
    }
    let mut actions = Vec::new();
    let p = theme::pal(ui);
    let mut open = true;
    egui::Window::new(crate::i18n::ts("队列"))
        .open(&mut open)
        .collapsible(false)
        .resizable(true)
        .default_size(vec2(560.0, 380.0))
        .anchor(egui::Align2::CENTER_CENTER, [0.0, 0.0])
        .show(ui.ctx(), |ui| {
            ui.horizontal(|ui| {
                ui.label(RichText::new("全局并发").font(theme::body()).color(p.muted));
                ui.label(
                    RichText::new(state.global_concurrent.to_string())
                        .font(theme::number())
                        .color(p.text),
                );
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    if icons::ghost(ui, Icon::Refresh, "刷新", true).clicked() {
                        actions.push(Action::OpenQueues);
                    }
                });
            });
            ui.add_space(4.0);
            ui.separator();

            if state.queues.is_empty() {
                ui.add_space(24.0);
                ui.vertical_centered(|ui| {
                    let (rect, _) = ui.allocate_exact_size(vec2(44.0, 44.0), egui::Sense::hover());
                    ui.painter()
                        .circle_filled(rect.center(), 22.0, p.accent_soft);
                    Icon::List.paint(ui.painter(), rect.shrink(14.0), p.accent);
                    ui.add_space(8.0);
                    ui.label(
                        RichText::new("没有自定义队列")
                            .font(theme::strong())
                            .color(p.text),
                    );
                    ui.label(
                        RichText::new("任务按全局并发调度；可在配置里新增队列后回到这里启停。")
                            .font(theme::small())
                            .color(p.muted),
                    );
                });
                return;
            }

            egui::ScrollArea::vertical()
                .auto_shrink([false, false])
                .max_height(280.0)
                .show(ui, |ui| {
                    for (index, queue) in state.queues.iter().enumerate() {
                        let (rect, _) = ui.allocate_exact_size(
                            vec2(ui.available_width(), 40.0),
                            egui::Sense::hover(),
                        );
                        if index % 2 == 1 {
                            ui.painter()
                                .rect_filled(rect, CornerRadius::same(4), p.zebra);
                        }
                        ui.painter().circle_filled(
                            egui::pos2(rect.left() + 12.0, rect.center().y),
                            3.5,
                            if queue.active { p.success } else { p.faint },
                        );
                        let name = crate::views::elide(
                            ui,
                            &queue.name,
                            theme::body(),
                            rect.width() * 0.34,
                            p.text,
                        );
                        ui.painter().galley(
                            egui::pos2(rect.left() + 24.0, rect.center().y - name.size().y * 0.5),
                            name,
                            p.text,
                        );
                        let meta = format!(
                            "并发 {} · 限速 {} · 优先级 {}",
                            queue.max_concurrent,
                            if queue.speed_limit > 0 {
                                crate::format::speed(queue.speed_limit)
                            } else {
                                "不限".to_string()
                            },
                            queue.priority
                        );
                        let meta = crate::views::elide(
                            ui,
                            &meta,
                            theme::small(),
                            rect.width() * 0.44,
                            p.muted,
                        );
                        ui.painter().galley(
                            egui::pos2(
                                rect.left() + rect.width() * 0.38,
                                rect.center().y - meta.size().y * 0.5,
                            ),
                            meta,
                            p.muted,
                        );
                        // 右侧按钮：正在运行 → 停止；已停止 → 启动。
                        let label = if queue.active { "停止" } else { "启动" };
                        let button_rect = egui::Rect::from_center_size(
                            egui::pos2(rect.right() - 34.0, rect.center().y),
                            vec2(56.0, 26.0),
                        );
                        let response = ui.interact(
                            button_rect,
                            ui.make_persistent_id(("queue-toggle", index)),
                            egui::Sense::click(),
                        );
                        let fill = if response.hovered() { p.hover } else { p.input };
                        ui.painter().rect_filled(
                            button_rect,
                            CornerRadius::same(theme::RADIUS_SM),
                            fill,
                        );
                        let text =
                            ui.painter()
                                .layout_no_wrap(label.to_string(), theme::small(), p.text);
                        ui.painter().galley(
                            egui::pos2(
                                button_rect.center().x - text.size().x * 0.5,
                                button_rect.center().y - text.size().y * 0.5,
                            ),
                            text,
                            p.text,
                        );
                        if response.clicked() {
                            actions.push(Action::ToggleQueue {
                                name: queue.name.clone(),
                                start: !queue.active,
                            });
                        }
                    }
                });
        });
    if !open {
        state.queues_open = false;
    }
    actions
}
