//! 菜单栏与工具栏。
//!
//! 两者都不执行业务动作：只把点击翻译成 [`Action`]，由 `app` 层换成控制面
//! 调用。这样「哪些按钮存在」与「按钮真能干什么」分开可测，也避免绘制层
//! 悄悄持有后端句柄。

use egui::{Align, CornerRadius, Layout, Margin, Rect, Sense, Stroke, Ui, vec2};

use crate::icons::{self, Icon};
use crate::model::{PRIORITY_HIGH, PRIORITY_LOW, PRIORITY_NORMAL, UiState};
use crate::theme;

/// 界面动作。新增动作时**必须**同时在 `app` 层实现，否则点了没反应比没有按钮更糟。
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Action {
    Add,
    /// 添加种子：打开添加对话框并把链接框聚焦，提示粘贴 magnet。
    /// 完整的 .torrent 文件导入需要后端字节路由 + 文件对话框，属契约级欠账。
    AddTorrent,
    Pause,
    Resume,
    Start,
    Remove,
    Detail,
    PauseAll,
    ResumeAll,
    RemoveCompleted,
    SetPriority(i32),
    CopyLink,
    OpenFolder,
    OpenSettings,
    OpenQueues,
    OpenDataDir,
    OpenHomepage,
    About,
    OpenShortcuts,
    OpenFind,
    FindNext,
    OpenBatch,
    OpenColumns,
    OpenRecent,
    CheckUpdate,
    ToggleTheme,
    ZoomIn,
    ZoomOut,
    ZoomReset,
    ToggleQueue {
        name: String,
        start: bool,
    },
    Quit,
}

/// 菜单栏：把能力按「文件 / 任务 / 视图 / 帮助」摊开。
///
/// egui 没有原生菜单栏，这条 30px 的横条是 macOS 菜单的等价物。它同时解决
/// 一个实际问题：工具栏只能放最常用的动作，其余功能（清除已完成、缩放、
/// 关于）此前根本没有入口。
pub fn menu(ui: &mut Ui, state: &UiState, actions: &mut Vec<Action>) {
    let p = theme::pal(ui);
    egui::MenuBar::new().ui(ui, |ui| {
        ui.menu_button("文件", |ui| {
            if item(ui, "添加任务", "⌘N", true) {
                actions.push(Action::Add);
            }
            if item(ui, "添加种子（磁力链接）", "", true) {
                actions.push(Action::AddTorrent);
            }
            if item(ui, "批量添加…", "", true) {
                actions.push(Action::OpenBatch);
            }
            if item(ui, "检查更新", "", true) {
                actions.push(Action::CheckUpdate);
            }
            if item(ui, "打开数据目录", "", true) {
                actions.push(Action::OpenDataDir);
            }
            ui.separator();
            if item(ui, "设置…", "⌘,", true) {
                actions.push(Action::OpenSettings);
            }
            ui.separator();
            if item(ui, "退出 Siphon", "⌘Q", true) {
                actions.push(Action::Quit);
            }
        });

        ui.menu_button("任务", |ui| {
            let has = !state.selected.is_empty();
            let single = state.selected.len() == 1;
            if item(ui, "查找…", "⌘F", true) {
                actions.push(Action::OpenFind);
            }
            ui.separator();
            if item(ui, "开始所选", "", has) {
                actions.push(Action::Start);
            }
            if item(ui, "暂停所选", "", has) {
                actions.push(Action::Pause);
            }
            if item(ui, "全部开始", "", state.counts().paused > 0) {
                actions.push(Action::ResumeAll);
            }
            if item(ui, "全部暂停", "", state.counts().running() > 0) {
                actions.push(Action::PauseAll);
            }
            ui.separator();
            if item(ui, "优先级：高", "", single) {
                actions.push(Action::SetPriority(PRIORITY_HIGH));
            }
            if item(ui, "优先级：普通", "", single) {
                actions.push(Action::SetPriority(PRIORITY_NORMAL));
            }
            if item(ui, "优先级：低", "", single) {
                actions.push(Action::SetPriority(PRIORITY_LOW));
            }
            ui.separator();
            if item(ui, "在访达中显示", "", single) {
                actions.push(Action::OpenFolder);
            }
            if item(ui, "复制链接", "", single) {
                actions.push(Action::CopyLink);
            }
            if item(ui, "移除所选…", "⌫", has) {
                actions.push(Action::Remove);
            }
            if item(ui, "清除已完成", "", state.counts().done > 0) {
                actions.push(Action::RemoveCompleted);
            }
        });

        ui.menu_button("视图", |ui| {
            let theme_label = if state.dark_mode {
                "切换到浅色外观"
            } else {
                "切换到深色外观"
            };
            if item(ui, theme_label, "", true) {
                actions.push(Action::ToggleTheme);
            }
            ui.separator();
            if item(ui, "放大", "⌘+", state.zoom < 2.0) {
                actions.push(Action::ZoomIn);
            }
            if item(ui, "缩小", "⌘-", state.zoom > 0.5) {
                actions.push(Action::ZoomOut);
            }
            if item(ui, "实际大小", "⌘0", (state.zoom - 1.0).abs() > 0.001) {
                actions.push(Action::ZoomReset);
            }
            ui.separator();
            if item(ui, "队列…", "", true) {
                actions.push(Action::OpenQueues);
            }
            if item(ui, "显示的列…", "", true) {
                actions.push(Action::OpenColumns);
            }
            if item(ui, "最近下载…", "", true) {
                actions.push(Action::OpenRecent);
            }
        });

        ui.menu_button("帮助", |ui| {
            if item(ui, "键盘快捷键", "", true) {
                actions.push(Action::OpenShortcuts);
            }
            if item(ui, "关于 Siphon", "", true) {
                actions.push(Action::About);
            }
            if item(ui, "项目主页", "", true) {
                actions.push(Action::OpenHomepage);
            }
        });

        // 右上角常驻的事实：有多少任务在跑。菜单栏不抢工具栏的位置，但可以
        // 承载「一眼可读」的状态。
        ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
            summary(ui, &p, &state.counts());
        });
    });
}

