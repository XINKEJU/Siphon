//! 矢量图标与基于它的通用按钮。
//!
//! 全部用 `Painter` 手绘，**不引图标字体**：一个图标字体动辄几百 KB，而这里
//! 只需要十几枚 16px 的线性图标，路径代码比字体更小、也更跟得上主题色。
//!
//! 坐标系：把图标矩形归一化成 0..1 再落点，因此任何尺寸都不会变形。

use egui::{Color32, CornerRadius, Pos2, Rect, Response, Sense, Stroke, Ui, Vec2, pos2, vec2};

use crate::theme;

/// 界面用到的图标集合。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Icon {
    Add,
    Play,
    Pause,
    Trash,
    Search,
    Gear,
    Info,
    Folder,
    Copy,
    Refresh,
    ChevronDown,
    ChevronRight,
    Download,
    Upload,
    Clock,
    Check,
    Close,
    More,
    Flag,
    List,
    Magnet,
    Sun,
    Contrast,
    Music,
    Archive,
    Doc,
    Code,
    File,
    /// 视频：外框 + 播放三角。
    Video,
    /// 停止：实心方块。与 `Pause`（两道竖杠）必须一眼可分 ——
    /// 工具栏上「暂停所选」与「停止全部」曾用同一枚图标，用户无从分辨。
    Stop,
    /// 清扫：扫帚。与 `Trash` 区分开，表示「扫掉已完成的任务」而不是「删除所选」。
    Sweep,
}

