using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>
/// B3 — Peers 连接表的 geo 国家解析。
///
/// 数据源分层（与「离线优先、不撒谎」的项目口径一致）：
/// 1. 特殊地址离线判定：回环 / 局域网（RFC 1918、链路本地、ULA）/ CGNAT /
///    IPv6 保留段 —— 无需网络，直接给中文标签；
/// 2. 本地持久缓存 `%LOCALAPPDATA%\Siphon\geo-cache.json`（ip → 国家码，
///    上限 10000 条，原子写），进程重启后仍命中；
/// 3. 缓存未命中且网络可用时，批量查询 ip-api.com/batch（免费接口，100 IP/次、
///    15 次/分钟限流——全局节流至少 4.5 秒一次），结果写回缓存；
/// 4. 查询失败（离线/限流/超时）不缓存失败结果，下一个刷新周期自然重试；
///    拿不到就显示「未知」，不伪造国家。
/// </summary>
public static class PeerGeoStore
{
    private const int CacheCapacity = 10_000;
    private static readonly object Lock = new();
    private static Dictionary<string, string>? _cache;
    private static DateTime _lastBatchUtc = DateTime.MinValue;

    /// <summary>解析给定 IP 列表的国家码；返回 ip → 国家码（特殊段给中文标签，未知为空串）。</summary>
    public static async Task<IReadOnlyDictionary<string, string>> ResolveAsync(
        IEnumerable<string> ips, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var misses = new List<string>();

        foreach (var ip in ips.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!IPAddress.TryParse(Normalize(ip), out var address))
            {
                result[ip] = "";
                continue;
            }

            var special = SpecialLabel(address);
            if (special is not null)
            {
                result[ip] = special;
                continue;
            }

            var cached = CachedCountry(ip);
            if (cached.Length > 0)
            {
                result[ip] = cached;
            }
            else
            {
                misses.Add(ip);
            }
        }

        if (misses.Count > 0)
        {
            foreach (var (ip, code) in await BatchLookupAsync(misses, cancellationToken).ConfigureAwait(false))
            {
                result[ip] = code;
            }
        }

