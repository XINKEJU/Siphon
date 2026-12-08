using Microsoft.Win32;

namespace Siphon.Windows.Interop;

/// <summary>开机启动：写入/删除 HKCU 的 Run 项，参数 /startup 让应用静默进入托盘。</summary>
internal static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Siphon";

    public static bool IsEnabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey);
                return key?.GetValue(ValueName) is string value && value.Length > 0;
            }
            catch
            {
                return false;
            }
        }
    }

    public static void SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (key is null)
            {
                return;
            }

            if (enabled)
            {
                var executable = Environment.ProcessPath ?? "";
                if (executable.Length == 0)
                {
                    return;
                }

                key.SetValue(ValueName, $"\"{executable}\" /startup");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // 注册表被策略限制时保持静默；托盘菜单项会维持原状态。
        }
    }
}