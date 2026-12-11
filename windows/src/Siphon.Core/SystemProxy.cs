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
                return $"探测失败：{Error}";
            }

            if (!Enabled)
            {
                return "系统未启用代理（直连）";
            }

            if (!string.IsNullOrWhiteSpace(AutoConfigUrl))
            {
                return $"PAC 脚本：{AutoConfigUrl}";
            }

            if (AutoDetect)
            {
                return "自动检测（WPAD）已启用";
            }

            return HasStatic
                ? $"静态代理：{ProxyServer}" + (string.IsNullOrWhiteSpace(Bypass) ? "" : $"；绕过：{Bypass}")
                : "系统代理已启用但没有代理服务器";
        }
    }
}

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
            return SystemProxyInfo.None with { Source = "winhttp", Error = $"WinHttpGetIEProxyConfigForCurrentUser 失败（{error}）" };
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
                $"系统代理求值超过 {timeout.TotalSeconds:0} 秒，本次按直连处理");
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
                $"WinHttpOpen 失败（{Marshal.GetLastWin32Error()}）");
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
                    $"WinHttpGetProxyForUrl 失败（{Marshal.GetLastWin32Error()}）");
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
                    ? new SystemProxyProbe(null, "direct", "pac-invalid", returnedBypass ?? bypass, $"无法识别的 PAC 结果：{first}")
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
public enum ProxyMode
{
    Direct,
    System,
    Manual
}

public static class ProxyModeExtensions
{
    public static string ToId(this ProxyMode mode) => mode switch
    {
        ProxyMode.System => "system",
        ProxyMode.Manual => "manual",
        _ => "direct"
    };

    public static ProxyMode Parse(string? value) => (value ?? "").Trim().ToLowerInvariant() switch
    {
        "system" => ProxyMode.System,
        "manual" => ProxyMode.Manual,
        _ => ProxyMode.Direct
    };
}

/// <summary>一次全局代理解析结果。</summary>
public sealed record ProxyDecision(string? ProxyUrl, string Kind, string Source)
{
    public static readonly ProxyDecision Direct = new(null, "direct", "direct");
    public bool IsDirect => ProxyUrl is null;
}

/// <summary>全局代理设置的不可变快照，供引擎在没有按任务代理时使用。</summary>
public sealed record GlobalProxySettings(
    ProxyMode Mode,
    string ManualUrl,
    string Bypass,
    SystemProxyInfo SystemInfo,
    string? ManualError = null)
{
    public static readonly GlobalProxySettings Direct = new(ProxyMode.Direct, "", "", SystemProxyInfo.None);

    /// <summary>手动模式下可直接交给 aria2 的代理 URL。</summary>
    public string? ManualProxy => Mode == ProxyMode.Manual ? SystemProxy.NormalizeProxyUrl(ManualUrl) : null;

    public string Describe()
    {
        return Mode switch
        {
            ProxyMode.System => "系统代理：" + SystemInfo.Summary,
            ProxyMode.Manual => SystemProxy.NormalizeProxyUrl(ManualUrl) is { } proxy
                ? $"手动代理：{proxy}" + (string.IsNullOrWhiteSpace(Bypass) ? "" : $"；绕过：{Bypass}")
                : $"手动代理配置无效：{ManualUrl}",
            _ => "直连（不使用代理）"
        };
    }

    public static GlobalProxySettings FromConfig(SiphonConfig config, SystemProxyInfo? system = null)
    {
        var mode = ProxyModeExtensions.Parse(config.ProxyMode);
        var manual = (config.ProxyUrl ?? "").Trim();
        var bypass = (config.ProxyBypass ?? "").Trim();
        var error = mode == ProxyMode.Manual && SystemProxy.NormalizeProxyUrl(manual) is null
            ? "代理地址无效，需要 http://host:port 或 socks5://host:port"
            : null;

        return new GlobalProxySettings(
            mode,
            manual,
            bypass,
            system ?? (mode == ProxyMode.System ? SystemProxy.Detect() : SystemProxyInfo.None),
            error);
    }
}

/// <summary>
/// 全局代理决策中心。优先级：按任务代理 → 代理规则（ProxyRouter）→ 全局模式（手动 / 系统）。
/// 设置页每次保存都调用 <see cref="Apply(SiphonConfig)"/>，引擎随后按 URL 求值。
/// </summary>
public static class GlobalProxy
{
    private static readonly object Gate = new();
    private static GlobalProxySettings _current = GlobalProxySettings.Direct;

    public static GlobalProxySettings Current
    {
        get
        {
            lock (Gate)
            {
                return _current;
            }
        }
    }

    public static void Apply(SiphonConfig config)
    {
        var mode = ProxyModeExtensions.Parse(config.ProxyMode);
        var settings = GlobalProxySettings.FromConfig(config, mode == ProxyMode.System ? SystemProxy.Detect() : null);
        lock (Gate)
        {
            _current = settings;
        }
    }

