using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Siphon.Core;

public sealed record CurlDownloadResult(long Bytes, int ExitCode, string Output);

/// <summary>
/// B6：系统 curl.exe 引擎。借助 Win11 自带的 C:\Windows\System32\curl.exe 支持
/// ftp/ftps/sftp/smb/smbs/tftp/rtsp/gopher/imaps/pop3s/smtps/ldap/ldaps 等协议族。
///
/// - 参数一律经 ProcessStartInfo.ArgumentList 严格拼接，不经 shell 字符串展开，杜绝注入；
/// - 输出到 --output 指定文件，支持 --continue-at - 断点续传（服务器不支持 Range 时
///   curl 退出码 33，自动删除残留文件后从头重试一次）；
/// - curl 在 stderr 非 TTY 时不会输出进度条，因此进度采用“输出文件尺寸采样”这一真实来源，
///   同时兼容解析 stderr 中可能出现的百分比行；
/// - 失败时把 curl 的 stderr 原样透出，不做任何伪造成功。
/// </summary>
public sealed class SystemCurlEngine : IDownloadEngine
{
    /// <summary>本引擎经由系统 curl 支持的协议族（含 http(s)/file，路由层会优先让原生引擎处理 http(s)）。</summary>
    public static IReadOnlyList<string> SupportedSchemes { get; } = new[]
    {
        "ftp", "ftps", "sftp", "scp", "smb", "smbs", "tftp", "rtsp", "rtspu", "rtsps",
        "gopher", "gophers", "imap", "imaps", "pop3", "pop3s", "smtp", "smtps",
        "ldap", "ldaps", "telnet", "http", "https", "file", "ws", "wss"
    };

    private static readonly Regex PercentRegex = new(@"(\d+(?:\.\d+)?)\s*%", RegexOptions.Compiled);

    public string Name => "curl";

    public bool CanHandle(DownloadTask task)
    {
        if (!Uri.TryCreate(task.Source, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        return scheme is not ("http" or "https" or "file" or "data" or "magnet" or "ed2k")
               && SupportedSchemes.Contains(scheme);
    }

    public async Task RunAsync(DownloadTask task, IProgress<TransferProgress> progress,
        CancellationToken cancellationToken)
    {
        // 显式指定 engine=curl 时，http/https 也放行：用户可能就是想用 curl 的
        // 代理链、--interface 或可复现的命令行来排查问题。旧行为是直接拒绝，
        // 这让「每任务 engine 覆盖」在 HTTP 上形同虚设。
        var forcedByTask = string.Equals(task.PreferredEngine, "curl", StringComparison.OrdinalIgnoreCase);
        if (!CanHandle(task) && !(forcedByTask && IsHttpSource(task.Source)))
        {
            throw new NotSupportedException(L10n.T("curl 引擎不支持该 URL：{0}", task.Source));
        }

        var directory = Path.GetDirectoryName(task.Destination);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new InvalidOperationException(L10n.T("任务缺少保存路径"));
        }

        Directory.CreateDirectory(directory);
        var result = await DownloadAsync(
            task.Source,
            task.Destination,
            headers: task.Headers,
            progress: progress,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        task.Total = result.Bytes;
        task.Downloaded = result.Bytes;
        progress.Report(new TransferProgress(result.Bytes, result.Bytes, 0, 0));
    }

    /// <summary>定位系统 curl.exe；缺失时明确抛错，绝不伪造成功。</summary>
    public static string ResolveCurlPath()
    {
        var candidates = new List<string>();
        if (!string.IsNullOrEmpty(Environment.SystemDirectory))
        {
            candidates.Add(Path.Combine(Environment.SystemDirectory, "curl.exe"));
        }

        var windir = Environment.GetEnvironmentVariable("SystemRoot");
        if (!string.IsNullOrEmpty(windir))
        {
            candidates.Add(Path.Combine(windir, "System32", "curl.exe"));
            candidates.Add(Path.Combine(windir, "Sysnative", "curl.exe")); // 32 位进程访问 64 位 System32
            candidates.Add(Path.Combine(windir, "SysWOW64", "curl.exe"));
        }

        var pathVariable = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in pathVariable.Split(Path.PathSeparator,
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            candidates.Add(Path.Combine(directory, "curl.exe"));
            candidates.Add(Path.Combine(directory, "curl"));
        }

        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // 非法路径项直接跳过。
            }
        }

        throw new FileNotFoundException(
            L10n.T("未找到系统 curl.exe。Win11 通常自带 C:\\Windows\\System32\\curl.exe；") +
            L10n.T("若被精简移除，请安装 curl 或将其目录加入 PATH，缺失时不会伪造下载结果。"));
    }

