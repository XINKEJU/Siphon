using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Siphon.Core;

namespace Siphon.Windows.Interop;

/// <summary>
/// 浏览器接管的第二环：把扩展同步到稳定目录，供用户「加载已解压的扩展程序」。
///
/// 为什么不做静默安装：Chrome 44 起禁止本地 CRX 通过 External Extensions 安装（必须是商店签名），
/// Firefox 正式版拒绝未签名附加组件。macOS 侧 <c>NativeMessagingHostInstaller</c> 走的是同一条路：
/// 把扩展放到固定目录、复制路径、打开扩展页，由用户点一次「加载」。
///
/// 目录必须放在数据目录而不是安装目录：Chrome 会记住已解压扩展的绝对路径，
/// 装在 <c>%LOCALAPPDATA%\Programs\Siphon</c> 里一旦升级换目录，浏览器就报「扩展不存在」。
/// </summary>
internal static class BrowserExtensionInstaller
{
    public static string Root => Path.Combine(SiphonPaths.Root, "BrowserExtensions");

    public static string ChromiumDirectory => Path.Combine(Root, "Chromium");

    public static string FirefoxDirectory => Path.Combine(Root, "Firefox");

    public static string XpiPath => Path.Combine(Root, "SiphonExtension.xpi");

    /// <summary>随应用分发的扩展源目录（安装目录下的 <c>BrowserExtension</c>，或开发树里的 Resources）。</summary>
    public static string? SourceDirectory()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "BrowserExtension");
        if (Directory.Exists(bundled))
        {
            return bundled;
        }

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 8 && dir is not null; depth++)
        {
            // 开发树里扩展与 macOS 共用，仓库分区后位于 macos/Resources/BrowserExtension。
            foreach (var candidate in new[]
                     {
                         Path.Combine(dir.FullName, "macos", "Resources", "BrowserExtension"),
                         Path.Combine(dir.FullName, "Resources", "BrowserExtension")
                     })
            {
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
            }

            dir = dir.Parent;
        }

        return null;
    }

    /// <summary>扩展版本号（读清单，读不到时返回空）。</summary>
    public static string ExtensionVersion()
    {
        foreach (var folder in new[] { SourceDirectory(), ChromiumDirectory })
        {
            if (folder is null)
            {
                continue;
            }

            try
            {
                var manifest = Path.Combine(folder, "manifest.json");
                if (!File.Exists(manifest))
                {
                    continue;
                }

                var version = JsonNode.Parse(File.ReadAllText(manifest))?["version"]?.ToString();
                if (!string.IsNullOrWhiteSpace(version))
                {
                    return version;
                }
            }
            catch
            {
                // 清单损坏时继续尝试下一个目录。
            }
        }

        return "";
    }

    /// <summary>
    /// 刷新两个可加载目录与 Firefox 的 .xpi。返回实际发生变化的路径，
    /// 界面据此提示用户重新加载扩展。
    /// </summary>
    public static IReadOnlyList<string> Prepare()
    {
        var changed = new List<string>();
        try
        {
            var source = SourceDirectory();
            if (source is null)
            {
                SiphonLog.Warn(L10n.T("浏览器接管：未找到内置扩展目录，跳过扩展同步"));
                return changed;
            }

            Directory.CreateDirectory(ChromiumDirectory);
            Directory.CreateDirectory(FirefoxDirectory);

            var chromiumChanged = SyncTree(source, ChromiumDirectory, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "manifest-firefox.json"
            });
            // Windows 的扩展是用户「加载已解压的扩展程序」，没有 macOS 那种安装器
            // 代为申请网站权限。清单里只写 optional_host_permissions 时用户不会
            // 主动去扩展弹窗里点授权：page.js 不注入（视频浮钮消失）、webRequest
            // 收不到响应（媒体嗅探失效）。这里生成一份 Windows 专用清单，把
            // http/https 作为安装期权限直接授予。
            var chromiumManifest = BuildWindowsManifest(Path.Combine(source, "manifest.json"));
            if (chromiumManifest is not null &&
                WriteIfChanged(Path.Combine(ChromiumDirectory, "manifest.json"), chromiumManifest))
            {
                chromiumChanged = true;
            }
            if (chromiumChanged)
            {
                changed.Add(ChromiumDirectory);
            }

            var firefoxManifest = BuildFirefoxManifest(source);
            var firefoxChanged = SyncTree(source, FirefoxDirectory, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "manifest.json",
                "manifest-firefox.json"
            });

            if (firefoxManifest is not null &&
                WriteIfChanged(Path.Combine(FirefoxDirectory, "manifest.json"), firefoxManifest))
            {
                firefoxChanged = true;
            }

            if (firefoxChanged)
            {
                changed.Add(FirefoxDirectory);
            }

            if ((firefoxChanged || !File.Exists(XpiPath)) && Directory.Exists(FirefoxDirectory))
            {
                if (BuildXpi())
                {
                    changed.Add(XpiPath);
                }
            }

            if (changed.Count > 0)
            {
                SiphonLog.Info(L10n.T("浏览器接管：已同步扩展目录（{0}）", string.Join("、", changed.Select(Path.GetFileName))));
            }
        }
        catch (Exception ex)
        {
            SiphonLog.Exception(L10n.T("浏览器接管：扩展目录同步失败"), ex);
        }

        return changed;
    }

    /// <summary>「设置 → 集成」里展示的扩展安装指引。</summary>
    public static string Describe()
    {
        var source = SourceDirectory();
        var builder = new StringBuilder();
        builder.AppendLine(source is null
            ? L10n.T("未找到内置扩展目录，请重新安装 Siphon。")
            : L10n.T("扩展版本：{0}（内置源 {1}）", ExtensionVersion(), source));
        builder.AppendLine(L10n.T("Chromium 目录：{0}", ChromiumDirectory));
        builder.AppendLine(L10n.T("网站访问：{0}", HasSiteAccess(Path.Combine(ChromiumDirectory, "manifest.json")) ? L10n.T("已随扩展预授权") : L10n.T("未预授权，请点「重新注册浏览器接管」")));
        builder.AppendLine(L10n.T("Firefox 目录：{0}", FirefoxDirectory));
        builder.AppendLine(L10n.T("Firefox 临时载入包：{0}", XpiPath));
        builder.Append(L10n.T("扩展清单更新后，需要在浏览器扩展页点一次「重新加载」才会生效。"));
        return builder.ToString();
    }

    private static bool HasSiteAccess(string manifestPath)
    {
        try
        {
            if (!File.Exists(manifestPath))
            {
                return false;
            }

            var node = JsonNode.Parse(File.ReadAllText(manifestPath)) as JsonObject;
            return node?["host_permissions"] is JsonArray hosts &&
                   hosts.Any(h => h?.ToString() is "http://*/*" or "https://*/*");
        }
        catch
        {
            return false;
        }
    }

    /// <summary>给 Windows 分发的清单补上网站访问权限（macOS 源清单保持原样）。</summary>
    private static string? BuildWindowsManifest(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (node is null)
            {
                return null;
            }

            GrantSiteAccess(node);
            // browser_specific_settings 是 Firefox(Gecko) 专用字段，Chromium 加载时
            // 会在扩展页报 "Unrecognized manifest key 'browser_specific_settings'"
            // 警告（用户看到的「插件报警」）。Firefox 清单另行生成，这里只清理 Chromium。
            node.Remove("browser_specific_settings");
            return Serialize(node);
        }
        catch (Exception ex)
        {
            SiphonLog.Exception(L10n.T("浏览器接管：生成 Windows 扩展清单失败"), ex);
            return null;
        }
    }

    private static void GrantSiteAccess(JsonObject node)
    {
        var hosts = node["host_permissions"] as JsonArray;
        if (hosts is null)
        {
            hosts = new JsonArray();
            node["host_permissions"] = hosts;
        }

        var granted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var h in hosts)
        {
            var value = h?.ToString();
            if (!string.IsNullOrEmpty(value))
            {
                granted.Add(value);
            }
        }

        foreach (var origin in new[] { "http://*/*", "https://*/*" })
        {
            if (granted.Add(origin))
            {
                hosts.Add(origin);
            }
        }

        // 同一个 origin 既是强制权限又是可选权限时，Chrome 会在扩展页报
        // "Optional permission '...' is redundant with the required permissions" 警告。
        // http/https 已在安装期强制授予，从可选列表里剔除，避免这条报警。
        if (node["optional_host_permissions"] is JsonArray optional)
        {
            for (var i = optional.Count - 1; i >= 0; i--)
            {
                var value = optional[i]?.ToString();
                if (!string.IsNullOrEmpty(value) && granted.Contains(value))
                {
                    optional.RemoveAt(i);
                }
            }
            if (optional.Count == 0)
            {
                node.Remove("optional_host_permissions");
            }
        }
    }

    private static string? BuildFirefoxManifest(string source)
    {
        var path = Path.Combine(source, "manifest-firefox.json");
        if (!File.Exists(path))
        {
            return null;
        }

        var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        if (node is null)
        {
            return null;
        }

        // background.js 在 Firefox 下是普通脚本；`type: module` 是 Chrome 的写法，
        // 留着会让部分 Firefox 构建直接拒绝后台页。
        if (node["background"] is JsonObject background)
        {
            background.Remove("type");
        }

        // 同 Chromium：Firefox 也不会替我们点「可选网站权限」，视频浮钮与媒体
        // 嗅探同样依赖 broad host permission。
        GrantSiteAccess(node);

        return Serialize(node);
    }

    /// <summary>.NET 10 起 JsonNode.ToJsonString(options) 必须带 TypeInfoResolver，
    /// 否则运行时抛 InvalidOperationException（清单静默不更新）。</summary>
    private static string Serialize(JsonObject node)
        => node.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
        }) + Environment.NewLine;

    private static bool BuildXpi()
    {
        try
        {
            var temp = XpiPath + ".tmp";
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }

            ZipFile.CreateFromDirectory(FirefoxDirectory, temp, CompressionLevel.Optimal, false);
            File.Move(temp, XpiPath, true);
            return true;
        }
        catch (Exception ex)
        {
            SiphonLog.Exception(L10n.T("浏览器接管：生成 Firefox .xpi 失败"), ex);
            return false;
        }
    }

    /// <summary>把源目录同步到目标目录；只改写内容真的变了的文件，返回是否有变化。</summary>
    private static bool SyncTree(string source, string target, HashSet<string> skipTopLevel)
    {
        var changed = false;

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var topLevel = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
            if (skipTopLevel.Contains(topLevel))
            {
                continue;
            }

            var destination = Path.Combine(target, relative);
            if (CopyIfChanged(file, destination))
            {
                changed = true;
            }
        }

        return changed;
    }

    private static bool CopyIfChanged(string source, string destination)
    {
        var info = new FileInfo(destination);
        if (info.Exists && info.Length == new FileInfo(source).Length &&
            string.Equals(File.ReadAllText(source), File.ReadAllText(destination), StringComparison.Ordinal))
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, true);
        return true;
    }

    private static bool WriteIfChanged(string path, string content)
    {
        if (File.Exists(path) && string.Equals(File.ReadAllText(path), content, StringComparison.Ordinal))
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return true;
    }
}