impl Icon {
    /// 在 `rect` 内绘制。颜色由调用方给（通常是当前主题的文字色）。
    pub fn paint(self, painter: &egui::Painter, rect: Rect, color: Color32) {
        let w = (rect.width() / 15.0).clamp(1.2, 2.0);
        let p = |x: f32, y: f32| -> Pos2 {
            pos2(
                rect.left() + x * rect.width(),
                rect.top() + y * rect.height(),
            )
        };
        let line = |a: Pos2, b: Pos2| {
            painter.line_segment([a, b], Stroke::new(w, color));
        };
        let poly = |pts: Vec<Pos2>| {
            painter.add(egui::Shape::line(pts, Stroke::new(w, color)));
        };
        let circle = |center: Pos2, r: f32| {
            painter.circle_stroke(center, r * rect.width(), Stroke::new(w, color));
        };
        match self {
            Icon::Add => {
                line(p(0.5, 0.16), p(0.5, 0.84));
                line(p(0.16, 0.5), p(0.84, 0.5));
            }
            Icon::Play => {
                painter.add(egui::Shape::convex_polygon(
                    vec![p(0.32, 0.16), p(0.84, 0.5), p(0.32, 0.84)],
                    color,
                    Stroke::NONE,
                ));
            }
            Icon::Pause => {
                for (x, wd) in [(0.28, 0.14), (0.58, 0.14)] {
                    let r = Rect::from_min_max(p(x, 0.16), p(x + wd, 0.84));
                    painter.rect_filled(r, CornerRadius::same(1), color);
                }
            }
            Icon::Trash => {
                line(p(0.18, 0.28), p(0.82, 0.28));
                poly(vec![
                    p(0.40, 0.28),
                    p(0.42, 0.17),
                    p(0.58, 0.17),
                    p(0.60, 0.28),
                ]);
                poly(vec![
                    p(0.26, 0.28),
                    p(0.31, 0.86),
                    p(0.69, 0.86),
                    p(0.74, 0.28),
                ]);
                line(p(0.44, 0.40), p(0.44, 0.74));
                line(p(0.56, 0.40), p(0.56, 0.74));
            }
            Icon::Search => {
                circle(p(0.44, 0.44), 0.26);
                line(p(0.64, 0.64), p(0.86, 0.86));
            }
            Icon::Gear => {
                circle(p(0.5, 0.5), 0.17);
                for step in 0..8 {
                    let angle = std::f32::consts::TAU * step as f32 / 8.0;
                    let (sin, cos) = angle.sin_cos();
                    line(
                        p(0.5 + cos * 0.27, 0.5 + sin * 0.27),
                        p(0.5 + cos * 0.38, 0.5 + sin * 0.38),
                    );
                }
            }
            Icon::Info => {
                circle(p(0.5, 0.5), 0.36);
                painter.circle_filled(p(0.5, 0.30), w * 0.9, color);
                line(p(0.5, 0.46), p(0.5, 0.72));
            }
            Icon::Folder => {
                poly(vec![
                    p(0.14, 0.76),
                    p(0.14, 0.28),
                    p(0.42, 0.28),
                    p(0.50, 0.39),
                    p(0.86, 0.39),
                    p(0.86, 0.76),
                    p(0.14, 0.76),
                ]);
            }
            Icon::Copy => {
                painter.rect_stroke(
                    Rect::from_min_max(p(0.16, 0.16), p(0.62, 0.62)),
                    CornerRadius::same(1),
                    Stroke::new(w, color),
                    egui::StrokeKind::Inside,
                );
                painter.rect_stroke(
                    Rect::from_min_max(p(0.38, 0.38), p(0.84, 0.84)),
                    CornerRadius::same(1),
                    Stroke::new(w, color),
                    egui::StrokeKind::Inside,
                );
            }
            Icon::Refresh => {
                let center = p(0.5, 0.5);
                let r = 0.32 * rect.width();
                let mut pts = Vec::new();
                for step in 0..=24 {
                    let angle = -0.6 + step as f32 / 24.0 * 4.9;
                    pts.push(pos2(center.x + angle.cos() * r, center.y + angle.sin() * r));
                }
                poly(pts);
                let end: f32 = -0.6 + 4.9;
                let tip = pos2(center.x + end.cos() * r, center.y + end.sin() * r);
                line(
                    tip,
                    pos2(tip.x - 0.2 * rect.width(), tip.y + 0.02 * rect.height()),
                );
                line(
                    tip,
                    pos2(tip.x + 0.02 * rect.width(), tip.y + 0.2 * rect.height()),
                );
            }
            Icon::ChevronDown => poly(vec![p(0.24, 0.38), p(0.5, 0.64), p(0.76, 0.38)]),
            Icon::ChevronRight => poly(vec![p(0.38, 0.24), p(0.64, 0.5), p(0.38, 0.76)]),
            Icon::Download => {
                line(p(0.5, 0.14), p(0.5, 0.64));
                poly(vec![p(0.30, 0.46), p(0.5, 0.66), p(0.70, 0.46)]);
                line(p(0.20, 0.86), p(0.80, 0.86));
            }
            Icon::Upload => {
                line(p(0.5, 0.14), p(0.5, 0.64));
                poly(vec![p(0.30, 0.34), p(0.5, 0.14), p(0.70, 0.34)]);
                line(p(0.20, 0.86), p(0.80, 0.86));
            }
            Icon::Clock => {
                circle(p(0.5, 0.5), 0.36);
                line(p(0.5, 0.5), p(0.5, 0.28));
                line(p(0.5, 0.5), p(0.66, 0.58));
            }
            Icon::Check => poly(vec![p(0.20, 0.52), p(0.42, 0.72), p(0.80, 0.28)]),
            Icon::Close => {
                line(p(0.22, 0.22), p(0.78, 0.78));
                line(p(0.78, 0.22), p(0.22, 0.78));
            }
            Icon::More => {
                for x in [0.24, 0.5, 0.76] {
                    painter.circle_filled(p(x, 0.5), w * 1.1, color);
                }
            }
            Icon::Flag => {
                line(p(0.28, 0.14), p(0.28, 0.88));
                painter.add(egui::Shape::convex_polygon(
                    vec![p(0.28, 0.16), p(0.80, 0.30), p(0.28, 0.46)],
                    color,
                    Stroke::NONE,
                ));
            }
            Icon::List => {
                for y in [0.26, 0.5, 0.74] {
                    painter.circle_filled(p(0.20, y), w * 0.9, color);
                    line(p(0.36, y), p(0.84, y));
                }
            }
            Icon::Magnet => {
                // 马蹄形：两条腿 + 半圆顶部 + 两道极靴横杠。
                let mut top = Vec::new();
                for step in 0..=16 {
                    let t = step as f32 / 16.0;
                    top.push(p(
                        0.26 + 0.48 * t,
                        0.46 - 0.30 * (t * std::f32::consts::PI).sin(),
                    ));
                }
                poly(vec![p(0.26, 0.86), p(0.26, 0.46)]);
                poly(vec![p(0.74, 0.86), p(0.74, 0.46)]);
                poly(top);
                line(p(0.18, 0.78), p(0.34, 0.78));
                line(p(0.66, 0.78), p(0.82, 0.78));
            }
            Icon::Sun => {
                circle(p(0.5, 0.5), 0.19);
                for step in 0..8 {
                    let angle = std::f32::consts::TAU * step as f32 / 8.0;
                    let (sin, cos) = angle.sin_cos();
                    line(
                        p(0.5 + cos * 0.30, 0.5 + sin * 0.30),
                        p(0.5 + cos * 0.42, 0.5 + sin * 0.42),
                    );
                }
            }
            Icon::Contrast => {
                // 半明半暗的圆：比「太阳/月亮」更省路径，且在两种主题下都读得懂。
                circle(p(0.5, 0.5), 0.34);
                let mut half = vec![p(0.5, 0.16)];
                for step in 0..=16 {
                    let angle =
                        -std::f32::consts::FRAC_PI_2 + std::f32::consts::PI * step as f32 / 16.0;
                    half.push(p(0.5 + 0.34 * angle.cos(), 0.5 + 0.34 * angle.sin()));
                }
                half.push(p(0.5, 0.84));
                painter.add(egui::Shape::convex_polygon(half, color, Stroke::NONE));
            }
            Icon::Music => {
                // 两个符头 + 符干 + 横梁。
                circle(p(0.32, 0.74), 0.12);
                circle(p(0.72, 0.66), 0.12);
                line(p(0.44, 0.72), p(0.44, 0.22));
                line(p(0.84, 0.64), p(0.84, 0.14));
                line(p(0.44, 0.22), p(0.84, 0.14));
                line(p(0.44, 0.34), p(0.84, 0.26));
            }
            Icon::Archive => {
                // 压缩包：箱体 + 中间拉链。
                poly(vec![
                    p(0.22, 0.28),
                    p(0.78, 0.28),
                    p(0.78, 0.84),
                    p(0.22, 0.84),
                    p(0.22, 0.28),
                ]);
                line(p(0.22, 0.44), p(0.78, 0.44));
                painter.rect_filled(
                    Rect::from_min_max(p(0.46, 0.55), p(0.54, 0.69)),
                    CornerRadius::same(1),
                    color,
                );
            }
            Icon::Doc => {
                // 文档：折角纸 + 三条正文线。
                poly(vec![
                    p(0.28, 0.14),
                    p(0.62, 0.14),
                    p(0.76, 0.30),
                    p(0.76, 0.86),
                    p(0.28, 0.86),
                    p(0.28, 0.14),
                ]);
                line(p(0.62, 0.14), p(0.62, 0.30));
                line(p(0.62, 0.30), p(0.76, 0.30));
                for y in [0.48, 0.60, 0.72] {
                    line(p(0.38, y), p(0.66, y));
                }
            }
            Icon::Code => {
                poly(vec![p(0.42, 0.28), p(0.18, 0.50), p(0.42, 0.72)]);
                poly(vec![p(0.58, 0.28), p(0.82, 0.50), p(0.58, 0.72)]);
                line(p(0.54, 0.22), p(0.46, 0.78));
            }
            Icon::File => {
                poly(vec![
                    p(0.28, 0.14),
                    p(0.60, 0.14),
                    p(0.74, 0.30),
                    p(0.74, 0.86),
                    p(0.28, 0.86),
                    p(0.28, 0.14),
                ]);
                line(p(0.60, 0.14), p(0.60, 0.30));
                line(p(0.60, 0.30), p(0.74, 0.30));
            }
            Icon::Video => {
                // 屏幕外框 + 中间播放三角，和 `Play`（裸三角）区分开。
                poly(vec![
                    p(0.14, 0.24),
                    p(0.86, 0.24),
                    p(0.86, 0.76),
                    p(0.14, 0.76),
                    p(0.14, 0.24),
                ]);
                painter.add(egui::Shape::convex_polygon(
                    vec![p(0.42, 0.38), p(0.64, 0.50), p(0.42, 0.62)],
                    color,
                    Stroke::NONE,
                ));
            }
            Icon::Stop => {
                painter.rect_filled(
                    Rect::from_min_max(p(0.24, 0.24), p(0.76, 0.76)),
                    CornerRadius::same(2),
                    color,
                );
            }
            Icon::Sweep => {
                // 扫帚：斜柄 + 梯形刷头 + 两道刷毛。
                line(p(0.80, 0.14), p(0.46, 0.52));
                poly(vec![
                    p(0.46, 0.52),
                    p(0.58, 0.62),
                    p(0.36, 0.86),
                    p(0.14, 0.66),
                    p(0.34, 0.54),
                    p(0.46, 0.52),
                ]);
                line(p(0.30, 0.62), p(0.44, 0.74));
                line(p(0.24, 0.70), p(0.38, 0.82));
            }
        }
    }
}

