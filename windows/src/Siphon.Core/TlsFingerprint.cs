using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Siphon.Core;

/// <summary>
/// E17 — 浏览器式 TLS 指纹重试（与 macOS / rust 同决策的 clean-room 实现）：
///
/// .NET 的 SslStream 无法定制 ClientHello（扩展顺序、padding 等），自己分发
/// curl-impersonate 二进制要多 10–20MB、多一份签名与许可，且拿不到只有 yt-dlp
/// 才认识的站点信息。所以与 macOS 一样：**不内置 curl-impersonate**。
///
/// 反爬站点（403 / 429 / Cloudflare 挑战页）拒绝的是 TLS 指纹而不是重试间隔。
/// 最省事的答案是借本机 yt-dlp 自带的 curl_cffi 桥接（`--impersonate`）：
/// 有桥接就借，失败重试一次；没有桥接就把原始错误报上去，不掩盖原因。
///
/// 探测结果按二进制路径 + 修改时间缓存：`--list-impersonate-targets` 要起一个
/// Python 进程，不能在每次下载时都跑。
/// </summary>
public static class TlsFingerprintSupport
{
    private static readonly (string Key, string? Target)?[] ProbeCache = new (string, string?)?[1];
    private static readonly object Lock = new();

    /// <summary>
    /// 本机 yt-dlp 可用的 `--impersonate` 目标（如 `chrome-136`）；
    /// 未安装 yt-dlp 或没有 curl_cffi 桥接时返回 null。
    /// </summary>
    public static string? ImpersonationTarget(string configuredToolPath)
    {
        string exe;
        try
        {
            exe = ExternalToolEngine.ResolveTool("yt-dlp", configuredToolPath);
        }
        catch
        {
            return null;
        }

        string key;
        try
        {
            key = $"{exe}|{File.GetLastWriteTimeUtc(exe).Ticks}";
        }
        catch
        {
            key = exe;
        }

        lock (Lock)
        {
            var cached = ProbeCache[0];
            if (cached is { } hit && hit.Key == key)
            {
                return hit.Target;
            }

            var target = ProbeImpersonationTarget(exe);
            ProbeCache[0] = (key, target);
            return target;
        }
    }

    /// <summary>403 / 429 / Cloudflare 挑战页 = 站点要的是浏览器指纹。判定模式与 rust 端 looks_blocked 一致。</summary>
    public static bool LooksBlocked(string error)
    {
        if (string.IsNullOrEmpty(error))
        {
            return false;
        }

        var lower = error.ToLowerInvariant();
        return lower.Contains("403") || lower.Contains("429") || lower.Contains("cloudflare")
            || lower.Contains("captcha") || lower.Contains("just a moment")
            || lower.Contains("access denied") || lower.Contains("challenge")
            || lower.Contains("bot verification");
    }

    /// <summary>跑一次 `--list-impersonate-targets`，解析出最新 Chrome 指纹目标。</summary>
    private static string? ProbeImpersonationTarget(string exe)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "--list-impersonate-targets",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var process = Process.Start(psi);
            if (process is null)
            {
                return null;
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var exitTask = process.WaitForExitAsync(timeoutCts.Token);
            if (Task.WhenAny(exitTask, Task.Delay(TimeSpan.FromSeconds(15))).Result != exitTask)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // 进程已退出。
                }

                return null;
            }

            var output = stdoutTask.Result;
            if (string.IsNullOrWhiteSpace(output))
            {
                return null;
            }

            // 行形如 `chrome-136     windows-10     curl_cffi`；表头 / 警告行一律跳过。
            var clients = output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .Where(line => !line.StartsWith("client", StringComparison.OrdinalIgnoreCase)
                               && !line.StartsWith('-')
                               && !line.StartsWith('['))
                .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0])
                .Where(LooksLikeTarget)
                .ToList();

            // 同一浏览器有多个版本时取最新的那个：老指纹更容易被新的反爬规则识别。
            var chromes = clients.Where(c => c.StartsWith("chrome-", StringComparison.OrdinalIgnoreCase)).ToList();
            var target = chromes.Count > 0
                ? chromes.OrderByDescending(VersionNumber).First()
                : clients.FirstOrDefault();
            return target?.ToLowerInvariant();
        }
        catch (Exception ex)
        {
            SiphonLog.Warn(L10n.T("[tls-fp] yt-dlp impersonation 探测失败：{0}", ex.Message));
            return null;
        }
    }

    /// <summary>`Client-1.2` 形状才认（`Chrome-136`、`safari-18.4`）。没有这个约束，
    /// 一个只回 JSON 的桩程序会被当成目标名传进 `--impersonate`。</summary>
    private static bool LooksLikeTarget(string token)
    {
        var parts = token.Split('-');
        return parts.Length == 2
               && parts[0].Length >= 3
               && char.IsLetter(parts[0][0])
               && char.IsDigit(parts[1][0]);
    }

    /// <summary>`chrome-136` → 136（用于挑最新指纹）。目标来自 yt-dlp 输出，原始大小写参与比较。</summary>
    private static int VersionNumber(string target)
    {
        var digits = new string(target.Reverse().TakeWhile(char.IsDigit).Reverse().ToArray());
        return int.TryParse(digits, out var number) ? number : 0;
    }
}

