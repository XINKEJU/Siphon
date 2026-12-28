using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
namespace Siphon.Core;


/// <summary>
/// Windows「Internet 选项」里的当前用户代理配置快照。
/// 数据来自 WinHTTP 的 <c>WinHttpGetIEProxyConfigForCurrentUser</c>，注册表兜底。
/// </summary>
public sealed record SystemProxyInfo(
    bool Enabled,
    bool AutoDetect,
    string? AutoConfigUrl,
    string? ProxyServer,
    string? Bypass,
    string Source,
    string? Error = null)
{
    public static readonly SystemProxyInfo None = new(false, false, null, null, null, "none");

    /// <summary>存在可直接使用的静态代理（非 PAC / 非 WPAD）。</summary>
    public bool HasStatic => Enabled && !string.IsNullOrWhiteSpace(ProxyServer);

    /// <summary>存在需要按 URL 求值的配置（PAC 脚本或自动探测）。</summary>
    public bool NeedsResolution => Enabled && !string.IsNullOrWhiteSpace(AutoConfigUrl) || AutoDetect;

    public string Summary
    {
        get
        {
            if (Error is not null)
            {
                return L10n.T("探测失败：{0}", Error);
            }

            if (!Enabled)
            {
                return L10n.T("系统未启用代理（直连）");
            }

            if (!string.IsNullOrWhiteSpace(AutoConfigUrl))
            {
                return L10n.T("PAC 脚本：{0}", AutoConfigUrl);
            }

            if (AutoDetect)
            {
                return L10n.T("自动检测（WPAD）已启用");
            }

            return HasStatic
                ? L10n.T("静态代理：{0}", ProxyServer) + (string.IsNullOrWhiteSpace(Bypass) ? "" : L10n.T("；绕过：{0}", Bypass))
                : L10n.T("系统代理已启用但没有代理服务器");
        }
    }
}

/// <summary>一次按 URL 求值后的系统代理结果。</summary>


/// <summary>一次按 URL 求值后的系统代理结果。</summary>
public sealed record SystemProxyProbe(string? ProxyUrl, string Kind, string Source, string? Bypass, string? Error = null)
{
    public static readonly SystemProxyProbe Direct = new(null, "direct", "direct", null);
    public bool IsDirect => ProxyUrl is null;
}

/// <summary>
/// 系统代理探测与归一化：
/// 1. <c>WinHttpGetIEProxyConfigForCurrentUser</c> 读当前用户的代理配置（与「Internet 选项」一致）；
/// 2. <c>WinHttpGetProxyForUrl</c> 执行 PAC 脚本或 WPAD 自动探测，拿到按 URL 的代理；
/// 3. 把 Windows 的 <c>http=h:p;https=h:p;socks=h:p</c> 串归一化成 aria2 / .NET 都能用的代理 URL。
/// </summary>


/// <summary>
/// 系统代理探测与归一化：
/// 1. <c>WinHttpGetIEProxyConfigForCurrentUser</c> 读当前用户的代理配置（与「Internet 选项」一致）；
/// 2. <c>WinHttpGetProxyForUrl</c> 执行 PAC 脚本或 WPAD 自动探测，拿到按 URL 的代理；
/// 3. 把 Windows 的 <c>http=h:p;https=h:p;socks=h:p</c> 串归一化成 aria2 / .NET 都能用的代理 URL。
/// </summary>
public static class SystemProxy
{
    private const int WinHttpAccessTypeDefaultProxy = 0;
    private const int WinHttpAutoproxyAutoDetect = 0x00000001;
    private const int WinHttpAutoproxyConfigUrl = 0x00000002;
    private const int WinHttpAutoproxyAllowAutoconfig = 0x00000100;
    private const int AutoDetectTypeDhcp = 0x00000001;
    private const int AutoDetectTypeDnsA = 0x00000002;
    private const int WinHttpAccessTypeNamedProxy = 3;

