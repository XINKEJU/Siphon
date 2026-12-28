using System.Runtime.CompilerServices;
using Microsoft.UI;
using Siphon.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Siphon.Windows;

/// <summary>10 套内置主题的配色定义（E2）。浅色/深色背景与强调色分开给出。</summary>
public sealed record ThemeDefinition(
    string Id,
    string DisplayName,
    uint DarkBackground,
    uint LightBackground,
    uint DarkAccent,
    uint LightAccent);

/// <summary>
/// E2/E5：运行时主题与界面缩放。
///
/// 主题通过替换窗口根元素的角色 Brush 资源实现；切换后强制 RequestedTheme
/// 变更一次，让已有的 ThemeResource 引用重新求值。界面缩放通过统一调整
/// TextBlock / Control / FontIcon 的字号实现，避免 RenderTransform 导致的裁剪。
/// </summary>
public static class ThemeManager
{
    public static readonly IReadOnlyList<ThemeDefinition> Themes = new[]
    {
        new ThemeDefinition("siphon", L10n.T("Siphon（默认）"), 0xFF151922, 0xFFF7F9FC, 0xFF38BDF8, 0xFF2563EB),
        new ThemeDefinition("classic", L10n.T("经典（Classic）"), 0xFF1F1F1F, 0xFFF0F0F0, 0xFF4A90E2, 0xFF0A246A),
        new ThemeDefinition("native", L10n.T("原生（Native）"), 0xFF202020, 0xFFF5F5F5, 0xFF4CC2FF, 0xFF0078D4),
        new ThemeDefinition("metro", L10n.T("磁贴（Metro）"), 0xFF1D1D1D, 0xFFFFFFFF, 0xFF00B7C3, 0xFF00A4EF),
        new ThemeDefinition("adwaita", "GNOME（Adwaita）", 0xFF242424, 0xFFFAFAFA, 0xFF78AEED, 0xFF3584E4),
        new ThemeDefinition("breeze", "KDE（Breeze）", 0xFF232629, 0xFFEFF0F1, 0xFF3DAEE9, 0xFF2980B9),
        new ThemeDefinition("luna", "Windows XP（Luna）", 0xFF2B2B2B, 0xFFECE9D8, 0xFF6C9BE8, 0xFF316AC5),
        new ThemeDefinition("aero", "Windows 7（Aero）", 0xFF16232E, 0xFFF0F7FC, 0xFF6FC3FF, 0xFF0078D7),
        new ThemeDefinition("aqua", L10n.T("水蓝（Aqua）"), 0xFF1E1E1E, 0xFFECECEC, 0xFF64D2FF, 0xFF007AFF),
        new ThemeDefinition("emerald", L10n.T("翡翠（Emerald）"), 0xFF10231C, 0xFFF2FAF6, 0xFF34D399, 0xFF059669),
        new ThemeDefinition(CustomThemeStore.Id, L10n.T("自定义（Custom）"), 0xFF151922, 0xFFF7F9FC, 0xFF38BDF8, 0xFF2563EB)
    };

    private static readonly ConditionalWeakTable<DependencyObject, FontBaseline> FontBaselines = new();
    private static readonly ConditionalWeakTable<DependencyObject, FontBaseline> LineHeightBaselines = new();
    private static readonly ConditionalWeakTable<FrameworkElement, ScaleState> ScaleStates = new();

    public static ThemeDefinition Find(string? id)
    {
        if (string.Equals(id, CustomThemeStore.Id, StringComparison.OrdinalIgnoreCase) &&
            CustomThemeStore.Load() is { } custom)
        {
            var background = ParseArgb(custom.Background);
            return new ThemeDefinition(CustomThemeStore.Id, $"Custom · {custom.Name}",
                background, background, ParseArgb(custom.Accent), ParseArgb(custom.Accent));
        }

        return Themes.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Themes[0];
    }

    /// <summary>按主题模式与系统外观解析当前是否为深色；主窗口标题栏按钮配色也复用同一判定。</summary>
    public static bool ResolveDark(FrameworkElement root, string? mode) => mode switch
    {
        "dark" => true,
        "light" => false,
        _ => ActualIsDark(root)
    };

