using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;

namespace Siphon.Core;

/// <summary>
/// G4（对标 Ghost-Downloader-3 github_pack）：GitHub / HuggingFace 镜像加速。
///
/// - 命中 GitHub 系（github.com / raw / gist / codeload / objects）与 HF 系
///   （huggingface.co / cdn-lfs-*）的地址按镜像清单做「频闪竞速」选路；
/// - 竞速：原站先探测总长，随后各镜像按 400ms 间隔错峰启动 Range 0-0 探测，
///   第一个返回 2xx 且总长与原站一致（原站不可达时只要求 2xx）的镜像胜出；
///   全部失败自动回落原站地址，绝不因镜像故障拖垮下载；
/// - 胜出结果按主机缓存 10 分钟，期间同一站点的新任务直接复用，不再竞速；
/// - 镜像健康度并入 HostHealthStore，连续失败的镜像由冷却机制自然沉底。
/// </summary>
public static class GitHubAccelerator
{
    /// <summary>内置镜像前缀（ghproxy 家族，须以 / 结尾）。Ghost 的清单口径的快照。</summary>
    public static readonly string[] DefaultMirrors =
    [
        "https://ghproxy.net/",
        "https://gh-proxy.com/",
        "https://ghfast.top/",
        "https://ghproxy.cc/",
        "https://gh.llkk.cc/",
    ];

    private const string HuggingFaceMirror = "https://hf-mirror.com/";
    private const int RaceStaggerMs = 400;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);

    private static readonly object Lock = new();
    private static readonly Dictionary<string, (string Url, DateTimeOffset At)> WinnerCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> GithubHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com", "raw.githubusercontent.com", "gist.githubusercontent.com",
        "codeload.github.com", "objects.githubusercontent.com",
    };

    private static readonly HashSet<string> HuggingFaceHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "huggingface.co", "cdn-lfs.huggingface.co", "cdn-lfs-us-1.huggingface.co",
        "cdn-lfs-eu-1.huggingface.co", "cdn-lfs.hf.co",
    };

    /// <summary>镜像清单：用户自定义优先，空则用内置默认。</summary>
    public static IReadOnlyList<string> Mirrors(IReadOnlyList<string> custom)
        => custom is { Count: > 0 } && custom.Any(m => !string.IsNullOrWhiteSpace(m))
            ? custom.Where(m => !string.IsNullOrWhiteSpace(m)).Select(NormalizeMirror).ToArray()
            : DefaultMirrors;

    private static string NormalizeMirror(string mirror)
    {
        var trimmed = mirror.Trim().TrimEnd('/');
        // hf-mirror 特例：整域替换而不是前缀拼接。
        return trimmed.EndsWith("hf-mirror.com", StringComparison.OrdinalIgnoreCase)
            ? HuggingFaceMirror
            : trimmed + "/";
    }

    public static bool IsAcceleratable(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
           (GithubHosts.Contains(uri.Host) || HuggingFaceHosts.Contains(uri.Host));

    /// <summary>镜像前缀拼接；HF 系走整域替换。</summary>
    public static string Transform(string url, string mirror)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return url;
        }

        if (HuggingFaceHosts.Contains(uri.Host))
        {
            return HuggingFaceMirror + url;
        }

        return mirror.EndsWith("/", StringComparison.Ordinal) ? mirror + url : mirror + "/" + url;
    }

    /// <summary>
    /// 竞速选路：返回用于下载的地址（可能是镜像或原站）。探测失败一律回落原站。
    /// </summary>
    public static async Task<string> ResolveAsync(string url, IReadOnlyList<string> customMirrors,
        IReadOnlyDictionary<string, string>? headers, CancellationToken cancellationToken)
    {
        if (!IsAcceleratable(url))
        {
            return url;
        }

        lock (Lock)
        {
            if (WinnerCache.TryGetValue(url, out var hit) &&
                DateTimeOffset.UtcNow - hit.At < CacheTtl)
            {
                return hit.Url;
            }
        }

        using var client = OutboundBinding.CreateClient() ?? new HttpClient();
        client.Timeout = TimeSpan.FromSeconds(12);

        // 原站基准：拿总长（拿不到也继续——镜像只要求返回 2xx 即可参选）。
        long? expectedTotal = null;
        try
        {
            expectedTotal = await ProbeTotalAsync(client, url, headers, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // 原站探测失败不阻塞竞速：有可能整站被墙，镜像反而是唯一通路。
        }

        var winners = Mirrors(customMirrors)
            .Select(mirror => (mirror, candidate: Transform(url, mirror)))
            .Where(x => !string.Equals(x.candidate, url, StringComparison.Ordinal))
            .ToArray();

        using var gate = new SemaphoreSlim(1, 1);
        string? winner = null;
        var races = winners.Select(async (entry, index) =>
        {
            try
            {
                await Task.Delay(index * RaceStaggerMs, cancellationToken).ConfigureAwait(false);
                var total = await ProbeTotalAsync(client, entry.candidate, headers, cancellationToken)
                    .ConfigureAwait(false);
                var ok = expectedTotal is null || total is null || total == expectedTotal;
                if (!ok)
                {
                    return;
                }

                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    winner ??= entry.candidate; // 频闪顺序即优先级：先到先得
                }
                finally
                {
                    gate.Release();
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 单个镜像失败只影响它自己，竞速继续。
            }
        }).ToArray();

        try
        {
            await Task.WhenAll(races).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // 汇总层面的异常已在各分支吃掉，这里保底。
        }

        var chosen = winner ?? url;
        lock (Lock)
        {
            WinnerCache[url] = (chosen, DateTimeOffset.UtcNow);
            if (WinnerCache.Count > 200)
            {
                foreach (var key in WinnerCache.Where(kv => DateTimeOffset.UtcNow - kv.Value.At > CacheTtl)
                             .Select(kv => kv.Key).ToArray())
                {
                    WinnerCache.Remove(key);
                }
            }
        }

        return chosen;
    }

    /// <summary>Range 0-0 探测，返回 Content-Range 总长（无 Range 支持时回退 ContentLength）。</summary>
    private static async Task<long?> ProbeTotalAsync(HttpClient client, string url,
        IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url));
        request.Headers.Range = new RangeHeaderValue(0, 0);
        if (headers is not null)
        {
            foreach (var pair in headers)
            {
                if (!string.Equals(pair.Key, "Range", StringComparison.OrdinalIgnoreCase))
                {
                    request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
                }
            }
        }
        else
        {
            request.Headers.UserAgent.ParseAdd("Siphon/0.6.4 (Windows)");
        }

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            return response.Content.Headers.ContentRange?.Length;
        }

        return response.IsSuccessStatusCode ? response.Content.Headers.ContentLength : null;
    }
}

