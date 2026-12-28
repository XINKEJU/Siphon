using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Siphon.Core;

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
    /// F10：最近一次电源动作失败的原因，供界面如实显示（空表示没有失败）。
    /// 睡眠/关机受组策略、电源策略与令牌特权影响，光靠返回值无法定位，所以保留具体错误。
    /// </summary>
    public static string LastPowerError { get; private set; } = "";

    /// <summary>F10：当前进程是否已提权（管理员）。仅用于诊断与提示，不作为功能前置条件。</summary>
    public static bool IsElevated
    {
        get
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// C8：让系统进入睡眠（等效「开始 → 睡眠」）。使用 PowrProf 的
    /// SetSuspendState(FALSE, FALSE, FALSE)：不禁用唤醒事件、不强制、禁用休眠路径。
    /// 调用前先启用 SeShutdownPrivilege——该特权默认存在但处于禁用状态，
    /// 不启用时部分机器会直接返回 ERROR_PRIVILEGE_NOT_HELD。
    /// 失败时返回 false，并把原因写进 <see cref="LastPowerError"/>。
    /// </summary>
    public static bool SleepNow()
    {
        LastPowerError = "";
        try
        {
            if (!TryEnablePrivilege("SeShutdownPrivilege"))
            {
                LastPowerError = L10n.T("无法启用 SeShutdownPrivilege（可能被组策略禁用）");
            }

            if (SetSuspendState(false, false, false))
            {
                return true;
            }

            var error = Marshal.GetLastWin32Error();
            LastPowerError = DescribeWin32(error, "SetSuspendState");
            Debug.WriteLine(L10n.T("请求睡眠失败：{0}", LastPowerError));
            return false;
        }
        catch (Exception ex)
        {
            LastPowerError = ex.Message;
            Debug.WriteLine(L10n.T("请求睡眠失败：{0}", ex.Message));
            return false;
        }
    }

    /// <summary>
    /// C8：30 秒后关机（shutdown /s /t 30）。期间用户可用 `shutdown /a` 取消；
    /// 返回进程是否成功启动，失败由调用方报告。会短暂等待以捕获「拒绝访问」这类立即失败。
    /// </summary>
    public static bool BeginShutdown()
    {
        LastPowerError = "";
        try
        {
            TryEnablePrivilege("SeShutdownPrivilege");

            var startInfo = new ProcessStartInfo("shutdown.exe")
            {
                CreateNoWindow = true,
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add("/s");
            startInfo.ArgumentList.Add("/t");
            startInfo.ArgumentList.Add("30");
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                LastPowerError = L10n.T("shutdown.exe 未能启动");
                return false;
            }

            // shutdown.exe 正常时立即返回 0；策略拒绝会很快以非 0 退出。
            if (process.WaitForExit(1500) && process.ExitCode != 0)
            {
                LastPowerError = process.ExitCode == 5
                    ? L10n.T("拒绝访问：当前账户没有关机权限（可能被组策略限制）")
                    : L10n.T("shutdown.exe 退出码 {0}", process.ExitCode);
                Debug.WriteLine(L10n.T("启动关机计划失败：{0}", LastPowerError));
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            LastPowerError = ex.Message;
            Debug.WriteLine(L10n.T("启动关机计划失败：{0}", ex.Message));
            return false;
        }
    }

    /// <summary>
    /// J6：休眠（Hibernate，等效「开始 → 休眠」）。与 SleepNow 同一 API，仅 hibernate=true；
    /// 系统未启用休眠（无 hiberfil.sys）时会失败并记录原因。
    /// </summary>
    public static bool HibernateNow()
    {
        LastPowerError = "";
        try
        {
            if (!TryEnablePrivilege("SeShutdownPrivilege"))
            {
                LastPowerError = L10n.T("无法启用 SeShutdownPrivilege（可能被组策略禁用）");
            }

            if (SetSuspendState(true, false, false))
            {
                return true;
            }

            var error = Marshal.GetLastWin32Error();
            LastPowerError = DescribeWin32(error, "SetSuspendState(hibernate)");
            Debug.WriteLine(L10n.T("请求休眠失败：{0}", LastPowerError));
            return false;
        }
        catch (Exception ex)
        {
            LastPowerError = ex.Message;
            Debug.WriteLine(L10n.T("请求休眠失败：{0}", ex.Message));
            return false;
        }
    }

    /// <summary>
    /// J6：挂断（Disconnect）——断开本机所有活动的 RAS 拨号/VPN 连接
    /// （rasdial 无参列出连接名，逐个 /disconnect）。没有活动连接时返回 true 并把提示写入 LastPowerError。
    /// 现代网络（以太网/Wi-Fi）不属于 RAS，不做干预；失败原因写进 <see cref="LastPowerError"/>。
    /// </summary>
    public static bool DisconnectRas()
    {
        LastPowerError = "";
        try
        {
            var names = ListRasConnections();
            if (names.Count == 0)
            {
                LastPowerError = L10n.T("没有活动的拨号/VPN 连接");
                return true;
            }

            var ok = true;
            foreach (var name in names)
            {
                var startInfo = new ProcessStartInfo("rasdial.exe")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                startInfo.ArgumentList.Add(name);
                startInfo.ArgumentList.Add("/disconnect");
                using var process = Process.Start(startInfo);
                if (process is null || (process.WaitForExit(5000) && process.ExitCode != 0))
                {
                    ok = false;
                    LastPowerError = L10n.T("断开 {0} 失败（退出码 {1}）", name, process?.ExitCode);
                }
            }

            return ok;
        }
        catch (Exception ex)
        {
            LastPowerError = ex.Message;
            return false;
        }
    }

    /// <summary>rasdial 无参运行时按行列出活动连接名（首行为标题，空行结束）。</summary>
    private static List<string> ListRasConnections()
    {
        var result = new List<string>();
        try
        {
            var startInfo = new ProcessStartInfo("rasdial.exe")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true
            };
            using var process = Process.Start(startInfo);
            if (process is null || !process.WaitForExit(3000))
            {
                return result;
            }

            var lines = process.StandardOutput.ReadToEnd().Split('\n');
            for (var i = 1; i < lines.Length; i++)
            {
                var name = lines[i].Trim();
                if (name.Length == 0 || name.Contains("命令已完成", StringComparison.Ordinal))
                {
                    break;
                }

                result.Add(name);
            }
        }
        catch
        {
            // rasdial 不存在或无 RAS 服务时视为无连接。
        }

        return result;
    }

    private static string DescribeWin32(int error, string api) => error switch
    {
        0 => L10n.T("{0} 返回失败但没有错误码（可能被电源策略拦截）", api),
        5 => L10n.T("拒绝访问：缺少关机/休眠特权"),
        1300 => L10n.T("未持有必需特权（ERROR_NOT_ALL_ASSIGNED）"),
        1314 => L10n.T("权限不足（ERROR_PRIVILEGE_NOT_HELD），可能需要以管理员身份运行"),
        _ => L10n.T("{0} 失败，Win32 错误码 {1}", api, error)
    };

    /// <summary>启用当前进程令牌里的指定特权（默认是禁用状态）。返回是否成功。</summary>
    private static bool TryEnablePrivilege(string name)
    {
        IntPtr token = IntPtr.Zero;
        var luid = new Luid();
        var tp = new TokenPrivileges();
        try
        {
            if (!OpenProcessToken(Process.GetCurrentProcess().Handle,
                    TokenAdjustPrivileges | TokenQuery, out token))
            {
                return false;
            }

            if (!LookupPrivilegeValue(null, name, ref luid))
            {
                return false;
            }

            tp.PrivilegeCount = 1;
            tp.Luid = luid;
            tp.Attributes = SePrivilegeEnabled;

            return AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero)
                   && Marshal.GetLastWin32Error() == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (token != IntPtr.Zero)
            {
                CloseHandle(token);
            }
        }
    }

    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public Luid Luid;
        public uint Attributes;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValue(string? systemName, string name, ref Luid luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
        ref TokenPrivileges newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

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
            Debug.WriteLine(L10n.T("取消关机失败：{0}", ex.Message));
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