    /// <summary>应用主题与缩放；root 通常是窗口的根 Grid。</summary>
    public static void Apply(FrameworkElement root, string? themeId, string? mode, double uiScale)
    {
        var theme = Find(themeId);
        var dark = ResolveDark(root, mode);

        var colors = BuildRoles(theme, dark);
        foreach (var (key, color) in colors)
        {
            root.Resources[key] = new SolidColorBrush(color);
        }

        var scale = Math.Clamp(uiScale, 1.0, 2.0);

        // E5：行高 Metrics 随 UiScale 同步缩放（不只是字号）。
        ApplyMetrics(root, scale);

        var target = dark ? ElementTheme.Dark : ElementTheme.Light;
        // 同色系内切换主题时 RequestedTheme 可能不变；先反向再正向以刷新 ThemeResource。
        root.RequestedTheme = target == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
        root.RequestedTheme = target;

        var scaleState = ScaleStates.GetOrCreateValue(root);
        scaleState.Scale = scale;
        if (!scaleState.Hooked)
        {
            scaleState.Hooked = true;
            // 列表/模板元素在主题应用之后才创建，布局完成后再补一次字号缩放。
            root.LayoutUpdated += (_, _) =>
            {
                if (scaleState.Scale <= 1.0 ||
                    (DateTime.UtcNow - scaleState.LastPass).TotalMilliseconds < 400)
                {
                    return;
                }

                scaleState.LastPass = DateTime.UtcNow;
                ApplyScale(root, scaleState.Scale);
            };
        }

        ApplyScale(root, scaleState.Scale);
    }

    private static bool ActualIsDark(FrameworkElement root)
    {
        if (root.ActualTheme is ElementTheme.Dark or ElementTheme.Light)
        {
            return root.ActualTheme == ElementTheme.Dark;
        }

        return Application.Current.RequestedTheme == ApplicationTheme.Dark;
    }

    // ------------------------------------------------------------------
    // E5：行高 Metrics —— 正文 / 标题行高与控件、行、导航项高度，随 UiScale 缩放。
    // ------------------------------------------------------------------

    public const string BodyLineHeightKey = "SiphonMetricBodyLineHeight";
    public const string TitleLineHeightKey = "SiphonMetricTitleLineHeight";
    public const string ControlHeightKey = "SiphonMetricControlHeight";
    public const string RowHeightKey = "SiphonMetricRowHeight";
    public const string NavItemHeightKey = "SiphonMetricNavItemHeight";

    public const double BodyLineHeightBase = 20.0;
    public const double TitleLineHeightBase = 22.0;
    public const double ControlHeightBase = 36.0;
    public const double RowHeightBase = 38.0;
    public const double NavItemHeightBase = 36.0;

    private static void ApplyMetrics(FrameworkElement root, double scale)
    {
        root.Resources[BodyLineHeightKey] = BodyLineHeightBase * scale;
        root.Resources[TitleLineHeightKey] = TitleLineHeightBase * scale;
        root.Resources[ControlHeightKey] = ControlHeightBase * scale;
        root.Resources[RowHeightKey] = RowHeightBase * scale;
        root.Resources[NavItemHeightKey] = NavItemHeightBase * scale;
    }

    /// <summary>读取当前窗口的行高 Metric；尚未应用主题时回退基准值。</summary>
    public static double GetMetric(FrameworkElement root, string key, double fallback)
    {
        if (root.Resources.TryGetValue(key, out var value) && value is double metric && metric > 0)
        {
            return metric;
        }

        return fallback;
    }

