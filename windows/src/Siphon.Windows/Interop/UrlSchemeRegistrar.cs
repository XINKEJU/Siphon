using System.Runtime.InteropServices;
using Microsoft.Win32;
using Siphon.Core;

namespace Siphon.Windows.Interop;

/// <summary>
/// Shell 集成（全部写在 HKCU，无需管理员）：
/// 1. siphon:// 控制链接；
/// 2. http/https/ftp/ftps/sftp/magnet/.torrent/.metalink 的“打开方式”能力注册
///    （不抢已有默认程序，只让自己出现在系统选择列表里；magnet 无默认处理时直接接管）；
/// 3. 资源管理器右键“用 Siphon 下载”（SystemFileAssociations，不改变默认关联）；
/// 4. “发送到 → Siphon”快捷方式。
/// </summary>
internal static class UrlSchemeRegistrar
{
    private const string SchemeRoot = @"Software\Classes\siphon";
    private const string CapabilitiesRoot = @"Software\Siphon\Capabilities";
    private const string MarkerValue = "Siphon.ShellIntegration";

    // 集成方案变更时递增，旧版本写入的标记不再命中，从而补齐新增项。
    private const string IntegrationVersion = "3";

    private static readonly string[] UrlSchemes =
        { "http", "https", "ftp", "ftps", "sftp", "magnet" };

    private static readonly string[] TorrentExtensions = { ".torrent" };
    private static readonly string[] MetalinkExtensions = { ".metalink", ".meta4" };

    public static void EnsureRegistered()
    {
        try
        {
            var executable = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executable))
            {
                return;
            }

            var marker = executable + "|" + IntegrationVersion;
            using var root = Registry.CurrentUser.CreateSubKey(@"Software\Siphon");
            if (root?.GetValue(MarkerValue) as string == marker)
            {
                return;
            }

            EnsureSiphonScheme(executable);
            EnsureProgId("Siphon.Url", L10n.T("Siphon 下载链接"), executable, isUrlProtocol: true);
            EnsureProgId("Siphon.Torrent", L10n.T("Siphon 种子"), executable, isUrlProtocol: false);
            EnsureProgId("Siphon.Metalink", L10n.T("Siphon 元链接"), executable, isUrlProtocol: false);

            EnsureCapabilities(executable);
            EnsureMagnetHandler(executable);
            EnsureDefaultIfUnassigned(".torrent", "Siphon.Torrent");
            EnsureDefaultIfUnassigned(".metalink", "Siphon.Metalink");
            EnsureDefaultIfUnassigned(".meta4", "Siphon.Metalink");
            EnsureExplorerVerb(".torrent", executable);
            EnsureExplorerVerb(".metalink", executable);
            EnsureExplorerVerb(".meta4", executable);
            EnsureSendToShortcut(executable);

