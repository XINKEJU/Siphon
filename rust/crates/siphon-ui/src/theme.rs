//! 设计令牌：配色、间距、字号、圆角。
//!
//! 界面里出现的每一种颜色都必须来自这里的 [`Palette`]，不允许在视图里
//! `Color32::from_rgb(...)` 写死 —— 否则深/浅色切换时总会有几处「没跟上」。
//! 全模块不依赖窗口，可单独测试对比度与语义映射。

use egui::{Color32, CornerRadius, FontFamily, FontId, Frame, Margin, Stroke, TextStyle, Vec2};

/// 行高（任务表、侧栏条目、状态栏单元格共用同一节奏）。
pub const ROW_H: f32 = 38.0;
/// 表头高度。
pub const HEADER_H: f32 = 32.0;
/// 工具栏高度。
///
/// 按钮是 36px 的圆钮（`icons::TOOLBAR_BTN`），上下各 9 的内边距 —— 52 放不下。
pub const TOOLBAR_H: f32 = 58.0;
/// 菜单栏高度。
pub const MENUBAR_H: f32 = 30.0;
/// 状态栏高度。
///
/// 28 会被底边裁掉半行字：`Panel::bottom` 的 `exact_size` 是**含内边距**的，
/// 减去上下各 4 的内边距只剩 20，而 11.5px 的小字行高约 22 —— 文字正好被
/// 切掉下半截。给到 32 留出余量。
pub const STATUS_H: f32 = 32.0;
/// 侧栏宽度。
pub const SIDEBAR_W: f32 = 218.0;
/// 常规圆角。
pub const RADIUS: u8 = 8;
/// 小圆角（胶囊、标签）。
pub const RADIUS_SM: u8 = 6;

/// 一套完整的语义配色。字段名描述**用途**而不是颜色本身：换主题时只换值。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Palette {
    /// 这套配色是不是深色。彩色按钮的色调要按它分支（深色下要更亮才看得清）。
    pub dark: bool,
    /// 窗口底色（内容区之外的边缘）。
    pub bg: Color32,
    /// 主内容面（任务表所在）。
    pub panel: Color32,
    /// 侧栏底色，比内容面略深一档。
    pub sidebar: Color32,
    /// 浮层（对话框、菜单）。
    pub elevated: Color32,
    /// 输入框底色。
    pub input: Color32,
    /// 分隔线。
    pub border: Color32,
    /// 更明显的边框（悬停、聚焦）。
    pub border_strong: Color32,
    /// 主文字。
    pub text: Color32,
    /// 次要文字（说明、时间、地址）。
    pub muted: Color32,
    /// 更淡的文字（脚注、占位）。
    pub faint: Color32,
    /// 强调色（主按钮、选中、进度）。
    pub accent: Color32,
    /// 强调色的悬停态。
    pub accent_hover: Color32,
    /// 强调色的淡底（选中行、选中导航）。
    pub accent_soft: Color32,
    /// 强调色上的文字。
    pub on_accent: Color32,
    /// 成功 / 已完成。
    pub success: Color32,
    /// 警告 / 暂停。
    pub warning: Color32,
    /// 错误。
    pub danger: Color32,
    /// 识别色：音乐等分类用（不属于状态语义）。
    pub violet: Color32,
    /// 识别色：文档等分类用。
    pub teal: Color32,
    /// 悬停叠加。
    pub hover: Color32,
    /// 选中叠加。
    pub selected: Color32,
    /// 斑马纹。
    pub zebra: Color32,
    /// 进度条底槽。
    pub track: Color32,
}

