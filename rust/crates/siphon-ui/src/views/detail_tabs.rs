//! 详情窗口的分页内容：状态 / 限速 / 完成。
//!
//! 分页只是「同一份事实的不同读法」，所以每个分页都自己声明边界：
//! - 限速页**不能**改单任务限速：控制面只有全局限速的写入入口（`/config`），
//!   BT 引擎也不支持运行中热改。这里如实显示任务记录里的值，并指路设置。
//! - 完成页没有「完成后关机 / 自动打开」这类动作（macOS 侧才有），如实说明，
//!   不给一个按下去没反应的开关。

use egui::{CornerRadius, Margin, Rect, RichText, Sense, Stroke, Ui, pos2, vec2};

use siphon_api::control::{TaskView, TorrentDetail};

use crate::format;
use crate::icons::{self, Icon};
use crate::model::{DetailTab, UiState};
use crate::theme;
use crate::views::elide;
use crate::views::toolbar::Action;

/// 分页条。切换只改 `state.detail_tab`，内容在下一帧按新分页绘制。
///
/// `has_torrent` 决定「文件 / 连接 / 追踪器」是否出现：普通 HTTP 任务没有种子
/// 概念，凭空给三个空分页只会让人以为丢数据。
pub fn tab_bar(ui: &mut Ui, state: &mut UiState, has_torrent: bool, p: &theme::Palette) {
    let current = state.detail_tab.resolved(has_torrent);
    ui.horizontal(|ui| {
        for tab in DetailTab::ALL {
            if tab.torrent_only() && !has_torrent {
                continue;
            }
            let selected = current == tab;
            let text = RichText::new(tab.label()).font(if selected {
                theme::strong()
            } else {
                theme::small()
            });
            let response = ui
                .add(
                    egui::Button::new(text)
                        .frame(false)
                        .min_size(vec2(64.0, 26.0)),
                )
                .on_hover_text(tab.hint());
            if response.clicked() {
                state.detail_tab = tab;
            }
            if selected {
                // 选中态画一条下划线：`Button::frame(false)` 没有底色，
                // 只靠文字颜色在浅色主题下不够醒目。
                let rect = response.rect;
                ui.painter().hline(
                    rect.x_range().shrink(10.0),
                    rect.bottom() - 2.0,
                    Stroke::new(2.0, p.accent),
                );
            }
        }
    });
    ui.add_space(2.0);
    ui.separator();
}

/// 文件页的操作结果：改选择 / 重新校验都要回到 app 层发请求。
#[derive(Debug, Default)]
pub struct FilesOutcome {
    pub select: Option<Vec<usize>>,
    pub recheck: bool,
}

/// 文件页：种子内每个文件的完成度，点一下切换是否下载。
pub fn files(ui: &mut Ui, torrent: &TorrentDetail, p: &theme::Palette) -> FilesOutcome {
    let mut outcome = FilesOutcome::default();
    ui.add_space(8.0);
    ui.horizontal(|ui| {
        ui.label(
            RichText::new(format!(
                "文件（{} 项，点击切换是否下载）",
                torrent.files.len()
            ))
            .font(theme::small())
            .color(p.faint),
        );
        if icons::ghost(ui, Icon::Refresh, "重校验", torrent.live).clicked() {
            outcome.recheck = true;
        }
    });
    if !torrent.live {
        ui.add_space(4.0);
        ui.label(
            RichText::new("BT 会话已重启：文件列表不可用（任务本身仍在）")
                .font(theme::small())
                .color(p.warning),
        );
        return outcome;
    }
    if torrent.files.is_empty() {
        ui.add_space(4.0);
        ui.label(
            RichText::new("这个种子还没有解析出文件")
                .font(theme::small())
                .color(p.faint),
        );
        return outcome;
    }

    ui.add_space(6.0);
    egui::ScrollArea::vertical()
        .max_height(320.0)
        .auto_shrink([false, false])
        .show(ui, |ui| {
            for (index, file) in torrent.files.iter().enumerate() {
                let (rect, response) =
                    ui.allocate_exact_size(vec2(ui.available_width(), 26.0), Sense::click());
                if response.hovered() {
                    ui.painter()
                        .rect_filled(rect, CornerRadius::same(4), p.hover);
                } else if index % 2 == 1 {
                    ui.painter()
                        .rect_filled(rect, CornerRadius::same(4), p.zebra);
                }
                let box_rect = Rect::from_center_size(
                    pos2(rect.left() + 12.0, rect.center().y),
                    vec2(13.0, 13.0),
                );
                let stroke = if file.selected {
                    p.accent
                } else {
                    p.border_strong
                };
                ui.painter().rect_stroke(
                    box_rect,
                    CornerRadius::same(3),
                    Stroke::new(1.2, stroke),
                    egui::StrokeKind::Inside,
                );
                if file.selected {
                    ui.painter()
                        .rect_filled(box_rect.shrink(3.0), CornerRadius::same(2), p.accent);
                }
                let path = elide(
                    ui,
                    &file.path,
                    theme::small(),
                    rect.width() - 190.0,
                    if file.selected { p.text } else { p.faint },
                );
                ui.painter().galley(
                    pos2(rect.left() + 24.0, rect.center().y - path.size().y * 0.5),
                    path,
                    p.text,
                );
                let size = format!(
                    "{} / {}",
                    format::bytes(file.completed),
                    format::bytes(file.length)
                );
                let galley = ui.painter().layout_no_wrap(size, theme::number(), p.muted);
                ui.painter().galley(
                    pos2(
                        rect.right() - galley.size().x,
                        rect.center().y - galley.size().y * 0.5,
                    ),
                    galley,
                    p.muted,
                );
                if response.clicked() {
                    let mut indexes = Vec::new();
                    for (other_index, other) in torrent.files.iter().enumerate() {
                        let chosen = if other_index == index {
                            !other.selected
                        } else {
                            other.selected
                        };
                        if chosen {
                            indexes.push(other.index);
                        }
                    }
                    outcome.select = Some(indexes);
                }
            }
        });
    ui.add_space(6.0);
    ui.label(
        RichText::new(format!("Info Hash {}", torrent.info_hash))
            .font(theme::small())
            .color(p.faint),
    );
    outcome
}

