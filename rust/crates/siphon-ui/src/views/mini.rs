//! 下载小窗（对齐 macOS `DownloadPopupView` 与 Windows `MiniWindow`）。
//!
//! 一个独立的常驻小视口：实时速度、总进度、焦点任务与最近任务，底部给
//! 全部暂停/继续、在访达中显示与复制链接。
//!
//! # 线程与数据
//!
//! egui 的延迟视口回调要求 `Fn + Send + Sync + 'static`，**不能借用 app 的
//! 状态**。所以这里用两样东西解耦：
//! - 小窗自己按需向后端要一份快照（500 ms 节流），不依赖主循环推送；
//! - 小窗把用户意图经 `mpsc::Sender<MiniCommand>` 发回主循环，由主循环调后端。
//!
//! **为什么不让主循环推送快照**：主窗口的 `App::logic` 与小窗的回调由 eframe
//! 分别驱动，主循环推的快照会永远停在第一帧。小窗自己拉取 + 自己发重绘请求，
//! 与主窗口是否在重绘完全解耦。

use std::sync::mpsc::Sender;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use egui::{Align, CornerRadius, Layout, RichText, Sense, Stroke, Ui, vec2};
use siphon_api::control::ControlBackend;

use crate::icons::{self, Icon};
use crate::theme;

/// 小窗里的一条任务。
#[derive(Debug, Clone, Default)]
pub struct MiniTask {
    pub id: String,
    pub name: String,
    pub state: String,
    pub downloaded: i64,
    pub total: i64,
    pub speed: i64,
}

/// 小窗要显示的全部事实。
#[derive(Debug, Clone, Default)]
pub struct MiniSnapshot {
    pub total_speed: i64,
    pub downloaded: i64,
    pub total: i64,
    pub active: usize,
    pub waiting: usize,
    pub paused: usize,
    pub done: usize,
    pub failed: usize,
    /// 正在跑的排前面，其余按原顺序；最多取 5 条。
    pub tasks: Vec<MiniTask>,
}

/// 小窗里的用户意图。
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum MiniCommand {
    Pause(String),
    Resume(String),
    PauseAll,
    ResumeAll,
    /// 在文件管理器里定位这个任务的文件。
    Reveal(String),
    CopyLink(String),
    /// 把主窗口叫到前台。
    ShowMain,
    /// 用户关了小窗。
    Close,
}

/// 窗口内容宽度。与 `app.rs` 里创建视口时的 `with_inner_size` 保持一致。
const WIDTH: f32 = 330.0;
/// 最小高度：与 `with_min_inner_size` 一致，低于它系统不会照做。
const MIN_HEIGHT: f32 = 220.0;
/// 最多 5 条任务时的自然高度。
const MAX_HEIGHT: f32 = 470.0;
/// 一条任务行的高度。
const ROW_H: f32 = 44.0;
/// 刚创建窗口的这一小段时间里不理会关闭请求。
///
/// 窗口刚出现时系统偶尔会补发一次关闭请求（尤其在窗口还没拿到焦点时），
/// 照做就等于「点开即消失」。真实的用户关闭不会发生在创建后的第一秒内。
const CLOSE_GRACE: Duration = Duration::from_millis(1000);

/// 小窗自己读后端的状态。
pub struct MiniState {
    backend: Arc<dyn ControlBackend>,
    cache: Mutex<(Instant, MiniSnapshot)>,
    /// 本次打开后第一次绘制的时刻；`None` 表示还没画过。
    opened_at: Mutex<Option<Instant>>,
    /// 上次请求的窗口高度；只在任务条数变化时重发，避免与用户的手动缩放打架。
    requested_height: Mutex<Option<f32>>,
}

impl MiniState {
    pub fn new(backend: Arc<dyn ControlBackend>) -> Self {
        Self {
            backend,
            cache: Mutex::new((
                Instant::now() - Duration::from_secs(1),
                MiniSnapshot::default(),
            )),
            opened_at: Mutex::new(None),
            requested_height: Mutex::new(None),
        }
    }

    /// 每次打开小窗时调用：忘掉上一次的宽高与关闭宽限。
    pub fn mark_opened(&self) {
        if let Ok(mut guard) = self.opened_at.lock() {
            *guard = None;
        }
        if let Ok(mut guard) = self.requested_height.lock() {
            *guard = None;
        }
    }

