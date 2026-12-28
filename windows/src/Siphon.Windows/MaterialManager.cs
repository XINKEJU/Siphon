using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;
using Siphon.Core;

namespace Siphon.Windows;

/// <summary>
/// E9：窗口材质。macOS 26 的 Liquid Glass 由系统合成器做实时折射与镜面高光，
/// Windows 没有等价 API（Mica/Acrylic 只做背景模糊与色调），因此这里提供最接近的近似：
/// <list type="bullet">
/// <item><c>mica</c>：Windows 11 桌面材质，默认。</item>
/// <item><c>acrylic</c>：亚克力，模糊更强、可透出桌面。</item>
/// <item><c>glass</c>：亚克力打底 + 自绘高光叠层（顶部斜向白色渐变 + 细边高光），
/// 视觉上接近 Liquid Glass 的「玻璃片」观感，但没有折射/透镜效果。</item>
/// <item><c>solid</c>：关闭系统材质，纯色背景（省电/远程桌面友好）。</item>
/// </list>
/// 任何一步失败都静默回退，不让材质问题影响窗口可用性。
/// </summary>
internal static class MaterialManager
{
    private const string GlassOverlayName = "SiphonGlassHighlight";

    public static string Normalize(string? material) => material?.Trim().ToLowerInvariant() switch
    {
        "acrylic" => "acrylic",
        "glass" => "glass",
        "solid" => "solid",
        _ => "mica"
    };

    public static string DisplayName(string? material) => Normalize(material) switch
    {
        "acrylic" => L10n.T("亚克力（Acrylic）"),
        "glass" => L10n.T("玻璃（近似 Liquid Glass）"),
        "solid" => L10n.T("纯色（Solid）"),
        _ => L10n.T("云母（Mica）")
    };

    /// <summary>按配置应用材质；<paramref name="root"/> 用于挂高光叠层，可为空。</summary>
    public static void Apply(Window window, Panel? root, string? material)
    {
        var mode = Normalize(material);
        RemoveOverlay(root);

        try
        {
            switch (mode)
            {
                case "solid":
                    window.SystemBackdrop = null;
                    break;
                case "acrylic":
                    window.SystemBackdrop = TryCreateAcrylic() ?? TryCreateMica();
                    break;
                case "glass":
                    window.SystemBackdrop = TryCreateAcrylic() ?? TryCreateMica();
                    AddOverlay(root);
                    break;
                default:
                    window.SystemBackdrop = TryCreateMica() ?? TryCreateAcrylic();
                    break;
            }
        }
        catch
        {
            // 系统材质不可用（旧系统 / 远程会话 / 禁用透明效果）时保持纯色背景。
        }

        ApplyTint(window, mode);
    }

    /// <summary>glass 模式下让标题栏按钮也跟随透明，避免出现色块断层。</summary>
    private static void ApplyTint(Window window, string mode)
    {
        try
        {
            var titleBar = window.AppWindow?.TitleBar;
            if (titleBar is null)
            {
                return;
            }

            titleBar.ButtonBackgroundColor = Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        }
        catch
        {
            // 忽略：部分窗口类型没有标题栏。
        }
    }

    private static SystemBackdrop? TryCreateMica()
    {
        try
        {
            return new MicaBackdrop { Kind = MicaKind.BaseAlt };
        }
        catch
        {
            try
            {
                return new MicaBackdrop();
            }
            catch
            {
                return null;
            }
        }
    }

    private static SystemBackdrop? TryCreateAcrylic()
    {
        try
        {
            return new DesktopAcrylicBackdrop();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 高光叠层：左上到右下的一道白色渐变 + 顶部 1px 亮边，模拟玻璃表面的镜面反射。
    /// 置于内容之下（索引 0）且不参与命中测试，不影响任何交互。
    /// </summary>
    private static void AddOverlay(Panel? root)
    {
        if (root is null)
        {
            return;
        }

        var isLight = false;
        try
        {
            isLight = new UISettings().GetColorValue(UIColorType.Background).R > 128;
        }
        catch
        {
            // 取不到系统主题就按深色处理。
        }

        var highlight = isLight ? Colors.White : Colors.White;
        var brush = new LinearGradientBrush
        {
            StartPoint = new global::Windows.Foundation.Point(0, 0),
            EndPoint = new global::Windows.Foundation.Point(1, 1)
        };
        brush.GradientStops.Add(new GradientStop
        {
            Color = Color.FromArgb((byte)(isLight ? 90 : 46), highlight.R, highlight.G, highlight.B),
            Offset = 0
        });
        brush.GradientStops.Add(new GradientStop
        {
            Color = Color.FromArgb(0, highlight.R, highlight.G, highlight.B),
            Offset = 0.55
        });

        var overlay = new Border
        {
            Name = GlassOverlayName,
            Background = brush,
            BorderBrush = new SolidColorBrush(Color.FromArgb((byte)(isLight ? 60 : 32), 255, 255, 255)),
            BorderThickness = new Thickness(0, 1, 0, 0),
            IsHitTestVisible = false
        };

        root.Children.Insert(0, overlay);
    }

    private static void RemoveOverlay(Panel? root)
    {
        if (root is null)
        {
            return;
        }

        for (var i = root.Children.Count - 1; i >= 0; i--)
        {
            if (root.Children[i] is FrameworkElement { Name: GlassOverlayName })
            {
                root.Children.RemoveAt(i);
            }
        }
    }
}