/// 菜单栏右侧的任务摘要：`进行中 2 · 等待 1 · 已完成 12`。
fn summary(ui: &mut Ui, p: &theme::Palette, counts: &crate::model::Counts) {
    let text = if counts.total == 0 {
        "就绪".to_string()
    } else {
        format!(
            "进行中 {} · 等待 {} · 已完成 {}",
            counts.active, counts.waiting, counts.done
        )
    };
    let color = if counts.active > 0 { p.accent } else { p.faint };
    ui.label(egui::RichText::new(text).font(theme::small()).color(color));
}

/// 工具栏一行。左侧新建与分组动作，右侧搜索与全局入口。
///
/// 视觉口径向 macOS 版靠拢：唯一主动作用圆形蓝色「+」，播放/暂停/移除/详情
/// 收进同一条浅灰胶囊（分段控件），而不是一排散开的方形按钮。这样在一眼
/// 扫过时，「能新建」和「对选中项操作」是两组不同的意图。
pub fn show(ui: &mut Ui, state: &mut UiState, actions: &mut Vec<Action>) {
    let p = theme::pal(ui);
    ui.horizontal(|ui| {
        ui.set_height(36.0);
        if icons::round_primary(ui, Icon::Add, "添加链接、磁力或本地路径（⌘N）", true).clicked()
        {
            actions.push(Action::Add);
        }
        if icons::button(ui, Icon::Magnet, "添加种子：粘贴磁力链接（magnet:）", true)
            .on_hover_text("打开添加框并定位到链接栏，粘贴 magnet: 链接")
            .clicked()
        {
            actions.push(Action::AddTorrent);
        }
        ui.add_space(4.0);
        separator(ui, &p);

        let has = !state.selected.is_empty();
        let single = state.selected.len() == 1;
        let controls = icons::segment(
            ui,
            "toolbar-controls",
            &[
                (Icon::Play, "开始所选（⌘R）", has),
                (Icon::Pause, "暂停所选（⌘P）", has),
                (Icon::Trash, "移除所选（⌫）", has),
                (Icon::Info, "任务详情（双击行）", single),
            ],
        );
        if controls[0].clicked() {
            actions.push(Action::Start);
        }
        if controls[1].clicked() {
            actions.push(Action::Pause);
        }
        if controls[2].clicked() {
            state.confirm_remove = true;
        }
        if controls[3].clicked() {
            actions.push(Action::Detail);
        }
        ui.add_space(4.0);
        separator(ui, &p);

        // 批量动作直达：与「更多」菜单同源，但无需展开菜单。启用态由全局
        // 计数决定（与菜单项一致），空列表时不给可点的按钮。
        //
        // 图标**必须**与上面那组单任务动作区分开：早先这里用 `Pause` + `Trash`，
        // 与「暂停所选 / 移除所选」逐个重名，工具栏上并排出现两枚一模一样的
        // 图标，没人看得出哪个作用在所选、哪个作用在全部。
        let counts = state.counts();
        let batch = icons::segment(
            ui,
            "toolbar-batch",
            &[
                (
                    Icon::Stop,
                    "停止全部进行中任务",
                    counts.active > 0 || counts.waiting > 0,
                ),
                (Icon::Sweep, "清除已完成任务", counts.done > 0),
            ],
        );
        if batch[0].clicked() {
            actions.push(Action::PauseAll);
        }
        if batch[1].clicked() {
            actions.push(Action::RemoveCompleted);
        }
        ui.add_space(4.0);
        separator(ui, &p);
        if icons::button(ui, Icon::List, "队列…", true)
            .on_hover_text("查看队列并发与启停")
            .clicked()
        {
            actions.push(Action::OpenQueues);
        }

        ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
            // 这里只留「设置」一个全局入口。外观切换挪到状态栏：它和设置是
            // 两件不同的事（一个改外观、一个改行为），并排放会让用户以为
            // 齿轮里也能改主题，或以为半圆图标是设置的子项。
            if icons::button(ui, Icon::Gear, "设置（⌘,）", true).clicked() {
                actions.push(Action::OpenSettings);
            }
            ui.add_space(2.0);
            search(ui, state);
        });
    });
}

