using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Siphon.Core;

/// <summary>
/// B6/B7：yt-dlp 与 gallery-dl 进程封装。
///
/// 只有配置了路径或在 PATH 中找到可执行文件时才会运行；找不到时明确失败，
/// 不会生成占位文件或伪造进度。yt-dlp 使用机器可读的 progress-template，
/// gallery-dl 则按目标目录新增文件大小汇报进度。
/// </summary>
public sealed class ExternalToolEngine : IDownloadEngine
{
    private static readonly Regex PercentRegex = new(
        @"\[download\]\s+(?<percent>[\d.]+)%\s+of\s+~?\s*(?<size>[\d.]+)\s*(?<unit>[KMGTP]?i?B)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly Func<SiphonConfig> _config;

    public ExternalToolEngine(Func<SiphonConfig> config)
    {
        _config = config;
    }

    public string Name => "external";

    public bool CanHandle(DownloadTask task)
    {
        var engine = task.PreferredEngine;
        return engine is "ytdlp" or "yt-dlp" or "gallery-dl" or "gallerydl";
    }

    public async Task RunAsync(DownloadTask task, IProgress<TransferProgress> progress,
        CancellationToken cancellationToken)
    {
        var engine = task.PreferredEngine;
        if (engine is "gallery-dl" or "gallerydl")
        {
            await RunGalleryDlAsync(task, progress, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await RunYtDlpAsync(task, progress, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RunYtDlpAsync(DownloadTask task, IProgress<TransferProgress> progress,
        CancellationToken cancellationToken)
    {
        var exe = ResolveTool("yt-dlp", _config().YtDlpPath);
        var destination = task.Destination;
        if (string.IsNullOrWhiteSpace(destination))
        {
            throw new InvalidOperationException(L10n.T("任务缺少保存路径"));
        }

        var directory = Path.GetDirectoryName(destination)
                        ?? throw new InvalidOperationException(L10n.T("任务保存路径无效"));
        Directory.CreateDirectory(directory);

        var baseArguments = new List<string>
        {
            "--newline",
            "--no-colors",
            "--no-part",
            "--no-playlist",
            "--progress-template",
            "download:%(progress.downloaded_bytes)s/%(progress.total_bytes_estimate)s",
            "-o", destination,
            task.Source
        };

        // G2/G4：画质档位、字幕、章节/片段、直播录制——展开任务上带的扩展选项。
        baseArguments.AddRange(YtDlpOptionsBuilder.BuildArguments(YtDlpTaskOptions.FromJson(task.YtDlpOptions)));

        // G7：片段截取（--download-sections）与字幕嵌入需要 ffmpeg；本机有则显式告知 yt-dlp。
        if (FindFfmpeg() is { } ffmpegPath)
        {
            baseArguments.Add("--ffmpeg-location");
            baseArguments.Add(ffmpegPath);
        }

        // B13：全局代理也要覆盖 yt-dlp，否则系统代理只对 aria2 / 原生引擎生效。
        if (await ResolveProxyForTaskAsync(task, cancellationToken).ConfigureAwait(false) is { } proxy)
        {
            baseArguments.Add("--proxy");
            baseArguments.Add(proxy);
        }

        // B13：出站绑定走 yt-dlp 的 --source-address（只接受 IP）。
        if (OutboundBinding.SourceAddress is { } sourceAddress)
        {
            baseArguments.Add("--source-address");
            baseArguments.Add(sourceAddress);
        }

        // E17：403/429/挑战页 = 站点要的是浏览器指纹，不是重试间隔。
        // 借 yt-dlp 自带的 curl_cffi 桥接（--impersonate）重跑一次；伪装也失败
        // 才把原始 stderr 报上去，不掩盖真正原因。与 macOS / rust 同语义。
        string? impersonate = null;
        // G6：站点级指纹表命中的站点从第一跑就伪装，不等 403 教训。
        var siteTarget = SiteFingerprintPolicy.Lookup(task.Source);
        if (siteTarget is { } wanted)
        {
            var configured = wanted.Length > 0
                ? wanted
                : TlsFingerprintSupport.ImpersonationTarget(_config().YtDlpPath);
            if (configured is not null)
            {
                SiphonLog.Info(L10n.T("[tls-fp] 站点 {0} 命中指纹表，首跑即伪装：--impersonate {1}",
                    new Uri(task.Source).Host, configured));
                impersonate = configured;
            }
        }

        (int ExitCode, string Error) outcome;
        while (true)
        {
            var arguments = new List<string>(baseArguments);
            if (impersonate is not null)
            {
                arguments.Insert(0, impersonate);
                arguments.Insert(0, "--impersonate");
            }

            outcome = await RunProcessAsync(exe, arguments, directory, line =>
            {
                if (!TryParseYtDlpProgress(line, out var downloaded, out var total))
                {
                    return;
                }

                progress.Report(new TransferProgress(downloaded, total, 0, 0));
            }, cancellationToken).ConfigureAwait(false);

            if (outcome.ExitCode == 0)
            {
                break;
            }

            if (impersonate is null && TlsFingerprintSupport.LooksBlocked(outcome.Error)
                && !cancellationToken.IsCancellationRequested)
            {
                var target = TlsFingerprintSupport.ImpersonationTarget(_config().YtDlpPath);
                if (target is not null)
                {
                    SiphonLog.Info(L10n.T("[tls-fp] yt-dlp 疑似被反爬拦截，借 curl_cffi 桥接重试一次：--impersonate {0}", target));
                    impersonate = target;
                    continue;
                }
            }

            throw new InvalidOperationException(L10n.T("yt-dlp 退出码 {0}：{1}", outcome.ExitCode, outcome.Error));
        }

        var actual = File.Exists(destination)
            ? destination
            : FindNewest(directory, Path.GetFileNameWithoutExtension(destination));
        if (actual is null)
        {
            throw new FileNotFoundException(L10n.T("yt-dlp 未生成输出文件：{0}", destination));
        }

        if (!string.Equals(actual, destination, StringComparison.OrdinalIgnoreCase))
        {
            File.Move(actual, destination, true);
        }

        var size = new FileInfo(destination).Length;
        task.Total = size;
        task.Downloaded = size;
        progress.Report(new TransferProgress(size, size, 0, 0));
    }

    /// <summary>
    /// B13：外部工具（yt-dlp / gallery-dl）的代理：任务显式 direct 时不传，
    /// 其余情况按全局代理（规则 → 手动 / 系统，含 PAC）解析；解析不出就不加参数。
    /// </summary>
    private static async Task<string?> ResolveProxyForTaskAsync(DownloadTask task, CancellationToken cancellationToken)
    {
        var raw = task.Proxy?.Trim();
        if (raw is "direct")
        {
            return null;
        }

        if (!string.IsNullOrEmpty(raw) && raw is not ("system" or "auto_detect"))
        {
            return SystemProxy.NormalizeProxyUrl(raw);
        }

        var decision = await GlobalProxy.ResolveAsync(task.Source, null, cancellationToken).ConfigureAwait(false);
        return decision.ProxyUrl;
    }

    private async Task RunGalleryDlAsync(DownloadTask task, IProgress<TransferProgress> progress,
        CancellationToken cancellationToken)
    {
        var exe = ResolveTool("gallery-dl", _config().GalleryDlPath);
        var destination = task.Destination;
        var directory = Path.GetDirectoryName(destination)
                        ?? throw new InvalidOperationException(L10n.T("任务保存路径无效"));
        Directory.CreateDirectory(directory);

        var before = SnapshotFiles(directory);
        var arguments = new List<string> { "--directory", directory, "--no-colors", task.Source };
        if (await ResolveProxyForTaskAsync(task, cancellationToken).ConfigureAwait(false) is { } proxy)
        {
            arguments.Add("--proxy");
            arguments.Add(proxy);
        }

        // G6：MDM 契约是图库下载并发 4——这里用进程闸控制同时跑的 gallery-dl
        // 数量（内部下载仍由工具自己按站点限速）。任务级 GlobalConcurrent 之上
        // 再收紧一层，避免图库站点被本地 IP 打爆。
        await GalleryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RunGalleryDlCoreAsync(task, exe, arguments, directory, before, progress, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            GalleryGate.Release();
        }
    }

    /// <summary>G6：图库进程并发闸（MDM 事实 = 4）。</summary>
    private static readonly SemaphoreSlim GalleryGate = new(4, 4);

    private async Task RunGalleryDlCoreAsync(DownloadTask task, string exe, List<string> arguments,
        string directory, HashSet<string> before,
        IProgress<TransferProgress> progress, CancellationToken cancellationToken)
    {
        using var progressCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var monitor = Task.Run(async () =>
        {
            while (!progressCts.IsCancellationRequested)
            {
                try
                {
                    var (count, bytes) = MeasureNewFiles(directory, before);
                    if (count > 0)
                    {
                        progress.Report(new TransferProgress(bytes, 0, 0, 0));
                    }
                }
                catch
                {
                    // 目录正在写入时忽略单次枚举错误。
                }

                await Task.Delay(500, progressCts.Token).ConfigureAwait(false);
            }
        }, CancellationToken.None);

        int exitCode;
        string error;
        try
        {
            (exitCode, error) = await RunProcessAsync(exe, arguments, directory, _ => { }, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            progressCts.Cancel();
            try
            {
                await monitor.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 正常结束。
            }
        }

        var (finalCount, finalBytes) = MeasureNewFiles(directory, before);
        if (exitCode != 0)
        {
            throw new InvalidOperationException(
                L10n.T("gallery-dl 退出码 {0}，新增文件 {1} 个：{2}", exitCode, finalCount, error));
        }

        if (finalCount == 0)
        {
            throw new InvalidOperationException(L10n.T("gallery-dl 未下载任何文件：{0}", error));
        }

        // gallery-dl 的输出是一组文件，任务路径改为目标目录。
        task.Destination = directory;
        task.Total = finalBytes;
        task.Downloaded = finalBytes;
        progress.Report(new TransferProgress(finalBytes, finalBytes, 0, 0));
    }

    /// <summary>供 Options 页做“检测路径”展示，不会启动进程。</summary>
    public static (string? Path, string? Error) LocateTool(string name, string configured)
    {
        try
        {
            return (ResolveTool(name, configured), null);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    internal static string ResolveTool(string name, string configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (File.Exists(configured))
            {
                return configured;
            }

            throw new FileNotFoundException(
                L10n.T("配置的 {0} 路径不存在：{1}。请在选项 → 高级中修正，或清空后使用 PATH 查找。", name, configured));
        }

        var candidates = new[] { name + ".exe", name, name + ".cmd", name + ".bat" };

        // macOS 用户用 brew 把 yt-dlp 装进全局 PATH；Windows 没有等价的默认途径，
        // 所以优先查应用自身目录——随安装包附带的 yt-dlp.exe 放在这里即可开箱即用，
        // 不必让用户手动配置路径。先于 PATH，避免系统里别的同名版本被误用。
        var searchDirs = new List<string> { AppContext.BaseDirectory };
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        searchDirs.AddRange(path.Split(Path.PathSeparator,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        foreach (var directory in searchDirs)
        {
            foreach (var candidate in candidates)
            {
                var full = Path.Combine(directory, candidate);
                if (File.Exists(full))
                {
                    return full;
                }
            }
        }

        throw new FileNotFoundException(
            L10n.T("未找到 {0}。请安装后把可执行文件路径填入选项 → 高级；未安装时不会伪造下载结果。", name));
    }

    private async Task<(int ExitCode, string Error)> RunProcessAsync(string exe,
        IReadOnlyList<string> arguments, string workingDirectory,
        Action<string> onOutputLine, CancellationToken cancellationToken)
    {
        var isScript = exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
                       exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

        var info = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory
        };

        if (isScript)
        {
            info.FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
            info.Arguments = $"/c \"\"{exe}\" {string.Join(' ', arguments.Select(QuoteForCmd))}\"";
        }
        else
        {
            info.FileName = exe;
            foreach (var argument in arguments)
            {
                info.ArgumentList.Add(argument);
            }
        }

        using var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        var stderr = new StringBuilder();
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is null)
            {
                return;
            }

            lock (stderr)
            {
                stderr.AppendLine(args.Data);
                if (stderr.Length > 8000)
                {
                    stderr.Remove(0, stderr.Length - 8000);
                }
            }
        };

        if (!process.Start())
        {
            throw new InvalidOperationException(L10n.T("无法启动 {0}", exe));
        }

        process.BeginErrorReadLine();

        using var registration = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // 进程已退出。
            }
        });

        while (true)
        {
            var line = await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            onOutputLine(line);
        }

        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        string error;
        lock (stderr)
        {
            error = stderr.ToString().Trim();
        }

        return (process.ExitCode, error);
    }

    private static string QuoteForCmd(string value)
        => "\"" + value.Replace("\"", "\\\"") + "\"";

    private static bool TryParseYtDlpProgress(string line, out long downloaded, out long total)
    {
        downloaded = 0;
        total = 0;

        var trimmed = line.Trim();
        if (trimmed.StartsWith("download:", StringComparison.OrdinalIgnoreCase))
        {
            var payload = trimmed["download:".Length..];
            var slash = payload.IndexOf('/');
            if (slash > 0)
            {
                long.TryParse(payload[..slash], out downloaded);
                long.TryParse(payload[(slash + 1)..], out total);
                return downloaded > 0;
            }
        }

        var match = PercentRegex.Match(trimmed);
        if (!match.Success)
        {
            return false;
        }

        if (!double.TryParse(match.Groups["percent"].Value, NumberStyles.Float,
                CultureInfo.InvariantCulture, out var percent))
        {
            return false;
        }

        var size = double.Parse(match.Groups["size"].Value, CultureInfo.InvariantCulture);
        total = (long)(size * UnitMultiplier(match.Groups["unit"].Value));
        downloaded = (long)(total * percent / 100d);
        return downloaded > 0;
    }

    private static double UnitMultiplier(string unit) => unit.ToUpperInvariant() switch
    {
        "KB" => 1000d,
        "KIB" => 1024d,
        "MB" => 1000d * 1000,
        "MIB" => 1024d * 1024,
        "GB" => 1000d * 1000 * 1000,
        "GIB" => 1024d * 1024 * 1024,
        "TB" => 1000d * 1000 * 1000 * 1000,
        "TIB" => 1024d * 1024 * 1024 * 1024,
        _ => 1d
    };

    private static HashSet<string> SnapshotFiles(string directory)
    {
        try
        {
            return Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static (int Count, long Bytes) MeasureNewFiles(string directory, HashSet<string> before)
    {
        var count = 0;
        long bytes = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            if (before.Contains(file))
            {
                continue;
            }

            try
            {
                count++;
                bytes += new FileInfo(file).Length;
            }
            catch
            {
                // 文件可能仍在写入。
            }
        }

        return (count, bytes);
    }

    private static string? FindNewest(string directory, string stem)
    {
        try
        {
            return Directory.EnumerateFiles(directory, stem + ".*")
                .Select(path => new FileInfo(path))
                .OrderByDescending(info => info.LastWriteTimeUtc)
                .Select(info => info.FullName)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>G7：从 PATH 与 yt-dlp 同目录定位 ffmpeg.exe（片段截取/字幕嵌入依赖）。</summary>
    private static string? FindFfmpeg() => FfmpegPath.Value;

    private static readonly Lazy<string?> FfmpegPath = new(() =>
    {
        var probe = new[] { "ffmpeg.exe", "ffmpeg" };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in probe)
            {
                var candidate = Path.Combine(dir.Trim(), name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }, LazyThreadSafetyMode.PublicationOnly);
}
