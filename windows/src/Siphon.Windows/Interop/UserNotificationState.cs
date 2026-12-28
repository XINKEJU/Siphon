using System.Runtime.InteropServices;

namespace Siphon.Windows.Interop;

/// <summary>
/// A18：读取 Windows 的用户通知状态。用户正在播放（全屏 D3D）、运行演示或处于"忙碌"时，
/// 应用自己的弹窗（下载小窗、进度窗）先等一等，等状态解除再弹——系统气泡通知由 Windows 自己处理。
/// </summary>
internal static class UserNotificationState
{
    private const int QUNS_BUSY = 2;
    private const int QUNS_RUNNING_D3D_FULL_SCREEN = 3;
    private const int QUNS_PRESENTATION_MODE = 4;
    private const int S_OK = 0;

    /// <summary>现在是否应当暂缓弹窗。查询失败时返回 false：宁可多弹一个窗，也不让"等一等"变成永远不弹。</summary>
    public static bool ShouldHoldPopups()
    {
        try
        {
            var hr = SHQueryUserNotificationState(out var state);
            return hr == S_OK && state is QUNS_BUSY or QUNS_RUNNING_D3D_FULL_SCREEN or QUNS_PRESENTATION_MODE;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);
}