        return result;
    }

    /// <summary>同步读取当前缓存（UI 刷新行时用；未命中显示「未知」，异步预热后下个 tick 生效）。</summary>
    public static string CachedCountry(string ip)
    {
        lock (Lock)
        {
            if (_cache is { } cache && cache.TryGetValue(ip, out var code))
            {
                return code;
            }
        }

        LoadCache();
        lock (Lock)
        {
            return _cache is { } loaded && loaded.TryGetValue(ip, out var code) ? code : "";
        }
    }

    /// <summary>后台预热：把未知 IP 丢进批量解析并写缓存；失败静默（UI 不受影响）。</summary>
    public static void WarmAsync(IEnumerable<string> ips, CancellationToken cancellationToken = default)
    {
        var list = ips.Where(ip => IPAddress.TryParse(Normalize(ip), out _)).Distinct().ToList();
        if (list.Count == 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await ResolveAsync(list, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // 网络不可用/限流：不缓存失败，下个刷新周期自然重试。
            }
        }, CancellationToken.None);
    }

    /// <summary>清空 geo 缓存（feature 调试用）。</summary>
    public static void Clear()
    {
        lock (Lock)
        {
            _cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            File.Delete(CacheFile);
        }
        catch
        {
            // 文件不存在或被占用：忽略。
        }
    }

    private static string CacheFile => Path.Combine(SiphonPaths.Root, "geo-cache.json");

    private static string Normalize(string ip)
        => ip.Trim().StartsWith("::ffff:", StringComparison.Ordinal) ? ip.Trim()[7..] : ip.Trim();

    private static string? SpecialLabel(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
        {
            return L10n.T("回环");
        }

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            if (bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
                (bytes[0] == 192 && bytes[1] == 168))
            {
                return L10n.T("局域网");
            }

            if (bytes[0] == 100 && bytes[1] is >= 64 and <= 127)
            {
                return L10n.T("运营商内网");
            }

            if (bytes[0] == 169 && bytes[1] == 254)
            {
                return L10n.T("链路本地");
            }

            return null;
        }

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || IsUla(address))
            {
                return L10n.T("局域网");
            }
        }

        return null;
    }

    private static bool IsUla(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.Length == 16 && (bytes[0] & 0xFE) == 0xFC;
    }

    private static void LoadCache()
    {
        lock (Lock)
        {
            if (_cache is not null)
            {
                return;
            }

            var loaded = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(CacheFile))
                {
                    var node = JsonNode.Parse(File.ReadAllText(CacheFile));
                    if (node is JsonObject obj)
                    {
                        foreach (var (ip, code) in obj)
                        {
                            if (code is not null)
                            {
                                loaded[ip] = code.ToString();
                            }
                        }
                    }
                }
            }
            catch
            {
                // 缓存损坏当作空表，下次成功查询会重写。
            }

            _cache = loaded;
        }
    }

    private static void SaveCache()
    {
        lock (Lock)
        {
            if (_cache is not { } cache || cache.Count == 0)
            {
                return;
            }

            try
            {
                // 超过容量时丢弃最早的条目（字典保序，先写入的先淘汰）。
                while (cache.Count > CacheCapacity)
                {
                    var oldest = cache.Keys.First();
                    cache.Remove(oldest);
                }

                var obj = new JsonObject();
                foreach (var (ip, code) in cache)
                {
                    obj[ip] = code;
                }

                var tmp = CacheFile + ".tmp";
                File.WriteAllText(tmp, obj.ToJsonString());
                File.Move(tmp, CacheFile, true);
            }
            catch
            {
                // 落盘失败不影响本次结果，下次再写。
            }
        }
    }

    private static async Task<IReadOnlyList<(string Ip, string Code)>> BatchLookupAsync(
        IReadOnlyList<string> ips, CancellationToken cancellationToken)
    {
        // 免费接口 15 次/分钟：全局节流，至少间隔 4.5 秒。
        lock (Lock)
        {
            if (DateTime.UtcNow - _lastBatchUtc < TimeSpan.FromSeconds(4.5))
            {
                return Array.Empty<(string, string)>();
            }

            _lastBatchUtc = DateTime.UtcNow;
        }

        var batch = ips.Take(100).ToList();
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
            var url = "http://ip-api.com/batch?fields=status,countryCode";
            var body = new JsonArray();
            foreach (var ip in batch)
            {
                body.Add(ip);
            }

            using var content = new StringContent(
                body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
            using var response = await http.PostAsync(url, content, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return Array.Empty<(string, string)>();
            }

            var array = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false)) as JsonArray;
            if (array is null)
            {
                return Array.Empty<(string, string)>();
            }

            var resolved = new List<(string, string)>();
            lock (Lock)
            {
                _cache ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var changed = false;
                for (var i = 0; i < array.Count && i < batch.Count; i++)
                {
                    var entry = array[i] as JsonObject;
                    // status=fail（保留段等）缓存空串：避免同批 IP 每个刷新周期反复查询。
                    var code = entry?["status"]?.ToString() == "success"
                        ? entry["countryCode"]?.ToString() ?? ""
                        : "";
                    if (_cache.TryGetValue(batch[i], out var existing) && existing == code)
                    {
                        continue;
                    }

                    _cache[batch[i]] = code;
                    changed = true;
                    resolved.Add((batch[i], code));
                }

                if (changed)
                {
                    SaveCache();
                }
            }

            return resolved;
        }
        catch
        {
            // 网络/解析失败：全部留未知，不缓存失败。
            return Array.Empty<(string, string)>();
        }
    }
}

/// <summary>
/// B3 — Peers 连接表的 RTT 实测：对远端 IP 发一次 ICMP Echo（1 秒超时），
/// 结果缓存 60 秒；不响应 ICMP 的 peer 显示「—」。并发上限 8，避免一次
/// 刷新周期打几十个 ping。
/// </summary>
public static class PeerRttStore
{
    private const int CacheSeconds = 60;
    private static readonly object Lock = new();
    private static readonly Dictionary<string, (long? Rtt, DateTime At)> Results = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim Gate = new(8, 8);