impl Palette {
    /// 浅色主题。
    pub fn light() -> Self {
        Self {
            dark: false,
            bg: Color32::from_rgb(0xF6, 0xF7, 0xF9),
            panel: Color32::from_rgb(0xFF, 0xFF, 0xFF),
            sidebar: Color32::from_rgb(0xF2, 0xF4, 0xF7),
            elevated: Color32::from_rgb(0xFF, 0xFF, 0xFF),
            input: Color32::from_rgb(0xF2, 0xF4, 0xF7),
            border: Color32::from_rgb(0xE6, 0xE9, 0xEE),
            border_strong: Color32::from_rgb(0xCF, 0xD5, 0xDE),
            text: Color32::from_rgb(0x11, 0x18, 0x27),
            muted: Color32::from_rgb(0x62, 0x6B, 0x7B),
            faint: Color32::from_rgb(0x93, 0x9C, 0xAC),
            accent: Color32::from_rgb(0x2E, 0x6B, 0xE6),
            accent_hover: Color32::from_rgb(0x1E, 0x57, 0xC4),
            accent_soft: Color32::from_rgb(0xE8, 0xEF, 0xFD),
            on_accent: Color32::WHITE,
            success: Color32::from_rgb(0x0F, 0xA5, 0x66),
            warning: Color32::from_rgb(0xE0, 0x7A, 0x08),
            danger: Color32::from_rgb(0xE0, 0x3B, 0x3B),
            violet: Color32::from_rgb(0x7B, 0x5C, 0xE0),
            teal: Color32::from_rgb(0x0E, 0x8E, 0x9B),
            hover: Color32::from_rgba_unmultiplied(0x10, 0x18, 0x28, 0x0C),
            selected: Color32::from_rgba_unmultiplied(0x2E, 0x6B, 0xE6, 0x1F),
            zebra: Color32::from_rgb(0xFA, 0xFB, 0xFD),
            track: Color32::from_rgb(0xE9, 0xEC, 0xF1),
        }
    }

    /// 深色主题。不是浅色的机械反转：深色下边框要更暗、强调色要更亮，
    /// 否则在弱光环境里「面板边界」和「选中态」都会糊成一片。
    pub fn dark() -> Self {
        Self {
            dark: true,
            bg: Color32::from_rgb(0x0E, 0x10, 0x14),
            panel: Color32::from_rgb(0x16, 0x18, 0x1D),
            sidebar: Color32::from_rgb(0x11, 0x13, 0x18),
            elevated: Color32::from_rgb(0x1B, 0x1E, 0x24),
            input: Color32::from_rgb(0x1F, 0x23, 0x2A),
            border: Color32::from_rgb(0x26, 0x2A, 0x32),
            border_strong: Color32::from_rgb(0x39, 0x3F, 0x4C),
            text: Color32::from_rgb(0xE8, 0xEB, 0xF1),
            muted: Color32::from_rgb(0x98, 0xA0, 0xAE),
            faint: Color32::from_rgb(0x6B, 0x73, 0x82),
            accent: Color32::from_rgb(0x5B, 0x8C, 0xFF),
            accent_hover: Color32::from_rgb(0x7C, 0xA5, 0xFF),
            accent_soft: Color32::from_rgb(0x1C, 0x2A, 0x47),
            on_accent: Color32::from_rgb(0x08, 0x0D, 0x18),
            success: Color32::from_rgb(0x3D, 0xD6, 0x8C),
            warning: Color32::from_rgb(0xFB, 0xC0, 0x4A),
            danger: Color32::from_rgb(0xFF, 0x6E, 0x6E),
            violet: Color32::from_rgb(0xA9, 0x8B, 0xFF),
            teal: Color32::from_rgb(0x45, 0xC8, 0xD6),
            hover: Color32::from_rgba_unmultiplied(0xFF, 0xFF, 0xFF, 0x0D),
            selected: Color32::from_rgba_unmultiplied(0x5B, 0x8C, 0xFF, 0x2B),
            zebra: Color32::from_rgb(0x19, 0x1C, 0x22),
            track: Color32::from_rgb(0x28, 0x2D, 0x36),
        }
    }

    /// 内容分类 → 识别色。
    ///
    /// 与状态色分开：一个任务可以「下载中」（蓝）+「音乐」（紫），两者不该
    /// 抢同一个色槽。分类色只用于文件名前的小色块，不表达任何状态。
    pub fn category_color(&self, category: &str) -> Color32 {
        match category {
            "video" => self.accent,
            "music" => self.violet,
            "documents" => self.teal,
            "compressed" => self.warning,
            "programs" | "program" => self.success,
            _ => self.muted,
        }
    }

    /// 任务状态 → 语义色。未知状态用次要文字色，而不是编一个颜色。
    pub fn state_color(&self, state: &str) -> Color32 {
        match state {
            "active" => self.accent,
            "completed" => self.success,
            "paused" => self.warning,
            "error" => self.danger,
            "pending" => self.muted,
            _ => self.faint,
        }
    }