    public static void Apply(GlobalProxySettings settings)
    {
        lock (Gate)
        {
            _current = settings;
        }
    }

    /// <summary>系统代理配置可能被用户在 Windows 设置里改过，刷新一次快照。</summary>
    public static GlobalProxySettings RefreshSystem()
    {
        SystemProxy.Invalidate();
        var current = Current;
        if (current.Mode != ProxyMode.System)
        {
            return current;
        }

        var refreshed = new GlobalProxySettings(current.Mode, current.ManualUrl, current.Bypass,
            SystemProxy.Detect(force: true), current.ManualError);
        Apply(refreshed);
        return refreshed;
    }

    /// <summary>
    /// 解析一个 URL 该走哪个代理（含 PAC / WPAD）。规则的显式命中优先于全局模式。
    /// 返回 null 表示直连。
    /// </summary>
    public static async Task<ProxyDecision> ResolveAsync(string url, string? host = null,
        CancellationToken cancellationToken = default)
    {
        var rule = ProxyRouter.Shared.TryResolve(url, host);
        if (rule is not null)
        {
            return rule.IsDirect
                ? new ProxyDecision(null, "direct", "rule")
                : new ProxyDecision(rule.Proxy, rule.Kind, "rule");
        }

        var settings = Current;
        if (settings.Mode == ProxyMode.Direct)
        {
            return ProxyDecision.Direct;
        }

        var targetHost = host;
        if (string.IsNullOrWhiteSpace(targetHost) && Uri.TryCreate(url, UriKind.Absolute, out var parsed))
        {
            targetHost = parsed.Host;
        }

        if (SystemProxy.IsBypassed(targetHost, settings.Bypass))
        {
            return new ProxyDecision(null, "direct", "bypass");
        }

        if (settings.Mode == ProxyMode.Manual)
        {
            var proxy = SystemProxy.NormalizeProxyUrl(settings.ManualUrl);
            return proxy is null
                ? new ProxyDecision(null, "direct", "manual-invalid")
                : new ProxyDecision(proxy, proxy.StartsWith("socks", StringComparison.OrdinalIgnoreCase) ? "socks" : "http", "manual");
        }

        var probe = await SystemProxy.ProbeAsync(url, settings.Bypass, null, cancellationToken).ConfigureAwait(false);
        return probe.ProxyUrl is null
            ? new ProxyDecision(null, "direct", probe.Source)
            : new ProxyDecision(probe.ProxyUrl, probe.Kind, probe.Source);
    }

    /// <summary>
    /// 同步解析（不做 PAC / WPAD 求值）：用于已有代理串的归一化与 aria2 启动参数。
    /// 系统模式只使用静态代理；PAC 场景由 <see cref="ResolveAsync"/> 在添加任务时求值。
    /// </summary>
    public static ProxyDecision ResolveStatic(string url, string? host = null)
    {
        var rule = ProxyRouter.Shared.TryResolve(url, host);
        if (rule is not null)
        {
            return rule.IsDirect
                ? new ProxyDecision(null, "direct", "rule")
                : new ProxyDecision(rule.Proxy, rule.Kind, "rule");
        }

        var settings = Current;
        var targetHost = host;
        if (string.IsNullOrWhiteSpace(targetHost) && Uri.TryCreate(url, UriKind.Absolute, out var parsed))
        {
            targetHost = parsed.Host;
        }

        if (SystemProxy.IsBypassed(targetHost, settings.Bypass))
        {
            return new ProxyDecision(null, "direct", "bypass");
        }

        switch (settings.Mode)
        {
            case ProxyMode.Manual:
                var manual = SystemProxy.NormalizeProxyUrl(settings.ManualUrl);
                return manual is null
                    ? new ProxyDecision(null, "direct", "manual-invalid")
                    : new ProxyDecision(manual, manual.StartsWith("socks", StringComparison.OrdinalIgnoreCase) ? "socks" : "http", "manual");
            case ProxyMode.System:
                var staticProxy = SystemProxy.NormalizeProxyServer(settings.SystemInfo.ProxyServer);
                return staticProxy is null
                    ? new ProxyDecision(null, "direct", "system-pending")
                    : new ProxyDecision(staticProxy,
                        staticProxy.StartsWith("socks", StringComparison.OrdinalIgnoreCase) ? "socks" : "http", "system-static");
            default:
                return ProxyDecision.Direct;
        }
    }
}

/// <summary>本地接口 / CLI：system-proxy（探测系统代理，或按 URL 求值）。</summary>
public sealed class SystemProxyFeatureService : IFeatureService
{
    public string Name => "system-proxy";
    public string Description => "探测 Windows 系统代理（注册表 / PAC / WPAD），或按 URL 求值出实际代理";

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
                        return FeatureResult.Fail("resolve 需要 url 参数");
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
                    return FeatureResult.Fail($"未知 action：{action}");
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
