using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Siphon.Core;

/// <summary>C19：默认浏览器探测结果。</summary>
public sealed record BrowserDetection(
    string DefaultBrowser,
    string Ua,
    string Engine,
    string Version,
    string ProgId,
    string Executable);

/// <summary>
/// C19：从 Windows 注册表（UserChoice / App Paths / Classes）与 exe 版本资源推导
/// 默认浏览器的 User-Agent。只做兼容性默认值，不伪造版本：探测失败时明确返回 unknown。
/// 探测结果按进程缓存一次，与 macOS BrowserUserAgent.current 语义一致。
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class BrowserUserAgent
{
    private enum BrowserKind
    {
        Unknown,
        Chrome,
        Edge,
        Firefox,
        Brave,
        Vivaldi,
        Opera
    }

    private static readonly Lazy<BrowserDetection> Cached =
        new(DetectCore, LazyThreadSafetyMode.PublicationOnly);

    public BrowserDetection Current => Cached.Value;

    public static BrowserDetection Detect() => Cached.Value;

    public string DefaultBrowser => Cached.Value.DefaultBrowser;
    public string Ua => Cached.Value.Ua;
    public string Engine => Cached.Value.Engine;
    public string Version => Cached.Value.Version;

    private static BrowserDetection DetectCore()
    {
        if (!OperatingSystem.IsWindows())
        {
            return Unknown(L10n.T("非 Windows 平台无法读取注册表"));
        }

        var progId = ReadUserChoice();
        var kind = Classify(progId);
        var exeName = ExeNameFor(kind);
        var executable = ResolveExecutable(kind, progId, exeName);
        var version = executable is not null ? ReadVersion(executable) : "unknown";
        var display = DisplayNameFor(kind, progId);

        if (kind == BrowserKind.Unknown)
        {
            return new BrowserDetection(
                "unknown",
                "Siphon/1.0 (Windows NT 10.0; Win64; x64)",
                "unknown",
                "unknown",
                progId ?? "",
                executable ?? "");
        }

        var ua = BuildUserAgent(kind, version);
        return new BrowserDetection(display, ua, EngineFor(kind), version, progId ?? "", executable ?? "");
    }

    private static BrowserDetection Unknown(string reason)
    {
        SiphonLog.Warn($"[browser-ua] {reason}");
        return new BrowserDetection(
            "unknown",
            "Siphon/1.0 (Windows NT 10.0; Win64; x64)",
            "unknown",
            "unknown",
            "",
            "");
    }

    private static string? ReadUserChoice()
    {
        // 用户级 UserChoice 优先；再退回机器级与 https 关联。
        foreach (var (root, subKey) in new[]
                 {
                     (Registry.CurrentUser, UserChoiceKey("http")),
                     (Registry.LocalMachine, UserChoiceKey("http")),
                     (Registry.CurrentUser, UserChoiceKey("https")),
                     (Registry.LocalMachine, UserChoiceKey("https"))
                 })
        {
            var value = ReadValue(root, subKey, "ProgId");
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private static string UserChoiceKey(string scheme)
        => $@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\{scheme}\UserChoice";

    private static string? ReadValue(RegistryKey root, string subKey, string? name)
    {
        try
        {
            using var key = root.OpenSubKey(subKey);
            return key?.GetValue(name)?.ToString();
        }
        catch (Exception ex)
        {
            SiphonLog.Warn(L10n.T("[browser-ua] 读取注册表 {0} 失败：{1}", subKey, ex.Message));
            return null;
        }
    }

    private static BrowserKind Classify(string? progId)
    {
        if (string.IsNullOrWhiteSpace(progId))
        {
            return BrowserKind.Unknown;
        }

        var value = progId.ToLowerInvariant();
        if (value.Contains("firefox") || value.Contains("waterfox") || value.Contains("librewolf"))
        {
            return BrowserKind.Firefox;
        }

        if (value.Contains("msedge") || value is "edgehtml" or "microsoftedgehtml")
        {
            return BrowserKind.Edge;
        }

        if (value.Contains("brave"))
        {
            return BrowserKind.Brave;
        }

        if (value.Contains("vivaldi"))
        {
            return BrowserKind.Vivaldi;
        }

        if (value.Contains("opera") || value.Contains("opr"))
        {
            return BrowserKind.Opera;
        }

        if (value.Contains("chrome") || value.Contains("chromium"))
        {
            return BrowserKind.Chrome;
        }

        return BrowserKind.Unknown;
    }

    private static string? ExeNameFor(BrowserKind kind) => kind switch
    {
        BrowserKind.Chrome => "chrome.exe",
        BrowserKind.Edge => "msedge.exe",
        BrowserKind.Firefox => "firefox.exe",
        BrowserKind.Brave => "brave.exe",
        BrowserKind.Vivaldi => "vivaldi.exe",
        BrowserKind.Opera => "opera.exe",
        _ => null
    };

    private static string? ResolveExecutable(BrowserKind kind, string? progId, string? exeName)
    {
        // 1) ProgId 的 shell\open\command 最精确。
        if (!string.IsNullOrWhiteSpace(progId))
        {
            foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                var command = ReadValue(root, $@"Software\Classes\{progId}\shell\open\command", null);
                var candidate = ExtractExePath(command);
                if (candidate is not null && File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        // 2) App Paths（安装器通常注册这里）。
        if (!string.IsNullOrWhiteSpace(exeName))
        {
            var appPaths = $@"Software\Microsoft\Windows\CurrentVersion\App Paths\{exeName}";
            foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                var candidate = ExtractExePath(ReadValue(root, appPaths, null));
                if (candidate is not null && File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        // 3) 常见安装位置兜底。
        foreach (var candidate in KnownLocations(kind, exeName))
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static IEnumerable<string> KnownLocations(BrowserKind kind, string? exeName)
    {
        if (string.IsNullOrWhiteSpace(exeName))
        {
            yield break;
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var prefixes = kind switch
        {
            BrowserKind.Chrome => new[]
            {
                Path.Combine(programFiles, "Google", "Chrome", "Application"),
                Path.Combine(programFilesX86, "Google", "Chrome", "Application"),
                Path.Combine(localAppData, "Google", "Chrome", "Application")
            },
            BrowserKind.Edge => new[]
            {
                Path.Combine(programFiles, "Microsoft", "Edge", "Application"),
                Path.Combine(programFilesX86, "Microsoft", "Edge", "Application")
            },
            BrowserKind.Firefox => new[]
            {
                Path.Combine(programFiles, "Mozilla Firefox"),
                Path.Combine(programFilesX86, "Mozilla Firefox")
            },
            BrowserKind.Brave => new[]
            {
                Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "Application"),
                Path.Combine(programFiles, "BraveSoftware", "Brave-Browser", "Application")
            },
            BrowserKind.Vivaldi => new[]
            {
                Path.Combine(localAppData, "Vivaldi", "Application"),
                Path.Combine(programFiles, "Vivaldi", "Application")
            },
            BrowserKind.Opera => new[]
            {
                Path.Combine(localAppData, "Programs", "Opera"),
                Path.Combine(programFiles, "Opera")
            },
            _ => Array.Empty<string>()
        };

        foreach (var prefix in prefixes)
        {
            if (!string.IsNullOrWhiteSpace(prefix))
            {
                yield return Path.Combine(prefix, exeName);
            }
        }
    }

    private static string? ExtractExePath(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        var text = command.Trim();
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            if (end > 1)
            {
                return text[1..end];
            }
        }

        foreach (var token in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return token.Trim('"');
            }
        }

        return null;
    }

    private static string ReadVersion(string executable)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(executable);
            var raw = !string.IsNullOrWhiteSpace(info.ProductVersion)
                ? info.ProductVersion
                : info.FileVersion;
            var match = Regex.Match(raw ?? "", @"\d+(?:\.\d+){0,3}");
            return match.Success ? match.Value : "unknown";
        }
        catch (Exception ex)
        {
            SiphonLog.Warn(L10n.T("[browser-ua] 读取 {0} 版本失败：{1}", executable, ex.Message));
            return "unknown";
        }
    }

    private static string DisplayNameFor(BrowserKind kind, string? progId) => kind switch
    {
        BrowserKind.Chrome => "Google Chrome",
        BrowserKind.Edge => "Microsoft Edge",
        BrowserKind.Firefox => "Mozilla Firefox",
        BrowserKind.Brave => "Brave Browser",
        BrowserKind.Vivaldi => "Vivaldi",
        BrowserKind.Opera => "Opera",
        _ => string.IsNullOrWhiteSpace(progId) ? "unknown" : progId
    };

    private static string EngineFor(BrowserKind kind) => kind switch
    {
        BrowserKind.Firefox => "Gecko",
        BrowserKind.Chrome or BrowserKind.Edge or BrowserKind.Brave or BrowserKind.Vivaldi or BrowserKind.Opera => "Blink",
        _ => "unknown"
    };

    private static string BuildUserAgent(BrowserKind kind, string version)
    {
        const string platform = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";
        var major = version.Split('.')[0];
        if (kind == BrowserKind.Firefox)
        {
            return $"{platform}; rv:{major}) Gecko/20100101 Firefox/{major}";
        }

        var chrome = $"{platform} AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{version} Safari/537.36";
        return kind switch
        {
            BrowserKind.Edge => chrome + $" Edg/{version}",
            BrowserKind.Brave => chrome + $" Brave/{version}",
            BrowserKind.Vivaldi => chrome + $" Vivaldi/{version}",
            BrowserKind.Opera => chrome + $" OPR/{version}",
            _ => chrome
        };
    }
}

// MARK: - IFeatureService 服务

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class BrowserUaService : IFeatureService
{
    public string Name => "browser-ua";
    public string Description => L10n.T("探测 Windows 默认浏览器并返回 User-Agent、引擎与版本");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var result = BrowserUserAgent.Detect();
            return Task.FromResult(FeatureResult.Ok(node =>
            {
                node["defaultBrowser"] = result.DefaultBrowser;
                node["ua"] = result.Ua;
                node["engine"] = result.Engine;
                node["version"] = result.Version;
                node["progId"] = result.ProgId;
                node["executable"] = result.Executable;
            }));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }
}
