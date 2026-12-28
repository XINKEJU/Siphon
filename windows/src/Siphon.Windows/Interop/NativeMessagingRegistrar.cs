using System.Text;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using Siphon.Core;

namespace Siphon.Windows.Interop;

/// <summary>
/// 浏览器接管的第一环：把 Native Messaging 宿主 <c>com.xinkeju.siphon</c> 注册给本机
/// 已安装的浏览器（全部写 HKCU，无需管理员）。
///
/// macOS 侧由 <c>NativeMessagingHostInstaller</c> 在启动时自愈；Windows 此前只有
/// <c>windows/scripts/register-native-messaging.ps1</c> 手动脚本，加上 MSI 里默认关闭的
/// <c>NATIVE_MESSAGING</c> 组件，结果是「装了桌面端但浏览器扩展连不上网关」，
/// 扩展只能退回需要手动粘贴令牌的 HTTP 通道，接管必然失效。
///
/// Windows 上浏览器不读目录里的清单，而是读注册表：
/// <c>HKCU\Software\&lt;厂商&gt;\NativeMessagingHosts\com.xinkeju.siphon</c> 的默认值指向清单文件。
/// 清单本身写到 <see cref="SiphonPaths.NativeMessagingDir"/>，<c>path</c> 一律写绝对路径
/// （Firefox 不接受相对路径），文件用无 BOM 的 UTF-8。
/// </summary>
internal static class NativeMessagingRegistrar
{
    public const string HostName = "com.xinkeju.siphon";

    /// <summary>由扩展 <c>manifest.json</c> 的 <c>key</c> 钉死的 Chromium 扩展 ID。</summary>
    public const string ChromiumExtensionId = "miekohmodiedgbojhghdcjpoejfgjonl";

    /// <summary>
    /// K19：Edge Add-ons / Opera 等其他商店自派的扩展 ID（商店上架后由 Partner Center
    /// 颁发，与 Chrome 商店 ID 不同）。占位值不满足 Chromium ID 格式，不进白名单；
    /// 上架后把真实 ID 填进来即可生效。
    /// </summary>
    public const string EdgeStoreExtensionId = "EDGE_ADDONS_ID_PENDING";

    /// <summary>其他商店占位 ID 列表；与 MDM OTHER_STORE_IDS 同口径。</summary>
    private static readonly string[] OtherStoreExtensionIds = [EdgeStoreExtensionId];

    /// <summary>Chromium 扩展 ID 格式：32 个 a–p 字母（manifest key 哈希）。</summary>
    public static bool IsValidChromiumId(string? id) =>
        id is { Length: 32 } && id.All(ch => ch is >= 'a' and <= 'p');

    /// <summary>Native host 清单允许的全部 Chromium 扩展 ID（本体的 + 各商店的）。</summary>
    private static string[] ChromiumAllowedIds() =>
        new[] { ChromiumExtensionId }
            .Concat(OtherStoreExtensionIds.Where(IsValidChromiumId))
            .ToArray();

