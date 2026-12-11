using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace Siphon.Windows.Interop;

/// <summary>
/// 按 DIP（逻辑像素）设置窗口尺寸，并把窗口摆进显示器工作区。
///
/// 尺寸：直接用 <see cref="AppWindow.Resize"/> 在非 100% 缩放下会再折一次 DPI：
/// 实测 125% 环境下请求 860×640 只得到 660×492（正好乘了 96/125），
/// 设置页因此被裁切、导航项挤不下。这里改用 SetWindowPos 按物理像素设置；
/// 缩放系数取自 XamlRoot.RasterizationScale，它是布局真正使用的比例。
/// 窗口构造时句柄还没有关联显示器，GetDpiForWindow 会返回 96，所以要在内容 Loaded 之后校正一次。
///
/// 位置：WinUI 3 新建窗口默认落在 (0,0)。任务栏停靠在屏幕顶部时（工作区 top=42），
/// 标题栏（约 29px @125%）整条被任务栏盖住，鼠标按下去命中的是任务栏，
/// 于是窗口「拖不动」。这里统一按工作区（已排除任务栏）夹取坐标：
/// 既保证标题栏可点，也保证窗口不会跑到屏幕外。
/// </summary>
internal static class WindowSizing
{
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint MonitorDefaultToNearest = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(
        IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Point point, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

    /// <summary>构造期先摆一次，内容加载后按真实缩放再校正一次。</summary>
    /// <param name="owner">参照窗口：居中于它，并用它所在的显示器工作区；为空则居中于工作区。</param>
    public static void Apply(Window window, int widthDips, int heightDips, Window? owner = null)
    {
        // 顺带把图标挂上：所有走这条路径的窗口（设置 / 预览 / 任务进度 / 小窗）都需要，
        // 否则任务栏与 Alt+Tab 里显示的是 Windows 的通用占位图标。
        WindowIcon.Apply(window);

        Place(window, owner, widthDips, heightDips, CurrentScale(window), center: true);

        if (window.Content is not FrameworkElement anchor)
        {
            return;
        }

        void OnLoaded(object sender, RoutedEventArgs e)
        {
            anchor.Loaded -= OnLoaded;
            var scale = anchor.XamlRoot?.RasterizationScale ?? CurrentScale(window);
            // 第二次只校正尺寸并把窗口拉回工作区，不重新居中——用户此时可能已经挪过窗口。
            Place(window, owner, widthDips, heightDips, scale, center: false);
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

            // 构造期窗口还没落到显示器上，GetDpiForWindow 会给 96（100%）；
            // 这时按它算出来的尺寸会明显偏小（125% 下 1280 DIP 只得到 1280 物理像素）。
            // 退回窗口所在显示器的有效 DPI，首次摆放就是对的，不需要启动后再跳一次。
            if (dpi <= 96)
            {
                var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
                if (monitor != IntPtr.Zero
                    && GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0
                    && dpiX > 96)
                {
                    dpi = dpiX;
                }
            }

            return dpi > 0 ? dpi / 96.0 : 1.0;
        }
        catch
        {
            return 1.0;
        }
    }

    /// <summary>窗口当前的 DPI 缩放系数（96 DPI 为 1.0）；构造期句柄未关联显示器时可能是 1.0。</summary>
    public static double ScaleOf(Window window) => CurrentScale(window);

    /// <summary>
    /// 限制窗口的最小尺寸（DIP）。窗口构造期 DPI 还没就绪，调用方应在内容 Loaded 后再校正一次。
    /// </summary>
    public static void SetMinimumSize(Window window, int minWidthDips, int minHeightDips)
    {
        try
        {
            if (window.AppWindow.Presenter is not OverlappedPresenter presenter)
            {
                return;
            }

            var scale = CurrentScale(window);
            presenter.PreferredMinimumWidth = (int)Math.Round(minWidthDips * scale);
            presenter.PreferredMinimumHeight = (int)Math.Round(minHeightDips * scale);
        }
        catch
        {
            // 窗口已关闭或演示器不支持时忽略。
        }
    }

    /// <summary>
    /// 按物理像素恢复上次保存的窗口矩形，并把窗口夹回它所在显示器的工作区。
    /// 返回 false 表示这份矩形不可用（尺寸过小，或整块落在屏幕外），调用方应改用默认尺寸。
    /// </summary>
    public static bool RestoreBounds(
        Window window, int x, int y, int width, int height, int minWidth, int minHeight)
    {
        if (width < minWidth || height < minHeight)
        {
            return false;
        }

        try
        {
            var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(window.AppWindow.Id);
            if (hwnd == IntPtr.Zero)
            {
                return false;
            }

            var monitor = MonitorFromPoint(
                new Point { X = x + width / 2, Y = y + height / 2 }, MonitorDefaultToNearest);
            if (monitor == IntPtr.Zero)
            {
                return false;
            }

            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(monitor, ref info))
            {
                return false;
            }

            var work = info.Work;
            var workWidth = work.Right - work.Left;
            var workHeight = work.Bottom - work.Top;
            if (workWidth <= 200 || workHeight <= 200)
            {
                return false;
            }

            // 整块落在工作区之外（外接屏拔掉、分辨率改小）时放弃恢复，避免窗口看不见。
            if (x + width <= work.Left || x >= work.Right || y + height <= work.Top || y >= work.Bottom)
            {
                return false;
            }

            width = Math.Min(width, workWidth);
            height = Math.Min(height, workHeight);
            x = Math.Clamp(x, work.Left, Math.Max(work.Left, work.Right - width));
            y = Math.Clamp(y, work.Top, Math.Max(work.Top, work.Bottom - height));

            return SetWindowPos(hwnd, IntPtr.Zero, x, y, width, height, SwpNoZOrder | SwpNoActivate);
        }
        catch
        {
            return false;
        }
    }