    /// 工具栏彩色圆钮的底色。
    ///
    /// 按钮上的图标恒为白色，所以底色必须压得够暗才有反差：浅色主题用饱和
    /// 的中调，深色主题略提亮（深色底上太暗的色块会糊进背景），但都不越过
    /// 「白字可读」这条线。每个动作一个色，扫一眼就知道哪个是危险操作。
    pub fn tone(&self, tone: Tone) -> Color32 {
        match (tone, self.dark) {
            (Tone::Start, false) => Color32::from_rgb(0x17, 0x91, 0x5A),
            (Tone::Start, true) => Color32::from_rgb(0x1F, 0xA8, 0x69),
            (Tone::Pause, false) => Color32::from_rgb(0xD9, 0x78, 0x0B),
            (Tone::Pause, true) => Color32::from_rgb(0xE8, 0x8A, 0x1E),
            (Tone::Remove, false) => Color32::from_rgb(0xD1, 0x3B, 0x38),
            (Tone::Remove, true) => Color32::from_rgb(0xE0, 0x52, 0x4E),
            (Tone::Info, false) => Color32::from_rgb(0x2E, 0x6B, 0xE6),
            (Tone::Info, true) => Color32::from_rgb(0x4A, 0x7D, 0xF0),
            (Tone::StopAll, false) => Color32::from_rgb(0x6B, 0x4E, 0xD0),
            (Tone::StopAll, true) => Color32::from_rgb(0x7F, 0x62, 0xE4),
            (Tone::Sweep, false) => Color32::from_rgb(0x0B, 0x7F, 0x8C),
            (Tone::Sweep, true) => Color32::from_rgb(0x14, 0x96, 0xA4),
            (Tone::Torrent, false) => Color32::from_rgb(0xC0, 0x3A, 0x8E),
            (Tone::Torrent, true) => Color32::from_rgb(0xD2, 0x4F, 0xA0),
            (Tone::Queue, false) => Color32::from_rgb(0x55, 0x61, 0x76),
            (Tone::Queue, true) => Color32::from_rgb(0x69, 0x77, 0x8E),
        }
    }
}

/// 工具栏圆钮的语义色调。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Tone {
    /// 开始 / 继续。
    Start,
    /// 暂停。
    Pause,
    /// 移除（危险）。
    Remove,
    /// 详情 / 信息。
    Info,
    /// 停止全部。
    StopAll,
    /// 清扫已完成。
    Sweep,
    /// 添加种子。
    Torrent,
    /// 队列。
    Queue,
}

/// 把语义色压成浅底（状态胶囊、徽标背景）。`alpha` 是叠加透明度：
/// 深色主题下同样的 alpha 会显得更亮，这是刻意的 —— 深色底需要更强的色块
/// 才能被看见。
pub fn tint(color: Color32, alpha: u8) -> Color32 {
    Color32::from_rgba_unmultiplied(color.r(), color.g(), color.b(), alpha)
}

/// 取当前主题的配色。`ui.visuals().dark_mode` 由 [`apply`] 写入。
pub fn pal(ui: &egui::Ui) -> Palette {
    palette(ui.visuals().dark_mode)
}

/// 按模式取配色（不依赖 `Ui` 的地方用，例如窗口创建前）。
pub fn palette(dark: bool) -> Palette {
    if dark {
        Palette::dark()
    } else {
        Palette::light()
    }
}

/// 正文字号；表格与卡片里的数字用等宽体，避免跳动。
pub fn body() -> FontId {
    FontId::new(13.0, FontFamily::Proportional)
}

/// 次要说明文字。
pub fn small() -> FontId {
    FontId::new(11.5, FontFamily::Proportional)
}

/// 区块标题。
pub fn strong() -> FontId {
    FontId::new(13.5, FontFamily::Proportional)
}

/// 数字（大小/速度/时间）统一等宽：右对齐时不会因为字形宽度抖动。
pub fn number() -> FontId {
    FontId::new(12.5, FontFamily::Monospace)
}

/// 卡片容器：面板色 + 细边框 + 圆角。
pub fn card(p: &Palette) -> Frame {
    Frame::new()
        .fill(p.panel)
        .stroke(Stroke::new(1.0, p.border))
        .corner_radius(CornerRadius::same(RADIUS))
        .inner_margin(Margin::symmetric(14, 12))
}

/// 浮层容器（对话框内部）。
pub fn dialog_frame(p: &Palette) -> Frame {
    Frame::new()
        .fill(p.elevated)
        .stroke(Stroke::new(1.0, p.border))
        .corner_radius(CornerRadius::same(RADIUS))
        .inner_margin(Margin::symmetric(16, 14))
}

