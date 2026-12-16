//! 任务表：自绘行 + 虚拟化滚动。
//!
//! 为什么不用 `egui::Grid`：Grid 每个单元格都是一个独立控件，几千个任务时
//! 布局与 ID 分配会明显拖慢帧率，而且没法画出「整行悬停 / 整行选中 / 右键
//! 菜单落在这一行」的效果。这里改成「先用 `show_rows` 只渲染可见区间，再在
//! 每行的矩形里手绘各列」：行高固定，列位由 [`columns`] 纯函数算出，可以
//! 脱离窗口单测。
//!
//! 交互约定与 macOS 版一致：
//! - 单击选中，⌘/Ctrl 追加，Shift 按**可见顺序**连选；
//! - 双击打开详情；
//! - 右键先选中该行，再弹出任务菜单。

use egui::{Color32, CornerRadius, CursorIcon, Rect, Sense, Stroke, Ui, pos2, vec2};

use crate::format;
use crate::icons::{self, Icon};
use siphon_api::control::TaskView;

use crate::model::{SortDir, SortKey, UiState};
use crate::theme;
use crate::views::elide;
use crate::views::toolbar::Action;
use std::collections::BTreeSet;

/// 表格的一次绘制产出。绘制层不直接改后端，只把意图交回 `app`。
#[derive(Debug, Default)]
pub struct Outcome {
    /// 双击的任务 id。
    pub opened: Option<String>,
    pub actions: Vec<Action>,
}

/// 列。`Name` 是弹性列，其余固定宽。
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
pub enum Col {
    Name,
    Category,
    Queue,
    State,
    Size,
    Progress,
    Speed,
    Eta,
    Added,
    Source,
    Note,
}

impl Col {
    fn sort_key(self) -> SortKey {
        match self {
            Col::Name => SortKey::Name,
            Col::Category => SortKey::Category,
            Col::Queue => SortKey::Queue,
            Col::State => SortKey::State,
            Col::Size => SortKey::Size,
            Col::Progress => SortKey::Progress,
            Col::Speed => SortKey::Speed,
            Col::Eta => SortKey::Eta,
            Col::Added => SortKey::Added,
            Col::Source => SortKey::Source,
            Col::Note => SortKey::Note,
        }
    }

    /// 窄窗口下的丢列顺序：数字越大越先被丢掉。文件名不参与（永不可丢）。
    ///
    /// 与「视觉顺序」分开：时间/来源/备注排在表格末尾看起来自然，但**来源 URL
    /// 与备注是最长也最不常用的两列**，压窄时应该最先让位；「剩余时间」只有
    /// 正在下载时才有意义，也比分类先让位。
    fn drop_rank(self) -> u8 {
        match self {
            Col::Name => 0,
            Col::Note => 11,
            Col::Source => 10,
            Col::Eta => 9,
            // 分类在侧栏已有一份，压窄时先让位；队列一行只有两三个字，
            // 而且「为什么这条还没开始」只有这一列能回答。
            Col::Category => 8,
            Col::Queue => 7,
            Col::Speed => 5,
            Col::Size => 4,
            Col::Added => 3,
            Col::Progress => 2,
            Col::State => 1,
        }
    }
}

/// 一列的落位。`x` 相对表格左边缘。
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct Column {
    pub col: Col,
    pub label: &'static str,
    pub x: f32,
    /// 文字列宽（不含列间距）。
    pub width: f32,
    pub right: bool,
}

const GAP: f32 = 16.0;
const PAD: f32 = 14.0;
/// 名称列的最小宽度：再窄就只能显示两三个字，不如丢掉末尾几列。
/// 200 而不是 220：默认窗口（1180 − 侧栏 218 ≈ 940）刚好放得下「分类」与
/// 「添加时间」两列，再高就只能二选一。
const NAME_MIN: f32 = 200.0;
/// 文件名列的左侧留白：色块图标（24）+ 间距（8）。
const NAME_LEAD: f32 = 32.0;