    public static string? TryResolveCurlPath()
    {
        try
        {
            return ResolveCurlPath();
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// 核心下载：curl --location --fail --output 落盘，支持断点续传与超时；
    /// 进度来源为输出文件尺寸采样（stderr 非 TTY 时 curl 不输出进度条）。
    /// </summary>
    public static async Task<CurlDownloadResult> DownloadAsync(string url, string destination,
        IReadOnlyList<string>? extraArgs = null,
        IReadOnlyDictionary<string, string>? headers = null,
        int timeoutSeconds = 0,
        IProgress<TransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            throw new ArgumentException(L10n.T("url 必须是绝对地址"), nameof(url));
        }

        if (string.IsNullOrWhiteSpace(destination))
        {
            throw new ArgumentException(L10n.T("destination 不能为空"), nameof(destination));
        }

        var curl = ResolveCurlPath();
        var directory = Path.GetDirectoryName(Path.GetFullPath(destination));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var total = await ProbeContentLengthAsync(curl, url, headers, cancellationToken).ConfigureAwait(false);
        var minFree = SiphonConfig.Load().MinFreeDiskBytes;
        var disk = DiskGuard.Check(destination, total ?? 0, minFree);
        if (!disk.Ok)
        {
            throw new DiskGuardException(disk.Error ?? L10n.T("磁盘剩余空间不足"));
        }

        var stopwatch = Stopwatch.StartNew();
        var (exitCode, stderr, timedOut, _) = await RunCurlOnceAsync(
            curl, url, destination, headers, extraArgs, timeoutSeconds,
            resume: File.Exists(destination),
            total, progress, stopwatch, cancellationToken).ConfigureAwait(false);

        if (exitCode == 33 && File.Exists(destination))
        {
            // 退出码 33 = 服务器不支持 byte range，无法续传：删除残留文件后从头重试一次。
            try
            {
                File.Delete(destination);
            }
            catch
            {
                // 删除失败时让下一次下载直接报错暴露问题。
            }

            stopwatch.Restart();
            (exitCode, stderr, timedOut, _) = await RunCurlOnceAsync(
                curl, url, destination, headers, extraArgs, timeoutSeconds,
                resume: false, total, progress, stopwatch, cancellationToken).ConfigureAwait(false);
        }

        if (exitCode != 0)
        {
            throw timedOut
                ? new TimeoutException(L10n.T("curl 超时退出（exitCode={0}）：{1}", exitCode, stderr.Trim()))
                : new InvalidOperationException(L10n.T("curl 退出码 {0}：{1}", exitCode, stderr.Trim()));
        }

        if (!File.Exists(destination))
        {
            throw new FileNotFoundException(L10n.T("curl 报告成功但没有生成输出文件：{0}", destination));
        }

        var bytes = new FileInfo(destination).Length;
        progress?.Report(new TransferProgress(bytes, total is > 0 ? total.Value : bytes, 0, 0));
        return new CurlDownloadResult(bytes, exitCode, stderr.Trim());
    }

    private static bool IsHttpSource(string source)
        => source.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
           source.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static string MaskProxyForLog(string proxy)
        => Uri.TryCreate(proxy, UriKind.Absolute, out var uri) && uri.UserInfo.Length > 0
            ? proxy.Replace(uri.UserInfo, "***:***", StringComparison.Ordinal)
            : proxy;

    private static async Task<(int ExitCode, string StdErr, bool TimedOut, bool JobKilled)> RunCurlOnceAsync(
        string curl, string url, string destination,
        IReadOnlyDictionary<string, string>? headers, IReadOnlyList<string>? extraArgs,
        int timeoutSeconds, bool resume, long? total,
        IProgress<TransferProgress>? progress, Stopwatch watch, CancellationToken cancellationToken)
    {
        var arguments = new List<string>
        {
            "--location",
            "--fail",
            "--silent",
            "--show-error",
            "--output", destination,
            "--connect-timeout", "30"
        };

        // B13：curl 的 --interface 接受本地地址/网卡名。
        if (OutboundBinding.CurlInterface is { } boundInterface)
        {
            arguments.Add("--interface");
            arguments.Add(boundInterface);
        }

        // G03：curl 原生支持 http/https/socks4/socks5 代理。这里用同步解析（不做 PAC），
        // 因为子进程参数必须在启动前定好；PAC 求值结果在添加任务时已缓存到全局快照。
        if (SystemProxy.NormalizeProxyUrl(GlobalProxy.ResolveStatic(url).ProxyUrl) is { } curlProxy)
        {
            arguments.Add("--proxy");
            arguments.Add(curlProxy);
            // 供回归脚本断言「curl 真的拿到了代理」；口令不入日志。
            SiphonLog.Info(L10n.T("[curl] 走代理 {0}", MaskProxyForLog(curlProxy)));
        }
        if (timeoutSeconds > 0)
        {
            arguments.Add("--max-time");
            arguments.Add(timeoutSeconds.ToString(CultureInfo.InvariantCulture));
        }

        if (resume)
        {
            arguments.Add("--continue-at");
            arguments.Add("-");
        }

        if (headers is not null)
        {
            foreach (var pair in headers)
            {
                if (!string.IsNullOrWhiteSpace(pair.Key))
                {
                    arguments.Add("--header");
                    arguments.Add($"{pair.Key}: {pair.Value}");
                }
            }
        }

        if (extraArgs is not null)
        {
            arguments.AddRange(extraArgs);
        }

        arguments.Add(url);

        var info = new ProcessStartInfo { FileName = curl };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        long lastBytes = 0;
        var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var runner = new ProcessRunner(useJobObject: true);
        var runTask = runner.RunAsync(info, null, cancellationToken);
        var monitor = Task.Run(async () =>
        {
            try
            {
                while (!monitorCts.IsCancellationRequested)
                {
                    await Task.Delay(500, monitorCts.Token).ConfigureAwait(false);
                    if (!File.Exists(destination))
                    {
                        continue;
                    }

                    long length;
                    try
                    {
                        length = new FileInfo(destination).Length;
                    }
                    catch
                    {
                        continue;
                    }

                    if (progress is not null && length != lastBytes)
                    {
                        var seconds = Math.Max(watch.Elapsed.TotalSeconds, 0.001);
                        // 总长未知时如实上报 Total=0（不伪造进度百分比）。
                        var reportTotal = total is > 0 ? Math.Max(total.Value, length) : 0;
                        progress.Report(new TransferProgress(length, reportTotal, length / seconds, 0));
                        lastBytes = length;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 监控结束。
            }
            catch
            {
                // 文件系统瞬时错误不影响下载。
            }
        }, CancellationToken.None);

        ProcessResult result;
        try
        {
            result = await runTask.ConfigureAwait(false);
        }
        finally
        {
            monitorCts.Cancel();
            try
            {
                await monitor.ConfigureAwait(false);
            }
            catch
            {
                // 收尾监控任务。
            }
        }

        return (result.ExitCode, result.StdErr, result.TimedOut, result.JobKilled);
    }

    /// <summary>尽力探测下载总长度（HEAD + 重定向跟随）；失败返回 null，不影响主流程。</summary>
    private static async Task<long?> ProbeContentLengthAsync(string curl, string url,
        IReadOnlyDictionary<string, string>? headers, CancellationToken cancellationToken)
    {
        try
        {
            var arguments = new List<string> { "--head", "--silent", "--show-error", "--location" };
            if (OutboundBinding.CurlInterface is { } boundInterface)
            {
                arguments.Add("--interface");
                arguments.Add(boundInterface);
            }
            // G03：探测也要走同一个代理，否则取到的是代理环境下的长度差异。
            if (SystemProxy.NormalizeProxyUrl(GlobalProxy.ResolveStatic(url).ProxyUrl) is { } probeProxy)
            {
                arguments.Add("--proxy");
                arguments.Add(probeProxy);
            }
            if (headers is not null)
            {
                foreach (var pair in headers)
                {
                    if (!string.IsNullOrWhiteSpace(pair.Key))
                    {
                        arguments.Add("--header");
                        arguments.Add($"{pair.Key}: {pair.Value}");
                    }
                }
            }

            arguments.Add(url);

            var result = await ProcessRunner.RunAsync(curl, arguments, TimeSpan.FromSeconds(20),
                useJobObject: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                return null;
            }

            long? last = null;
            foreach (var line in result.StdOut.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                    long.TryParse(trimmed["Content-Length:".Length..].Trim(), out var length))
                {
                    last = length; // 跟随重定向时取最后一个 Content-Length
                }
            }

            return last is > 0 ? last : null;
        }
        catch
        {
            return null; // 探测失败不影响下载本身。
        }
    }

    /// <summary>解析 curl stderr 中的百分比行（仅在 curl 愿意输出进度时出现），返回最后看到的百分比。</summary>
    public static double? TryParsePercent(string line)
    {
        var match = PercentRegex.Match(line);
        return match.Success
            ? double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)
            : null;
    }
}

// MARK: - IFeatureService 服务

public sealed class CurlDownloadService : IFeatureService
{
    public string Name => "curl-download";
    public string Description => L10n.T("调用系统 curl.exe 下载（ftp/sftp/smb/rtsp/gopher/ldap 等协议族），返回字节数与退出码");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var url = FeatureResult.String(args, "url");
        var dest = FeatureResult.String(args, "dest");
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(dest))
        {
            return FeatureResult.Fail(L10n.T("url 与 dest 不能为空"));
        }