    /// <summary>同步读取缓存值（UI 行构建时用）；null 表示尚未实测，空串表示实测不通。</summary>
    public static string CachedRtt(string ip)
    {
        lock (Lock)
        {
            if (Results.TryGetValue(ip, out var hit))
            {
                return hit.Rtt is { } rtt ? $"{rtt} ms" : "-";
            }
        }

        WarmAsync(new[] { ip });
        return "";
    }

    /// <summary>批量预热：超期条目重新 ping；失败也缓存（显示「—」），避免每 4 秒重复打。</summary>
    public static void WarmAsync(IEnumerable<string> ips)
    {
        var due = new List<string>();
        lock (Lock)
        {
            foreach (var ip in ips.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Results.TryGetValue(ip, out var hit) ||
                    DateTime.UtcNow - hit.At > TimeSpan.FromSeconds(CacheSeconds))
                {
                    due.Add(ip);
                }
            }
        }

        if (due.Count == 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.WhenAll(due.Select(PingOneAsync)).ConfigureAwait(false);
        }, CancellationToken.None);
    }

    private static async Task PingOneAsync(string ip)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            long? rtt = null;
            try
            {
                using var ping = new Ping();
                var reply = await ping.SendPingAsync(ip, 1000).ConfigureAwait(false);
                if (reply.Status == IPStatus.Success)
                {
                    rtt = reply.RoundtripTime;
                }
            }
            catch
            {
                // 防火墙/无路由：视为不通。
            }

            lock (Lock)
            {
                Results[ip] = (rtt, DateTime.UtcNow);
            }
        }
        finally
        {
            Gate.Release();
        }
    }
}

// MARK: - IFeatureService 服务

/// <summary>
/// `feature peer-geo` — B3 geo/RTT 查询。
/// action=lookup ips=a,b,c：国家码解析（含缓存命中与批量查询）。
/// action=rtt ips=a,b,c：ICMP RTT 实测（等待结果，供冒烟测试）。
/// action=clear：清空 geo 缓存文件。
/// </summary>
public sealed class PeerGeoService : IFeatureService
{
    public string Name => "peer-geo";
    public string Description => L10n.T("B3 Peers 连接表 geo 国家（离线标签+缓存+批量解析）与 ICMP RTT 实测");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var action = args["action"]?.ToString() ?? "lookup";
        var ipList = (args["ips"]?.ToString() ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        if (action == "clear")
        {
            PeerGeoStore.Clear();
            return FeatureResult.Ok(node =>
            {
                node["cleared"] = true;
            });
        }

        if (ipList.Count == 0)
        {
            return FeatureResult.Fail(L10n.T("ips 不能为空（逗号分隔）"));
        }

        if (action == "rtt")
        {
            var tasks = ipList.Select(async ip =>
            {
                try
                {
                    using var ping = new Ping();
                    var reply = await ping.SendPingAsync(ip, 2000).ConfigureAwait(false);
                    return reply.Status == IPStatus.Success ? (long?)reply.RoundtripTime : null;
                }
                catch
                {
                    return null;
                }
            }).ToList();
            var rtts = await Task.WhenAll(tasks).ConfigureAwait(false);
            return FeatureResult.Ok(node =>
            {
                var results = new JsonObject();
                for (var i = 0; i < ipList.Count; i++)
                {
                    results[ipList[i]] = rtts[i] is { } rtt ? $"{rtt} ms" : "-";
                }

                node["rtt"] = results;
            });
        }

        var geo = await PeerGeoStore.ResolveAsync(ipList, cancellationToken).ConfigureAwait(false);
        return FeatureResult.Ok(node =>
        {
            var results = new JsonObject();
            foreach (var (ip, code) in geo)
            {
                results[ip] = code.Length > 0 ? code : L10n.T("未知");
            }

            node["geo"] = results;
            node["source"] = "special-ranges + local-cache + ip-api-batch";
        });
    }
}
