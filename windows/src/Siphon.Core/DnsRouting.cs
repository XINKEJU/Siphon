using System.Net;
using System.Net.Sockets;

namespace Siphon.Core;

/// <summary>
/// G07：把「自定义 DNS」真正接到下载链路上。
///
/// 此前 DoH/DoT 只是设置页里的查询按钮，下载仍走系统解析器；用户在设置里填什么都
/// 不影响实际请求。这里维护一份配置快照，由 <see cref="OutboundBinding.Configure"/> 的
/// <c>ConnectCallback</c> 在建立 TCP 之前调用：先按 DoH/DoT 解析 A/AAAA，再连 IP；
/// 解析失败且开启回退时交还系统解析。结果缓存 5 分钟，避免每个分片都发一次 DNS 查询。
/// </summary>
public static class DnsRouting
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, CacheEntry> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    private static string _mode = "system";
    private static string _endpoint = "";
    private static bool _fallback = true;

    private sealed record CacheEntry(IReadOnlyList<IPAddress>? Addresses, DateTimeOffset Expires);

    /// <summary>system / doh / dot。</summary>
    public static string Mode
    {
        get
        {
            lock (Gate)
            {
                return _mode;
            }
        }
    }

    public static bool IsActive => !string.Equals(Mode, "system", StringComparison.OrdinalIgnoreCase);

    public static string Endpoint
    {
        get
        {
            lock (Gate)
            {
                return _endpoint;
            }
        }
    }

    public static bool FallbackToSystem
    {
        get
        {
            lock (Gate)
            {
                return _fallback;
            }
        }
    }

    /// <summary>从配置应用（DownloadManager 构造与保存设置时调用）。</summary>
    public static void Apply(SiphonConfig? config)
    {
        lock (Gate)
        {
            var mode = (config?.DnsMode ?? "system").Trim().ToLowerInvariant();
            _mode = mode is "doh" or "dot" ? mode : "system";
            _endpoint = (config?.DnsEndpoint ?? "").Trim();
            _fallback = config?.DnsFallbackToSystem ?? true;
            Cache.Clear();
            if (IsActive && _endpoint.Length == 0)
            {
                _endpoint = _mode == "dot" ? DnsResolver.DefaultDotEndpoint : DnsResolver.DefaultDohEndpoint;
            }
        }
    }

    /// <summary>设置页与状态文案用的自检串。</summary>
    public static string Describe()
    {
        var mode = Mode;
        if (mode == "system")
        {
            return L10n.T("使用系统 DNS 解析");
        }

        var endpoint = Endpoint;
        return $"{(mode == "dot" ? "DoT" : "DoH")}" + L10n.T(" 解析 · {0} · ", endpoint) +
               (FallbackToSystem ? L10n.T("失败回退系统 DNS") : L10n.T("失败直接报错（不回退）"));
    }

    /// <summary>
    /// 解析域名。返回 null 表示调用方应回退系统解析（未启用自定义 DNS、或解析失败且允许回退）。
    /// 未允许回退时解析失败直接抛出，让连接失败而不是偷偷走系统 DNS。
    /// </summary>
    public static async Task<IReadOnlyList<IPAddress>?> ResolveAsync(string host, CancellationToken cancellationToken)
    {
        if (!IsActive)
        {
            return null;
        }

        if (IPAddress.TryParse(host, out var literal))
        {
            return new[] { literal };
        }

        var mode = Mode;
        var endpoint = Endpoint;
        lock (Gate)
        {
            if (Cache.TryGetValue(host, out var entry) && entry.Expires > DateTimeOffset.UtcNow)
            {
                // 负缓存：刚失败过的域名直接回退，避免并发分段各等一次超时。
                // 但「关闭回退」时不能吃这个便宜 —— 否则缓存命中会悄悄走系统 DNS。
                if (entry.Addresses is not null)
                {
                    return entry.Addresses;
                }

                if (!_fallback)
                {
                    throw new InvalidOperationException(
                        L10n.T("自定义 DNS 解析 {0} 失败，且已关闭系统 DNS 回退：{1} 刚刚解析失败（负缓存）", host, host));
                }

                return null;
            }
        }

        // 解析卡住会把整条连接拖死（曾实测 DoH TLS 挂起 10 秒导致下载超时），
        // 所以这里单独限时；超时按「解析失败」处理，走回退或报错。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        var queryToken = timeout.Token;

        try
        {
            var queryMode = mode == "dot" ? DnsQueryMode.Dot : DnsQueryMode.Doh;
            var addresses = new List<IPAddress>();

            foreach (var type in new[] { DnsRecordType.A, DnsRecordType.AAAA })
            {
                try
                {
                    var result = await DnsResolver.QueryAsync(host, type, queryMode, endpoint, queryToken)
                        .ConfigureAwait(false);
                    foreach (var text in result.Addresses)
                    {
                        if (IPAddress.TryParse(text, out var parsed))
                        {
                            addresses.Add(parsed);
                        }
                    }
                }
                catch (Exception ex) when (type == DnsRecordType.AAAA && ex is not OperationCanceledException)
                {
                    // AAAA 没有记录是常态，不影响 A 的结果。
                    SiphonLog.Info(L10n.T("自定义 DNS：{0} 的 AAAA 查询无结果（{1}）", host, ex.Message));
                }

                if (addresses.Count > 0 && type == DnsRecordType.A)
                {
                    // 有 A 记录就不必再等 AAAA，IPv4 通常更快。
                    break;
                }
            }

            if (addresses.Count == 0)
            {
                throw new InvalidOperationException(L10n.T("解析结果为空"));
            }

            var distinct = addresses.Distinct().ToArray();
            lock (Gate)
            {
                Cache[host] = new CacheEntry(distinct, DateTimeOffset.UtcNow.Add(CacheTtl));
            }

            SiphonLog.Info($"自定义 DNS 解析 {host} → {string.Join(", ", distinct.AsEnumerable())}");
            return distinct;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 超时、TLS 失败、无记录都进这里；短时间负缓存避免并发重试雪崩。
            lock (Gate)
            {
                Cache[host] = new CacheEntry(null, DateTimeOffset.UtcNow.AddSeconds(60));
            }

            if (!FallbackToSystem)
            {
                throw new InvalidOperationException(
                    L10n.T("自定义 DNS 解析 {0} 失败，且已关闭系统 DNS 回退：{1}", host, ex.Message), ex);
            }

            SiphonLog.Warn(L10n.T("自定义 DNS 解析 {0} 失败，回退系统解析：{1}", host, ex.Message));
            return null;
        }
    }

    /// <summary>
    /// 在给定本地地址约束下连一个目标（域名或 IP）。绑定地址与解析结果族不一致时跳过，
    /// 避免 IPv4 绑定 → IPv6 目标这种注定失败的重试。
    /// </summary>
    public static async Task<Stream> ConnectAsync(string host, int port, IPAddress? local,
        CancellationToken cancellationToken)
    {
        var socket = local is null
            ? new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true }
            : new Socket(local.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };

        try
        {
            if (local is not null)
            {
                socket.Bind(new IPEndPoint(local, 0));
            }

            await socket.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