/// 连接页：当前对端。空列表要区分「真没连上人」与「拿不到快照」。
pub fn peers(ui: &mut Ui, torrent: &TorrentDetail, p: &theme::Palette) {
    ui.add_space(8.0);
    if !torrent.live {
        empty(ui, p, "BT 会话已重启，拿不到对端列表（任务本身仍在）");
        return;
    }
    if torrent.peers.is_empty() {
        empty(
            ui,
            p,
            "还没有连接到的对端。磁力链接需要先找到 DHT/tracker 上的人",
        );
        return;
    }
    ui.label(
        RichText::new(format!("对端（{}）", torrent.peers.len()))
            .font(theme::small())
            .color(p.faint),
    );
    ui.add_space(4.0);
    egui::ScrollArea::vertical()
        .max_height(340.0)
        .auto_shrink([false, false])
        .show(ui, |ui| {
            for (index, peer) in torrent.peers.iter().enumerate() {
                let (rect, response) =
                    ui.allocate_exact_size(vec2(ui.available_width(), 26.0), Sense::hover());
                if response.hovered() {
                    ui.painter()
                        .rect_filled(rect, CornerRadius::same(4), p.hover);
                } else if index % 2 == 1 {
                    ui.painter()
                        .rect_filled(rect, CornerRadius::same(4), p.zebra);
                }
                // 地址 + 客户端名（没有就留空，不写 unknown）。
                let client = if peer.client.is_empty() {
                    String::new()
                } else {
                    format!("· {}", peer.client)
                };
                let left = elide(
                    ui,
                    &format!("{} {}", peer.address, client),
                    theme::small(),
                    rect.width() - 170.0,
                    p.text,
                );
                ui.painter().galley(
                    pos2(rect.left() + 8.0, rect.center().y - left.size().y * 0.5),
                    left,
                    p.text,
                );
                let right = format!(
                    "↓ {} ↑ {}",
                    format::bytes(peer.downloaded),
                    format::bytes(peer.uploaded)
                );
                let galley = ui.painter().layout_no_wrap(right, theme::number(), p.muted);
                ui.painter().galley(
                    pos2(
                        rect.right() - galley.size().x - 8.0,
                        rect.center().y - galley.size().y * 0.5,
                    ),
                    galley,
                    p.muted,
                );
            }
        });
}

