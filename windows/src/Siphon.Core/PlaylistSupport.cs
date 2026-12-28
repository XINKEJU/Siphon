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

    /// <summary>
    /// 判断输入是否指向文本播放列表文件（m3u / m3u8 / pls / xspf）：
    /// 本地路径、file:// 或 http(s) 地址且扩展名匹配。
    /// </summary>
    public static bool LooksLikeTextPlaylist(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var value = input.Trim();
        if (value.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                value = new Uri(value).LocalPath;
            }
            catch (UriFormatException)
            {
                return false;
            }
        }

        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var path = value.Split('?', '#')[0];
            return path.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".pls", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".xspf", StringComparison.OrdinalIgnoreCase);
        }

        if (value.Contains("://"))
        {
            return false;
        }

        return value.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith(".pls", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith(".xspf", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 解析文本播放列表文件（m3u/m3u8/pls/xspf）：本地路径直接读，http(s) 地址
    /// 用原生引擎取文本。条目相对 URL 按来源地址补全（对齐 macOS PlaylistImporter）。
    /// </summary>
    public static async Task<IReadOnlyList<PlaylistEntry>> ListTextPlaylistAsync(string input,
        string? configuredCurlPath = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            throw new ArgumentException(L10n.T("url 不能为空"), nameof(input));
        }

        var value = input.Trim();
        string content;
        string? baseName;
        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var (exitCode, stdout, error) = await FetchTextAsync(value, configuredCurlPath, cancellationToken).ConfigureAwait(false);
            if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                throw new InvalidOperationException(L10n.T("读取失败：{0}", error));
            }

            content = stdout;
            baseName = value;
        }
        else
        {
            if (value.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    value = new Uri(value).LocalPath;
                }
                catch (UriFormatException)
                {
                    // 保持原值，下面的 File 调用会给出明确错误。
                }
            }

            if (!File.Exists(value))
            {
                throw new FileNotFoundException(L10n.T("文件不存在：{0}", value));
            }

            content = await File.ReadAllTextAsync(value, cancellationToken).ConfigureAwait(false);
            baseName = null;
        }

        var entries = PlaylistImporter.Parse(content, baseName);
        if (entries.Count == 0)
        {
            throw new InvalidOperationException(L10n.T("播放列表为空或该地址不是播放列表/频道"));
        }

        return entries.Count > MaxEntries ? entries.Take(MaxEntries).ToList() : entries;
    }

    /// <summary>用系统 curl.exe 取播放列表文本（2 MB 上限，防误下大文件）。</summary>
    private static async Task<(int ExitCode, string Stdout, string Error)> FetchTextAsync(string url,
        string? configuredCurlPath, CancellationToken cancellationToken)
    {
        var exe = ExternalToolEngine.ResolveTool("curl", configuredCurlPath ?? "");
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            ArgumentList =
            {
                "-fsSL", "--max-filesize", "2097152", "--max-time", "60", url
            },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException(L10n.T("无法启动 curl.exe"));
        var stdout = await process.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        var error = await process.StandardError.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return (process.ExitCode, stdout, error);
    }

    public static async Task<IReadOnlyList<PlaylistEntry>> ListOnlineAsync(string url,
        string? configuredToolPath = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException(L10n.T("url 不能为空"), nameof(url));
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
                SiphonLog.Info(L10n.T("[tls-fp] 播放列表枚举疑似被反爬拦截，重试一次：--impersonate {0}", target));
                (exitCode, stdout, error) = await RunCaptureAsync(exe,
                    baseArgs.Append("--impersonate").Append(target).Append(url).ToArray(),
                    seconds: 120, cancellationToken).ConfigureAwait(false);
            }
        }

        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            throw new InvalidOperationException(
                L10n.T("yt-dlp 枚举播放列表失败（退出码 {0}）：{1}", exitCode, Truncate(error)));
        }

        var json = JsonNode.Parse(stdout) as JsonObject
            ?? throw new InvalidOperationException(L10n.T("yt-dlp 输出不是 JSON 对象"));
        var entriesNode = json["entries"] as JsonArray;
        if (entriesNode is null || entriesNode.Count == 0)
        {
            throw new InvalidOperationException(L10n.T("播放列表为空或该地址不是播放列表/频道"));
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
            entries.Add(new PlaylistEntry(itemUrl, title is null ? L10n.T("第 {0} 项", index) : $"#{index} {title}", duration));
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
            throw new ArgumentException(L10n.T("url 不能为空"), nameof(url));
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
                L10n.T("gallery-dl 枚举图库失败（退出码 {0}）：{1}", exitCode, Truncate(error)));
        }

        var urls = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal)
            .Take(5000)
            .ToList();
        if (urls.Count == 0)
        {
            throw new InvalidOperationException(L10n.T("gallery-dl 没有返回可下载地址"));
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
            ?? throw new InvalidOperationException(L10n.T("无法启动 {0}", Path.GetFileName(exe)));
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

            throw new InvalidOperationException(L10n.T("{0} 枚举超时（{1} 秒）", Path.GetFileName(exe), seconds));
        }

        timeoutCts.Cancel();
        return (process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }

    private static string Truncate(string text)
        => text.Length <= 300 ? text.Trim() : text[..300].Trim() + "…";
}