/// <summary>
/// G4 下载引擎装饰器：命中加速名单的任务在开跑前竞速选路（改写 task.Source 指向
/// 胜出镜像），失败回落原站；其余任务直通。装饰器保持内层引擎名，界面显示不变。
/// </summary>
public sealed class GitHubAcceleratorEngine : IDownloadEngine
{
    private readonly IDownloadEngine _inner;
    private readonly Func<bool> _enabled;
    private readonly Func<IReadOnlyList<string>> _mirrors;

    public GitHubAcceleratorEngine(IDownloadEngine inner, Func<bool> enabled, Func<IReadOnlyList<string>> mirrors)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _enabled = enabled;
        _mirrors = mirrors;
    }

    public string Name => _inner.Name;

    public bool CanHandle(DownloadTask task) => _inner.CanHandle(task);

    public async Task RunAsync(DownloadTask task, IProgress<TransferProgress> progress,
        CancellationToken cancellationToken)
    {
        if (_enabled() && GitHubAccelerator.IsAcceleratable(task.Source))
        {
            try
            {
                task.Source = await GitHubAccelerator.ResolveAsync(
                    task.Source, _mirrors(), task.Headers, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 竞速整体失败（含取消之外的一切）不阻塞下载：Source 保持原址。
            }
        }

        await _inner.RunAsync(task, progress, cancellationToken).ConfigureAwait(false);
    }
}
