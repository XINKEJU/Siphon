//! 进度详情窗口：一个任务看透，并能就地操作。
//!
//! 与任务表的分工：表负责「一眼看全 + 批量动作」，详情负责「单任务的全部
//! 事实」。BT 的 `live:false` 是如实状态（会话不过夜），这里必须显式说明，
//! 不能编一份空文件清单冒充「种子没有文件」。

use egui::{CornerRadius, Margin, Rect, RichText, Sense, Stroke, Ui, pos2, vec2};

use siphon_api::control::{TaskView, TorrentDetail};

use crate::format;
use crate::icons::{self, Icon};
use crate::model::{UiState, priority_label};
use crate::theme;
use crate::views::elide;
use crate::views::toolbar::Action;

/// 详情窗口的纯数据投影。绘制层不持有后端句柄，app 层每帧填入。
pub struct DetailData<'a> {
    pub task: &'a TaskView,
    pub torrent: Option<&'a TorrentDetail>,
}

/// 详情窗口的产出：动作交给 app，文件选择与重校验单独给，便于断言。
#[derive(Debug, Default)]
pub struct Outcome {
    pub actions: Vec<Action>,
    /// 新的选中文件序号（从 1 开始）。`None` 表示本次没改。
    pub torrent_select: Option<Vec<usize>>,
    /// 要求重校验。
    pub torrent_recheck: Option<String>,
}

pub fn show(ui: &mut Ui, state: &mut UiState, data: Option<DetailData<'_>>) -> Outcome {
    let mut outcome = Outcome::default();
    if state.detail.is_none() {
        return outcome;
    }
    let p = theme::pal(ui);
    let mut open = true;
    let title = data
        .as_ref()
        .map(|d| format!("任务详情 — {}", short_name(&d.task.name)))
        .unwrap_or_else(|| "任务详情".to_string());
    egui::Window::new(title)
        .open(&mut open)
        .collapsible(false)
        .resizable(true)
        .default_size([620.0, 620.0])
        .min_width(480.0)
        .anchor(egui::Align2::CENTER_CENTER, [0.0, 0.0])
        .show(ui.ctx(), |ui| {
            let Some(data) = data else {
                ui.label("任务已不存在（可能已被移除）");
                return;
            };
            let task = data.task;
            header(ui, task, &p);
            ui.add_space(10.0);
            action_row(ui, state, task, &mut outcome);
            ui.add_space(12.0);
            progress_card(ui, task, &p);
            ui.add_space(10.0);
            stats(ui, task, &p);
            ui.add_space(10.0);
            locations(ui, task, &p, &mut outcome);
            if let Some(error) = &task.error {
                ui.add_space(10.0);
                egui::Frame::new()
                    .fill(theme::tint(p.danger, 24))
                    .corner_radius(CornerRadius::same(theme::RADIUS_SM))
                    .inner_margin(Margin::symmetric(12, 8))
                    .show(ui, |ui| {
                        ui.label(RichText::new(error).font(theme::small()).color(p.danger));
                    });
            }
            if let Some(torrent) = data.torrent {
                ui.add_space(12.0);
                torrent_section(ui, state, torrent, &p, &mut outcome);
            }
        });
    if !open {
        state.detail = None;
    }
    outcome
}

/// 标题区：状态胶囊 + 名称。
fn header(ui: &mut Ui, task: &TaskView, p: &theme::Palette) {
    let color = p.state_color(&task.state);
    let pill_width = crate::views::task_table::state_pill_width(ui, &task.state);
    ui.horizontal(|ui| {
        let (rect, _) = ui.allocate_exact_size(vec2(pill_width, 18.0), Sense::hover());
        icons::pill(
            ui.painter(),
            rect.left(),
            rect.center().y,
            format::state_label(&task.state),
            color,
            theme::tint(color, 24),
        );
        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
            ui.label(
                RichText::new(priority_label(task.priority))
                    .font(theme::small())
                    .color(if task.priority != 0 {
                        p.accent
                    } else {
                        p.faint
                    }),
            );
            ui.label(RichText::new("优先级").font(theme::small()).color(p.faint));
        });
    });
    ui.add_space(4.0);
    ui.label(
        RichText::new(&task.name)
            .font(egui::FontId::proportional(15.5))
            .strong()
            .color(p.text),
    );
}

/// 动作条：常用操作直接放在详情里，不用回表格右键。
fn action_row(ui: &mut Ui, state: &mut UiState, task: &TaskView, out: &mut Outcome) {
    ui.horizontal_wrapped(|ui| {
        let can_start = matches!(task.state.as_str(), "paused" | "error" | "pending");
        if icons::ghost(ui, Icon::Play, "开始", can_start).clicked() {
            out.actions.push(Action::Start);
        }
        if icons::ghost(ui, Icon::Pause, "暂停", task.state == "active").clicked() {
            out.actions.push(Action::Pause);
        }
        if icons::ghost(ui, Icon::Folder, "在访达中显示", task.destination.is_some()).clicked()
        {
            out.actions.push(Action::OpenFolder);
        }
        if icons::ghost(ui, Icon::Copy, "复制链接", true).clicked() {
            out.actions.push(Action::CopyLink);
        }
        if icons::ghost(ui, Icon::Trash, "移除", true).clicked() {
            state.confirm_remove = true;
        }
    });
}