    private static readonly object Gate = new();
    private static SystemProxyInfo? _cached;
    private static DateTime _cachedAt = DateTime.MinValue;
    private static readonly Dictionary<string, (SystemProxyProbe Probe, DateTime At)> ProbeCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan DetectTtl = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ProbeTtl = TimeSpan.FromSeconds(30);

    /// <summary>读取系统代理配置（10 秒内复用，避免设置页反复打开时重复探测）。</summary>
    public static SystemProxyInfo Detect(bool force = false)
    {
        lock (Gate)
        {
            if (!force && _cached is not null && DateTime.UtcNow - _cachedAt < DetectTtl)
            {
                return _cached;
            }
        }

        var detected = DetectCore();
        lock (Gate)
        {
            _cached = detected;
            _cachedAt = DateTime.UtcNow;
        }

        return detected;
    }

    public static void Invalidate()
    {
        lock (Gate)
        {
            _cached = null;
            _cachedAt = DateTime.MinValue;
            ProbeCache.Clear();
        }
    }

    private static SystemProxyInfo DetectCore()
    {
        try
        {
            var config = new WinHttpCurrentUserIeProxyConfig();
            if (WinHttpGetIEProxyConfigForCurrentUser(ref config))
            {
                var st = config;
                try
                {
                    var autoConfig = st.LpszAutoConfigUrl == IntPtr.Zero ? null : Marshal.PtrToStringUni(st.LpszAutoConfigUrl);
                    var proxy = st.LpszProxy == IntPtr.Zero ? null : Marshal.PtrToStringUni(st.LpszProxy);
                    var bypass = st.LpszProxyBypass == IntPtr.Zero ? null : Marshal.PtrToStringUni(st.LpszProxyBypass);
                    var enabled = st.FAutoDetect || !string.IsNullOrWhiteSpace(autoConfig) ||
                                  !string.IsNullOrWhiteSpace(proxy);
                    return new SystemProxyInfo(enabled, st.FAutoDetect, autoConfig, proxy, bypass, "winhttp");
                }
                finally
                {
                    FreeIfNeeded(st.LpszAutoConfigUrl);
                    FreeIfNeeded(st.LpszProxy);
                    FreeIfNeeded(st.LpszProxyBypass);
                }
            }

            var error = Marshal.GetLastWin32Error();
            return SystemProxyInfo.None with { Source = "winhttp", Error = L10n.T("WinHttpGetIEProxyConfigForCurrentUser 失败（{0}）", error) };
        }
        catch (DllNotFoundException ex)
        {
            return SystemProxyInfo.None with { Source = "winhttp", Error = ex.Message };
        }
        catch (Exception ex)
        {
            return SystemProxyInfo.None with { Source = "winhttp", Error = ex.Message };
        }
    }

    /// <summary>
    /// 把 Windows / aria2 风格的代理串归一化成 <c>scheme://host:port</c>：
    /// 支持 <c>1.2.3.4:8080</c>、<c>http://1.2.3.4:8080</c>、
    /// <c>http=1.2.3.4:8080;https=…;socks=…</c>。无法识别时返回 null。
    /// </summary>
    public static string? NormalizeProxyServer(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var value = raw.Trim();
        if (value.Contains('='))
        {
            // Windows ProxyServer：按 scheme 分段，优先 http → https → socks。
            string? http = null, https = null, socks = null;
            foreach (var entry in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var eq = entry.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                var scheme = entry[..eq].Trim().ToLowerInvariant();
                var address = entry[(eq + 1)..].Trim();
                if (string.IsNullOrWhiteSpace(address))
                {
                    continue;
                }

                switch (scheme)
                {
                    case "http":
                        http ??= address;
                        break;
                    case "https":
                        https ??= address;
                        break;
                    case "socks":
                    case "socks4":
                    case "socks5":
                        socks ??= address;
                        break;
                }
            }

            if (http is not null)
            {
                return NormalizeProxyUrl("http://" + http);
            }

            if (https is not null)
            {
                return NormalizeProxyUrl("https://" + https);
            }

            if (socks is not null)
            {
                return NormalizeProxyUrl("socks5://" + socks);
            }

            return null;
        }

        return NormalizeProxyUrl(value);
    }

