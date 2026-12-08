using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace Siphon.Windows.Interop;

/// <summary>
/// 给窗口设置图标。
///
/// WinUI 3 的窗口类（WinUIDesktopWin32WindowClass）默认不带图标，unpackaged 应用即使
/// 在 csproj 里配了 <c>ApplicationIcon</c>（apphost 里有图标资源），任务栏按钮仍然会
/// 退回 Windows 的通用「窗口占位」图标——实测任务栏上显示的是一个蓝色小窗口图形，
/// 而不是 Siphon 的下载箭头。这里显式走两条路径：
/// 1. <c>AppWindow.SetIcon</c>：WindowsAppSDK 的正规入口，任务栏 / Alt+Tab / 任务视图都读它；
/// 2. <c>WM_SETICON</c>（16 与 32 两档）：部分 shell 路径（缩略图、旧的窗口列表）仍读它。
/// 任何一步失败都静默降级，不影响窗口显示。
/// </summary>
internal static class WindowIcon
{
    private const int WmSetIcon = 0x0080;
    private const int IconSmall = 0;
    private const int IconBig = 1;
    private const uint ImageIcon = 1;
    private const uint LoadFromFile = 0x00000010;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImage(
        IntPtr hinst, string name, uint type, int cx, int cy, uint load);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    /// <summary>给窗口套上 Assets 下的图标；默认用应用主图标。</summary>
    public static void Apply(Window window, string fileName = "AppIcon.ico")
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
            if (!File.Exists(path))
            {
                return;
            }

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            window.AppWindow.SetIcon(path);

            // 句柄交给窗口后由系统持有，这里不 DestroyIcon，避免窗口还在用时被回收。
            var small = LoadImage(IntPtr.Zero, path, ImageIcon, 16, 16, LoadFromFile);
            if (small != IntPtr.Zero)
            {
                SendMessage(hwnd, WmSetIcon, IconSmall, small);
            }

            var big = LoadImage(IntPtr.Zero, path, ImageIcon, 32, 32, LoadFromFile);
            if (big != IntPtr.Zero)
            {
                SendMessage(hwnd, WmSetIcon, IconBig, big);
            }
        }
        catch
        {
            // 图标属于外观增强，失败时保持系统默认图标。
        }
    }
}