/// 追踪器页：只有 URL 与「引擎不报状态」这一事实。
pub fn trackers(ui: &mut Ui, torrent: &TorrentDetail, p: &theme::Palette) {
    ui.add_space(8.0);
    if !torrent.live {
        empty(ui, p, "BT 会话已重启，拿不到 tracker 列表（任务本身仍在）");
        return;
    }
    if torrent.trackers.is_empty() {
        empty(
            ui,
            p,
            "种子里没有 tracker：纯 DHT 磁力链接就是这样，仍然能连上人",
        );
        return;
    }
    ui.label(
        RichText::new(format!("Tracker（{}）", torrent.trackers.len()))
            .font(theme::small())
            .color(p.faint),
    );
    ui.add_space(4.0);
    egui::ScrollArea::vertical()
        .max_height(340.0)
        .auto_shrink([false, false])
        .show(ui, |ui| {
            for (index, tracker) in torrent.trackers.iter().enumerate() {
                let (rect, _) =
                    ui.allocate_exact_size(vec2(ui.available_width(), 26.0), Sense::hover());
                if index % 2 == 1 {
                    ui.painter()
                        .rect_filled(rect, CornerRadius::same(4), p.zebra);
                }
                let text = elide(
                    ui,
                    &tracker.url,
                    theme::small(),
                    rect.width() - 100.0,
                    p.text,
                );
                ui.painter().galley(
                    pos2(rect.left() + 8.0, rect.center().y - text.size().y * 0.5),
                    text,
                    p.text,
                );
                // 状态固定 unknown：如实写「未提供」，不假装它在工作。
                let label = if tracker.status.is_empty() || tracker.status == "unknown" {
                    "引擎不报状态"
                } else {
                    tracker.status.as_str()
                };
                let galley =
                    ui.painter()
                        .layout_no_wrap(label.to_string(), theme::small(), p.faint);
                ui.painter().galley(
                    pos2(
                        rect.right() - galley.size().x - 8.0,
                        rect.center().y - galley.size().y * 0.5,
                    ),
                    galley,
                    p.faint,
                );
            }
        });
    ui.add_space(8.0);
    note(
        ui,
        p,
        "librqbit 不公开每次 announce 的结果与 tracker 健康度，所以这里只列地址；\
         不把「有 URL」写成「工作中」。",
    );
}

fn empty(ui: &mut Ui, p: &theme::Palette, text: &str) {
    ui.add_space(16.0);
    ui.add(egui::Label::new(RichText::new(text).font(theme::small()).color(p.faint)).wrap());
}

/// 限速页：任务的单任务限速 + 当前速度 + 为什么改不了。
pub fn limiter(ui: &mut Ui, task: &TaskView, p: &theme::Palette, actions: &mut Vec<Action>) {
    ui.add_space(10.0);
    egui::Grid::new("detail-limiter")
        .num_columns(2)
        .spacing([20.0, 8.0])
        .show(ui, |ui| {
            row(ui, "单任务限速", &limit_text(task.speed_limit), p);
            row(ui, "当前速度", &format::speed(task.speed), p);
            row(ui, crate::i18n::ts("全局限速"), "在设置里统一调整", p);
            row(
                ui,
                crate::i18n::ts("状态"),
                format::state_label(&task.state),
                p,
            );
        });

    ui.add_space(12.0);
    note(
        ui,
        p,
        "本版控制面只能写全局限速（`/config` 的 `speedLimit`）；单任务限速只在\
         添加任务时生效，运行中修改需要引擎支持热改（BT 引擎不支持）。\
         所以这里如实显示任务记录里的值，改不了的部分不放假开关。",
    );

    ui.add_space(10.0);
    if ui
        .add(egui::Button::new("打开设置").min_size(vec2(96.0, 28.0)))
        .clicked()
    {
        actions.push(Action::OpenSettings);
    }
}

/// 完成页：什么时候完成、落在哪、备注与错误。
pub fn completion(ui: &mut Ui, task: &TaskView, p: &theme::Palette, actions: &mut Vec<Action>) {
    ui.add_space(10.0);
    egui::Grid::new("detail-completion")
        .num_columns(2)
        .spacing([20.0, 8.0])
        .show(ui, |ui| {
            let completed = task
                .completed_at
                .as_deref()
                .map(format::iso_datetime)
                .unwrap_or_else(|| "尚未完成".to_string());
            row(ui, "完成时间", &completed, p);
            row(ui, "添加时间", &iso_or_dash(task.added_at.as_deref()), p);
            row(ui, crate::i18n::ts("大小"), &format::bytes(task.total), p);
            // 只显示用户写的备注：错误在下面单独用红框显示，别重复两遍。
            let note = task
                .note
                .as_deref()
                .filter(|note| !note.is_empty())
                .unwrap_or("—");
            row(ui, "备注", note, p);
        });

    ui.add_space(10.0);
    card(ui, p, |ui| {
        ui.label(
            RichText::new("保存位置")
                .font(theme::small())
                .color(p.faint),
        );
        let path = task
            .destination
            .as_deref()
            .unwrap_or("（尚未确定落点）")
            .to_string();
        ui.label(RichText::new(path).font(theme::small()).color(p.muted));
        ui.add_space(6.0);
        ui.horizontal(|ui| {
            if icons::ghost(ui, Icon::Folder, "在访达中显示", task.destination.is_some()).clicked()
            {
                actions.push(Action::OpenFolder);
            }
            if icons::ghost(ui, Icon::Copy, "复制链接", true).clicked() {
                actions.push(Action::CopyLink);
            }
        });
    });

    if let Some(error) = &task.error {
        ui.add_space(8.0);
        egui::Frame::new()
            .fill(theme::tint(p.danger, 24))
            .corner_radius(CornerRadius::same(theme::RADIUS_SM))
            .inner_margin(Margin::symmetric(12, 8))
            .show(ui, |ui| {
                ui.label(RichText::new(error).font(theme::small()).color(p.danger));
            });
    }

    ui.add_space(12.0);
    note(
        ui,
        p,
        "Rust 版没有「完成后自动打开 / 关机」这类动作；需要时用「在访达中显示」\
         自己打开。种子完成后的做种仍由引擎按设置进行。",
    );
}

