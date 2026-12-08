using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace Siphon.Windows.Interop;

/// <summary>
/// 按 DIP（逻辑像素）设置窗口尺寸。
///
/// 直接用 <see cref="AppWindow.Resize"/> 在非 100% 缩放下会再折一次 DPI：
/// 实测 125% 环境下请求 860×640 只得到 660×492（正好乘了 96/125），
/// 设置页因此被裁切、导航项挤不下。
///
/// 这里改用 SetWindowPos 按物理像素设置；缩放系数取自 XamlRoot.RasterizationScale，
/// 它是布局真正使用的比例。窗口构造时句柄还没有关联显示器，GetDpiForWindow 会返回 96，
/// 所以要在内容 Loaded 之后校正一次。
/// </summary>
internal static class WindowSizing
{
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(
        IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    /// <summary>构造期先设一次，内容加载后按真实缩放再校正一次。</summary>
    public static void Apply(Window window, int widthDips, int heightDips)
    {
        Resize(window, widthDips, heightDips, CurrentScale(window));

        if (window.Content is not FrameworkElement anchor)
        {
            return;
        }

        void OnLoaded(object sender, RoutedEventArgs e)
        {
            anchor.Loaded -= OnLoaded;
            var scale = anchor.XamlRoot?.RasterizationScale ?? CurrentScale(window);
            Resize(window, widthDips, heightDips, scale);
        }

        if (anchor.IsLoaded)
        {
            OnLoaded(anchor, new RoutedEventArgs());
        }
        else
        {
            anchor.Loaded += OnLoaded;
        }
    }

    private static double CurrentScale(Window window)
    {
        try
        {
            var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(window.AppWindow.Id);
            var dpi = GetDpiForWindow(hwnd);
            return dpi > 0 ? dpi / 96.0 : 1.0;
        }
        catch
        {
            return 1.0;
        }
    }

    private static void Resize(Window window, int widthDips, int heightDips, double scale)
    {
        try
        {
            var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(window.AppWindow.Id);
            var width = (int)Math.Round(widthDips * scale);
            var height = (int)Math.Round(heightDips * scale);
            if (SetWindowPos(hwnd, IntPtr.Zero, 0, 0, width, height, SwpNoZOrder | SwpNoActivate))
            {
                return;
            }
        }
        catch
        {
            // 句柄还没就绪时走回退路径。
        }

        window.AppWindow.Resize(new global::Windows.Graphics.SizeInt32(widthDips, heightDips));
    }
}