    private static Dictionary<string, Color> BuildRoles(ThemeDefinition theme, bool dark)
    {
        var background = Argb(dark ? theme.DarkBackground : theme.LightBackground);
        var accent = Argb(dark ? theme.DarkAccent : theme.LightAccent);
        var elevated = dark ? Blend(background, Colors.White, 0.08) : Colors.White;
        var alt = dark ? Blend(background, Colors.White, 0.04) : Blend(background, Colors.Black, 0.03);
        var pane = WithAlpha(background, 0xB3);

        var textPrimary = dark ? Color.FromArgb(255, 245, 247, 250) : Color.FromArgb(255, 15, 23, 42);
        var textSecondary = dark ? Color.FromArgb(255, 155, 166, 184) : Color.FromArgb(255, 91, 102, 117);
        var textTertiary = dark ? Color.FromArgb(255, 111, 123, 140) : Color.FromArgb(255, 138, 148, 163);
        var border = dark ? Color.FromArgb(0x33, 0x2A, 0x34, 0x46) : Color.FromArgb(0x1F, 0x0F, 0x17, 0x2A);
        var divider = dark ? Color.FromArgb(0x1F, 0x2A, 0x34, 0x46) : Color.FromArgb(0x14, 0x0F, 0x17, 0x2A);

        var roles = new Dictionary<string, Color>(StringComparer.Ordinal)
        {
            ["SiphonWindowBackgroundBrush"] = Colors.Transparent,
            ["SiphonSurfaceBrush"] = background,
            ["SiphonSurfaceAltBrush"] = alt,
            ["SiphonElevatedBrush"] = elevated,
            ["SiphonBorderBrush"] = border,
            ["SiphonDividerBrush"] = divider,
            ["SiphonTextPrimaryBrush"] = textPrimary,
            ["SiphonTextSecondaryBrush"] = textSecondary,
            ["SiphonTextTertiaryBrush"] = textTertiary,
            ["SiphonAccentBrush"] = accent,
            ["SiphonAccentSoftBrush"] = WithAlpha(accent, 0x26),
            ["SiphonSuccessBrush"] = dark ? Color.FromArgb(255, 52, 211, 153) : Color.FromArgb(255, 5, 150, 105),
            ["SiphonWarningBrush"] = dark ? Color.FromArgb(255, 251, 191, 36) : Color.FromArgb(255, 217, 119, 6),
            ["SiphonErrorBrush"] = dark ? Color.FromArgb(255, 248, 113, 113) : Color.FromArgb(255, 220, 38, 38),
            ["SiphonSelectionBrush"] = WithAlpha(accent, 0x33),
            ["SiphonIconTileBrush"] = WithAlpha(accent, 0x1F),
            ["SiphonPaneBrush"] = pane,
            ["NavigationViewDefaultPaneBackground"] = pane,
            ["NavigationViewExpandedPaneBackground"] = pane
        };

        // E6：MDM 的 22 个角色逐一映射为独立 Brush 条目（角色名与
        // Sources/Siphon/MDM/ThemeSystem.swift 的 MDMRole 一致）。
        var success = dark ? Color.FromArgb(255, 52, 211, 153) : Color.FromArgb(255, 5, 150, 105);
        var warning = dark ? Color.FromArgb(255, 251, 191, 36) : Color.FromArgb(255, 217, 119, 6);
        var error = dark ? Color.FromArgb(255, 248, 113, 113) : Color.FromArgb(255, 220, 38, 38);
        var listRow = dark ? Blend(background, Colors.White, 0.02) : elevated;
        var listRowHot = dark ? Blend(background, Colors.White, 0.10) : Blend(background, accent, 0.08);
        var selection = WithAlpha(accent, 0x33);
        var buttonHot = dark ? Blend(background, Colors.White, 0.10) : elevated;
        var buttonPressed = dark ? Blend(background, Colors.White, 0.16) : alt;

        var mdmRoles = new Dictionary<string, Color>(StringComparer.Ordinal)
        {
            // 列表体系
            ["MDMRoleListBackgroundBrush"] = background,
            ["MDMRoleListRowBrush"] = listRow,
            ["MDMRoleListRowAlternateBrush"] = alt,
            ["MDMRoleListRowHotBrush"] = listRowHot,
            // 选择
            ["MDMRoleSelectionBrush"] = selection,
            ["MDMRoleSelectionFocusBrush"] = accent,
            // 文本
            ["MDMRoleCaptionBrush"] = textTertiary,
            ["MDMRoleTextBrush"] = textPrimary,
            ["MDMRoleSecondaryTextBrush"] = textSecondary,
            // 按钮体系
            ["MDMRoleButtonHotBrush"] = buttonHot,
            ["MDMRoleButtonPressedBrush"] = buttonPressed,
            ["MDMRoleDefaultButtonBorderBrush"] = accent,
            // 进度体系
            ["MDMRoleMeterFillBrush"] = success,
            ["MDMRoleProgressBarBrush"] = accent,
            // 状态
            ["MDMRoleErrorBrush"] = error,
            ["MDMRoleWarningBrush"] = warning,
            ["MDMRoleSuccessBrush"] = success,
            // 分组与字段
            ["MDMRoleTabPageBrush"] = alt,
            ["MDMRoleGroupLineBrush"] = divider,
            ["MDMRoleFieldBorderBrush"] = border,
            // 表面
            ["MDMRoleSurfaceBrush"] = background,
            ["MDMRoleSurfaceRaisedBrush"] = elevated
        };
        foreach (var (key, color) in mdmRoles)
        {
            roles[key] = color;
        }

        if (string.Equals(theme.Id, CustomThemeStore.Id, StringComparison.Ordinal) &&
            CustomThemeStore.Load() is { } custom)
        {
            foreach (var (key, hex) in custom.Roles)
            {
                if (roles.ContainsKey(key))
                {
                    roles[key] = Argb(ParseArgb(hex));
                }
            }
        }

        return roles;
    }