    private static void Place(
        Window window, Window? owner, int widthDips, int heightDips, double scale, bool center)
    {
        var width = (int)Math.Round(widthDips * scale);
        var height = (int)Math.Round(heightDips * scale);

        try
        {
            var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(window.AppWindow.Id);
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var ownerHwnd = owner is null ? IntPtr.Zero : HwndOf(owner);
            var work = WorkArea(ownerHwnd != IntPtr.Zero ? ownerHwnd : hwnd);
            var hasWork = work.Right - work.Left > 200 && work.Bottom - work.Top > 200;

            if (hasWork)
            {
                width = Math.Min(width, work.Right - work.Left);
                height = Math.Min(height, work.Bottom - work.Top);
            }

            int x;
            int y;

            if (center && ownerHwnd != IntPtr.Zero && GetWindowRect(ownerHwnd, out var ownerRect))
            {
                x = ownerRect.Left + ((ownerRect.Right - ownerRect.Left) - width) / 2;
                y = ownerRect.Top + ((ownerRect.Bottom - ownerRect.Top) - height) / 2;
            }
            else if (center && hasWork)
            {
                x = work.Left + ((work.Right - work.Left) - width) / 2;
                y = work.Top + ((work.Bottom - work.Top) - height) / 2;
            }
            else if (GetWindowRect(hwnd, out var current))
            {
                x = current.Left;
                y = current.Top;
            }
            else
            {
                x = 0;
                y = 0;
            }

            if (hasWork)
            {
                // 夹进工作区：标题栏不会被顶部任务栏吃掉，窗口也不会落到屏幕外。
                x = Math.Clamp(x, work.Left, Math.Max(work.Left, work.Right - width));
                y = Math.Clamp(y, work.Top, Math.Max(work.Top, work.Bottom - height));
            }

            if (SetWindowPos(hwnd, IntPtr.Zero, x, y, width, height, SwpNoZOrder | SwpNoActivate))
            {
                return;
            }
        }
        catch
        {
            // 句柄还没就绪时走回退路径。
        }

        try
        {
            window.AppWindow.Resize(new SizeInt32(widthDips, heightDips));
        }
        catch
        {
            // 极端情况下窗口已关闭，忽略。
        }
    }

    private static IntPtr HwndOf(Window window)
    {
        try
        {
            return Microsoft.UI.Win32Interop.GetWindowFromWindowId(window.AppWindow.Id);
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private static Rect WorkArea(IntPtr hwnd)
    {
        try
        {
            var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
            {
                return info.Work;
            }
        }
        catch
        {
            // 拿不到工作区时退回 0，调用方会跳过夹取。
        }

        return default;
    }
}