    /// 取一份快照；距上次拉取不足 500 ms 就直接复用。
    pub fn snapshot(&self) -> MiniSnapshot {
        let mut guard = match self.cache.lock() {
            Ok(guard) => guard,
            // 拿不到锁（极罕见）就返回空态：阻塞 UI 帧比显示旧数据更糟。
            Err(_) => return MiniSnapshot::default(),
        };
        if guard.0.elapsed() >= Duration::from_millis(500) {
            guard.1 = build(self.backend.as_ref());
            guard.0 = Instant::now();
        }
        guard.1.clone()
    }

    /// 窗口是否已经过了「刚创建」的宽限期，可以理会关闭请求。
    fn close_allowed(&self) -> bool {
        match self.opened_at.lock() {
            Ok(mut guard) => {
                let opened = *guard.get_or_insert_with(Instant::now);
                opened.elapsed() >= CLOSE_GRACE
            }
            // 拿不到锁就按「还没到时间」处理：宁可晚一帧关窗，也不要误关。
            Err(_) => false,
        }
    }

    /// 把窗口高度对齐到**实际排出来**的内容高度：一条任务时不留半屏空白，
    /// 五条任务时不把底栏顶出窗口。
    ///
    /// 高度只能实测：egui 在两个控件之间会自动加 `item_spacing`，`add_space`
    /// 也会再叠一份，按「行数 × 行高 + 常数」估算会差出一整个按钮的高度
    /// （实测两条任务时底栏被切掉一半）。`Frame::show` 返回的矩形就是排完
    /// 之后的真实高度，直接用它最省心。
    fn sync_height(&self, ui: &Ui, viewport_id: egui::ViewportId, content: f32) {
        let desired = content.clamp(MIN_HEIGHT, MAX_HEIGHT);
        let Ok(mut last) = self.requested_height.lock() else {
            return;
        };
        let previous = last.unwrap_or(MAX_HEIGHT);
        if (desired - previous).abs() < 2.0 {
            return;
        }
        *last = Some(desired);
        ui.ctx().send_viewport_cmd_to(
            viewport_id,
            egui::ViewportCommand::InnerSize(vec2(WIDTH, desired)),
        );
    }
}

/// 从后端任务表投影小窗要显示的东西。
fn build(backend: &dyn ControlBackend) -> MiniSnapshot {
    let tasks = backend.tasks();
    let counts = crate::model::Counts::of(&tasks);
    let downloaded: i64 = tasks.iter().map(|task| task.downloaded.max(0)).sum();
    let total: i64 = tasks.iter().map(|task| task.total.max(0)).sum();
    let total_speed: i64 = tasks
        .iter()
        .filter(|task| task.state == "active")
        .map(|task| task.speed.max(0))
        .sum();
    let mut rows: Vec<MiniTask> = tasks
        .iter()
        .filter(|task| !matches!(task.state.as_str(), "completed" | "removed"))
        .map(|task| MiniTask {
            id: task.id.clone(),
            name: task.name.clone(),
            state: task.state.clone(),
            downloaded: task.downloaded,
            total: task.total,
            speed: task.speed,
        })
        .collect();
    // 正在跑的排前面：用户开小窗就是要看「现在在动什么」。
    rows.sort_by_key(|task| if task.state == "active" { 0 } else { 1 });
    rows.truncate(5);
    MiniSnapshot {
        total_speed,
        downloaded,
        total,
        active: counts.active,
        waiting: counts.waiting,
        paused: counts.paused,
        done: counts.done,
        failed: counts.failed,
        tasks: rows,
    }
}

/// 小窗里可点的动作（绘制层内部用，翻译成 `MiniCommand`）。
enum RowAction {
    Pause,
    Resume,
}

impl RowAction {
    fn of(state: &str) -> Self {
        match state {
            "active" | "pending" => RowAction::Pause,
            _ => RowAction::Resume,
        }
    }
}