/// 进度区：大号百分比 + 速度/剩余 + 进度条。
fn progress_card(ui: &mut Ui, task: &TaskView, p: &theme::Palette) {
    egui::Frame::new()
        .fill(p.input)
        .corner_radius(CornerRadius::same(theme::RADIUS))
        .inner_margin(Margin::symmetric(14, 12))
        .show(ui, |ui| {
            ui.horizontal(|ui| {
                let fraction = format::progress(task.downloaded, task.total);
                let percent = if task.total > 0 {
                    format!("{:.1}%", fraction * 100.0)
                } else {
                    "—".to_string()
                };
                ui.label(
                    RichText::new(percent)
                        .font(egui::FontId::monospace(22.0))
                        .color(if task.state == "completed" {
                            p.success
                        } else {
                            p.text
                        }),
                );
                ui.add_space(6.0);
                ui.vertical(|ui| {
                    ui.add_space(3.0);
                    ui.label(
                        RichText::new(format!(
                            "{} / {}",
                            format::bytes(task.downloaded),
                            format::bytes(task.total)
                        ))
                        .font(theme::small())
                        .color(p.muted),
                    );
                    ui.label(
                        RichText::new(format!(
                            "{} · 剩余 {}",
                            format::speed(task.speed),
                            format::eta(task.downloaded, task.total, task.speed)
                        ))
                        .font(theme::small())
                        .color(p.muted),
                    );
                });
            });
            ui.add_space(8.0);
            let fraction = format::progress(task.downloaded, task.total);
            let (rect, _) = ui.allocate_exact_size(vec2(ui.available_width(), 8.0), Sense::hover());
            ui.painter()
                .rect_filled(rect, CornerRadius::same(4), p.track);
            let color = match task.state.as_str() {
                "completed" => p.success,
                "error" => p.danger,
                "paused" => p.warning,
                _ => p.accent,
            };
            if fraction > 0.0 {
                let fill = Rect::from_min_size(
                    rect.min,
                    vec2((rect.width() * fraction).max(8.0), rect.height()),
                );
                ui.painter().rect_filled(fill, CornerRadius::same(4), color);
            }
        });
}

/// 指标卡：三列网格。数字用等宽体，右对齐的观感比逐个对齐文字更整齐。
fn stats(ui: &mut Ui, task: &TaskView, p: &theme::Palette) {
    let items: [(&str, String); 6] = [
        ("大小", format::bytes(task.total)),
        ("已下载", format::bytes(task.downloaded)),
        ("速度", format::speed(task.speed)),
        (
            "剩余时间",
            format::eta(task.downloaded, task.total, task.speed),
        ),
        ("连接数", task.peers.to_string()),
        (
            "分类",
            format::category_label(crate::model::category_of(task)).to_string(),
        ),
    ];
    egui::Grid::new("detail-stats")
        .num_columns(3)
        .spacing([8.0, 8.0])
        .show(ui, |ui| {
            for (index, (label, value)) in items.iter().enumerate() {
                stat_card(ui, label, value, p);
                if index % 3 == 2 {
                    ui.end_row();
                }
            }
        });
}

fn stat_card(ui: &mut Ui, label: &str, value: &str, p: &theme::Palette) {
    egui::Frame::new()
        .fill(p.panel)
        .stroke(Stroke::new(1.0, p.border))
        .corner_radius(CornerRadius::same(theme::RADIUS_SM))
        .inner_margin(Margin::symmetric(10, 7))
        .show(ui, |ui| {
            ui.set_min_width(120.0);
            ui.label(RichText::new(label).font(theme::small()).color(p.faint));
            ui.label(RichText::new(value).font(theme::number()).color(p.text));
        });
}