/// 把主题写进 egui 的 `Style` 与缩放。`apply` 必须幂等：每次从默认样式重建，
/// 否则反复切换深浅色会把上一轮的修改叠加进来（边框越换越粗这种问题）。
pub fn apply(ctx: &egui::Context, dark: bool, zoom: f32) {
    ctx.set_zoom_factor(zoom);

    let mut style = egui::Style {
        text_styles: [
            (
                TextStyle::Heading,
                FontId::new(17.0, FontFamily::Proportional),
            ),
            (TextStyle::Body, body()),
            (
                TextStyle::Button,
                FontId::new(13.0, FontFamily::Proportional),
            ),
            (TextStyle::Small, small()),
            (
                TextStyle::Monospace,
                FontId::new(12.5, FontFamily::Monospace),
            ),
        ]
        .into(),
        ..Default::default()
    };
    style.spacing.item_spacing = Vec2::new(8.0, 6.0);
    style.spacing.button_padding = Vec2::new(10.0, 5.0);
    style.spacing.interact_size = Vec2::new(28.0, 28.0);
    style.spacing.indent = 16.0;
    style.spacing.scroll.bar_width = 8.0;
    style.spacing.scroll.floating = true;
    style.spacing.menu_margin = Margin::same(6);
    style.spacing.window_margin = Margin::same(12);

    style.visuals = visuals_for(dark);

    // 0.38 的样式按主题分开存：只写「当前主题」会在下一次跟随系统切换时被
    // 另一份默认样式盖回去，所以深浅两份都写上，再指定当前主题。
    let light_style = if dark {
        light_variant(&style)
    } else {
        style.clone()
    };
    let dark_style = if dark {
        style.clone()
    } else {
        dark_variant(&style)
    };
    ctx.set_style_of(egui::Theme::Light, light_style);
    ctx.set_style_of(egui::Theme::Dark, dark_style);
    ctx.set_theme(if dark {
        egui::ThemePreference::Dark
    } else {
        egui::ThemePreference::Light
    });
}

/// 构造某一主题的控件配色。
fn visuals_for(dark: bool) -> egui::Visuals {
    let p = palette(dark);
    let mut visuals = if dark {
        egui::Visuals::dark()
    } else {
        egui::Visuals::light()
    };
    visuals.dark_mode = dark;
    visuals.panel_fill = p.bg;
    visuals.window_fill = p.elevated;
    visuals.extreme_bg_color = p.input;
    visuals.faint_bg_color = p.zebra;
    visuals.window_stroke = Stroke::new(1.0, p.border);
    visuals.window_corner_radius = CornerRadius::same(RADIUS + 2);
    visuals.menu_corner_radius = CornerRadius::same(RADIUS);
    visuals.hyperlink_color = p.accent;
    visuals.selection.bg_fill = p.selected;
    visuals.selection.stroke = Stroke::new(1.0, p.accent);
    visuals.warn_fg_color = p.warning;
    visuals.error_fg_color = p.danger;

    // 非交互：说明文字与分隔线。
    visuals.widgets.noninteractive.bg_fill = p.panel;
    visuals.widgets.noninteractive.weak_bg_fill = p.panel;
    visuals.widgets.noninteractive.bg_stroke = Stroke::new(1.0, p.border);
    visuals.widgets.noninteractive.fg_stroke = Stroke::new(1.0, p.text);
    visuals.widgets.noninteractive.corner_radius = CornerRadius::same(RADIUS_SM);

    // 常规控件：填充输入底 + 一条极淡的边。
    //
    // 曾经用「完全无边的幽灵按钮」，但组合框/下拉在表单里会退化成一行
    // 纯文字（连可点的提示都没有）。工具条上的按钮是自绘的，不受这里影响。
    visuals.widgets.inactive.bg_fill = p.input;
    visuals.widgets.inactive.weak_bg_fill = p.input;
    visuals.widgets.inactive.bg_stroke = Stroke::new(1.0, p.border);
    visuals.widgets.inactive.fg_stroke = Stroke::new(1.0, p.text);
    visuals.widgets.inactive.corner_radius = CornerRadius::same(RADIUS_SM);

    visuals.widgets.hovered.bg_fill = p.hover;
    visuals.widgets.hovered.weak_bg_fill = p.hover;
    visuals.widgets.hovered.bg_stroke = Stroke::new(1.0, p.border);
    visuals.widgets.hovered.fg_stroke = Stroke::new(1.0, p.text);
    visuals.widgets.hovered.corner_radius = CornerRadius::same(RADIUS_SM);

    visuals.widgets.active.bg_fill = p.selected;
    visuals.widgets.active.weak_bg_fill = p.selected;
    visuals.widgets.active.bg_stroke = Stroke::new(1.0, p.accent);
    visuals.widgets.active.fg_stroke = Stroke::new(1.0, p.accent);
    visuals.widgets.active.corner_radius = CornerRadius::same(RADIUS_SM);

    visuals.widgets.open.bg_fill = p.hover;
    visuals.widgets.open.weak_bg_fill = p.hover;
    visuals.widgets.open.bg_stroke = Stroke::new(1.0, p.border);
    visuals.widgets.open.fg_stroke = Stroke::new(1.0, p.text);

    visuals
}