/// 画小窗内容。`tx` 用来把意图发回主循环。
pub fn draw(
    ui: &mut Ui,
    state: &Arc<MiniState>,
    tx: &Sender<MiniCommand>,
    viewport_id: egui::ViewportId,
) {
    let p = theme::pal(ui);
    // 自己的心跳：延迟视口不重发回调就会被 egui 收掉，不发重绘请求则会停在
    // 最后一帧。
    ui.ctx()
        .request_repaint_after_for(Duration::from_millis(500), viewport_id);

    // 用户点了系统关闭按钮：延迟视口的回调里 `input().viewport()` 指的是
    // **当前这个视口**，所以只有在小窗自己的回调里才读得到它的关闭请求。
    if ui.ctx().viewport_id() == viewport_id
        && ui.ctx().input(|input| input.viewport().close_requested())
        && state.close_allowed()
    {
        let _ = tx.send(MiniCommand::Close);
    }

    let snapshot = state.snapshot();

    ui.painter().rect_filled(ui.max_rect(), 0, p.panel);
    let frame = egui::Frame::new()
        .inner_margin(egui::Margin::symmetric(14, 12))
        .show(ui, |ui| {
            header(ui, &snapshot, tx, &p);
            ui.add_space(8.0);
            overall(ui, &snapshot, &p);
            ui.add_space(10.0);
            tasks(ui, &snapshot, tx, &p);
            ui.add_space(10.0);
            footer(ui, &snapshot, tx, &p);
        });
    state.sync_height(ui, viewport_id, frame.response.rect.height());
}

/// 顶栏：总速度 + 回到主窗口。
///
/// 标题栏已经写着「Siphon 小窗」，这里不再重复一遍应用名。
fn header(ui: &mut Ui, snapshot: &MiniSnapshot, tx: &Sender<MiniCommand>, p: &theme::Palette) {
    ui.horizontal(|ui| {
        ui.label(
            RichText::new(crate::format::speed(snapshot.total_speed))
                .font(theme::number())
                .color(if snapshot.total_speed > 0 {
                    p.accent
                } else {
                    p.faint
                }),
        );
        ui.label(RichText::new("总速度").font(theme::small()).color(p.faint));
        ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
            if ui
                .button(RichText::new("主窗口").font(theme::small()))
                .clicked()
            {
                let _ = tx.send(MiniCommand::ShowMain);
            }
        });
    });
}

/// 总进度条 + 计数。
fn overall(ui: &mut Ui, snapshot: &MiniSnapshot, p: &theme::Palette) {
    let fraction = if snapshot.total > 0 {
        (snapshot.downloaded as f32 / snapshot.total as f32).clamp(0.0, 1.0)
    } else {
        0.0
    };
    // 总大小未知（磁力还没解析出元数据）时不能写「0 B」：那会让人以为
    // 已经下完了。`desired_width` 也**不能**给 `f32::INFINITY`——`ProgressBar`
    // 不会像 `TextEdit` 那样夹到可用宽度，它会真的按无限宽去分配，把后面
    // 任务行的可用宽度一起撑爆（行尾的暂停钮被挤出窗口）。
    let text = if snapshot.total > 0 {
        format!(
            "{} / {}",
            crate::format::bytes(snapshot.downloaded),
            crate::format::bytes(snapshot.total)
        )
    } else {
        format!("已下载 {}", crate::format::bytes(snapshot.downloaded))
    };
    let width = ui.available_width();
    ui.add(
        egui::ProgressBar::new(fraction)
            .desired_width(width)
            .text(text),
    );
    ui.add_space(4.0);
    ui.horizontal(|ui| {
        for (label, value, color) in [
            ("下载中", snapshot.active, p.accent),
            ("等待", snapshot.waiting, p.muted),
            ("暂停", snapshot.paused, p.warning),
            (crate::i18n::ts("完成"), snapshot.done, p.success),
            ("出错", snapshot.failed, p.danger),
        ] {
            if value == 0 && label != crate::i18n::ts("下载中") && label != crate::i18n::ts("完成")
            {
                continue;
            }
            ui.label(
                RichText::new(format!("{label} {value}"))
                    .font(theme::small())
                    .color(if value > 0 { color } else { p.faint }),
            );
        }
    });
}