/// 图标按钮：30×30 命中区，悬停时浮出浅底。
///
/// `enabled == false` 时不接受点击，图标降为淡色 —— 界面里「没有选中任务
/// 就不能点暂停」必须看得出来，而不是点了没反应。
pub fn button(ui: &mut Ui, icon: Icon, tooltip: &str, enabled: bool) -> Response {
    button_sized(ui, icon, tooltip, enabled, 30.0)
}

/// 图标按钮，命中区尺寸可指定。状态栏只有 24px 可用高，放不下 30×30。
pub fn button_sized(ui: &mut Ui, icon: Icon, tooltip: &str, enabled: bool, size: f32) -> Response {
    let p = theme::pal(ui);
    let sense = if enabled {
        Sense::click()
    } else {
        Sense::hover()
    };
    let (rect, response) = ui.allocate_exact_size(Vec2::splat(size), sense);
    let hovered = enabled && response.hovered();
    if hovered {
        ui.painter()
            .rect_filled(rect, CornerRadius::same(theme::RADIUS_SM), p.hover);
    }
    let color = if !enabled {
        p.faint
    } else if response.is_pointer_button_down_on() {
        p.accent
    } else {
        p.text
    };
    icon.paint(ui.painter(), rect.shrink(size * 0.25), color);
    if tooltip.is_empty() {
        response
    } else {
        response.on_hover_text(tooltip)
    }
}

