//! 弹窗：添加任务、批量添加、查找、快捷键表、列显隐、最近下载、移除确认、关于。
//! 所有输入写入对应的 `UiState` 子结构，提交由 app 层执行 —— 绘制层不碰后端。

use egui::{CornerRadius, Layout, Margin, RichText, Ui, vec2};

use crate::model::UiState;
use crate::theme;

/// 查找对话框一帧的产出：`next` 表示要选中下一个匹配行，`closed` 表示刚关闭。
#[derive(Debug, Default)]
pub struct FindOutcome {
    pub next: bool,
    pub closed: bool,
}

/// 内置分类：顺序与侧栏一致，值是后端认的 key。
const CATEGORIES: [(&str, &str); 7] = [
    ("general", "通用"),
    ("video", "视频"),
    ("music", "音乐"),
    ("documents", "文档"),
    ("compressed", "压缩包"),
    ("programs", "程序"),
    ("torrents", "种子"),
];

/// 返回 `Some(())` 表示用户点了「添加」（内容已在 state.add 里）。
pub fn show_add(ui: &mut Ui, state: &mut UiState) -> Option<()> {
    if !state.add.open {
        return None;
    }
    let mut submitted = false;
    let mut cancelled = false;
    // 队列名先取出来：下面要把 `state.add` 借成可变，不能同时读 `state.queues`。
    let queues: Vec<String> = state
        .queues
        .iter()
        .map(|queue| queue.name.clone())
        .collect();
    // 落点由全局设置决定，这里只读展示：任务级落点不在 `/add` 的契约里。
    let download_directory = state.settings.download_directory.clone();
    let p = theme::pal(ui);
    let dialog = &mut state.add;
    let response = egui::Window::new("添加任务")
        .open(&mut dialog.open)
        .resizable(false)
        .collapsible(false)
        .default_width(500.0)
        .anchor(egui::Align2::CENTER_CENTER, [0.0, 0.0])
        .show(ui.ctx(), |ui| {
            ui.set_width(462.0);

            field(ui, "链接", &p);
            let link = ui.add(
                egui::TextEdit::singleline(&mut dialog.url)
                    .hint_text("https://…  ·  magnet:?xt=…  ·  ftp://…")
                    .desired_width(f32::INFINITY),
            );
            // 焦点请求只需一帧，消费标记避免后续每帧都抢焦点（会打断用户输入）。
            if dialog.focus_url {
                link.request_focus();
                dialog.focus_url = false;
            }
            // 回车即提交：这个对话框 90% 的用法就是粘贴链接后回车。
            if link.lost_focus() && ui.input(|input| input.key_pressed(egui::Key::Enter)) {
                submitted = true;
            }
            ui.label(
                RichText::new("支持 http / https / ftp / magnet，也可填本地路径")
                    .font(theme::small())
                    .color(p.faint),
            );
            ui.add_space(10.0);

            field(ui, "文件名", &p);
            ui.add(
                egui::TextEdit::singleline(&mut dialog.name)
                    .hint_text("留空则从链接推断")
                    .desired_width(f32::INFINITY),
            );
            ui.add_space(10.0);

            ui.horizontal(|ui| {
                field(ui, "分类", &p);
                egui::ComboBox::from_id_salt("add-category")
                    .selected_text(
                        CATEGORIES
                            .iter()
                            .find(|(key, _)| *key == dialog.category)
                            .map(|(_, label)| *label)
                            .unwrap_or("自动识别"),
                    )
                    .width(132.0)
                    .show_ui(ui, |ui| {
                        ui.selectable_value(&mut dialog.category, String::new(), "自动识别");
                        for (key, label) in CATEGORIES {
                            ui.selectable_value(&mut dialog.category, key.to_string(), label);
                        }
                    });
                ui.add_space(20.0);
                field(ui, "队列", &p);
                if queues.is_empty() {
                    ui.add(
                        egui::TextEdit::singleline(&mut dialog.queue)
                            .hint_text("main")
                            .desired_width(110.0),
                    );
                } else {
                    egui::ComboBox::from_id_salt("add-queue")
                        .selected_text(if dialog.queue.is_empty() {
                            "默认"
                        } else {
                            dialog.queue.as_str()
                        })
                        .width(110.0)
                        .show_ui(ui, |ui| {
                            for queue in &queues {
                                ui.selectable_value(&mut dialog.queue, queue.clone(), queue);
                            }
                        });
                }
            });
            ui.add_space(12.0);

            ui.checkbox(&mut dialog.start_paused, "添加后保持暂停（稍后手动开始）");
            if !download_directory.is_empty() {
                ui.add_space(2.0);
                ui.label(
                    RichText::new(format!("保存到 {download_directory}"))
                        .font(theme::small())
                        .color(p.faint),
                );
            }
            if !dialog.error.is_empty() {
                ui.add_space(8.0);
                egui::Frame::new()
                    .fill(theme::tint(p.danger, 22))
                    .corner_radius(egui::CornerRadius::same(theme::RADIUS_SM))
                    .inner_margin(egui::Margin::symmetric(10, 7))
                    .show(ui, |ui| {
                        ui.label(
                            RichText::new(&dialog.error)
                                .font(theme::small())
                                .color(p.danger),
                        );
                    });
            }

            ui.add_space(14.0);
            ui.horizontal(|ui| {
                let add = ui.add(
                    egui::Button::new(
                        RichText::new("添加")
                            .font(theme::strong())
                            .color(p.on_accent),
                    )
                    .fill(p.accent)
                    .min_size(egui::vec2(92.0, 30.0)),
                );
                if add.clicked() {
                    submitted = true;
                }
                if ui
                    .add(
                        egui::Button::new(RichText::new("取消").font(theme::body()))
                            .frame(false)
                            .min_size(egui::vec2(64.0, 30.0)),
                    )
                    .clicked()
                {
                    cancelled = true;
                }
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    ui.label(
                        RichText::new("回车提交")
                            .font(theme::small())
                            .color(p.faint),
                    );
                });
            });
        });
    let _ = response;
    if cancelled {
        dialog.open = false;
        dialog.error.clear();
    }
    submitted.then_some(())
}