/// 任务列表：每行名字 + 分段进度 + 一个暂停/继续圆钮。
fn tasks(ui: &mut Ui, snapshot: &MiniSnapshot, tx: &Sender<MiniCommand>, p: &theme::Palette) {
    if snapshot.tasks.is_empty() {
        ui.vertical_centered(|ui| {
            ui.add_space(18.0);
            ui.label(RichText::new("没有正在进行的任务").color(p.muted));
        });
        return;
    }
    // `auto_shrink` 的两个方向分别是「横向 / 纵向」。横向不能缩（要占满宽度），
    // 纵向**必须**缩：否则即使只有一条任务，滚动区也会把 `max_height` 全占住，
    // 把底栏按钮顶到窗口外面去。
    egui::ScrollArea::vertical()
        .auto_shrink([false, true])
        .max_height(ROW_H * 5.0)
        .show(ui, |ui| {
            for task in &snapshot.tasks {
                let width = ui.available_width();
                let (row, _) = ui.allocate_exact_size(vec2(width, ROW_H), Sense::hover());
                let action = RowAction::of(&task.state);
                let button = egui::Rect::from_center_size(
                    egui::pos2(row.right() - 16.0, row.center().y),
                    vec2(26.0, 26.0),
                );
                let response = ui.interact(
                    button,
                    ui.make_persistent_id(("mini-task", &task.id)),
                    Sense::click(),
                );
                let tone = match action {
                    RowAction::Pause => theme::Tone::Pause,
                    RowAction::Resume => theme::Tone::Start,
                };
                let bg = if response.hovered() {
                    p.tone(tone).gamma_multiply(1.15)
                } else {
                    p.tone(tone)
                };
                ui.painter().circle_filled(button.center(), 13.0, bg);
                let icon = match action {
                    RowAction::Pause => Icon::Pause,
                    RowAction::Resume => Icon::Play,
                };
                icon.paint(ui.painter(), button.shrink(7.0), egui::Color32::WHITE);
                if response.clicked() {
                    let command = match action {
                        RowAction::Pause => MiniCommand::Pause(task.id.clone()),
                        RowAction::Resume => MiniCommand::Resume(task.id.clone()),
                    };
                    let _ = tx.send(command);
                }
                response.on_hover_text(match action {
                    RowAction::Pause => "暂停",
                    RowAction::Resume => "继续",
                });

                let name_width = row.width() - 52.0;
                let name = crate::views::elide(ui, &task.name, theme::body(), name_width, p.text);
                ui.painter()
                    .galley(egui::pos2(row.left() + 2.0, row.top() + 4.0), name, p.text);

                let fraction = if task.total > 0 {
                    (task.downloaded as f32 / task.total as f32).clamp(0.0, 1.0)
                } else {
                    0.0
                };
                let track = egui::Rect::from_min_max(
                    egui::pos2(row.left() + 2.0, row.bottom() - 9.0),
                    egui::pos2(row.right() - 44.0, row.bottom() - 5.0),
                );
                ui.painter()
                    .rect_filled(track, CornerRadius::same(2), p.track);
                if fraction > 0.0 {
                    let mut filled = track;
                    filled.set_width(track.width() * fraction);
                    ui.painter().rect_filled(
                        filled,
                        CornerRadius::same(2),
                        p.state_color(&task.state),
                    );
                }
                let meta = format!(
                    "{} · {}",
                    crate::format::bytes(task.downloaded),
                    crate::format::state_label(&task.state)
                );
                let meta_galley = ui.painter().layout_no_wrap(meta, theme::small(), p.faint);
                ui.painter().galley(
                    egui::pos2(row.left() + 2.0, row.bottom() - 24.0),
                    meta_galley,
                    p.faint,
                );
                ui.painter()
                    .hline(row.x_range(), row.bottom(), Stroke::new(1.0, p.border));
            }
        });
}

/// 底栏：批量动作 + 打开文件夹/复制链接（作用在第一条任务上）。
fn footer(ui: &mut Ui, snapshot: &MiniSnapshot, tx: &Sender<MiniCommand>, p: &theme::Palette) {
    let focus = snapshot.tasks.first().cloned();
    ui.horizontal(|ui| {
        let busy = snapshot.active > 0 || snapshot.waiting > 0;
        if icons::round_toned(ui, Icon::Stop, "全部暂停", busy, theme::Tone::StopAll).clicked()
        {
            let _ = tx.send(MiniCommand::PauseAll);
        }
        if icons::round_toned(
            ui,
            Icon::Play,
            "全部继续",
            snapshot.paused > 0,
            theme::Tone::Start,
        )
        .clicked()
        {
            let _ = tx.send(MiniCommand::ResumeAll);
        }
        if let Some(task) = &focus {
            if icons::round_toned(ui, Icon::Folder, "在访达中显示", true, theme::Tone::Queue)
                .clicked()
            {
                let _ = tx.send(MiniCommand::Reveal(task.id.clone()));
            }
            if icons::round_toned(ui, Icon::Copy, "复制链接", true, theme::Tone::Queue).clicked()
            {
                let _ = tx.send(MiniCommand::CopyLink(task.id.clone()));
            }
        }
        let _ = p;
    });
}