/// 主按钮：强调色实心 + 图标 + 文字。界面里同一屏只应出现一个。
pub fn primary(ui: &mut Ui, icon: Icon, label: &str, enabled: bool) -> Response {
    let p = theme::pal(ui);
    let galley = ui
        .painter()
        .layout_no_wrap(label.to_owned(), theme::strong(), p.on_accent);
    let width = galley.size().x + 16.0 + 7.0 + 26.0;
    let sense = if enabled {
        Sense::click()
    } else {
        Sense::hover()
    };
    let (rect, response) = ui.allocate_exact_size(vec2(width, 32.0), sense);
    let bg = if !enabled {
        p.track
    } else if response.hovered() {
        p.accent_hover
    } else {
        p.accent
    };
    let fg = if enabled { p.on_accent } else { p.faint };
    ui.painter()
        .rect_filled(rect, CornerRadius::same(theme::RADIUS_SM + 1), bg);
    icon.paint(
        ui.painter(),
        Rect::from_min_size(
            pos2(rect.left() + 13.0, rect.center().y - 8.0),
            Vec2::splat(16.0),
        ),
        fg,
    );
    ui.painter().galley(
        pos2(
            rect.left() + 13.0 + 16.0 + 7.0,
            rect.center().y - galley.size().y * 0.5,
        ),
        galley,
        fg,
    );
    response
}

/// 次级按钮：图标 + 文字，无底色，悬停浮出浅底。
pub fn ghost(ui: &mut Ui, icon: Icon, label: &str, enabled: bool) -> Response {
    let p = theme::pal(ui);
    let galley = ui
        .painter()
        .layout_no_wrap(label.to_owned(), theme::body(), p.text);
    let width = galley.size().x + 14.0 + 6.0 + 18.0;
    let sense = if enabled {
        Sense::click()
    } else {
        Sense::hover()
    };
    let (rect, response) = ui.allocate_exact_size(vec2(width, 28.0), sense);
    if enabled && response.hovered() {
        ui.painter()
            .rect_filled(rect, CornerRadius::same(theme::RADIUS_SM), p.hover);
    }
    let fg = if enabled { p.text } else { p.faint };
    icon.paint(
        ui.painter(),
        Rect::from_min_size(
            pos2(rect.left() + 9.0, rect.center().y - 7.0),
            Vec2::splat(14.0),
        ),
        fg,
    );
    ui.painter().galley(
        pos2(
            rect.left() + 9.0 + 14.0 + 6.0,
            rect.center().y - galley.size().y * 0.5,
        ),
        galley,
        fg,
    );
    response
}

