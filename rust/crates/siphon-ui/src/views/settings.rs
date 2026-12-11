//! 设置窗口：把后端 `/config` 的四项值呈现为可编辑表单，并附「更新」分节。
//!
//! 绘制层只收集编辑与按钮意图，真正的校验在 `model::build_config_patch`、
//! 写入在 `app::save_settings`（调 `ControlBackend::set_config`）。这样「显示
//! 的值」与「后端真值」永远同源，不会出现界面显示已保存但后端没改的幽灵。
//!
//! 更新分节是**即时生效**的：更新源与自动检查不属于后端 config，改了就落盘，
//! 不参与「保存」按钮。界面上明确写出这一点，避免用户以为要再点保存。

use egui::{RichText, Sense, Stroke, Ui, vec2};

use crate::model::UiState;
use crate::theme;

/// 分节标题：标题 + 一条通栏细线。设置窗口的分节此前只靠间距，长表单里
/// 很容易把「常规」的字段和「更新」的开关看成同一组。
fn section(ui: &mut Ui, title: &str, p: &theme::Palette) {
    ui.add_space(12.0);
    ui.label(
        RichText::new(title)
            .font(theme::strong())
            .strong()
            .color(p.text),
    );
    ui.add_space(3.0);
    let (rect, _) = ui.allocate_exact_size(vec2(ui.available_width(), 1.0), Sense::hover());
    ui.painter()
        .hline(rect.x_range(), rect.center().y, Stroke::new(1.0, p.border));
    ui.add_space(8.0);
}

/// 字段标题：比正文小一号的次要色，避免和输入内容抢注意力。
fn field_label(ui: &mut Ui, text: &str, p: &theme::Palette) {
    ui.label(RichText::new(text).font(theme::small()).color(p.muted));
}

/// 本帧用户点了什么。除 `Reload`/`Save` 外都由 app 层翻译成更新动作。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SettingsAction {
    Reload,
    Save,
    CheckUpdate,
    ApplyUpdateSource,
    SetAutoCheck(bool),
    /// 展开安装确认（不是直接开始下载）。
    ConfirmInstall,
    InstallUpdate,
    CancelInstall,
}

/// 返回本帧的动作；窗口未打开或没有按钮被点时为 `None`。
pub fn show(ui: &mut Ui, state: &mut UiState) -> Option<SettingsAction> {
    if !state.settings.open {
        return None;
    }
    let mut action = None;
    let mut close_clicked = false;
    let settings = &mut state.settings;
    let update = &mut state.update;
    let mut window_open = settings.open;
    let response = egui::Window::new("设置")
        .open(&mut window_open)
        .collapsible(false)
        .resizable(false)
        .default_width(460.0)
        .anchor(egui::Align2::CENTER_CENTER, [0.0, 0.0])
        .show(ui.ctx(), |ui| {
            ui.set_width(430.0);
            let p = theme::pal(ui);
            section(ui, "常规", &p);

            field_label(ui, "下载目录", &p);
            ui.add(
                egui::TextEdit::singleline(&mut settings.download_directory)
                    .desired_width(f32::INFINITY),
            );

            ui.add_space(8.0);
            field_label(ui, "全局并发（留空表示不修改）", &p);
            ui.add(
                egui::TextEdit::singleline(&mut settings.global_concurrent)
                    .hint_text("例如 4")
                    .desired_width(f32::INFINITY),
            );

            ui.add_space(8.0);
            field_label(ui, "全局限速（字节/秒，留空为不限速）", &p);
            ui.add(
                egui::TextEdit::singleline(&mut settings.speed_limit)
                    .hint_text("留空 = 不限速")
                    .desired_width(f32::INFINITY),
            );

            ui.add_space(8.0);
            ui.horizontal(|ui| {
                field_label(ui, "文件名冲突", &p);
                ui.label(
                    RichText::new(&settings.conflict_policy)
                        .font(theme::small())
                        .color(p.muted),
                )
                .on_hover_text("Rust 版固定为自动重命名，不能改成跳过或覆盖");
            });

            if !settings.error.is_empty() {
                ui.add_space(6.0);
                ui.colored_label(egui::Color32::from_rgb(200, 60, 60), &settings.error);
            }
            for note in &settings.notes {
                ui.colored_label(egui::Color32::from_rgb(200, 140, 40), note);
            }

            ui.add_space(14.0);
            ui.horizontal(|ui| {
                let save = ui.add(
                    egui::Button::new(
                        RichText::new("保存")
                            .font(theme::strong())
                            .color(p.on_accent),
                    )
                    .fill(p.accent)
                    .min_size(vec2(84.0, 28.0)),
                );
                if save.clicked() {
                    action = Some(SettingsAction::Save);
                }
                if ui.button("重新读取").clicked() {
                    action = Some(SettingsAction::Reload);
                }
                if ui.button("关闭").clicked() {
                    close_clicked = true;
                }
            });

            update_section(ui, update, &mut action, &p);
        });
    let _ = response;
    if close_clicked || !window_open {
        settings.open = false;
        // 关窗口即放弃未确认的安装，避免下次打开时突然出现一个待确认弹层。
        if update.confirm {
            update.confirm = false;
        }
    }
    action
}