        try
        {
            var curl = SystemCurlEngine.TryResolveCurlPath();
            if (curl is null)
            {
                return FeatureResult.Fail(L10n.T("未找到系统 curl.exe（Win11 自带 C:\\Windows\\System32\\curl.exe），缺失时不会伪造下载结果"),
                    "curl_missing");
            }

            var extra = new List<string>();
            if (args.TryGetPropertyValue("extra", out var extraNode) && extraNode is JsonArray extraList)
            {
                foreach (var item in extraList)
                {
                    if (item is not null)
                    {
                        extra.Add(item.GetValue<string>());
                    }
                }
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (args.TryGetPropertyValue("headers", out var headerNode) && headerNode is JsonObject headerObject)
            {
                foreach (var pair in headerObject)
                {
                    if (pair.Value is not null)
                    {
                        headers[pair.Key] = pair.Value.GetValue<string>();
                    }
                }
            }

            var timeoutSeconds = FeatureResult.Int(args, "timeoutSeconds", 0);
            var result = await SystemCurlEngine.DownloadAsync(
                url, dest, extra, headers, timeoutSeconds,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return FeatureResult.Ok(node =>
            {
                node["bytes"] = result.Bytes;
                node["exitCode"] = result.ExitCode;
                node["output"] = result.Output;
                node["scheme"] = new Uri(url).Scheme.ToLowerInvariant();
            });
        }
        catch (DiskGuardException ex)
        {
            return FeatureResult.Fail(ex.Message, ex.Code);
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

public sealed class CurlProbeService : IFeatureService
{
    public string Name => "curl-probe";
    public string Description => L10n.T("探测系统 curl.exe 可用性与 URL 协议支持（available/supported/scheme）");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var url = FeatureResult.String(args, "url");
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return FeatureResult.Fail(L10n.T("url 必须是绝对地址"));
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        var supported = SystemCurlEngine.SupportedSchemes.Contains(scheme);
        var curlPath = SystemCurlEngine.TryResolveCurlPath();
        var available = false;
        string? note = null;

        if (curlPath is null)
        {
            note = L10n.T("未找到系统 curl.exe（Win11 自带 C:\\Windows\\System32\\curl.exe）");
        }
        else
        {
            try
            {
                var version = await ProcessRunner.RunAsync(curlPath, new[] { "--version" },
                    TimeSpan.FromSeconds(15), useJobObject: true,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                available = version.ExitCode == 0;
                if (!available)
                {
                    note = L10n.T("curl --version 退出码 {0}：{1}", version.ExitCode, version.StdErr.Trim());
                }
            }
            catch (Exception ex)
            {
                note = L10n.T("curl --version 执行失败：{0}", ex.Message);
            }
        }

        var node = new JsonObject
        {
            ["ok"] = available && supported,
            ["available"] = available,
            ["supported"] = supported,
            ["scheme"] = scheme
        };
        if (curlPath is not null)
        {
            node["curlPath"] = curlPath;
        }

        if (note is not null)
        {
            node["note"] = note;
        }

        if (!available || !supported)
        {
            node["error"] = !supported
                ? L10n.T("协议 {0} 不在系统 curl 支持列表内", scheme)
                : note ?? L10n.T("系统 curl.exe 不可用");
        }

        return node;
    }
}
