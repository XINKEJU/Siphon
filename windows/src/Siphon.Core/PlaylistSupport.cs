using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>
/// G3 — 播放列表 / 频道在线枚举：yt-dlp --flat-playlist 只取清单不下载，
/// 供选集对话框勾选/范围筛选后逐条入队。上限 20000 条与 macOS 对齐。
/// </summary>
public static class PlaylistSupport
{
    public const int MaxEntries = 20_000;

    public static async Task<IReadOnlyList<PlaylistEntry>> ListOnlineAsync(string url,
        string? configuredToolPath = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException("url 不能为空", nameof(url));
        }

        var toolPath = configuredToolPath ?? SiphonConfig.Load().YtDlpPath;
        var exe = ExternalToolEngine.ResolveTool("yt-dlp", toolPath);
        var baseArgs = new[] { "--flat-playlist", "--no-warnings", "-J" };

        // E17：先按普通客户端取一次；失败且看起来是反爬拦截、本机 yt-dlp 又有
        // curl_cffi 桥接时，借浏览器 TLS 指纹再取一次。伪装也失败才报原始错误。
        var (exitCode, stdout, error) = await RunCaptureAsync(exe,
            baseArgs.Append(url).ToArray(), seconds: 120, cancellationToken).ConfigureAwait(false);
        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            var target = TlsFingerprintSupport.LooksBlocked(error)
                ? TlsFingerprintSupport.ImpersonationTarget(toolPath)
                : null;
            if (target is not null)
            {
                SiphonLog.Info($"[tls-fp] 播放列表枚举疑似被反爬拦截，重试一次：--impersonate {target}");
                (exitCode, stdout, error) = await RunCaptureAsync(exe,
                    baseArgs.Append("--impersonate").Append(target).Append(url).ToArray(),
                    seconds: 120, cancellationToken).ConfigureAwait(false);
            }
        }

        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            throw new InvalidOperationException(
                $"yt-dlp 枚举播放列表失败（退出码 {exitCode}）：{Truncate(error)}");
        }

        var json = JsonNode.Parse(stdout) as JsonObject
            ?? throw new InvalidOperationException("yt-dlp 输出不是 JSON 对象");
        var entriesNode = json["entries"] as JsonArray;
        if (entriesNode is null || entriesNode.Count == 0)
        {
            throw new InvalidOperationException("播放列表为空或该地址不是播放列表/频道");
        }

        var entries = new List<PlaylistEntry>();
        var index = 1;
        foreach (var node in entriesNode)
        {
            if (node is not JsonObject entry)
            {
                continue;
            }

            var itemUrl = entry["url"]?.ToString() ?? entry["webpage_url"]?.ToString() ?? entry["id"]?.ToString();
            if (string.IsNullOrWhiteSpace(itemUrl))
            {
                continue;
            }

            // 相对 id（频道条目常见）补全成完整观看地址。
            if (!itemUrl.Contains("://", StringComparison.Ordinal))
            {
                itemUrl = $"https://www.youtube.com/watch?v={itemUrl}";
            }

            var title = entry["title"]?.ToString();
            var duration = entry["duration"] is JsonNode durationNode &&
                           double.TryParse(durationNode.ToString(), out var seconds)
                ? (double?)seconds
                : null;
            entries.Add(new PlaylistEntry(itemUrl, title is null ? $"第 {index} 项" : $"#{index} {title}", duration));
            index++;
            if (entries.Count >= MaxEntries)
            {
                break;
            }
        }

        return entries;
    }

    /// <summary>G7 — gallery-dl -g 列图库直链（可带 --range）。上限 5000。</summary>
    public static async Task<IReadOnlyList<string>> ListGalleryUrlsAsync(string url, string? range = null,
        string? configuredToolPath = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException("url 不能为空", nameof(url));
        }

        var exe = ExternalToolEngine.ResolveTool("gallery-dl", configuredToolPath
            ?? SiphonConfig.Load().GalleryDlPath);
        var args = new List<string> { "-g", "--no-colors" };
        if (!string.IsNullOrWhiteSpace(range))
        {
            args.Add("--range");
            args.Add(range.Trim());
        }

        args.Add(url);
        var (exitCode, stdout, error) = await RunCaptureAsync(exe, args, seconds: 180, cancellationToken)
            .ConfigureAwait(false);
        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            throw new InvalidOperationException(
                $"gallery-dl 枚举图库失败（退出码 {exitCode}）：{Truncate(error)}");
        }

        var urls = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal)
            .Take(5000)
            .ToList();
        if (urls.Count == 0)
        {
            throw new InvalidOperationException("gallery-dl 没有返回可下载地址");
        }

        return urls;
    }

    private static async Task<(int ExitCode, string Stdout, string Error)> RunCaptureAsync(
        string exe, IReadOnlyList<string> arguments, int seconds, CancellationToken cancellationToken)
    {
        var quoted = string.Join(' ', arguments.Select(arg =>
            arg.Contains(' ', StringComparison.Ordinal) ? $"\"{arg}\"" : arg));
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = quoted,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法启动 {Path.GetFileName(exe)}");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var exitTask = process.WaitForExitAsync(timeoutCts.Token);
        var completed = await Task.WhenAny(exitTask,
            Task.Delay(TimeSpan.FromSeconds(seconds), CancellationToken.None)).ConfigureAwait(false);
        if (completed != exitTask)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // 进程已退出。
            }

            throw new InvalidOperationException($"{Path.GetFileName(exe)} 枚举超时（{seconds} 秒）");
        }

        timeoutCts.Cancel();
        return (process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }

    private static string Truncate(string text)
        => text.Length <= 300 ? text.Trim() : text[..300].Trim() + "…";
}