/// 字段小标题：比正文小一号、次要色，避免和输入内容抢注意力。
fn field(ui: &mut Ui, label: &str, p: &theme::Palette) {
    ui.label(RichText::new(label).font(theme::small()).color(p.muted));
}

/// 返回 `true` 表示确认删除，`false` 表示取消；`None` 表示弹窗未开。
pub fn confirm_remove(ui: &mut Ui, state: &mut UiState) -> Option<bool> {
    if !state.confirm_remove {
        return None;
    }
    let mut answer = None;
    egui::Window::new("移除任务")
        .collapsible(false)
        .resizable(false)
        .anchor(egui::Align2::CENTER_CENTER, [0.0, 0.0])
        .show(ui.ctx(), |ui| {
            ui.label(format!(
                "确定移除选中的 {} 项任务？下载中的文件会保留。",
                state.selected.len()
            ));
            ui.horizontal(|ui| {
                if ui.button("确认移除").clicked() {
                    answer = Some(true);
                }
                if ui.button("取消").clicked() {
                    answer = Some(false);
                }
            });
        });
    if answer.is_some() {
        state.confirm_remove = false;
    }
    answer
}

/// 「关于」窗口：版本号与两条对用户真正有用的链接。
///
/// 不放更新日志摘要 —— 那是发布页的事；这里只回答「我在用什么版本、去哪看
/// 文档、去哪报问题」。
pub fn about(ui: &mut Ui, state: &mut UiState) {
    if !state.about_open {
        return;
    }
    let p = theme::pal(ui);
    let mut open = true;
    egui::Window::new("关于 Siphon")
        .open(&mut open)
        .collapsible(false)
        .resizable(false)
        .default_width(360.0)
        .anchor(egui::Align2::CENTER_CENTER, [0.0, 0.0])
        .show(ui.ctx(), |ui| {
            ui.label(
                RichText::new("Siphon")
                    .font(egui::FontId::proportional(20.0))
                    .strong()
                    .color(p.text),
            );
            ui.label(
                RichText::new(format!("版本 {}", env!("CARGO_PKG_VERSION")))
                    .font(theme::small())
                    .color(p.muted),
            );
            ui.add_space(8.0);
            ui.label(
                RichText::new(
                    "跨平台下载管理器：同一套控制面驱动 GUI、CLI、浏览器扩展与 AI 客户端。",
                )
                .font(theme::small())
                .color(p.muted),
            );
            ui.add_space(10.0);
            ui.horizontal(|ui| {
                if ui.link("项目主页").clicked() {
                    ui.ctx()
                        .open_url(egui::OpenUrl::new_tab("https://github.com/XINKEJU/Siphon"));
                }
                if ui.link("报告问题").clicked() {
                    ui.ctx().open_url(egui::OpenUrl::new_tab(
                        "https://github.com/XINKEJU/Siphon/issues",
                    ));
                }
            });
        });
    if !open {
        state.about_open = false;
    }
}

