using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>一块可用出站网卡（一个接口可能有多条地址，这里按地址逐条列出）。</summary>
public sealed record OutboundInterfaceInfo(
    string Id,
    string Name,
    string Address,
    string Family,
    string Description,
    bool IsLoopback,
    bool IsUp);

/// <summary>绑定自检的结果：真实用哪个本地端点连出去。</summary>
public sealed record OutboundProbeResult(
    string Target,
    string? LocalEndPoint,
    bool Success,
    string? Error,
    double ElapsedMs);

/// <summary>
/// B13：出站地址选择。
///
/// Windows 上「多网卡」有两种含义，这里都支持：
/// 1. 指定源地址（<see cref="IPAddress"/>）——通过 SocketsHttpHandler.ConnectCallback 先 Bind
///    再 Connect，aria2 用 <c>--interface</c>、curl 用 <c>--interface</c>、yt-dlp 用
///    <c>--source-address</c> 表达同一语义；
/// 2. 指定网卡——网卡名/ID 在这里先解析成它的首选 IP，再按 1 处理，避免各引擎对网卡名的
///    支持差异（aria2 接受接口名，curl 需要地址）。
///
/// 未配置时一律返回空，调用方继续用原来的静态客户端，行为与旧版本完全一致。
/// </summary>
public static class OutboundBinding
{
    private static readonly object Gate = new();
    private static string _configured = "";
    private static IPAddress? _address;

    /// <summary>配置里保存的原始值（网卡 ID / 网卡名 / IP，空表示系统默认路由）。</summary>
    public static string Configured
    {
        get
        {
            lock (Gate)
            {
                return _configured;
            }
        }
    }

    /// <summary>解析后的绑定地址；null 表示不绑定。</summary>
    public static IPAddress? Address
    {
        get
        {
            lock (Gate)
            {
                return _address;
            }
        }
    }

    public static bool IsActive => Address is not null;

    /// <summary>从配置应用（DownloadManager 构造与保存设置时调用）。</summary>
    public static void Apply(SiphonConfig? config)
    {
        var raw = Normalize(config?.OutboundInterface);
        lock (Gate)
        {
            if (string.Equals(_configured, raw, StringComparison.Ordinal))
            {
                return;
            }

            _configured = raw;
            _address = ResolveAddress(raw);
        }
    }