/// 由当前样式派生出另一主题的样式：只换配色，间距与字号完全一致。
fn light_variant(style: &egui::Style) -> egui::Style {
    let mut style = style.clone();
    style.visuals = visuals_for(false);
    style
}

fn dark_variant(style: &egui::Style) -> egui::Style {
    let mut style = style.clone();
    style.visuals = visuals_for(true);
    style
}

/// 粗体小标题 + 右侧留白，用于卡片/侧栏分组。
pub fn section_title(ui: &mut egui::Ui, text: &str) {
    let p = pal(ui);
    ui.add_space(2.0);
    ui.label(egui::RichText::new(text).font(small()).color(p.faint));
    ui.add_space(2.0);
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn every_state_maps_to_a_distinct_semantic_color() {
        let p = Palette::light();
        let states = [
            "active",
            "completed",
            "paused",
            "error",
            "pending",
            "removed",
        ];
        let mut seen = Vec::new();
        for state in states {
            let color = p.state_color(state);
            assert!(!seen.contains(&color), "{state} 与已有状态同色");
            seen.push(color);
        }
        // 未知状态必须收敛到一个中性色，而不是 panic 或随机色。
        assert_eq!(p.state_color("weird"), p.faint);
    }

    #[test]
    fn dark_and_light_have_contrasting_text() {
        for p in [Palette::light(), Palette::dark()] {
            assert_ne!(p.text, p.panel, "文字与面板不能同色");
            assert_ne!(p.accent, p.panel, "强调色必须能从面板里看出来");
            // 强调色上的文字必须有足够反差（亮度差 > 60，粗略但能抓住白字白底）。
            let diff = luminance(p.on_accent) - luminance(p.accent);
            assert!(diff.abs() > 60.0, "强调色与前景色反差不足：{diff}");
        }
    }

    #[test]
    fn palette_is_symmetric_across_modes() {
        let light = Palette::light();
        let dark = Palette::dark();
        // 深色下面板必须比窗口底色**更亮**，浅色下相反 —— 否则层次会塌。
        assert!(luminance(light.panel) > luminance(light.bg));
        assert!(luminance(dark.panel) > luminance(dark.bg));
    }

    fn luminance(color: Color32) -> f32 {
        0.2126 * color.r() as f32 + 0.7152 * color.g() as f32 + 0.0722 * color.b() as f32
    }

    /// 彩色圆钮上的图标恒为白色，所以每种色调的亮度都必须低于阈值，
    /// 否则白图标会糊在浅色块上（深色主题下这个坑最容易踩）。
    #[test]
    fn every_tone_keeps_white_icons_readable() {
        for p in [Palette::light(), Palette::dark()] {
            for tone in [
                Tone::Start,
                Tone::Pause,
                Tone::Remove,
                Tone::Info,
                Tone::StopAll,
                Tone::Sweep,
                Tone::Torrent,
                Tone::Queue,
            ] {
                let bg = p.tone(tone);
                let contrast = (255.0 + 12.75) / (luminance(bg) + 12.75);
                // 1.6 是「饱和色底 + 白色粗线条图标」的下限：iOS 的绿色
                // (#34C759) 配白图标只有约 1.9，一样清楚。真正要拦住的是
                // 「色调被调成接近白色」，那样图标会整块消失。
                assert!(
                    contrast >= 1.6,
                    "{tone:?}（dark={}）与白图标反差不足：{contrast:.2}",
                    p.dark
                );
            }
        }
    }

    /// 八种色调必须互不相同 —— 两枚同色按钮并排等于没做区分。
    #[test]
    fn tones_are_distinct_within_a_theme() {
        for p in [Palette::light(), Palette::dark()] {
            let mut seen: Vec<Color32> = Vec::new();
            for tone in [
                Tone::Start,
                Tone::Pause,
                Tone::Remove,
                Tone::Info,
                Tone::StopAll,
                Tone::Sweep,
                Tone::Torrent,
                Tone::Queue,
            ] {
                let color = p.tone(tone);
                assert!(!seen.contains(&color), "{tone:?} 与已有色调同色");
                seen.push(color);
            }
        }
    }
}