            root?.SetValue(MarkerValue, marker);
        }
        catch
        {
            // 注册表/COM 不可用时仅失去 Shell 集成，命令行与 siphon:// 仍可用。
        }
    }

    private static void EnsureSiphonScheme(string executable)
    {
        using var root = Registry.CurrentUser.CreateSubKey(SchemeRoot);
        if (root is null)
        {
            return;
        }

        root.SetValue(null, "URL:Siphon Control Link");
        root.SetValue("URL Protocol", "");

        using var icon = root.CreateSubKey("DefaultIcon");
        icon?.SetValue(null, $"\"{executable}\",0");

        using var commandKey = root.CreateSubKey(@"shell\open\command");
        commandKey?.SetValue(null, $"\"{executable}\" \"%1\"");
    }

    private static void EnsureProgId(string progId, string description, string executable, bool isUrlProtocol)
    {
        using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{progId}");
        if (key is null)
        {
            return;
        }

        key.SetValue(null, description);
        if (isUrlProtocol)
        {
            key.SetValue("URL Protocol", "");
        }

        using var icon = key.CreateSubKey("DefaultIcon");
        icon?.SetValue(null, $"\"{executable}\",0");

        using var commandKey = key.CreateSubKey(@"shell\open\command");
        commandKey?.SetValue(null, $"\"{executable}\" \"%1\"");
    }

    private static void EnsureCapabilities(string executable)
    {
        using var capabilities = Registry.CurrentUser.CreateSubKey(CapabilitiesRoot);
        if (capabilities is null)
        {
            return;
        }

        capabilities.SetValue("ApplicationName", "Siphon");
        capabilities.SetValue("ApplicationDescription", L10n.T("Siphon 下载管理器"));
        capabilities.SetValue("ApplicationIcon", $"\"{executable}\",0");

        using (var urls = capabilities.CreateSubKey("URLAssociations"))
        {
            if (urls is not null)
            {
                foreach (var scheme in UrlSchemes)
                {
                    urls.SetValue(scheme, "Siphon.Url");
                }

                urls.SetValue("siphon", "Siphon.Url");
            }
        }

        using (var files = capabilities.CreateSubKey("FileAssociations"))
        {
            if (files is not null)
            {
                foreach (var extension in TorrentExtensions)
                {
                    files.SetValue(extension, "Siphon.Torrent");
                }

                foreach (var extension in MetalinkExtensions)
                {
                    files.SetValue(extension, "Siphon.Metalink");
                }
            }
        }

        using var registered = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications");
        registered?.SetValue("Siphon", CapabilitiesRoot);
    }

    /// <summary>magnet 通常没有系统默认处理程序，直接写入后可被 `start magnet:...` 唤起。</summary>
    private static void EnsureMagnetHandler(string executable)
    {
        // 这里的注释与类头一致：不抢已有默认程序。qBittorrent 等会写 HKCU 的 magnet\shell\open\command，
        // 无条件覆盖会让用户的磁力链接改由 Siphon 打开——只在没有别人认领（或认领者就是自己）时才写。
        using var existing = Registry.CurrentUser.OpenSubKey(@"Software\Classes\magnet\shell\open\command");
        if (existing?.GetValue(null) is string command
            && command.Length > 0
            && command.IndexOf(executable, StringComparison.OrdinalIgnoreCase) < 0)
        {
            return;
        }

        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\magnet");
        if (key is null)
        {
            return;
        }

        key.SetValue(null, "URL:Magnet Link");
        key.SetValue("URL Protocol", "");
        using var commandKey = key.CreateSubKey(@"shell\open\command");
        commandKey?.SetValue(null, $"\"{executable}\" \"%1\"");
    }

    /// <summary>只有系统里完全没人认领该扩展名时才设为默认，避免抢走用户已有的下载器。</summary>
    private static void EnsureDefaultIfUnassigned(string extension, string progId)
    {
        if (HasAssociation(extension))
        {
            return;
        }

        using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{extension}");
        key?.SetValue(null, progId);
    }

    private static bool HasAssociation(string extension)
    {
        using var currentUser = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{extension}");
        if (!string.IsNullOrWhiteSpace(currentUser?.GetValue(null) as string))
        {
            return true;
        }

        using var machine = Registry.LocalMachine.OpenSubKey($@"Software\Classes\{extension}");
        return !string.IsNullOrWhiteSpace(machine?.GetValue(null) as string);
    }

    /// <summary>给文件类型加一个右键动词，不改变默认打开方式。</summary>
    private static void EnsureExplorerVerb(string extension, string executable)
    {
        using var verb = Registry.CurrentUser.CreateSubKey(
            $@"Software\Classes\SystemFileAssociations\{extension}\shell\SiphonDownload");
        if (verb is null)
        {
            return;
        }

        verb.SetValue(null, L10n.T("用 Siphon 下载"));
        using var icon = verb.CreateSubKey("Icon");
        icon?.SetValue(null, $"\"{executable}\",0");
        using var command = verb.CreateSubKey("command");
        command?.SetValue(null, $"\"{executable}\" \"%1\"");
    }

    /// <summary>在“发送到”菜单放一个快捷方式（已存在则不覆盖）。</summary>
    private static void EnsureSendToShortcut(string executable)
    {
        try
        {
            var sendTo = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Microsoft", "Windows", "SendTo");
            Directory.CreateDirectory(sendTo);

            var linkPath = Path.Combine(sendTo, "Siphon.lnk");
            if (File.Exists(linkPath))
            {
                return;
            }

            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
            {
                return;
            }

            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(linkPath);
            shortcut.TargetPath = executable;
            shortcut.WorkingDirectory = Path.GetDirectoryName(executable) ?? "";
            shortcut.IconLocation = executable + ",0";
            shortcut.Description = L10n.T("用 Siphon 下载");
            shortcut.Save();
        }
        catch
        {
            // COM 自动化被禁用时跳过“发送到”。
        }
    }
}