    /// <summary>Firefox 系用的附加组件 ID（<c>browser_specific_settings.gecko.id</c>）。</summary>
    public const string FirefoxExtensionId = "siphon-connector@inkeju.com";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };

    /// <summary>一个 Siphon 可以接管的浏览器。</summary>
    /// <param name="Id">稳定标识，仅用于日志与界面。</param>
    /// <param name="Name">展示名。</param>
    /// <param name="Gecko">true 表示 Firefox 系，清单用 <c>allowed_extensions</c>。</param>
    /// <param name="RegistryRoots">HKCU 下的 <c>NativeMessagingHosts</c> 键（不含宿主名）。</param>
    /// <param name="DetectPaths">用于判断浏览器是否安装的路径，支持环境变量。</param>
    public sealed record Browser(
        string Id,
        string Name,
        bool Gecko,
        string[] RegistryRoots,
        string[] DetectPaths);

    /// <summary>一个浏览器的注册结果。</summary>
    /// <param name="Browser">浏览器。</param>
    /// <param name="ManifestPath">清单文件绝对路径。</param>
    /// <param name="RegistryKey">写入的注册表键（HKCU 相对路径）。</param>
    /// <param name="Changed">本次是否真的改写了清单或注册表。</param>
    public sealed record Registration(Browser Browser, string ManifestPath, string RegistryKey, bool Changed);

    public static string ChromiumManifestPath => Path.Combine(SiphonPaths.NativeMessagingDir, HostName + ".json");

    public static string FirefoxManifestPath =>
        Path.Combine(SiphonPaths.NativeMessagingDir, HostName + ".firefox.json");

    /// <summary>受支持的浏览器全集（不论是否安装）。</summary>
    public static IReadOnlyList<Browser> Browsers { get; } = new[]
    {
        new Browser("chrome", "Google Chrome", false,
            new[] { @"Software\Google\Chrome\NativeMessagingHosts" },
            new[]
            {
                @"%LOCALAPPDATA%\Google\Chrome\User Data",
                @"%PROGRAMFILES%\Google\Chrome\Application\chrome.exe",
                @"%PROGRAMFILES(X86)%\Google\Chrome\Application\chrome.exe"
            }),
        new Browser("chrome-beta", "Google Chrome Beta", false,
            new[] { @"Software\Google\Chrome Beta\NativeMessagingHosts" },
            new[]
            {
                @"%LOCALAPPDATA%\Google\Chrome Beta\User Data",
                @"%PROGRAMFILES%\Google\Chrome Beta\Application\chrome.exe",
                @"%PROGRAMFILES(X86)%\Google\Chrome Beta\Application\chrome.exe"
            }),
        new Browser("chrome-canary", "Google Chrome Canary", false,
            new[] { @"Software\Google\Chrome Canary\NativeMessagingHosts" },
            new[]
            {
                @"%LOCALAPPDATA%\Google\Chrome Canary\User Data",
                @"%LOCALAPPDATA%\Google\Chrome SxS\Application\chrome.exe"
            }),
        new Browser("edge", "Microsoft Edge", false,
            new[] { @"Software\Microsoft\Edge\NativeMessagingHosts" },
            new[]
            {
                @"%LOCALAPPDATA%\Microsoft\Edge\User Data",
                @"%PROGRAMFILES(X86)%\Microsoft\Edge\Application\msedge.exe",
                @"%PROGRAMFILES%\Microsoft\Edge\Application\msedge.exe"
            }),
        new Browser("brave", "Brave", false,
            new[]
            {
                @"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts",
                @"Software\Google\Chrome\NativeMessagingHosts"
            },
            new[]
            {
                @"%LOCALAPPDATA%\BraveSoftware\Brave-Browser\User Data",
                @"%PROGRAMFILES%\BraveSoftware\Brave-Browser\Application\brave.exe",
                @"%PROGRAMFILES(X86)%\BraveSoftware\Brave-Browser\Application\brave.exe"
            }),
        new Browser("chromium", "Chromium", false,
            new[] { @"Software\Chromium\NativeMessagingHosts" },
            new[] { @"%LOCALAPPDATA%\Chromium\User Data" }),
        new Browser("vivaldi", "Vivaldi", false,
            new[] { @"Software\Vivaldi\NativeMessagingHosts" },
            new[]
            {
                @"%LOCALAPPDATA%\Vivaldi\User Data",
                @"%PROGRAMFILES%\Vivaldi\Application\vivaldi.exe"
            }),
        new Browser("opera", "Opera", false,
            new[] { @"Software\Opera Software\NativeMessagingHosts" },
            new[]
            {
                @"%APPDATA%\Opera Software\Opera Stable",
                @"%LOCALAPPDATA%\Programs\Opera"
            }),
        new Browser("firefox", "Firefox", true,
            new[] { @"Software\Mozilla\NativeMessagingHosts" },
            new[]
            {
                @"%APPDATA%\Mozilla\Firefox\Profiles",
                @"%PROGRAMFILES%\Mozilla Firefox\firefox.exe",
                @"%PROGRAMFILES(X86)%\Mozilla Firefox\firefox.exe"
            }),
        new Browser("zen", "Zen", true,
            new[] { @"Software\Zen\NativeMessagingHosts", @"Software\Mozilla\NativeMessagingHosts" },
            new[] { @"%APPDATA%\zen", @"%LOCALAPPDATA%\Zen" }),
        new Browser("librewolf", "LibreWolf", true,
            new[] { @"Software\LibreWolf\NativeMessagingHosts", @"Software\Mozilla\NativeMessagingHosts" },
            new[] { @"%APPDATA%\librewolf", @"%LOCALAPPDATA%\LibreWolf" }),
        new Browser("waterfox", "Waterfox", true,
            new[] { @"Software\Waterfox\NativeMessagingHosts", @"Software\Mozilla\NativeMessagingHosts" },
            new[] { @"%APPDATA%\Waterfox", @"%LOCALAPPDATA%\Waterfox" })
    };

    /// <summary>本机已安装的浏览器。</summary>
    public static IReadOnlyList<Browser> InstalledBrowsers() =>
        Browsers.Where(IsInstalled).ToList();

    /// <summary>网关可执行文件（<c>Siphon.BrowserHost.exe</c>）的绝对路径。</summary>
    public static string? GatewayPath()
    {
        var direct = Path.Combine(AppContext.BaseDirectory, "Siphon.BrowserHost.exe");
        if (File.Exists(direct))
        {
            return direct;
        }

        // 开发树：应用输出在 windows/src/Siphon.Windows/bin/...，网关在 windows/src/Siphon.BrowserHost/bin。
        // 安装版两者同级（MSI 同时 harvest 两个发布目录），上面的直接命中即可。
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 8 && dir is not null; depth++)
        {
            foreach (var relative in new[]
                     {
                         Path.Combine("src", "Siphon.BrowserHost", "bin"),
                         Path.Combine("Siphon.BrowserHost", "bin")
                     })
            {
                var bin = Path.Combine(dir.FullName, relative);
                if (!Directory.Exists(bin))
                {
                    continue;
                }

                var found = Directory
                    .EnumerateFiles(bin, "Siphon.BrowserHost.exe", SearchOption.AllDirectories)
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
                if (found is not null)
                {
                    return found;
                }
            }

            dir = dir.Parent;
        }

        return null;
    }

    /// <summary>
    /// 启动自愈：给已安装的浏览器写清单 + 注册表。幂等，内容没变就不动文件
    /// （浏览器会缓存清单，无谓改写只会让扩展连接闪断）。
    /// </summary>
    public static IReadOnlyList<Registration> EnsureRegistered()
    {
        var results = new List<Registration>();
        try
        {
            var gateway = GatewayPath();
            if (gateway is null)
            {
                SiphonLog.Warn(L10n.T("浏览器接管：未找到 Siphon.BrowserHost.exe，跳过原生网关注册"));
                return results;
            }

            Directory.CreateDirectory(SiphonPaths.NativeMessagingDir);
            var chromiumWritten = WriteIfChanged(ChromiumManifestPath, BuildManifest(gateway, gecko: false));
            var firefoxWritten = WriteIfChanged(FirefoxManifestPath, BuildManifest(gateway, gecko: true));

            foreach (var browser in InstalledBrowsers())
            {
                var manifest = browser.Gecko ? FirefoxManifestPath : ChromiumManifestPath;
                var manifestChanged = browser.Gecko ? firefoxWritten : chromiumWritten;

                foreach (var root in browser.RegistryRoots)
                {
                    var key = root + "\\" + HostName;
                    var registryChanged = EnsureRegistryValue(key, manifest);
                    results.Add(new Registration(browser, manifest, key, manifestChanged || registryChanged));
                }
            }

            if (results.Count == 0)
            {
                SiphonLog.Info(L10n.T("浏览器接管：未检测到已安装的受支持浏览器"));
            }
            else if (results.Any(r => r.Changed))
            {
                SiphonLog.Info(L10n.T("浏览器接管：已更新 {0} 项原生网关注册", results.Count(r => r.Changed)));
            }
        }
        catch (Exception ex)
        {
            // 注册表/文件系统不可用时只是失去浏览器接管，其余功能照常。
            SiphonLog.Exception(L10n.T("浏览器接管：原生网关注册失败"), ex);
        }

        return results;
    }

    /// <summary>移除所有由 Siphon 写入的注册表项与清单（卸载或排障时用）。</summary>
    public static void Unregister()
    {
        try
        {
            foreach (var browser in Browsers)
            {
                foreach (var root in browser.RegistryRoots)
                {
                    var key = root + "\\" + HostName;
                    using var parent = Registry.CurrentUser.OpenSubKey(root);
                    if (parent?.OpenSubKey(HostName) is not null)
                    {
                        parent.DeleteSubKeyTree(HostName, throwOnMissingSubKey: false);
                    }

                    _ = key;
                }
            }

            foreach (var manifest in new[] { ChromiumManifestPath, FirefoxManifestPath })
            {
                if (File.Exists(manifest))
                {
                    File.Delete(manifest);
                }
            }
        }
        catch (Exception ex)
        {
            SiphonLog.Exception(L10n.T("浏览器接管：移除原生网关注册失败"), ex);
        }
    }

    /// <summary>给「设置 → 集成」用的状态摘要。</summary>
    public static string Describe()
    {
        var gateway = GatewayPath();
        var installed = InstalledBrowsers();

        if (gateway is null)
        {
            return L10n.T("未找到 Siphon.BrowserHost.exe，无法注册浏览器接管。");
        }

        if (installed.Count == 0)
        {
            return L10n.T("未检测到受支持的浏览器（Chrome / Edge / Brave / Chromium / Vivaldi / Opera / Firefox 系）。");
        }

        var builder = new StringBuilder();
        builder.AppendLine(L10n.T("已注册浏览器：{0}", string.Join("、", installed.Select(b => b.Name))));
        builder.AppendLine(L10n.T("网关：{0}", gateway));
        builder.AppendLine(L10n.T("Chromium 清单：{0}", ChromiumManifestPath));
        builder.AppendLine(L10n.T("Firefox 清单：{0}", FirefoxManifestPath));
        builder.Append(L10n.T("白名单扩展 ID：{0}（Chromium）/ {1}（Firefox 系）",
            string.Join(", ", ChromiumAllowedIds()), FirefoxExtensionId));
        return builder.ToString();
    }

    private static string BuildManifest(string gateway, bool gecko)
    {
        var node = new JsonObject
        {
            ["name"] = HostName,
            ["description"] = "Siphon native messaging gateway",
            ["path"] = gateway,
            ["type"] = "stdio"
        };

        if (gecko)
        {
            node["allowed_extensions"] = new JsonArray(FirefoxExtensionId);
        }
        else
        {
            node["allowed_origins"] = new JsonArray(
                ChromiumAllowedIds().Select(id => (JsonNode)$"chrome-extension://{id}/").ToArray());
        }

        return node.ToJsonString(JsonOptions) + Environment.NewLine;
    }

    private static bool WriteIfChanged(string path, string content)
    {
        if (File.Exists(path) && string.Equals(File.ReadAllText(path), content, StringComparison.Ordinal))
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // 无 BOM：带 BOM 的清单会被部分浏览器判为非法 JSON。
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return true;
    }

    private static bool EnsureRegistryValue(string key, string manifestPath)
    {
        using var handle = Registry.CurrentUser.CreateSubKey(key);
        if (handle is null)
        {
            return false;
        }

        if (string.Equals(handle.GetValue(null) as string, manifestPath, StringComparison.Ordinal))
        {
            return false;
        }

        handle.SetValue(null, manifestPath);
        return true;
    }

    private static bool IsInstalled(Browser browser)
    {
        foreach (var raw in browser.DetectPaths)
        {
            var path = Environment.ExpandEnvironmentVariables(raw);
            if (Directory.Exists(path) || File.Exists(path))
            {
                return true;
            }
        }

        return false;
    }
}
