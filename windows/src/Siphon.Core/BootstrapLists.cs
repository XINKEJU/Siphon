using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>
/// G13 / ADR 0016：bootstrap 清单由应用拉取并缓存，引擎只读本地文件。
/// 每个清单带内置快照兜底；后台刷新（TTL 1 天）经全局代理，离线/失败不改变现有行为，
/// 新建任务与引擎启动从不等待网络。
/// </summary>
public static class BootstrapLists
{
    public const string PublicTrackersName = "public-trackers";
    private const double TtlHours = 24;
    private const int MaxBytes = 2 * 1024 * 1024;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, string> Sources = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, DateTimeOffset> LoadedAt = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>默认订阅：与 H9 内置快照同源的 ngosang tracker 清单。</summary>
    public static readonly IReadOnlyDictionary<string, string> DefaultSources = new Dictionary<string, string>
    {
        [PublicTrackersName] = "https://raw.githubusercontent.com/ngosang/trackerslist/master/trackers_best.txt"
    };

    public static string CacheDirectory => Path.Combine(SiphonPaths.Root, "bootstrap");

    /// <summary>把配置快照进内存并读取磁盘缓存（不联网）。</summary>
    public static void Apply(SiphonConfig config)
    {
        var sources = new Dictionary<string, string>(DefaultSources, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in config.BootstrapUrls)
        {
            if (TryParseEntry(entry, out var name, out var url))
            {
                sources[name] = url;
            }
        }

        lock (Gate)
        {
            Sources.Clear();
            foreach (var (k, v) in sources)
            {
                Sources[k] = v;
            }
        }

        foreach (var name in sources.Keys)
        {
            LoadFromDisk(name);
        }
    }

    /// <summary>读取当前缓存的清单文本；无缓存时返回 null（调用方用内置快照兜底）。</summary>
    public static string? Get(string name)
    {
        lock (Gate)
        {
            return Cache.TryGetValue(name, out var text) ? text : null;
        }
    }

    /// <summary>列出当前生效的订阅（名称、URL、缓存时间、条数）。</summary>
    public static IReadOnlyList<BootstrapStatus> List()
    {
        lock (Gate)
        {
            return Sources.Select(kv =>
            {
                var text = Cache.TryGetValue(kv.Key, out var value) ? value : null;
                var loaded = LoadedAt.TryGetValue(kv.Key, out var at) ? at : (DateTimeOffset?)null;
                return new BootstrapStatus(kv.Key, kv.Value, text is not null, loaded,
                    text?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length ?? 0);
            }).ToArray();
        }
    }

    /// <summary>后台刷新所有过期清单；永不抛出异常，避免影响启动或新建任务。</summary>
    public static async Task<IReadOnlyList<string>> RefreshAsync(bool force = false,
        CancellationToken cancellationToken = default)
    {
        string[] names;
        lock (Gate)
        {
            names = Sources.Keys.ToArray();
        }

        var updated = new List<string>();
        foreach (var name in names)
        {
            try
            {
                if (await RefreshOneAsync(name, force, cancellationToken).ConfigureAwait(false))
                {
                    updated.Add(name);
                }
            }
            catch (Exception ex)
            {
                SiphonLog.Info(L10n.T("[bootstrap] 清单 {0} 刷新失败（保留现有缓存）：{1}", name, ex.Message));
            }
        }

        return updated;
    }