    /// <summary>把任意输入收敛成规范值：IP 原样保留，网卡名/ID 解析成地址，非法值清空。</summary>
    public static string Normalize(string? raw)
    {
        var value = (raw ?? "").Trim();
        if (value.Length == 0 || value.Equals("auto", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("default", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("system", StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }

        return ResolveAddress(value) is { } address
            ? address.ToString()
            : "";
    }

    public static IPAddress? ResolveAddress(string? raw)
    {
        var value = (raw ?? "").Trim();
        if (value.Length == 0)
        {
            return null;
        }

        if (IPAddress.TryParse(value, out var parsed))
        {
            return IsLocalAddress(parsed) ? parsed : null;
        }

        // 网卡名或接口 ID：取该网卡的首选地址（优先 IPv4、非回环、非链路本地）。
        foreach (var nic in ListInterfaces())
        {
            if (!string.Equals(nic.Id, value, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(nic.Name, value, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(nic.Description, value, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (IPAddress.TryParse(nic.Address, out var address) && IsLocalAddress(address))
            {
                return address;
            }
        }

        return null;
    }

    public static bool IsLocalAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                foreach (var info in nic.GetIPProperties().UnicastAddresses)
                {
                    if (info.Address.Equals(address))
                    {
                        return true;
                    }
                }
            }
        }
        catch
        {
            // 枚举失败时按“不是本机地址”处理，避免把非法绑定悄悄放行。
        }

        return false;
    }

    /// <summary>当前所有可用出站地址（IPv4 优先，回环排后）。</summary>
    public static IReadOnlyList<OutboundInterfaceInfo> ListInterfaces()
    {
        var result = new List<OutboundInterfaceInfo>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                IPInterfaceProperties properties;
                try
                {
                    properties = nic.GetIPProperties();
                }
                catch
                {
                    continue;
                }

                var up = nic.OperationalStatus == OperationalStatus.Up;
                foreach (var unicast in properties.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetworkV6 &&
                        unicast.Address.IsIPv6LinkLocal)
                    {
                        continue;
                    }

                    result.Add(new OutboundInterfaceInfo(
                        nic.Id,
                        nic.Name,
                        unicast.Address.ToString(),
                        unicast.Address.AddressFamily == AddressFamily.InterNetwork ? "IPv4" : "IPv6",
                        nic.Description,
                        false,
                        up));
                }
            }
        }
        catch
        {
            // 无网卡时返回空表。
        }

        return result
            .OrderByDescending(i => i.Family == "IPv4")
            .ThenByDescending(i => i.IsUp)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// 给 handler 挂上源地址绑定。返回 handler 本身，方便链式调用。
    /// 未配置绑定时是空操作。
    /// </summary>
    public static SocketsHttpHandler Configure(SocketsHttpHandler handler)
    {
        // G07：回调常驻安装，绑定地址与 DNS 模式都在「连接时」动态读取 ——
        // 这样设置保存后无需重启，各引擎的静态连接池也能吃到新配置。
        handler.ConnectCallback = async (context, cancellationToken) =>
        {
            var endpoint = context.DnsEndPoint;
            var local = Address;

            // G07：启用自定义 DNS 时先按 DoH/DoT 解析，再连 IP；解析结果族与绑定地址不一致
            // 的候选直接跳过（IPv4 绑定连 IPv6 目标注定失败）。
            if (DnsRouting.IsActive)
            {
                var resolved = await DnsRouting.ResolveAsync(endpoint.Host, cancellationToken).ConfigureAwait(false);
                if (resolved is { Count: > 0 })
                {
                    Exception? last = null;
                    foreach (var candidate in resolved)
                    {
                        if (local is not null && candidate.AddressFamily != local.AddressFamily)
                        {
                            continue;
                        }

                        try
                        {
                            return await DnsRouting
                                .ConnectAsync(candidate.ToString(), endpoint.Port, local, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            last = ex;
                        }
                    }

                    if (!DnsRouting.FallbackToSystem || last is null)
                    {
                        throw last ?? new SocketException((int)SocketError.HostNotFound);
                    }
                }
            }

            return await DnsRouting.ConnectAsync(endpoint.Host, endpoint.Port, local, cancellationToken)
                .ConfigureAwait(false);
        };

        return handler;
    }

    /// <summary>
    /// 需要在「绑定生效」时使用的客户端；未绑定时返回 null，调用方继续用原有静态客户端。
    /// 每次新建（调用方用完即弃），避免把带绑定的客户端塞进共享连接池导致绑定切不回来。
    /// </summary>
    public static HttpClient? CreateClient(WebProxy? proxy = null, bool automaticDecompression = false)
    {
        if (Address is null)
        {
            return null;
        }

        return new HttpClient(CreateHandler(proxy, automaticDecompression))
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    /// <summary>打开下载用的 handler：统一带绑定（未绑定时就是普通的 handler）。</summary>
    public static SocketsHttpHandler CreateHandler(WebProxy? proxy = null, bool automaticDecompression = false)
        => Configure(new SocketsHttpHandler
        {
            Proxy = proxy,
            UseProxy = proxy is not null,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            AutomaticDecompression = automaticDecompression
                ? DecompressionMethods.All
                : DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(30),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

    /// <summary>aria2 的 --interface 接受接口名或地址，这里统一用地址（跨平台语义一致）。</summary>
    public static string? Aria2Interface => Address?.ToString();

    /// <summary>curl 的 --interface 支持地址、网卡名、host!addr 等形式，用地址最稳。</summary>
    public static string? CurlInterface => Address?.ToString();

    /// <summary>yt-dlp 的 --source-address 只接受 IP。</summary>
    public static string? SourceAddress => Address?.ToString();

    /// <summary>
    /// 自检：带绑定做一次真实 TCP 连接，返回操作系统实际选中的本地端点。
    /// 这样能证明绑定确实生效，而不是只看配置值。
    /// </summary>
    public static async Task<OutboundProbeResult> ProbeAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        var target = $"{host}:{port}";
        var address = Address;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            if (address is not null)
            {
                socket.Bind(new IPEndPoint(address, 0));
            }

            await socket.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            watch.Stop();
            var local = socket.LocalEndPoint as IPEndPoint;
            return new OutboundProbeResult(target, local?.ToString(), true, null, watch.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            watch.Stop();
            return new OutboundProbeResult(target, null, false, ex.Message, watch.Elapsed.TotalMilliseconds);
        }
    }

    public static string Describe()
    {
        var address = Address;
        if (address is null)
        {
            return Configured.Length == 0
                ? L10n.T("未绑定：使用系统默认路由（由操作系统按目标地址选网卡）")
                : L10n.T("配置值「{0}」无法解析成本机地址，已回落到系统默认路由", Configured);
        }

        var nic = ListInterfaces().FirstOrDefault(i => i.Address == address.ToString());
        return nic is null
            ? L10n.T("已绑定源地址 {0}", address)
            : L10n.T("已绑定 {0}（{1}）· {2}", nic.Name, address, nic.Description);
    }

    public static void Clear()
    {
        lock (Gate)
        {
            _configured = "";
            _address = null;
        }
    }
}

/// <summary>B13：网卡列举、绑定设置与自检的本地接口能力。</summary>
public sealed class NetworkBindService : IFeatureService
{
    public string Name => "network-bind";
    public string Description => L10n.T("列出本机地址、设置出站绑定地址（网卡名或 IP）、带绑定做连通性自检");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken = default)
    {
        // CLI / 本地接口是独立进程：先把 config.json 里的绑定值同步进来，否则读到的是空状态。
        if (OutboundBinding.Address is null || OutboundBinding.Configured.Length == 0)
        {
            OutboundBinding.Apply(SiphonConfig.Load());
        }

        var action = FeatureResult.String(args, "action", "list").Trim().ToLowerInvariant();
        switch (action)
        {
            case "set":
            {
                var raw = FeatureResult.String(args, "value");
                var normalized = OutboundBinding.Normalize(raw);
                if (normalized.Length == 0 && !string.IsNullOrWhiteSpace(raw))
                {
                    return FeatureResult.Fail(L10n.T("「{0}」不是本机地址，也不是已存在的网卡名", raw));
                }

                var config = SiphonConfig.Load();
                config.OutboundInterface = normalized;
                config.Save();
                OutboundBinding.Apply(config);
                return FeatureResult.Ok(node =>
                {
                    node["configured"] = OutboundBinding.Configured;
                    node["description"] = OutboundBinding.Describe();
                });
            }
            case "clear":
            {
                var config = SiphonConfig.Load();
                config.OutboundInterface = "";
                config.Save();
                OutboundBinding.Apply(config);
                return FeatureResult.Ok(node => node["description"] = OutboundBinding.Describe());
            }
            case "test":
            {
                var host = FeatureResult.String(args, "host", "127.0.0.1");
                var port = FeatureResult.Int(args, "port", 80);
                if (port is <= 0 or > 65535)
                {
                    return FeatureResult.Fail(L10n.T("port 必须在 1–65535 之间"));
                }

                var probe = await OutboundBinding.ProbeAsync(host, port, cancellationToken).ConfigureAwait(false);
                return FeatureResult.Ok(node =>
                {
                    node["target"] = probe.Target;
                    node["localEndPoint"] = probe.LocalEndPoint;
                    node["success"] = probe.Success;
                    node["error"] = probe.Error;
                    node["elapsedMs"] = Math.Round(probe.ElapsedMs, 1);
                    node["bound"] = OutboundBinding.Address?.ToString() ?? "";
                });
            }
            case "list":
                break;
            default:
                return FeatureResult.Fail(L10n.T("未知 action：{0}", action));
        }

        var interfaces = new JsonArray();
        foreach (var nic in OutboundBinding.ListInterfaces())
        {
            interfaces.Add(new JsonObject
            {
                ["id"] = nic.Id,
                ["name"] = nic.Name,
                ["address"] = nic.Address,
                ["family"] = nic.Family,
                ["description"] = nic.Description,
                ["isUp"] = nic.IsUp
            });
        }

        return FeatureResult.Ok(node =>
        {
            node["interfaces"] = interfaces;
            node["configured"] = OutboundBinding.Configured;
            node["address"] = OutboundBinding.Address?.ToString() ?? "";
            node["description"] = OutboundBinding.Describe();
        });
    }
}