/// 事件页：最近的状态变化（newest-first），与 macOS 详情「事件」tab 同形。
/// 事件由后端 `task(id)` 单条详情带出（列表刻意不带），重启后仍可查。
pub fn events(ui: &mut Ui, task: &TaskView, p: &theme::Palette) {
    ui.add_space(10.0);
    let Some(events) = task.events.as_ref() else {
        empty(ui, p, "这条任务没有事件记录");
        return;
    };
    if events.is_empty() {
        empty(ui, p, "还没有状态变化");
        return;
    }
    note(ui, p, "最近的生命周期事件（新 → 旧），重启后仍可查。");
    ui.add_space(6.0);
    egui::ScrollArea::vertical()
        .max_height(360.0)
        .show(ui, |ui| {
            for event in events {
                card(ui, p, |ui| {
                    ui.horizontal(|ui| {
                        ui.label(
                            RichText::new(format::iso_datetime(&event.at))
                                .font(theme::small())
                                .color(p.faint),
                        );
                        ui.add_space(ui.available_width());
                    });
                    ui.label(
                        RichText::new(&event.text)
                            .font(theme::small())
                            .color(p.text),
                    );
                });
                ui.add_space(4.0);
            }
        });
}

fn row(ui: &mut Ui, label: &str, value: &str, p: &theme::Palette) {
    ui.label(RichText::new(label).font(theme::small()).color(p.faint));
    ui.label(RichText::new(value).font(theme::number()).color(p.text));
    ui.end_row();
}

fn card(ui: &mut Ui, p: &theme::Palette, body: impl FnOnce(&mut Ui)) {
    egui::Frame::new()
        .fill(p.panel)
        .stroke(Stroke::new(1.0, p.border))
        .corner_radius(CornerRadius::same(theme::RADIUS_SM))
        .inner_margin(Margin::symmetric(12, 8))
        .show(ui, |ui| body(ui));
}

fn note(ui: &mut Ui, p: &theme::Palette, text: &str) {
    ui.add(egui::Label::new(RichText::new(text).font(theme::small()).color(p.faint)).wrap());
}

/// 单任务限速的展示：`None` 与 `0` 都是「不限速」（后端约定），负数视为未知。
fn limit_text(limit: Option<i64>) -> String {
    match limit {
        Some(value) if value > 0 => format!("{}/s", format::bytes(value)),
        Some(_) => "不限速".to_string(),
        None => "不限速".to_string(),
    }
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
    fn zero_and_none_both_mean_no_limit() {
        // 后端用「没有值」表示未设限速，aria2 语义里 0 也是不限速；两者显示一致。
        assert_eq!(limit_text(None), "不限速");
        assert_eq!(limit_text(Some(0)), "不限速");
        assert_eq!(limit_text(Some(1024)), "1.00 KiB/s");
    }

    #[test]
    fn every_tab_has_a_label_and_hint() {
        for tab in DetailTab::ALL {
            assert!(!tab.label().is_empty());
            assert!(!tab.hint().is_empty());
        }
        assert_eq!(DetailTab::default(), DetailTab::Status);
    }

    #[test]
    fn torrent_only_tabs_fall_back_to_status_without_a_torrent() {
        for tab in [DetailTab::Files, DetailTab::Peers, DetailTab::Trackers] {
            assert!(tab.torrent_only(), "{tab:?} 应该只对种子出现");
            assert_eq!(tab.resolved(false), DetailTab::Status);
            assert_eq!(tab.resolved(true), tab, "有种子数据时不该被改写");
        }
        // 限速/完成/状态/事件对每种任务都成立，不参与回退。
        for tab in [
            DetailTab::Status,
            DetailTab::Limiter,
            DetailTab::Completion,
            DetailTab::Events,
        ] {
            assert!(!tab.torrent_only());
            assert_eq!(tab.resolved(false), tab);
        }
    }
}