/// 批量添加对话框。返回本帧解析出的链接（`Some` 表示用户点了添加）。
/// 与单个添加共用「自动识别分类 / 队列 / 保持暂停」语义，逐条交给 app 层提交。
pub fn show_batch(ui: &mut Ui, state: &mut UiState, queue_names: &[String]) -> Option<Vec<String>> {
    if !state.batch.open {
        return None;
    }
    let p = theme::pal(ui);
    let mut submitted = None;
    let mut cancel = false;
    let mut open = state.batch.open;
    egui::Window::new("批量添加任务")
        .open(&mut open)
        .resizable(false)
        .collapsible(false)
        .default_width(520.0)
        .anchor(egui::Align2::CENTER_CENTER, [0.0, 0.0])
        .show(ui.ctx(), |ui| {
            ui.set_width(482.0);
            ui.label(
                RichText::new("每行一个链接，空行与 # 开头的行会被忽略。")
                    .font(theme::small())
                    .color(p.muted),
            );
            ui.add_space(6.0);
            ui.add(
                egui::TextEdit::multiline(&mut state.batch.text)
                    .hint_text("https://example.com/a.zip\nhttps://example.com/b.iso\n# 这是注释")
                    .desired_rows(8)
                    .desired_width(f32::INFINITY),
            );
            ui.add_space(8.0);
            ui.horizontal(|ui| {
                field(ui, "队列", &p);
                if queue_names.is_empty() {
                    ui.add(
                        egui::TextEdit::singleline(&mut state.batch.queue)
                            .hint_text("main")
                            .desired_width(120.0),
                    );
                } else {
                    egui::ComboBox::from_id_salt("batch-queue")
                        .selected_text(if state.batch.queue.is_empty() {
                            "默认".to_string()
                        } else {
                            state.batch.queue.clone()
                        })
                        .width(120.0)
                        .show_ui(ui, |ui| {
                            ui.selectable_value(&mut state.batch.queue, String::new(), "默认");
                            for name in queue_names {
                                ui.selectable_value(&mut state.batch.queue, name.clone(), name);
                            }
                        });
                }
                ui.add_space(16.0);
                ui.checkbox(&mut state.batch.start_paused, "添加后保持暂停");
            });
            let links = state.batch.links();
            ui.add_space(4.0);
            ui.label(
                RichText::new(format!("已识别 {} 个链接", links.len()))
                    .font(theme::small())
                    .color(if links.is_empty() { p.faint } else { p.success }),
            );
            if !state.batch.error.is_empty() {
                ui.add_space(4.0);
                ui.colored_label(p.danger, &state.batch.error);
            }
            ui.add_space(12.0);
            ui.horizontal(|ui| {
                let enabled = !links.is_empty();
                let add = ui.add(
                    egui::Button::new(
                        RichText::new(format!("添加 {} 个任务", links.len()))
                            .font(theme::strong())
                            .color(p.on_accent),
                    )
                    .fill(if enabled { p.accent } else { p.track })
                    .min_size(vec2(132.0, 30.0)),
                );
                if add.clicked() && enabled {
                    submitted = Some(links);
                }
                if ui.button("取消").clicked() {
                    cancel = true;
                }
            });
        });
    if cancel || !open {
        state.batch.open = false;
        state.batch.error.clear();
    }
    if submitted.is_some() {
        state.batch.open = false;
    }
    submitted
}