/// 落点与链接：路径可打开，链接可复制。
fn locations(ui: &mut Ui, task: &TaskView, p: &theme::Palette, out: &mut Outcome) {
    let path = task
        .destination
        .clone()
        .unwrap_or_else(|| "（尚未确定落点）".to_string());
    egui::Frame::new()
        .fill(p.panel)
        .stroke(Stroke::new(1.0, p.border))
        .corner_radius(CornerRadius::same(theme::RADIUS_SM))
        .inner_margin(Margin::symmetric(12, 8))
        .show(ui, |ui| {
            ui.horizontal(|ui| {
                let (rect, _) = ui.allocate_exact_size(vec2(14.0, 14.0), Sense::hover());
                Icon::Folder.paint(ui.painter(), rect, p.muted);
                ui.label(
                    RichText::new("保存位置")
                        .font(theme::small())
                        .color(p.faint),
                );
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    if icons::ghost(ui, Icon::Folder, "打开", task.destination.is_some()).clicked()
                    {
                        out.actions.push(Action::OpenFolder);
                    }
                });
            });
            // 路径用等宽小字并允许换行：截断后用户没法判断文件到底存哪儿。
            ui.label(RichText::new(&path).font(theme::small()).color(p.muted));
            ui.add_space(4.0);
            ui.label(
                RichText::new(format!("队列 {}", task.queue))
                    .font(theme::small())
                    .color(p.faint),
            );
            ui.add_space(6.0);
            ui.horizontal(|ui| {
                let (rect, _) = ui.allocate_exact_size(vec2(14.0, 14.0), Sense::hover());
                Icon::Copy.paint(ui.painter(), rect, p.muted);
                ui.label(RichText::new("链接").font(theme::small()).color(p.faint));
                if icons::ghost(ui, Icon::Copy, "复制", true).clicked() {
                    out.actions.push(Action::CopyLink);
                }
            });
            ui.label(RichText::new(&task.url).font(theme::small()).color(p.muted));
        });
}

/// BT 区：种子统计 + 文件勾选 + 重校验。
fn torrent_section(
    ui: &mut Ui,
    state: &mut UiState,
    torrent: &TorrentDetail,
    p: &theme::Palette,
    out: &mut Outcome,
) {
    ui.separator();
    ui.horizontal(|ui| {
        ui.label(RichText::new("种子").font(theme::strong()).color(p.text));
        if icons::ghost(ui, Icon::Refresh, "重校验", torrent.live).clicked() {
            out.torrent_recheck = Some(torrent.id.clone());
        }
    });
    if !torrent.live {
        ui.add_space(4.0);
        ui.label(
            RichText::new("BT 会话已重启：文件列表与 peer 数不可用（任务本身仍在）")
                .font(theme::small())
                .color(p.warning),
        );
    }
    ui.add_space(6.0);
    egui::Grid::new("torrent-stats")
        .num_columns(4)
        .spacing([16.0, 6.0])
        .show(ui, |ui| {
            bitrate(ui, "下载", format::speed(torrent.download_speed), p);
            bitrate(ui, "上传", format::speed(torrent.upload_speed), p);
            bitrate(ui, "已上传", format::bytes(torrent.uploaded), p);
            bitrate(ui, "分享率", format!("{:.2}", torrent.share_ratio), p);
            ui.end_row();
            bitrate(ui, "做种", torrent.seeders.to_string(), p);
            bitrate(ui, "下载者", torrent.leechers.to_string(), p);
            bitrate(
                ui,
                "顺序下载",
                if torrent.is_sequential { "是" } else { "否" }.to_string(),
                p,
            );
            bitrate(ui, "总大小", format::bytes(torrent.total_size), p);
            ui.end_row();
        });

    if torrent.files.is_empty() {
        return;
    }
    ui.add_space(8.0);
    ui.label(
        RichText::new(format!(
            "文件（{} 项，点击切换是否下载）",
            torrent.files.len()
        ))
        .font(theme::small())
        .color(p.faint),
    );
    let mut toggled: Option<Vec<usize>> = None;
    egui::ScrollArea::vertical()
        .max_height(190.0)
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
                    toggled = Some(indexes);
                }
            }
        });
    match toggled {
        Some(indexes) if indexes.is_empty() => {
            // 一个都不选等于「不下载」，后端会拒绝；在界面层直接说明原因。
            state.notice = "至少要保留一个文件".to_string();
        }
        Some(indexes) => out.torrent_select = Some(indexes),
        None => {}
    }

    ui.add_space(6.0);
    ui.label(
        RichText::new(format!("Info Hash {}", torrent.info_hash))
            .font(theme::small())
            .color(p.faint),
    );
}

fn bitrate(ui: &mut Ui, label: &str, value: String, p: &theme::Palette) {
    ui.vertical(|ui| {
        ui.label(RichText::new(label).font(theme::small()).color(p.faint));
        ui.label(RichText::new(value).font(theme::number()).color(p.text));
    });
}

fn short_name(name: &str) -> &str {
    const MAX: usize = 24;
    if name.chars().count() <= MAX {
        return name;
    }
    let end = name
        .char_indices()
        .nth(MAX)
        .map(|(i, _)| i)
        .unwrap_or(name.len());
    &name[..end]
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn short_name_keeps_utf8_boundaries() {
        assert_eq!(short_name("short.txt"), "short.txt");
        let long = "这是一个非常非常长的中文文件名用于测试截断边界.zip";
        let clipped = short_name(long);
        assert!(clipped.chars().count() <= 24);
        assert!(long.starts_with(clipped));
    }
}
