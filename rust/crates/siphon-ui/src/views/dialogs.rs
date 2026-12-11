//! 弹窗：添加任务、移除确认。所有输入直接写入 `UiState::add`，提交由 app 层执行。

use egui::{RichText, Ui};

use crate::model::UiState;
use crate::theme;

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