/// 查找对话框。查询串直接写入 `state.query` 驱动主列表过滤；「下一个」返回
/// 一个游标动作，由 app 层把选中项移到下一个可见任务（绘制层不持有任务表）。
pub fn show_find(ui: &mut Ui, state: &mut UiState) -> FindOutcome {
    if !state.find.open {
        return FindOutcome::default();
    }
    let p = theme::pal(ui);
    let mut outcome = FindOutcome::default();
    let mut open = state.find.open;
    let mut changed = false;
    egui::Window::new("查找任务")
        .open(&mut open)
        .resizable(false)
        .collapsible(false)
        .default_width(420.0)
        .anchor(egui::Align2::CENTER_TOP, [0.0, 90.0])
        .show(ui.ctx(), |ui| {
            ui.set_width(388.0);
            ui.horizontal(|ui| {
                let response = ui.add(
                    egui::TextEdit::singleline(&mut state.find.query)
                        .hint_text("文件名、链接或错误信息")
                        .desired_width(240.0),
                );
                if response.changed() {
                    changed = true;
                    response.request_focus();
                }
                if response.lost_focus() && ui.input(|i| i.key_pressed(egui::Key::Enter)) {
                    outcome.next = true;
                }
                if ui.button("下一个").clicked() {
                    outcome.next = true;
                }
            });
            let count = state
                .tasks
                .iter()
                .filter(|task| crate::model::query_matches(&state.find.query, task))
                .count();
            let text = if state.find.query.trim().is_empty() {
                "输入关键字开始查找".to_string()
            } else if count == 0 {
                "没有匹配的任务".to_string()
            } else {
                format!("找到 {count} 项匹配")
            };
            ui.label(
                RichText::new(text)
                    .font(theme::small())
                    .color(if count > 0 { p.success } else { p.muted }),
            );
            let _ = &changed;
        });
    if !open {
        state.find.open = false;
        // 关闭查找保留过滤结果：用户往往要继续看筛选后的列表，
        // 主工具栏的搜索框也显示同一关键字，再点清空即可恢复。
        state.query = state.find.query.clone();
        outcome.closed = true;
    }
    outcome
}

/// 快捷键表：列出所有已实现的快捷键，避免用户去猜unenforced的菜单提示。
pub fn show_shortcuts(ui: &mut Ui, state: &mut UiState) {
    if !state.shortcuts_open {
        return;
    }
    let p = theme::pal(ui);
    let mut open = state.shortcuts_open;
    const GROUPS: [(&str, &[(&str, &str)]); 2] = [
        (
            "任务",
            &[
                ("新建任务", "⌘N"),
                ("开始所选", "⌘R"),
                ("暂停 / 继续所选", "⌘P / 空格"),
                ("移除所选", "⌫ / Delete"),
                ("查找", "⌘F"),
            ],
        ),
        (
            "窗口",
            &[
                ("打开设置", "⌘,"),
                ("放大 / 缩小", "⌘+ / ⌘-"),
                ("实际大小", "⌘0"),
                ("退出", "⌘Q"),
            ],
        ),
    ];
    egui::Window::new("键盘快捷键")
        .open(&mut open)
        .resizable(false)
        .collapsible(false)
        .default_width(440.0)
        .anchor(egui::Align2::CENTER_CENTER, [0.0, 0.0])
        .show(ui.ctx(), |ui| {
            ui.set_width(404.0);
            for (title, rows) in GROUPS {
                ui.label(RichText::new(title).font(theme::strong()).color(p.text));
                ui.add_space(3.0);
                for (label, key) in rows {
                    ui.horizontal(|ui| {
                        ui.label(RichText::new(*label).font(theme::body()).color(p.text));
                        ui.with_layout(Layout::right_to_left(egui::Align::Center), |ui| {
                            egui::Frame::new()
                                .fill(p.input)
                                .corner_radius(CornerRadius::same(theme::RADIUS_SM))
                                .inner_margin(Margin::symmetric(7, 3))
                                .show(ui, |ui| {
                                    ui.label(
                                        RichText::new(*key).font(theme::number()).color(p.muted),
                                    );
                                });
                        });
                    });
                }
                ui.add_space(8.0);
            }
        });
    if !open {
        state.shortcuts_open = false;
    }
}

