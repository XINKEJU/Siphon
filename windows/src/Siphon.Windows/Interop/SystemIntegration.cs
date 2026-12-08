using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Siphon.Windows.Interop;

/// <summary>
/// 系统级小能力：下载中阻止系统休眠（C11）、完成提示音（C9）与
/// 完成动作的睡眠 / 关机（C8）。
/// </summary>
internal static class SystemIntegration
{
    private const uint ES_CONTINUOUS = 0x80000000;
    private const uint ES_SYSTEM_REQUIRED = 0x00000001;

    public const uint MessageBeepOk = 0x00000000;             // MB_OK
    public const uint MessageBeepIconHand = 0x00000010;       // MB_ICONHAND
    public const uint MessageBeepIconAsterisk = 0x00000040;   // MB_ICONASTERISK
    public const uint MessageBeepIconInformation = 0x00000040; // MB_ICONINFORMATION

    private static bool _awake;

    /// <summary>只在状态切换时调用 API，避免每次状态栏刷新都重复设置。</summary>
    public static void KeepAwake(bool keepAwake)
    {
        if (_awake == keepAwake)
        {
            return;
        }

        _awake = keepAwake;
        try
        {
            SetThreadExecutionState(ES_CONTINUOUS | (keepAwake ? ES_SYSTEM_REQUIRED : 0));
        }
        catch
        {
            // 老系统或受限环境忽略。
        }
    }

    public static void Beep()
    {
        try
        {
            MessageBeep(0xFFFFFFFF);
        }
        catch
        {
            // 无音频设备时忽略。
        }
    }

    /// <summary>供事件音效回退使用的可区分系统提示音。</summary>
    public static void MessageBeep(uint type)
    {
        if (!NativeMessageBeep(type))
        {
            Beep();
        }
    }

    /// <summary>
    /// C8：让系统进入睡眠（等效「开始 → 睡眠」）。使用 PowrProf 的
    /// SetSuspendState(FALSE, FALSE, FALSE)：不禁用唤醒事件、不强制、禁用休眠路径。
    /// 失败时返回 false，由调用方在界面上如实报告。
    /// </summary>
    public static bool SleepNow()
    {
        try
        {
            return SetSuspendState(false, false, false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"请求睡眠失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// C8：30 秒后关机（shutdown /s /t 30）。期间用户可用 `shutdown /a` 取消；
    /// 返回进程是否成功启动，失败由调用方报告。
    /// </summary>
    public static bool BeginShutdown()
    {
        try
        {
            var startInfo = new ProcessStartInfo("shutdown.exe");
            startInfo.ArgumentList.Add("/s");
            startInfo.ArgumentList.Add("/t");
            startInfo.ArgumentList.Add("30");
            var process = Process.Start(startInfo);
            return process is not null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"启动关机计划失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>取消已计划的关机（shutdown /a）。返回是否成功。</summary>
    public static bool CancelShutdown()
    {
        try
        {
            var startInfo = new ProcessStartInfo("shutdown.exe");
            startInfo.ArgumentList.Add("/a");
            var process = Process.Start(startInfo);
            return process is not null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"取消关机失败：{ex.Message}");
            return false;
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    [DllImport("user32.dll")]
    private static extern bool NativeMessageBeep(uint type);

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);
}