/// 状态胶囊：色点 + 文字，底色是同色 12% 透明度。返回它占用的宽度。
pub fn pill(
    painter: &egui::Painter,
    left: f32,
    center_y: f32,
    text: &str,
    color: Color32,
    background: Color32,
) -> f32 {
    let galley = painter.layout_no_wrap(text.to_owned(), theme::small(), color);
    let width = galley.size().x + 22.0;
    let rect = Rect::from_min_size(pos2(left, center_y - 9.0), vec2(width, 18.0));
    painter.rect_filled(rect, CornerRadius::same(9), background);
    painter.circle_filled(pos2(rect.left() + 8.0, center_y), 3.0, color);
    painter.galley(
        pos2(rect.left() + 15.0, center_y - galley.size().y * 0.5),
        galley,
        color,
    );
    width
}

/// 分组胶囊：一组同处浅灰圆角容器里的图标按钮，模仿 macOS 工具栏的
/// 分段控件。组内按钮共享容器底色，靠 hover 底色区分当前指向哪一个；
/// 返回值顺序与 `items` 一致，调用方按序翻译成动作。
///
/// 之所以自绘而不是并排 `Button::frame(false)`：后者没有"同组"的视觉
/// 暗示，用户看不出这几个按钮是一组互斥操作。
pub fn segment(ui: &mut Ui, id_salt: &str, items: &[(Icon, &str, bool)]) -> Vec<Response> {
    let p = theme::pal(ui);
    let height = 30.0;
    let cell = 32.0;
    let width = cell * items.len() as f32;
    let (outer, _) = ui.allocate_exact_size(vec2(width, height), Sense::hover());
    ui.painter()
        .rect_filled(outer, CornerRadius::same(theme::RADIUS), p.input);
    let mut responses = Vec::with_capacity(items.len());
    for (index, (icon, tip, enabled)) in items.iter().enumerate() {
        let cell_rect = Rect::from_min_size(
            pos2(outer.left() + index as f32 * cell, outer.top()),
            vec2(cell, height),
        );
        let sense = if *enabled {
            Sense::click()
        } else {
            Sense::hover()
        };
        let response = ui.interact(cell_rect, ui.make_persistent_id((id_salt, index)), sense);
        if *enabled && response.hovered() {
            ui.painter().rect_filled(
                cell_rect.shrink(1.0),
                CornerRadius::same(theme::RADIUS_SM),
                if response.is_pointer_button_down_on() {
                    p.selected
                } else {
                    p.hover
                },
            );
        }
        let color = if !*enabled {
            p.faint
        } else if response.is_pointer_button_down_on() {
            p.accent
        } else {
            p.text
        };
        icon.paint(ui.painter(), cell_rect.shrink(8.0), color);
        responses.push(if tip.is_empty() {
            response
        } else {
            response.on_hover_text(*tip)
        });
    }
    responses
}

/// 圆形主按钮：强调色实心圆 + 图标，模仿 macOS 工具栏的蓝色「+」。
/// 一屏只应出现一个，用来强调「新建」这个唯一主动作。
pub fn round_primary(ui: &mut Ui, icon: Icon, tooltip: &str, enabled: bool) -> Response {
    let p = theme::pal(ui);
    let size = 34.0;
    let sense = if enabled {
        Sense::click()
    } else {
        Sense::hover()
    };
    let (rect, response) = ui.allocate_exact_size(Vec2::splat(size), sense);
    let bg = if !enabled {
        p.track
    } else if response.hovered() {
        p.accent_hover
    } else {
        p.accent
    };
    ui.painter().circle_filled(rect.center(), size * 0.5, bg);
    icon.paint(
        ui.painter(),
        rect.shrink(9.0),
        if enabled { p.on_accent } else { p.faint },
    );
    if tooltip.is_empty() {
        response
    } else {
        response.on_hover_text(tooltip)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn icon_set_has_no_duplicates() {
        // 枚举里若有两个同义图标，说明设计没收敛；这里用 Debug 名做一次
        // 粗略去重（同名字符串不可能出现两次除非真的重复定义）。
        let names: Vec<String> = [
            Icon::Add,
            Icon::Play,
            Icon::Pause,
            Icon::Trash,
            Icon::Search,
            Icon::Gear,
            Icon::Info,
            Icon::Folder,
            Icon::Copy,
            Icon::Refresh,
        ]
        .iter()
        .map(|icon| format!("{icon:?}"))
        .collect();
        let mut sorted = names.clone();
        sorted.sort();
        sorted.dedup();
        assert_eq!(sorted.len(), names.len());
    }
}