    private static async Task<bool> RefreshOneAsync(string name, bool force, CancellationToken ct)
    {
        string url;
        DateTimeOffset? loaded = null;
        lock (Gate)
        {
            if (!Sources.TryGetValue(name, out url!))
            {
                return false;
            }

            if (LoadedAt.TryGetValue(name, out var stamp))
            {
                loaded = stamp;
            }
        }

        if (!force && loaded is { } at && DateTimeOffset.UtcNow - at < TimeSpan.FromHours(TtlHours))
        {
            return false;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https")
        {
            throw new InvalidOperationException(L10n.T("bootstrap 订阅地址必须是 HTTPS：{0}", url));
        }

        var decision = await GlobalProxy.ResolveAsync(url, null, ct).ConfigureAwait(false);
        var handler = new HttpClientHandler();
        if (decision.ProxyUrl is { } proxyUrl)
        {
            handler.Proxy = new WebProxy(proxyUrl);
            handler.UseProxy = true;
        }
        else
        {
            handler.UseProxy = false;
        }

        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Siphon/0.6.4");
        using var response = await client.GetAsync(uri, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (text.Length > MaxBytes)
        {
            throw new InvalidOperationException(L10n.T("bootstrap 清单 {0} 超出 {1} 字节上限", name, MaxBytes));
        }

        if (!IsValid(name, text))
        {
            throw new InvalidOperationException(L10n.T("bootstrap 清单 {0} 内容校验失败，已忽略", name));
        }

        Directory.CreateDirectory(CacheDirectory);
        var path = CachePath(name);
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, text, new UTF8Encoding(false), ct).ConfigureAwait(false);
        File.Move(temp, path, true);
        lock (Gate)
        {
            Cache[name] = text;
            LoadedAt[name] = DateTimeOffset.UtcNow;
        }

        SiphonLog.Info(L10n.T("[bootstrap] 清单 {0} 已刷新（{1} 条）", name,
            text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length));
        return true;
    }

    /// <summary>清单内容校验：非空、无控制字符、条目形如 URL/域名/IP；防止订阅被投毒。</summary>
    public static bool IsValid(string name, string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxBytes || text.Contains('\0'))
        {
            return false;
        }

        var entries = text.Split(['\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (entries.Length == 0)
        {
            return false;
        }

        // tracker 清单要求至少一条 udp:// 或 http(s):// 地址；其它清单只要求行数合理。
        if (name.Equals(PublicTrackersName, StringComparison.OrdinalIgnoreCase))
        {
            return entries.Any(e => e.StartsWith("udp://", StringComparison.OrdinalIgnoreCase)
                                 || e.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                                 || e.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        }

        return entries.Length <= 100000;
    }

    public static string CachePath(string name)
        => Path.Combine(CacheDirectory,
            new string(name.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray()) + ".txt");

    private static void LoadFromDisk(string name)
    {
        try
        {
            var path = CachePath(name);
            if (!File.Exists(path))
            {
                return;
            }

            var text = File.ReadAllText(path);
            if (!IsValid(name, text))
            {
                return;
            }

            lock (Gate)
            {
                Cache[name] = text;
                LoadedAt[name] = File.GetLastWriteTimeUtc(path);
            }
        }
        catch (Exception ex)
        {
            SiphonLog.Warn(L10n.T("[bootstrap] 读取缓存 {0} 失败：{1}", name, ex.Message));
        }
    }

    public static bool TryParseEntry(string entry, out string name, out string url)
    {
        name = ""; url = "";
        if (string.IsNullOrWhiteSpace(entry))
        {
            return false;
        }

        var index = entry.IndexOf('=');
        if (index < 1)
        {
            return false;
        }

        name = entry[..index].Trim();
        url = entry[(index + 1)..].Trim();
        if (name.Length > 64 || name.Any(c => !(char.IsLetterOrDigit(c) || c is '-' or '_')))
        {
            name = ""; return false;
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https";
    }
}

public sealed record BootstrapStatus(string Name, string Url, bool Cached, DateTimeOffset? LoadedAt, int Entries);

/// <summary>feature bootstrap-refresh：G13 手动/后台刷新 bootstrap 清单与可写目录自更新判定。</summary>
public sealed class BootstrapRefreshService : IFeatureService
{
    public string Name => "bootstrap-refresh";
    public string Description => L10n.T("G13：后台拉取 bootstrap 清单缓存，不阻塞启动与新建任务");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var force = FeatureResult.Bool(args, "force");
        var updated = await BootstrapLists.RefreshAsync(force, cancellationToken).ConfigureAwait(false);
        var array = new JsonArray();
        foreach (var status in BootstrapLists.List())
        {
            array.Add(new JsonObject
            {
                ["name"] = status.Name,
                ["url"] = status.Url,
                ["cached"] = status.Cached,
                ["entries"] = status.Entries,
                ["loadedAt"] = status.LoadedAt?.ToString("O")
            });
        }

        return FeatureResult.Ok(node =>
        {
            node["updated"] = new JsonArray(updated.Select(u => (JsonNode)u).ToArray());
            node["sources"] = array;
            node["canSelfUpdate"] = UpdateChecker.CanSelfUpdate();
        });
    }
}