/// <summary>
/// G6 —— 站点级 TLS 指纹表（静态快照，仿 SiteTrust 模式）：
///
/// 用户为反复被指纹拦截的站点配置 `"域名=impersonate 目标"`（目标可空 = 用
/// yt-dlp 桥接的默认目标）。命中的站点下载时直接走 curl_cffi 伪装通道，
/// 不再「先挨一次 403 再桥接重试」；域名按后缀匹配（含子域）。
/// </summary>
public static class SiteFingerprintPolicy
{
    private static readonly object Lock = new();
    private static List<(string Site, string Target)> _entries = new();

    /// <summary>解析 `站点=目标` 配置并建快照；站点按域名后缀匹配（含子域）。</summary>
    public static void Apply(SiphonConfig config)
    {
        var entries = new List<(string Site, string Target)>();
        foreach (var raw in config.SiteFingerprints)
        {
            var line = raw?.Trim();
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            var eq = line.IndexOf('=');
            var site = (eq >= 0 ? line[..eq] : line).Trim().ToLowerInvariant();
            var target = eq >= 0 ? line[(eq + 1)..].Trim() : "";
            if (site.Length == 0)
            {
                continue;
            }

            entries.Add((site, target));
        }

        lock (Lock)
        {
            _entries = entries;
        }
    }

    /// <summary>
    /// 命中站点时返回目标（空串 = 用桥接默认目标）；未命中返回 null。
    /// </summary>
    public static string? Lookup(string url)
    {
        if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var host = uri.Host.TrimEnd('.').ToLowerInvariant();
        lock (Lock)
        {
            foreach (var (site, target) in _entries)
            {
                if (host.Equals(site, StringComparison.OrdinalIgnoreCase) ||
                    host.EndsWith("." + site, StringComparison.OrdinalIgnoreCase))
                {
                    return target;
                }
            }
        }

        return null;
    }
}

// MARK: - IFeatureService 服务

/// <summary>
/// `feature tls-fingerprint` — E17 决策与状态查询。
/// action=status（默认）：本机 yt-dlp 桥接探测结果；不装 yt-dlp 时明确报告不可用。
/// action=test text=...：LooksBlocked 判定（供冒烟测试，不需要 yt-dlp）。
/// </summary>
public sealed class TlsFingerprintService : IFeatureService
{
    public string Name => "tls-fingerprint";
    public string Description => L10n.T("E17 浏览器式 TLS 指纹重试：yt-dlp curl_cffi 桥接探测（不内置 curl-impersonate）");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var action = args["action"]?.ToString() ?? "status";
        if (action is "test" or "blocked")
        {
            var text = args["text"]?.ToString() ?? "";
            return Task.FromResult(FeatureResult.Ok(node =>
            {
                node["blocked"] = TlsFingerprintSupport.LooksBlocked(text);
            }));
        }

        try
        {
            var config = SiphonConfig.Load();
            string? ytDlp = null;
            try
            {
                ytDlp = ExternalToolEngine.ResolveTool("yt-dlp", config.YtDlpPath);
            }
            catch
            {
                // 未安装 yt-dlp：下面明确报告。
            }

            var target = TlsFingerprintSupport.ImpersonationTarget(config.YtDlpPath);
            return Task.FromResult(FeatureResult.Ok(node =>
            {
                node["strategy"] = "borrow-ytdlp-curl_cffi";
                node["bundled"] = false;
                node["decision"] = L10n.T("不内置 curl-impersonate：借本机 yt-dlp 的 curl_cffi 桥接（--impersonate）做一次性反爬重试，与 macOS 同决策");
                node["ytDlpPath"] = ytDlp;
                node["impersonateTarget"] = target;
                node["available"] = target is not null;
            }));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }
}
