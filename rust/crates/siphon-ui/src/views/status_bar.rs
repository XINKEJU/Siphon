//! 底部状态栏：任务计数、吞吐、回环地址与更新徽标。
//!
//! 发现新版本时不打断操作：只在右下角放一个可点的徽标，点开设置里的「更新」
//! 分节看详情。更新检查失败**不在这里提示** —— 启动检查是静默的，把断网
//! 变成状态栏上的红字只会制造噪音。

use egui::{Align, Layout, RichText, Sense, Stroke, Ui, vec2};

use crate::icons::{self, Icon};
use crate::model::UiState;
use crate::theme;

/// 状态栏里可点的东西。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum StatusAction {
    OpenSettings,
    OpenQueues,
    ToggleTheme,
}

pub fn show(ui: &mut Ui, state: &UiState, rest: &str, mcp: Option<&str>) -> Option<StatusAction> {
    let p = theme::pal(ui);
    let mut action = None;
    let counts = state.counts();
    ui.horizontal(|ui| {
        // 面板高 32、上下内边距各 4，剩 24 可用。原先写死 20 会让文字贴顶，
        // 而行高本身约 22 —— 小于行高正是被裁掉下半截的原因。
        ui.set_height(24.0);
        // 左：三类计数。颜色只在非零时着色 —— 一整排彩色数字会互相抢注意力。
        count(
            ui,
            "下载中",
            counts.active,
            if counts.active > 0 {
                Some(p.accent)
            } else {
                None
            },
            &p,
        );
        count(ui, "等待", counts.waiting, None, &p);
        // 暂停是用户显式动作的结果，不显示会让人以为「任务消失了」。
        if counts.paused > 0 {
            count(ui, "暂停", counts.paused, Some(p.warning), &p);
        }
        count(
            ui,
            crate::i18n::ts("完成"),
            counts.done,
            if counts.done > 0 {
                Some(p.success)
            } else {
                None
            },
            &p,
        );
        if counts.failed > 0 {
            count(ui, "出错", counts.failed, Some(p.danger), &p);
        }

        if !state.notice.is_empty() {
            separator(ui, &p);
            let text = RichText::new(&state.notice)
                .font(theme::small())
                .color(p.muted);
            ui.label(text);
        }

        ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
            // 外观切换放在状态栏而不是工具栏：它和「设置」是两件事（一个改
            // 外观、一个改行为），并排放在齿轮旁边会让人以为半圆图标是设置
            // 的子项。视图菜单里仍有一份文字入口。
            let theme_tip = if state.dark_mode {
                "切换到浅色外观"
            } else {
                "切换到深色外观"
            };
            if icons::button_sized(ui, Icon::Contrast, theme_tip, true, 20.0).clicked() {
                action = Some(StatusAction::ToggleTheme);
            }
            separator(ui, &p);

            if let Some(info) = &state.update.available {
                let label = RichText::new(format!("可更新到 {}", info.version))
                    .font(theme::small())
                    .color(p.accent);
                if ui
                    .add(egui::Button::new(label).frame(false))
                    .on_hover_text("打开设置的更新分节")
                    .clicked()
                {
                    action = Some(StatusAction::OpenSettings);
                }
            }
            // 两个回环地址直接铺在状态栏会把右端挤满，且用户平时并不需要看到
            // 端口号。收进一个弹层：需要时复制，不需要时不占地方。
            let port = rest.rsplit(':').next().unwrap_or(rest);
            let trigger = ui.menu_button(
                RichText::new(format!("控制面 {port}"))
                    .font(theme::small())
                    .color(p.faint),
                |ui| {
                    service_menu(ui, rest, mcp);
                },
            );
            trigger
                .response
                .on_hover_text("CLI / 浏览器扩展 / AI 客户端的连接地址");
            separator(ui, &p);

            // 吞吐：只有真在下载时才用强调色，空闲时保持中性。
            let speed = state.total_speed();
            let (rect, response) = ui.allocate_exact_size(vec2(96.0, 18.0), Sense::click());
            let color = if speed > 0 { p.accent } else { p.faint };
            Icon::Download.paint(
                ui.painter(),
                egui::Rect::from_center_size(
                    egui::pos2(rect.left() + 6.0, rect.center().y),
                    vec2(12.0, 12.0),
                ),
                color,
            );
            let text =
                ui.painter()
                    .layout_no_wrap(crate::format::speed(speed), theme::number(), color);
            ui.painter().galley(
                egui::pos2(rect.left() + 20.0, rect.center().y - text.size().y * 0.5),
                text,
                color,
            );
            if response.clicked() {
                action = Some(StatusAction::OpenQueues);
            }
            if response.hovered() {
                response.on_hover_text("点击查看队列与并发");
            }
        });
    });
    action
}

/// 回环服务弹层：列出地址并允许一键复制。
///
/// 只读展示，不做开关 —— 端口在启动参数里决定，运行中改端口会让已连上的
/// 客户端全部掉线，那不是状态栏该干的事。
fn service_menu(ui: &mut Ui, rest: &str, mcp: Option<&str>) {
    let p = theme::pal(ui);
    ui.label(
        RichText::new("只监听本机回环地址")
            .font(theme::small())
            .color(p.muted),
    );
    ui.separator();
    ui.label(RichText::new(format!("REST  {rest}")).font(theme::number()));
    if ui.button("复制 REST 地址").clicked() {
        ui.ctx().copy_text(rest.to_string());
        ui.close();
    }
    if let Some(addr) = mcp {
        ui.separator();
        ui.label(RichText::new(format!("MCP  {addr}")).font(theme::number()));
        if ui.button("复制 MCP 地址").clicked() {
            ui.ctx().copy_text(addr.to_string());
            ui.close();
        }
    }
}

fn count(ui: &mut Ui, label: &str, value: usize, color: Option<egui::Color32>, p: &theme::Palette) {
    let text = RichText::new(format!("{label} {value}"))
        .font(theme::small())
        .color(color.unwrap_or(p.muted));
    ui.label(text);
    ui.add_space(2.0);
}

fn separator(ui: &mut Ui, p: &theme::Palette) {
    ui.add_space(4.0);
    let (rect, _) = ui.allocate_exact_size(vec2(1.0, 12.0), Sense::hover());
    ui.painter()
        .vline(rect.center().x, rect.y_range(), Stroke::new(1.0, p.border));
    ui.add_space(4.0);
}