/// 固定列（`true` = 右对齐）。数组顺序是**视觉顺序**，丢列顺序见
/// [`Col::drop_rank`]：压窄时按重要度让位，而不是简单地砍掉末尾几列。
const FIXED: [(Col, &str, f32, bool); 10] = [
    (Col::Category, "分类", 76.0, false),
    (Col::Queue, "队列", 72.0, false),
    (Col::State, "状态", 88.0, false),
    (Col::Size, "大小", 84.0, true),
    (Col::Progress, "进度", 124.0, false),
    (Col::Speed, "速度", 96.0, true),
    (Col::Eta, "剩余", 80.0, true),
    (Col::Added, "添加时间", 136.0, false),
    (Col::Source, "来源", 180.0, false),
    (Col::Note, "备注", 160.0, false),
];

/// 按可用宽度排版。窄窗口下按 [`Col::drop_rank`] 依次丢掉最不重要的列，
/// 而不是把每一列都压扁 —— 压扁后的「速度」列会显示成 `12…`，比不显示更糟。
/// `hidden` 是用户主动隐藏的列（按 `SortKey` 标识），优先级高于自动丢弃。
pub fn columns(width: f32, hidden: &BTreeSet<SortKey>) -> Vec<Column> {
    // FIXED 是常量表，中文原文在排版时按当前语言翻译（ts 无分配）。
    let mut visible: Vec<(Col, &'static str, f32, bool)> = FIXED
        .iter()
        .copied()
        .filter(|(col, _, _, _)| !hidden.contains(&col.sort_key()))
        .map(|(col, label, w, right)| (col, crate::i18n::ts(label), w, right))
        .collect();
    let fixed_sum = |cols: &[(Col, &'static str, f32, bool)]| -> f32 {
        cols.iter().map(|(_, _, w, _)| w + GAP).sum()
    };
    let mut name_width = width - PAD * 2.0 - fixed_sum(&visible);
    while name_width < NAME_MIN && !visible.is_empty() {
        // 丢「最不重要」的那一列：先看 drop_rank，同分时丢靠后的（视觉上更靠右）。
        let worst = visible
            .iter()
            .enumerate()
            .max_by_key(|(index, (col, _, _, _))| (col.drop_rank(), *index))
            .map(|(index, _)| index)
            .unwrap_or(0);
        visible.remove(worst);
        name_width = width - PAD * 2.0 - fixed_sum(&visible);
    }
    let name_width = name_width.max(140.0);
    let mut out = Vec::with_capacity(visible.len() + 1);
    out.push(Column {
        col: Col::Name,
        label: "文件名",
        x: PAD,
        width: name_width,
        right: false,
    });
    let mut x = PAD + name_width + GAP;
    for (col, label, w, right) in visible {
        out.push(Column {
            col,
            label,
            x,
            width: w,
            right,
        });
        x += w + GAP;
    }
    out
}

pub fn show(ui: &mut Ui, state: &mut UiState) -> Outcome {
    let mut outcome = Outcome::default();
    let p = theme::pal(ui);
    let width = ui.available_width();
    let cols = columns(width, &state.hidden_cols);

    header(ui, state, &cols, width);

    let visible = state.visible();
    let order: Vec<String> = visible.iter().map(|task| task.id.clone()).collect();
    let row_height = theme::ROW_H;

    if visible.is_empty() {
        empty_state(ui, state, &mut outcome);
        return outcome;
    }

    egui::ScrollArea::vertical()
        .auto_shrink([false, false])
        .show_rows(ui, row_height, visible.len(), |ui, range| {
            for index in range {
                let task = visible[index].clone();
                let (rect, mut response) =
                    ui.allocate_exact_size(vec2(width, row_height), Sense::click());
                let selected = state.selected.contains(&task.id);
                if selected {
                    ui.painter()
                        .rect_filled(rect, CornerRadius::same(4), p.selected);
                } else if response.hovered() {
                    ui.painter()
                        .rect_filled(rect, CornerRadius::same(4), p.hover);
                } else if index % 2 == 1 {
                    ui.painter()
                        .rect_filled(rect, CornerRadius::same(4), p.zebra);
                }
                if selected {
                    ui.painter().rect_filled(
                        Rect::from_min_size(rect.min, vec2(2.5, rect.height())),
                        CornerRadius::same(1),
                        p.accent,
                    );
                }

                paint_row(ui, rect, &task, &cols, &p);
                response = response.on_hover_cursor(CursorIcon::PointingHand);
                if let Some(error) = &task.error {
                    response = response.on_hover_text(error);
                }

                if response.clicked() {
                    let (command, shift) =
                        ui.input(|input| (input.modifiers.command, input.modifiers.shift));
                    state.select_row(&task.id, command, shift, &order);
                }
                if response.double_clicked() {
                    outcome.opened = Some(task.id.clone());
                }
                if response.secondary_clicked() && !state.selected.contains(&task.id) {
                    // 右键未选中的行：先把它选上，菜单里的动作才落到「用户以为
                    // 的那一行」，而不是上一次的选区。
                    state.selected.clear();
                    state.selected.insert(task.id.clone());
                    state.anchor = Some(task.id.clone());
                }
                response.context_menu(|ui| {
                    context_menu(ui, state, &task, &mut outcome);
                });
            }
        });
    outcome
}

/// 表头：可点排序，当前排序列显示箭头并高亮。
fn header(ui: &mut Ui, state: &mut UiState, cols: &[Column], width: f32) {
    let p = theme::pal(ui);
    let (rect, _) = ui.allocate_exact_size(vec2(width, theme::HEADER_H), Sense::hover());
    ui.painter().hline(
        rect.x_range(),
        rect.bottom() - 0.5,
        Stroke::new(1.0, p.border),
    );
    for column in cols {
        let cell = Rect::from_min_size(
            pos2(rect.left() + column.x, rect.top()),
            vec2(column.width, rect.height()),
        );
        let response = ui.interact(
            cell,
            ui.make_persistent_id(("header", column.label)),
            Sense::click(),
        );
        let active = state.sort_key == column.col.sort_key();
        if response.hovered() {
            ui.painter()
                .rect_filled(cell.shrink2(vec2(0.0, 4.0)), CornerRadius::same(4), p.hover);
        }
        let color = if active { p.accent } else { p.muted };
        let response = if column.col == Col::Added {
            response.on_hover_text("时间按 UTC 显示（后端以 UTC 落盘）")
        } else {
            response
        };
        let galley = ui
            .painter()
            .layout_no_wrap(column.label.to_string(), theme::small(), color);
        let mut text_x = if column.right {
            cell.right() - galley.size().x
        } else if column.col == Col::Name {
            cell.left() + NAME_LEAD
        } else {
            cell.left()
        };
        if active {
            let arrow = match state.sort_dir {
                SortDir::Asc => "↑",
                SortDir::Desc => "↓",
            };
            let marker = ui
                .painter()
                .layout_no_wrap(arrow.to_string(), theme::small(), p.accent);
            text_x = if column.right {
                text_x - marker.size().x - 2.0
            } else {
                text_x
            };
            let marker_x = if column.right {
                cell.right() - marker.size().x
            } else {
                cell.left() + galley.size().x + 2.0
            };
            ui.painter().galley(
                pos2(marker_x, cell.center().y - marker.size().y * 0.5),
                marker,
                p.accent,
            );
        }
        ui.painter().galley(
            pos2(text_x, cell.center().y - galley.size().y * 0.5),
            galley,
            color,
        );
        if response.clicked() {
            let key = column.col.sort_key();
            if state.sort_key == key {
                state.sort_dir = if state.sort_dir == SortDir::Desc {
                    SortDir::Asc
                } else {
                    SortDir::Desc
                };
            } else {
                state.sort_key = key;
                // 数字列默认降序（先看最大的），文字列默认升序。
                state.sort_dir = if column.right {
                    SortDir::Desc
                } else {
                    SortDir::Asc
                };
            }
        }
        response.context_menu(|ui| header_menu(ui, state, column));
    }
}

/// 表头右键菜单：本列过滤 + 快捷列显隐。用 `ui.interact` 拿到的是 `Response`，
/// 在遍历完绘制后再弹菜单，避免菜单打开时改动正在绘制的列布局。
fn header_menu(ui: &mut Ui, state: &mut UiState, column: &Column) {
    let key = column.col.sort_key();
    ui.label(egui::RichText::new(format!("过滤「{}」", column.label)).strong());
    let entry = state.column_filters.entry(key).or_default();
    let response = ui.text_edit_singleline(entry);
    if response.changed() {
        response.request_focus();
    }
    if ui.button("清除本列过滤").clicked() {
        state.column_filters.remove(&key);
        ui.close();
    }
    ui.separator();
    ui.menu_button("显示的列", |ui| columns_menu(ui, state));
}

/// 列显隐勾选列表。`文件名` 是任务身份列，不允许隐藏。
pub fn columns_menu(ui: &mut Ui, state: &mut UiState) {
    let all = [
        (SortKey::Name, "文件名"),
        (SortKey::Category, "分类"),
        (SortKey::Queue, crate::i18n::ts("队列")),
        (SortKey::State, crate::i18n::ts("状态")),
        (SortKey::Size, crate::i18n::ts("大小")),
        (SortKey::Progress, crate::i18n::ts("进度")),
        (SortKey::Speed, crate::i18n::ts("速度")),
        (SortKey::Eta, "剩余"),
        (SortKey::Added, "添加时间"),
        (SortKey::Source, "来源"),
        (SortKey::Note, "备注"),
    ];
    for (key, label) in all {
        let mut shown = !state.hidden_cols.contains(&key);
        let enabled = key != SortKey::Name;
        let response = ui.add_enabled(enabled, egui::Checkbox::new(&mut shown, label));
        if response.clicked() {
            if shown {
                state.hidden_cols.remove(&key);
            } else {
                state.hidden_cols.insert(key);
            }
        }
    }
    if ui.button("恢复全部列").clicked() {
        state.hidden_cols.clear();
        state.column_filters.clear();
    }
}

/// 画一行。列位来自 `cols`，与表头严格对齐。
fn paint_row(ui: &mut Ui, rect: Rect, task: &TaskView, cols: &[Column], p: &theme::Palette) {
    let center = rect.center().y;
    for column in cols {
        let cell = Rect::from_min_size(
            pos2(rect.left() + column.x, rect.top()),
            vec2(column.width, rect.height()),
        );
        match column.col {
            Col::Name => {
                let torrent = task.url.starts_with("magnet:")
                    || crate::model::category_of(task) == "torrents";
                // 图标按内容分类区分，并放在同色淡底方块里：纯线框图标在 14px
                // 下会糊成一个空心方框，既看不出类型也看不出可点击性。
                let category = crate::model::category_of(task);
                let icon = if torrent {
                    Icon::Magnet
                } else {
                    category_icon(category)
                };
                let color = if torrent {
                    p.accent
                } else {
                    p.category_color(category)
                };
                let chip =
                    Rect::from_center_size(pos2(cell.left() + 12.0, center), vec2(24.0, 24.0));
                ui.painter()
                    .rect_filled(chip, CornerRadius::same(6), theme::tint(color, 26));
                icon.paint(
                    ui.painter(),
                    Rect::from_center_size(chip.center(), vec2(13.0, 13.0)),
                    color,
                );

                let priority_chip = if task.priority != 0 { 22.0 } else { 0.0 };
                let name = elide(
                    ui,
                    &task.name,
                    theme::body(),
                    column.width - NAME_LEAD - 8.0 - priority_chip,
                    p.text,
                );
                ui.painter().galley(
                    pos2(cell.left() + NAME_LEAD, center - name.size().y * 0.5),
                    name,
                    p.text,
                );
                if priority_chip > 0.0 {
                    let (label, color) = if task.priority > 0 {
                        (crate::i18n::ts("高"), p.accent)
                    } else {
                        (crate::i18n::ts("低"), p.faint)
                    };
                    icons::pill(
                        ui.painter(),
                        cell.right() - 26.0,
                        center,
                        label,
                        color,
                        theme::tint(color, 26),
                    );
                }
            }
            Col::Category => {
                let text = elide(
                    ui,
                    format::category_label(crate::model::category_of(task)),
                    theme::small(),
                    column.width,
                    p.muted,
                );
                ui.painter().galley(
                    pos2(cell.left(), center - text.size().y * 0.5),
                    text,
                    p.muted,
                );
            }
            Col::Queue => {
                let text = elide(
                    ui,
                    &crate::model::queue_text(task),
                    theme::small(),
                    column.width,
                    p.muted,
                );
                ui.painter().galley(
                    pos2(cell.left(), center - text.size().y * 0.5),
                    text,
                    p.muted,
                );
            }
            Col::State => {
                let color = p.state_color(&task.state);
                icons::pill(
                    ui.painter(),
                    cell.left(),
                    center,
                    format::state_label(&task.state),
                    color,
                    theme::tint(color, 24),
                );
            }
            Col::Size => {
                numeric(ui, cell, &format::bytes(task.total), center, p.muted);
            }
            Col::Progress => {
                let fraction = format::progress(task.downloaded, task.total);
                let filled_color = match task.state.as_str() {
                    "completed" => p.success,
                    "error" => p.danger,
                    "paused" => p.warning,
                    _ => p.accent,
                };
                let bar_width = (column.width - 44.0).max(20.0);
                let track =
                    Rect::from_min_size(pos2(cell.left(), center - 3.0), vec2(bar_width, 6.0));
                ui.painter()
                    .rect_filled(track, CornerRadius::same(3), p.track);
                if fraction > 0.0 {
                    let fill =
                        Rect::from_min_size(track.min, vec2((bar_width * fraction).max(6.0), 6.0));
                    ui.painter()
                        .rect_filled(fill, CornerRadius::same(3), filled_color);
                }
                let label = if task.total > 0 {
                    format!("{:.0}%", fraction * 100.0)
                } else {
                    "—".to_string()
                };
                let galley = ui.painter().layout_no_wrap(
                    label,
                    theme::number(),
                    if task.state == "active" {
                        p.text
                    } else {
                        p.muted
                    },
                );
                ui.painter().galley(
                    pos2(
                        cell.right() - galley.size().x,
                        center - galley.size().y * 0.5,
                    ),
                    galley,
                    p.text,
                );
            }
            Col::Speed => {
                // 已完成/已暂停的任务没有「当前速度」，写 `—` 比 `0 B/s`
                // 更诚实：后者看起来像「正在下但卡住了」。
                let (text, color) = match task.state.as_str() {
                    "completed" | "paused" | "removed" => ("—".to_string(), p.faint),
                    _ if task.speed > 0 => (format::speed(task.speed), p.accent),
                    _ => (format::speed(task.speed), p.faint),
                };
                numeric(ui, cell, &text, center, color);
            }
            Col::Eta => {
                numeric(
                    ui,
                    cell,
                    &format::eta(task.downloaded, task.total, task.speed),
                    center,
                    p.muted,
                );
            }
            Col::Added => {
                // 旧记录没有 addedAt：`format::iso_datetime` 回 `—`，不编时间。
                let text = task
                    .added_at
                    .as_deref()
                    .map(format::iso_datetime)
                    .unwrap_or_else(|| "—".to_string());
                let galley = ui.painter().layout_no_wrap(text, theme::number(), p.muted);
                ui.painter().galley(
                    pos2(cell.left(), center - galley.size().y * 0.5),
                    galley,
                    p.muted,
                );
            }
            Col::Source => {
                let text = elide(
                    ui,
                    &crate::model::source_text(task),
                    theme::small(),
                    column.width,
                    p.muted,
                );
                ui.painter().galley(
                    pos2(cell.left(), center - text.size().y * 0.5),
                    text,
                    p.muted,
                );
            }
            Col::Note => {
                // 有备注显示备注，没有就显示错误原因（与 macOS 的 description 列
                // 同义）。错误用危险色，让它在一屏里能被一眼看到。
                let has_note = task.note.as_deref().is_some_and(|note| !note.is_empty());
                let color = if has_note {
                    p.muted
                } else if task.error.is_some() {
                    p.danger
                } else {
                    p.faint
                };
                let text = elide(
                    ui,
                    &crate::model::note_text(task),
                    theme::small(),
                    column.width,
                    color,
                );
                ui.painter()
                    .galley(pos2(cell.left(), center - text.size().y * 0.5), text, color);
            }
        }
    }
}

/// 右对齐的数字单元。等宽字体保证刷新时列不左右抖动。
/// 内容分类 → 文件类型图标。
fn category_icon(category: &str) -> Icon {
    match category {
        "video" => Icon::Play,
        "music" => Icon::Music,
        "documents" => Icon::Doc,
        "compressed" => Icon::Archive,
        "programs" | "program" => Icon::Code,
        _ => Icon::File,
    }
}

fn numeric(ui: &mut Ui, cell: Rect, text: &str, center: f32, color: Color32) {
    let galley = ui
        .painter()
        .layout_no_wrap(text.to_string(), theme::number(), color);
    ui.painter().galley(
        pos2(
            cell.right() - galley.size().x,
            center - galley.size().y * 0.5,
        ),
        galley,
        color,
    );
}

/// 右键菜单。动作作用于「当前选区」，不是只作用于这一行 —— 多选后右键，
/// 用户期望的是对所选的一批生效。
fn context_menu(ui: &mut Ui, state: &mut UiState, task: &TaskView, out: &mut Outcome) {
    let p = theme::pal(ui);
    let multi = state.selected.len() > 1;
    let suffix = if multi {
        format!("（{} 项）", state.selected.len())
    } else {
        String::new()
    };
    if icons::ghost(ui, Icon::Play, &format!("开始{suffix}"), true).clicked() {
        out.actions.push(Action::Start);
        ui.close();
    }
    if icons::ghost(ui, Icon::Pause, &format!("暂停{suffix}"), true).clicked() {
        out.actions.push(Action::Pause);
        ui.close();
    }
    if icons::ghost(ui, Icon::Info, "详情", !multi).clicked() {
        out.actions.push(Action::Detail);
        ui.close();
    }
    ui.separator();
    ui.menu_button(crate::i18n::ts("优先级"), |ui| {
        if ui.button(crate::i18n::ts("高")).clicked() {
            out.actions
                .push(Action::SetPriority(crate::model::PRIORITY_HIGH));
            ui.close();
        }
        if ui.button(crate::i18n::ts("普通")).clicked() {
            out.actions
                .push(Action::SetPriority(crate::model::PRIORITY_NORMAL));
            ui.close();
        }
        if ui.button(crate::i18n::ts("低")).clicked() {
            out.actions
                .push(Action::SetPriority(crate::model::PRIORITY_LOW));
            ui.close();
        }
    });
    if icons::ghost(ui, Icon::Folder, "在访达中显示", !multi).clicked() {
        out.actions.push(Action::OpenFolder);
        ui.close();
    }
    if icons::ghost(ui, Icon::Copy, "复制链接", true).clicked() {
        out.actions.push(Action::CopyLink);
        ui.close();
    }
    ui.separator();
    if icons::ghost(ui, Icon::Trash, &format!("移除{suffix}"), true).clicked() {
        state.confirm_remove = true;
        ui.close();
    }
    let _ = (&p, task);
}

/// 空态：说明「为什么空」并给一条出路。比一行「没有匹配的任务」有用得多。
fn empty_state(ui: &mut Ui, state: &mut UiState, out: &mut Outcome) {
    let p = theme::pal(ui);
    let height = ui.available_height().max(220.0);
    let (rect, _) = ui.allocate_exact_size(vec2(ui.available_width(), height), Sense::hover());
    let center = pos2(rect.center().x, rect.top() + height * 0.32);
    ui.painter().circle_filled(center, 30.0, p.accent_soft);
    Icon::Download.paint(
        ui.painter(),
        Rect::from_center_size(center, vec2(24.0, 24.0)),
        p.accent,
    );

    let (title, hint) = if !state.query.trim().is_empty() {
        (
            format!("没有匹配「{}」的任务", state.query.trim()),
            "换个关键词，或清空搜索查看全部".to_string(),
        )
    } else if state.category != "all" {
        (
            "这个分类还没有任务".to_string(),
            "切回「全部任务」看看".to_string(),
        )
    } else {
        (
            "还没有任务".to_string(),
            "粘贴链接或磁力，或从浏览器扩展一键接续".to_string(),
        )
    };
    let title = elide(ui, &title, theme::strong(), rect.width() - 40.0, p.text);
    ui.painter().galley(
        pos2(center.x - title.size().x * 0.5, center.y + 44.0),
        title,
        p.text,
    );
    let hint = elide(ui, &hint, theme::small(), rect.width() - 40.0, p.muted);
    ui.painter().galley(
        pos2(center.x - hint.size().x * 0.5, center.y + 66.0),
        hint,
        p.muted,
    );

    // 按钮放在文字下方，用真实控件（可点、可聚焦）。
    let button_rect = Rect::from_center_size(pos2(center.x, center.y + 104.0), vec2(120.0, 32.0));
    let response = ui.interact(
        button_rect,
        ui.make_persistent_id("empty-cta"),
        Sense::click(),
    );
    let bg = if response.hovered() {
        p.accent_hover
    } else {
        p.accent
    };
    ui.painter()
        .rect_filled(button_rect, CornerRadius::same(theme::RADIUS_SM + 1), bg);
    let label = if !state.query.trim().is_empty() {
        "清空搜索"
    } else if state.category != "all" {
        "查看全部任务"
    } else {
        "添加任务"
    };
    let text = ui
        .painter()
        .layout_no_wrap(label.to_string(), theme::strong(), p.on_accent);
    ui.painter().galley(
        pos2(
            button_rect.center().x - text.size().x * 0.5,
            button_rect.center().y - text.size().y * 0.5,
        ),
        text,
        p.on_accent,
    );
    if response.clicked() {
        if !state.query.trim().is_empty() {
            state.query.clear();
        } else if state.category != "all" {
            state.category = "all".to_string();
        } else {
            out.actions.push(Action::Add);
            state.add.open();
        }
    }
}

/// 一处小工具：给测试与详情窗口复用「状态色 + 胶囊文案」。
pub fn state_pill_width(ui: &Ui, state: &str) -> f32 {
    let p = theme::pal(ui);
    let galley = ui.painter().layout_no_wrap(
        format::state_label(state).to_string(),
        theme::small(),
        p.text,
    );
    galley.size().x + 22.0
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn columns_fill_the_width_without_overlap() {
        // 1600 宽才放得下全部 10 列；窗口默认 1180（内容区约 940）放不下。
        let cols = columns(1600.0, &BTreeSet::new());
        assert_eq!(cols.len(), FIXED.len() + 1, "宽窗口应显示全部列");
        assert_eq!(cols[0].col, Col::Name);
        // 每列都在前一列右侧，且不重叠。
        for pair in cols.windows(2) {
            assert!(
                pair[0].x + pair[0].width <= pair[1].x,
                "{:?} 与 {:?} 重叠",
                pair[0].col,
                pair[1].col
            );
        }
        let last = cols.last().unwrap();
        assert!(
            last.x + last.width <= 1600.0,
            "最后一列超出可用宽度：{}",
            last.x + last.width
        );
    }

    #[test]
    fn narrow_width_drops_columns_instead_of_squeezing() {
        let wide = columns(1600.0, &BTreeSet::new());
        let narrow = columns(640.0, &BTreeSet::new());
        assert!(narrow.len() < wide.len(), "窄窗口必须丢列");
        // 丢列不是把名称压到不可读。
        assert_eq!(narrow[0].col, Col::Name);
        assert!(narrow[0].width >= NAME_MIN);
        // 状态列永远保留：它是判断「任务怎么了」的必需信息。
        assert!(narrow.iter().any(|c| c.col == Col::State));
        assert!(!narrow.iter().any(|c| c.col == Col::Eta));
        // 长文本列最先让位：来源 URL 与备注在 640 宽下不该占位置。
        assert!(!narrow.iter().any(|c| c.col == Col::Source));
        assert!(!narrow.iter().any(|c| c.col == Col::Note));
    }

    #[test]
    fn default_window_keeps_added_time_and_queue_but_drops_source_and_note() {
        // 窗口默认 1180 − 侧栏 218 − 边距 ≈ 940。时间列与队列列比来源/备注重要，
        // 这个宽度下应该看得到它们，看不到两条长文本列。
        let cols = columns(940.0, &BTreeSet::new());
        assert!(
            cols.iter().any(|c| c.col == Col::Added),
            "默认宽度应保留添加时间"
        );
        assert!(
            cols.iter().any(|c| c.col == Col::Queue),
            "默认宽度应保留队列列"
        );
        assert!(!cols.iter().any(|c| c.col == Col::Source));
        assert!(!cols.iter().any(|c| c.col == Col::Note));
        assert!(cols.iter().any(|c| c.col == Col::Progress));
    }

    #[test]
    fn drop_order_follows_importance_not_text_position() {
        // 默认宽度下先让位的是「剩余时间」（只有下载中才有意义）、两条长文本列、
        // 以及侧栏已有一份的分类；队列、状态、进度必须留着。
        let cols = columns(940.0, &BTreeSet::new());
        assert!(!cols.iter().any(|c| c.col == Col::Eta));
        assert!(!cols.iter().any(|c| c.col == Col::Category));
        assert!(cols.iter().any(|c| c.col == Col::Queue));
        assert!(cols.iter().any(|c| c.col == Col::State));
    }

    #[test]
    fn hidden_columns_are_omitted_and_layout_reflows() {
        let mut hidden = BTreeSet::new();
        hidden.insert(SortKey::Speed);
        hidden.insert(SortKey::Eta);
        let cols = columns(1160.0, &hidden);
        assert!(!cols.iter().any(|c| c.col == Col::Speed));
        assert!(!cols.iter().any(|c| c.col == Col::Eta));
        for pair in cols.windows(2) {
            assert!(pair[0].x + pair[0].width <= pair[1].x, "隐藏列后不应重叠");
        }
    }

    #[test]
    fn hiding_all_optional_columns_keeps_name_only() {
        let mut hidden = BTreeSet::new();
        for key in [
            SortKey::Category,
            SortKey::Queue,
            SortKey::State,
            SortKey::Size,
            SortKey::Progress,
            SortKey::Speed,
            SortKey::Eta,
            SortKey::Added,
            SortKey::Source,
            SortKey::Note,
        ] {
            hidden.insert(key);
        }
        let cols = columns(1160.0, &hidden);
        assert_eq!(cols.len(), 1);
        assert_eq!(cols[0].col, Col::Name, "文件名列永不可隐藏");
    }

    #[test]
    fn every_column_has_a_sort_key() {
        for (col, _, _, _) in FIXED {
            assert_eq!(col.sort_key(), col.sort_key());
        }
        assert_eq!(Col::Name.sort_key(), SortKey::Name);
        assert_eq!(Col::Eta.sort_key(), SortKey::Eta);
        assert_eq!(Col::Added.sort_key(), SortKey::Added);
        assert_eq!(Col::Queue.sort_key(), SortKey::Queue);
        assert_eq!(Col::Source.sort_key(), SortKey::Source);
        assert_eq!(Col::Note.sort_key(), SortKey::Note);
    }

    #[test]
    fn numeric_columns_are_right_aligned() {
        let cols = columns(1600.0, &BTreeSet::new());
        for col in cols {
            match col.col {
                Col::Size | Col::Speed | Col::Eta => assert!(col.right, "{:?} 应右对齐", col.col),
                Col::Name | Col::Category | Col::Queue | Col::State | Col::Progress => {
                    assert!(!col.right, "{:?} 应左对齐", col.col)
                }
                // 日期与长文本按左对齐读起来更快（固定宽度，抖动不敏感）。
                Col::Added | Col::Source | Col::Note => {
                    assert!(!col.right, "{:?} 应左对齐", col.col)
                }
            }
        }
    }

    #[test]
    fn every_fixed_column_is_unique() {
        // 丢列逻辑按位置删，重复的列会让 `max_by_key` 选到不确定的一项。
        let cols: BTreeSet<_> = FIXED.iter().map(|(col, _, _, _)| *col).collect();
        assert_eq!(cols.len(), FIXED.len());
    }
}