fn update_section(
    ui: &mut Ui,
    update: &mut crate::model::UpdateUi,
    action: &mut Option<SettingsAction>,
    p: &theme::Palette,
) {
    section(ui, "更新", p);
    ui.horizontal(|ui| {
        field_label(ui, "当前版本", p);
        ui.label(
            RichText::new(&update.current_version)
                .font(theme::number())
                .color(p.muted),
        );
    });
    ui.label(
        RichText::new("更新设置即时生效，不需要点上面的「保存」。")
            .font(theme::small())
            .color(p.faint),
    )
    .on_hover_text("更新源与自动检查存在数据目录的 update-preferences.json，CLI 与无界面宿主共用");

    ui.add_space(4.0);
    ui.horizontal(|ui| {
        field_label(ui, "更新源", p);
        egui::ComboBox::from_id_salt("siphon-update-source")
            .selected_text(update.source.label())
            .width(200.0)
            .show_ui(ui, |ui| {
                for choice in [
                    siphon_update::SourceChoice::Github,
                    siphon_update::SourceChoice::Feed,
                    siphon_update::SourceChoice::Disabled,
                ] {
                    if ui
                        .selectable_label(update.source == choice, choice.label())
                        .clicked()
                        && update.source != choice
                    {
                        update.source = choice;
                        *action = Some(SettingsAction::ApplyUpdateSource);
                    }
                }
            });
    });

    match update.source {
        siphon_update::SourceChoice::Github => {
            ui.horizontal(|ui| {
                field_label(ui, "仓库", p);
                ui.add(
                    egui::TextEdit::singleline(&mut update.repo)
                        .hint_text("owner/repo")
                        .desired_width(260.0),
                );
                if ui.button("应用").clicked() {
                    *action = Some(SettingsAction::ApplyUpdateSource);
                }
            });
            ui.label("公开仓库的 Releases 不消耗 API 配额读取（Atom 优先）。")
                .on_hover_text("限制：API 匿名配额 60 次/小时/IP；Atom 与资产页无配额");
        }
        siphon_update::SourceChoice::Feed => {
            ui.horizontal(|ui| {
                ui.label("地址");
                ui.add(
                    egui::TextEdit::singleline(&mut update.feed_url)
                        .hint_text("https://…/latest.json")
                        .desired_width(260.0),
                );
                if ui.button("应用").clicked() {
                    *action = Some(SettingsAction::ApplyUpdateSource);
                }
            });
            ui.label("必须是 HTTPS；包需要 SHA-256 与发布签名，否则拒绝安装。");
        }
        siphon_update::SourceChoice::Disabled => {
            ui.label("已关闭更新检查（手动检查也不会访问网络）。");
        }
    }

    if ui
        .checkbox(&mut update.auto_check, "启动时检查更新")
        .changed()
    {
        *action = Some(SettingsAction::SetAutoCheck(update.auto_check));
    }

    ui.add_space(4.0);
    ui.horizontal(|ui| {
        if ui
            .add_enabled(
                !update.checking && !update.installing,
                egui::Button::new(if update.checking {
                    "检查中…"
                } else {
                    "检查更新"
                }),
            )
            .clicked()
        {
            *action = Some(SettingsAction::CheckUpdate);
        }
        if update.can_install()
            && ui
                .add_enabled(!update.installing, egui::Button::new("安装并重启"))
                .clicked()
        {
            *action = Some(SettingsAction::ConfirmInstall);
        }
        if let Some(page) = update.release_page()
            && ui.button("打开发布页").clicked()
        {
            ui.ctx().open_url(egui::OpenUrl::new_tab(page.to_string()));
        }
    });

    if !update.status.is_empty() {
        ui.add_space(2.0);
        ui.label(&update.status);
    }
    if let Some(progress) = update.progress {
        ui.add_space(2.0);
        match update.percent() {
            Some(percent) => {
                ui.add(egui::ProgressBar::new(percent / 100.0).text(format!(
                    "{} {:.0}%",
                    progress.stage.label(),
                    percent
                )));
            }
            None => {
                ui.horizontal(|ui| {
                    ui.spinner();
                    ui.label(progress.stage.label());
                });
            }
        }
    }
    if !update.error.is_empty() {
        ui.colored_label(egui::Color32::from_rgb(200, 60, 60), &update.error);
    }
    if let Some(log) = &update.install_log {
        ui.label(format!("安装日志：{log}"));
    }

    // 确认区：把「从哪来、装什么、凭什么信」摆出来，再让用户按下去。
    if update.confirm && update.available.is_some() {
        ui.add_space(6.0);
        egui::Frame::group(ui.style()).show(ui, |ui| {
            ui.label("安装并重启 Siphon？");
            if let Some(summary) = update.confirm_summary() {
                ui.label(summary);
            }
            ui.label("替换当前应用后会自动重启；失败会回滚到当前版本。");
            if let Some(notes) = update
                .available
                .as_ref()
                .and_then(|info| info.notes.clone())
            {
                let brief: String = notes.chars().take(400).collect();
                ui.add_space(2.0);
                ui.collapsing("更新说明", |ui| {
                    ui.label(brief);
                });
            }
            ui.horizontal(|ui| {
                if ui
                    .add_enabled(!update.installing, egui::Button::new("安装并重启"))
                    .clicked()
                {
                    *action = Some(SettingsAction::InstallUpdate);
                }
                if ui.button("取消").clicked() {
                    *action = Some(SettingsAction::CancelInstall);
                }
            });
        });
    }
}