    /// <summary>归一化单条代理地址：host:port 补 http://，只保留受支持的 scheme。</summary>
    public static string? NormalizeProxyUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var value = raw.Trim().TrimEnd('/');
        if (value.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            {
                return null;
            }

            if (uri.Scheme is not ("http" or "https" or "socks" or "socks4" or "socks5"))
            {
                return null;
            }

            var userInfo = string.IsNullOrEmpty(uri.UserInfo) ? "" : uri.UserInfo + "@";
            return uri.IsDefaultPort
                ? $"{uri.Scheme}://{userInfo}{uri.Host}"
                : $"{uri.Scheme}://{userInfo}{uri.Host}:{uri.Port}";
        }

        var hostPort = value;
        if (!hostPort.Contains(':'))
        {
            return null;
        }

        return Uri.TryCreate("http://" + hostPort, UriKind.Absolute, out var parsed) && !string.IsNullOrEmpty(parsed.Host)
            ? parsed.IsDefaultPort ? $"http://{parsed.Host}" : $"http://{parsed.Host}:{parsed.Port}"
            : null;
    }

    /// <summary>
    /// G01：把代理 URL 变成带认证的 <see cref="WebProxy"/>。
    ///
    /// <c>new WebProxy(uri)</c> 不会从 userinfo 提取凭据，而 SocketsHttpHandler 在
    /// <c>Credentials</c> 为 null 时根本不发 <c>Proxy-Authorization</c> —— 设置里填的
    /// 用户名/口令对 .NET 引擎（HTTP 与 SOCKS5 都一样）等于没填，只会拿到 407。
    /// 这里显式剥离 userinfo，把凭据放进 Credentials。
    /// </summary>
    public static WebProxy? CreateWebProxy(string? proxyUrl)
    {
        var normalized = NormalizeProxyUrl(proxyUrl);
        if (normalized is null || !Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var proxy = new WebProxy(new UriBuilder(uri) { UserName = "", Password = "" }.Uri);
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var split = uri.UserInfo.IndexOf(':');
            var user = split < 0 ? uri.UserInfo : uri.UserInfo[..split];
            var password = split < 0 ? "" : uri.UserInfo[(split + 1)..];
            proxy.Credentials = new NetworkCredential(
                Uri.UnescapeDataString(user),
                Uri.UnescapeDataString(password));
        }

        return proxy;
    }

    /// <summary>
    /// 是否命中绕过列表。规则与 Windows ProxyOverride 一致：
    /// <c>&lt;local&gt;</c>（无点号主机）、<c>*</c>、通配符、纯主机名（含子域）。
    /// </summary>
    public static bool IsBypassed(string? host, string? bypass)
    {
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(bypass))
        {
            return false;
        }

        var target = host.Trim().Trim('[', ']').ToLowerInvariant();
        foreach (var token in bypass.Split(new[] { ';', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var entry = token.ToLowerInvariant();
            if (entry == "<local>")
            {
                if (!target.Contains('.') || target is "localhost" or "::1" || target.StartsWith("127.", StringComparison.Ordinal))
                {
                    return true;
                }

                continue;
            }

            if (entry == "*")
            {
                return true;
            }

            if (entry.Contains('*') || entry.Contains('?'))
            {
                var regex = System.Text.RegularExpressions.Regex.Escape(entry)
                    .Replace("\\*", ".*", StringComparison.Ordinal)
                    .Replace("\\?", ".", StringComparison.Ordinal);
                if (System.Text.RegularExpressions.Regex.IsMatch(target, "^" + regex + "$",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase |
                        System.Text.RegularExpressions.RegexOptions.CultureInvariant))
                {
                    return true;
                }

                continue;
            }

            if (target == entry || target.EndsWith("." + entry, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 按 URL 求值系统代理：先看静态代理，PAC / WPAD 走 WinHttp 求值（带超时与缓存）。
    /// 任何异常都降级为直连，并把原因写进 <see cref="SystemProxyProbe.Error"/>。
    /// </summary>
    public static async Task<SystemProxyProbe> ProbeAsync(
        string url,
        string? bypass = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var target = string.IsNullOrWhiteSpace(url) ? "http://example.com/" : url;
        var host = Uri.TryCreate(target, UriKind.Absolute, out var parsed) ? parsed.Host : null;
        // 传空串（而不是 null）时也要用系统绕过列表，否则回环与内网会被误送进代理。
        var effectiveBypass = string.IsNullOrWhiteSpace(bypass) ? Detect().Bypass : bypass;
        if (IsBypassed(host, effectiveBypass))
        {
            return new SystemProxyProbe(null, "direct", "bypass", effectiveBypass);
        }

        var info = Detect();
        if (info.Error is not null || !info.Enabled)
        {
            return new SystemProxyProbe(null, "direct", info.Error is null ? "direct" : "detect-error", effectiveBypass, info.Error);
        }

        if (!string.IsNullOrWhiteSpace(info.AutoConfigUrl) || info.AutoDetect)
        {
            var cacheKey = target;
            lock (Gate)
            {
                if (ProbeCache.TryGetValue(cacheKey, out var hit) && DateTime.UtcNow - hit.At < ProbeTtl)
                {
                    return hit.Probe;
                }
            }

            var probed = await ProbeViaWinHttpAsync(target, info, effectiveBypass, timeout ?? TimeSpan.FromSeconds(12), cancellationToken)
                .ConfigureAwait(false);
            lock (Gate)
            {
                if (ProbeCache.Count > 256)
                {
                    ProbeCache.Clear();
                }

                ProbeCache[cacheKey] = (probed, DateTime.UtcNow);
            }

            return probed;
        }

        var staticProxy = NormalizeProxyServer(info.ProxyServer);
        return staticProxy is null
            ? new SystemProxyProbe(null, "direct", "system-empty", effectiveBypass)
            : new SystemProxyProbe(staticProxy, SchemeOf(staticProxy), "system-static", effectiveBypass);
    }

    private static async Task<SystemProxyProbe> ProbeViaWinHttpAsync(
        string url, SystemProxyInfo info, string? bypass, TimeSpan timeout, CancellationToken cancellationToken)
    {
        // WinHTTP 的 PAC 求值可能卡在 WPAD（DHCP/DNS），放到线程池并加超时兜底；
        // 原生调用无法真正取消，超时后线程会在系统超时后自行返回。
        var task = Task.Run(() => ProbeViaWinHttp(url, info, bypass), CancellationToken.None);
        try
        {
            return await task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return new SystemProxyProbe(null, "direct", "timeout", bypass,
                L10n.T("系统代理求值超过 {0:0} 秒，本次按直连处理", timeout.TotalSeconds));
        }
        catch (Exception ex)
        {
            return new SystemProxyProbe(null, "direct", "error", bypass, ex.Message);
        }
    }

    private static SystemProxyProbe ProbeViaWinHttp(string url, SystemProxyInfo info, string? bypass)
    {
        var session = WinHttpOpen("Siphon/1.0", WinHttpAccessTypeDefaultProxy, null, null, 0);
        if (session == IntPtr.Zero)
        {
            return new SystemProxyProbe(null, "direct", "error", bypass,
                L10n.T("WinHttpOpen 失败（{0}）", Marshal.GetLastWin32Error()));
        }

        var pacPtr = IntPtr.Zero;
        try
        {
            WinHttpSetTimeouts(session, 5000, 5000, 5000, 10000);

            var options = new WinHttpAutoproxyOptions
            {
                FAutoLogonIfChallenged = true
            };

            if (!string.IsNullOrWhiteSpace(info.AutoConfigUrl))
            {
                options.DwFlags = WinHttpAutoproxyConfigUrl | WinHttpAutoproxyAllowAutoconfig;
                pacPtr = Marshal.StringToHGlobalUni(info.AutoConfigUrl);
                options.LpszAutoConfigUrl = pacPtr;
            }
            else
            {
                options.DwFlags = WinHttpAutoproxyAutoDetect;
                options.DwAutoDetectFlags = AutoDetectTypeDhcp | AutoDetectTypeDnsA;
            }

            var proxyInfo = new WinHttpProxyInfo();
            if (!WinHttpGetProxyForUrl(session, url, ref options, ref proxyInfo))
            {
                return new SystemProxyProbe(null, "direct", "pac-error", bypass,
                    L10n.T("WinHttpGetProxyForUrl 失败（{0}）", Marshal.GetLastWin32Error()));
            }

            try
            {
                var proxyChain = proxyInfo.LpszProxy == IntPtr.Zero ? null : Marshal.PtrToStringUni(proxyInfo.LpszProxy);
                var returnedBypass = proxyInfo.LpszProxyBypass == IntPtr.Zero ? null : Marshal.PtrToStringUni(proxyInfo.LpszProxyBypass);
                if (proxyInfo.DwAccessType is not WinHttpAccessTypeNamedProxy || string.IsNullOrWhiteSpace(proxyChain))
                {
                    return new SystemProxyProbe(null, "direct", info.AutoConfigUrl is null ? "wpad-direct" : "pac-direct",
                        returnedBypass ?? bypass);
                }

                // PAC 可能返回 "PROXY a:1; PROXY b:2; DIRECT" 链，取第一条可用指令。
                var first = proxyChain.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .FirstOrDefault();
                if (first is null)
                {
                    return new SystemProxyProbe(null, "direct", "pac-empty", returnedBypass ?? bypass);
                }

                // 兼容 WinHTTP 的 "PROXY host:port" / "SOCKS host:port" 前缀写法。
                var kind = "http";
                var address = first;
                var space = first.IndexOf(' ');
                if (space > 0)
                {
                    var prefix = first[..space].Trim().ToLowerInvariant();
                    address = first[(space + 1)..].Trim();
                    kind = prefix is "socks" or "socks5" or "socks4" ? "socks" : "http";
                }

                var normalized = NormalizeProxyUrl(kind == "socks" ? "socks5://" + address : "http://" + address);
                return normalized is null
                    ? new SystemProxyProbe(null, "direct", "pac-invalid", returnedBypass ?? bypass, L10n.T("无法识别的 PAC 结果：{0}", first))
                    : new SystemProxyProbe(normalized, kind, info.AutoConfigUrl is null ? "wpad" : "pac",
                        returnedBypass ?? bypass);
            }
            finally
            {
                FreeIfNeeded(proxyInfo.LpszProxy);
                FreeIfNeeded(proxyInfo.LpszProxyBypass);
            }
        }
        finally
        {
            if (pacPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(pacPtr);
            }

            WinHttpCloseHandle(session);
        }
    }

    private static string SchemeOf(string proxyUrl)
    {
        if (!Uri.TryCreate(proxyUrl, UriKind.Absolute, out var uri))
        {
            return "http";
        }

        return uri.Scheme is "socks" or "socks4" or "socks5" ? "socks" : "http";
    }

    private static void FreeIfNeeded(IntPtr pointer)
    {
        if (pointer != IntPtr.Zero)
        {
            GlobalFree(pointer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinHttpCurrentUserIeProxyConfig
    {
        public bool FAutoDetect;
        public IntPtr LpszAutoConfigUrl;
        public IntPtr LpszProxy;
        public IntPtr LpszProxyBypass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinHttpAutoproxyOptions
    {
        public int DwFlags;
        public int DwAutoDetectFlags;
        public IntPtr LpszAutoConfigUrl;
        public IntPtr LpvReserved;
        public int DwReserved;
        public bool FAutoLogonIfChallenged;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinHttpProxyInfo
    {
        public int DwAccessType;
        public IntPtr LpszProxy;
        public IntPtr LpszProxyBypass;
    }

    [DllImport("winhttp.dll", SetLastError = true)]
    private static extern bool WinHttpGetIEProxyConfigForCurrentUser(ref WinHttpCurrentUserIeProxyConfig config);

    [DllImport("winhttp.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr WinHttpOpen(string? agent, int accessType, string? proxy, string? bypass, int flags);

    [DllImport("winhttp.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool WinHttpGetProxyForUrl(
        IntPtr session, string url, ref WinHttpAutoproxyOptions options, ref WinHttpProxyInfo proxyInfo);

    [DllImport("winhttp.dll", SetLastError = true)]
    private static extern bool WinHttpSetTimeouts(IntPtr handle, int resolveTimeout, int connectTimeout,
        int sendTimeout, int receiveTimeout);

    [DllImport("winhttp.dll", SetLastError = true)]
    private static extern bool WinHttpCloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr memory);
}

/// <summary>代理模式：直连 / 系统代理 / 手动。</summary>


/// <summary>本地接口 / CLI：system-proxy（探测系统代理，或按 URL 求值）。</summary>
public sealed class SystemProxyFeatureService : IFeatureService
{
    public string Name => "system-proxy";
    public string Description => L10n.T("探测 Windows 系统代理（注册表 / PAC / WPAD），或按 URL 求值出实际代理");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var action = FeatureResult.String(args, "action", "detect").ToLowerInvariant();
        try
        {
            switch (action)
            {
                case "detect":
                {
                    var info = SystemProxy.Detect(force: FeatureResult.Bool(args, "refresh"));
                    return FeatureResult.Ok(node =>
                    {
                        Fill(node, info);
                        node["summary"] = info.Summary;
                        node["normalized"] = SystemProxy.NormalizeProxyServer(info.ProxyServer);
                    });
                }

                case "resolve":
                {
                    var url = FeatureResult.String(args, "url");
                    if (string.IsNullOrWhiteSpace(url))
                    {
                        return FeatureResult.Fail(L10n.T("resolve 需要 url 参数"));
                    }

                    var probe = await SystemProxy.ProbeAsync(url, FeatureResult.String(args, "bypass"),
                        null, cancellationToken).ConfigureAwait(false);
                    return FeatureResult.Ok(node =>
                    {
                        node["url"] = url;
                        node["proxy"] = probe.ProxyUrl;
                        node["kind"] = probe.Kind;
                        node["source"] = probe.Source;
                        node["bypass"] = probe.Bypass;
                        node["error"] = probe.Error;
                    });
                }

                case "global":
                {
                    var decision = await GlobalProxy.ResolveAsync(FeatureResult.String(args, "url"),
                        FeatureResult.String(args, "host"), cancellationToken).ConfigureAwait(false);
                    return FeatureResult.Ok(node =>
                    {
                        node["mode"] = GlobalProxy.Current.Mode.ToId();
                        node["description"] = GlobalProxy.Current.Describe();
                        node["proxy"] = decision.ProxyUrl;
                        node["kind"] = decision.Kind;
                        node["source"] = decision.Source;
                    });
                }

                default:
                    return FeatureResult.Fail(L10n.T("未知 action：{0}", action));
            }
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }

    internal static void Fill(JsonObject node, SystemProxyInfo info)
    {
        node["enabled"] = info.Enabled;
        node["autoDetect"] = info.AutoDetect;
        node["autoConfigUrl"] = info.AutoConfigUrl;
        node["proxyServer"] = info.ProxyServer;
        node["bypass"] = info.Bypass;
        node["source"] = info.Source;
        node["error"] = info.Error;
    }
}