/// 搜索框：图标 + 无边框输入 + 清空按钮，整体像一个输入框。
///
/// 布局**必须显式写死从左到右**：调用方在 `Layout::right_to_left` 里，
/// 而 egui 的 `Ui::horizontal` 会继承父级的方向 —— 继承下来放大镜就跑到
/// 右边去了，和 macOS 搜索框「图标在左」的惯例相反。
fn search(ui: &mut Ui, state: &mut UiState) {
    let p = theme::pal(ui);
    egui::Frame::new()
        .fill(p.input)
        .corner_radius(CornerRadius::same(theme::RADIUS_SM))
        .inner_margin(Margin::symmetric(8, 0))
        .show(ui, |ui| {
            // 固定行高 + 垂直居中：输入框自身高度随字号变，不钉住的话
            // 提示文字会贴着框顶，看起来像没对齐。
            const ROW_H: f32 = 28.0;
            ui.allocate_ui_with_layout(
                vec2(190.0, ROW_H),
                Layout::left_to_right(Align::Center),
                |ui| {
                    let (rect, _) = ui.allocate_exact_size(vec2(14.0, ROW_H), Sense::hover());
                    Icon::Search.paint(
                        ui.painter(),
                        Rect::from_center_size(rect.center(), vec2(13.0, 13.0)),
                        p.faint,
                    );
                    let response = ui.add(
                        egui::TextEdit::singleline(&mut state.query)
                            .hint_text("搜索文件名或链接")
                            .frame(egui::Frame::NONE)
                            .desired_width(150.0)
                            .align(egui::Align2::LEFT_CENTER)
                            .text_color(p.text),
                    );
                    if !state.query.is_empty()
                        && icons::button(ui, Icon::Close, "清空搜索", true).clicked()
                    {
                        state.query.clear();
                        response.request_focus();
                    }
                },
            );
        });
}

/// 竖分隔线：不占满整行，留出上下呼吸空间。
fn separator(ui: &mut Ui, p: &theme::Palette) {
    ui.add_space(3.0);
    let (rect, _) = ui.allocate_exact_size(vec2(1.0, 18.0), Sense::hover());
    ui.painter()
        .vline(rect.center().x, rect.y_range(), Stroke::new(1.0, p.border));
    ui.add_space(3.0);
}

/// 菜单项。返回 `true` 表示被点击，并顺手关掉菜单。
fn item(ui: &mut Ui, label: &str, shortcut: &str, enabled: bool) -> bool {
    let text = if shortcut.is_empty() {
        label.to_string()
    } else {
        format!("{label}    {shortcut}")
    };
    let clicked = ui
        .add_enabled(
            enabled,
            egui::Button::new(text)
                .frame(false)
                .min_size(vec2(168.0, 24.0)),
        )
        .clicked();
    if clicked {
        ui.close();
    }
    clicked
}