    private static uint ParseArgb(string hex)
    {
        var value = hex.Trim().TrimStart('#');
        try
        {
            return value.Length == 8
                ? Convert.ToUInt32(value, 16)
                : 0xFF000000 | Convert.ToUInt32(value, 16);
        }
        catch
        {
            return 0xFF151922;
        }
    }

    private static Color Argb(uint value) => Color.FromArgb(
        (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value);

    private static Color WithAlpha(Color color, byte alpha)
        => Color.FromArgb(alpha, color.R, color.G, color.B);

    private static Color Blend(Color from, Color to, double amount)
    {
        byte Mix(byte a, byte b) => (byte)Math.Clamp(a + (b - a) * amount, 0, 255);
        return Color.FromArgb(255, Mix(from.R, to.R), Mix(from.G, to.G), Mix(from.B, to.B));
    }

    /// <summary>按元素首次见到的字号为基准缩放，避免多次切换后累积放大。</summary>
    public static void ApplyScale(DependencyObject root, double scale)
    {
        Traverse(root, scale);
    }

    private static void Traverse(DependencyObject node, double scale)
    {
        switch (node)
        {
            case TextBlock textBlock:
                ScaleFont(textBlock, scale, () => textBlock.FontSize, value => textBlock.FontSize = value);
                // E5：显式设置了行高的文本按同一比例缩放（正文/标题行高建模）。
                if (double.IsFinite(textBlock.LineHeight) && textBlock.LineHeight > 0)
                {
                    ScaleFont(textBlock, scale, () => textBlock.LineHeight, value => textBlock.LineHeight = value,
                        LineHeightBaselines);
                }

                break;
            case FontIcon icon:
                ScaleFont(icon, scale, () => icon.FontSize, value => icon.FontSize = value);
                break;
        }

        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var index = 0; index < count; index++)
        {
            Traverse(VisualTreeHelper.GetChild(node, index), scale);
        }
    }

    private static void ScaleFont(DependencyObject element, double scale,
        Func<double> get, Action<double> set,
        ConditionalWeakTable<DependencyObject, FontBaseline>? table = null)
    {
        var baseline = (table ?? FontBaselines).GetOrCreateValue(element);
        if (!baseline.Captured)
        {
            baseline.Size = get();
            baseline.Captured = true;
        }

        if (scale > 0 && baseline.Size > 0)
        {
            var target = baseline.Size * scale;
            if (Math.Abs(get() - target) > 0.01)
            {
                set(target);
            }
        }
    }

    private sealed class FontBaseline
    {
        public bool Captured;
        public double Size;
    }

    private sealed class ScaleState
    {
        public double Scale = 1.0;
        public DateTime LastPass = DateTime.MinValue;
        public bool Hooked;
    }
}