/// 「显示的列」窗口：集中开关所有表格列。表头右键也有同一个勾选列表，
/// 这里给不知道右键入口的用户一个显式菜单项（视图 → 显示的列…）。
pub fn show_columns(ui: &mut Ui, state: &mut UiState) {
    if !state.columns_open {
        return;
    }
    let mut open = state.columns_open;
    egui::Window::new("显示的列")
        .open(&mut open)
        .resizable(false)
        .collapsible(false)
        .default_width(260.0)
        .anchor(egui::Align2::CENTER_CENTER, [0.0, 0.0])
        .show(ui.ctx(), |ui| {
            ui.set_width(232.0);
            ui.label(RichText::new("勾选要在任务表中显示的列").small());
            ui.add_space(6.0);
            crate::views::task_table::columns_menu(ui, state);
        });
    state.columns_open = open;
}

/// Unix 毫秒 → `YYYY-MM-DD`（UTC）。只用于「最近下载」的时间列，避免为一个
/// 日期显示引入 chrono。days→Y/M/D 用 Howard Hinnant 的 civil_from_days 算法。
fn format_day(millis: i64) -> String {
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

/// 「最近下载」窗口：读 `/recent` 快照（按完成时间倒序），只读展示。
/// `DownloadInfo` 与 `TaskView` 是两套契约（前者刻意不含本地路径），所以
/// 这里单独绘制，不复用任务表；点行不做动作，避免误导用户以为能操作历史项。
pub fn show_recent(ui: &mut Ui, state: &mut UiState) {
    if !state.recent_open {
        return;
    }
    let p = theme::pal(ui);
    let mut open = state.recent_open;
    egui::Window::new("最近下载")
        .open(&mut open)
        .resizable(true)
        .collapsible(false)
        .default_size([560.0, 380.0])
        .anchor(egui::Align2::CENTER_CENTER, [0.0, 0.0])
        .show(ui.ctx(), |ui| {
            if state.recent.is_empty() {
                ui.vertical_centered(|ui| {
                    ui.add_space(48.0);
                    ui.label(RichText::new("还没有下载记录").color(p.muted));
                    ui.label(
                        RichText::new("完成的任务会出现在这里")
                            .small()
                            .color(p.faint),
                    );
                });
                return;
            }
            egui::ScrollArea::vertical().show(ui, |ui| {
                for info in &state.recent {
                    ui.horizontal(|ui| {
                        ui.set_width(ui.available_width());
                        let name = elide_name(ui, &info.file_name, 300.0);
                        ui.label(RichText::new(name).strong());
                        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                            ui.label(
                                RichText::new(format_day(info.finished.unwrap_or(info.added)))
                                    .small()
                                    .color(p.muted),
                            );
                            ui.label(
                                RichText::new(crate::format::bytes(info.size))
                                    .small()
                                    .color(p.muted),
                            );
                            let state_color = if info.status == "complete" {
                                p.success
                            } else {
                                p.muted
                            };
                            ui.label(
                                RichText::new(crate::format::state_label(&info.status))
                                    .small()
                                    .color(state_color),
                            );
                        });
                    });
                    ui.add_space(2.0);
                }
            });
        });
    state.recent_open = open;
}

fn elide_name(ui: &mut Ui, name: &str, max_width: f32) -> String {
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
