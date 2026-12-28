using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
namespace Siphon.Core;


/// <summary>代理模式：直连 / 系统代理 / 手动 / 自定义 PAC。</summary>
public enum ProxyMode
{
    Direct,
    System,
    Manual,
    Pac
}


public static class ProxyModeExtensions
{
    public static string ToId(this ProxyMode mode) => mode switch
    {
        ProxyMode.System => "system",
        ProxyMode.Manual => "manual",
        ProxyMode.Pac => "pac",
        _ => "direct"
    };

    public static ProxyMode Parse(string? value) => (value ?? "").Trim().ToLowerInvariant() switch
    {
        "system" => ProxyMode.System,
        "manual" => ProxyMode.Manual,
        "pac" => ProxyMode.Pac,
        _ => ProxyMode.Direct
    };
}

/// <summary>一次全局代理解析结果。</summary>


/// <summary>一次全局代理解析结果。</summary>
public sealed record ProxyDecision(string? ProxyUrl, string Kind, string Source)
{
    public static readonly ProxyDecision Direct = new(null, "direct", "direct");
    public bool IsDirect => ProxyUrl is null;
}

/// <summary>全局代理设置的不可变快照，供引擎在没有按任务代理时使用。</summary>


/// <summary>全局代理设置的不可变快照，供引擎在没有按任务代理时使用。</summary>
public sealed record GlobalProxySettings(
    ProxyMode Mode,
    string ManualUrl,
    string Bypass,
    SystemProxyInfo SystemInfo,
    string? ManualError = null,
    string PacUrl = "")
{
    public static readonly GlobalProxySettings Direct = new(ProxyMode.Direct, "", "", SystemProxyInfo.None);

    /// <summary>手动模式下可直接交给 aria2 的代理 URL。</summary>
    public string? ManualProxy => Mode == ProxyMode.Manual ? SystemProxy.NormalizeProxyUrl(ManualUrl) : null;

    public string Describe()
    {
        return Mode switch
        {
            ProxyMode.System => L10n.T("系统代理：") + SystemInfo.Summary,
            ProxyMode.Pac => string.IsNullOrWhiteSpace(PacUrl)
                ? L10n.T("PAC 代理：未配置脚本地址")
                : L10n.T("PAC 代理：{0}", PacUrl),
            ProxyMode.Manual => SystemProxy.NormalizeProxyUrl(ManualUrl) is { } proxy
                ? L10n.T("手动代理：{0}", proxy) + (string.IsNullOrWhiteSpace(Bypass) ? "" : L10n.T("；绕过：{0}", Bypass))
                : L10n.T("手动代理配置无效：{0}", ManualUrl),
            _ => L10n.T("直连（不使用代理）")
        };
    }

    public static GlobalProxySettings FromConfig(SiphonConfig config, SystemProxyInfo? system = null)
    {
        var mode = ProxyModeExtensions.Parse(config.ProxyMode);
        var manual = (config.ProxyUrl ?? "").Trim();
        var bypass = (config.ProxyBypass ?? "").Trim();
        var pacUrl = (config.ProxyPacUrl ?? "").Trim();
        var error = mode == ProxyMode.Manual && SystemProxy.NormalizeProxyUrl(manual) is null
            ? L10n.T("代理地址无效，需要 http://host:port 或 socks5://host:port")
            : null;
        if (mode == ProxyMode.Pac && error is null)
        {
            if (!Uri.TryCreate(pacUrl, UriKind.Absolute, out var pacUri) ||
                pacUri.Scheme is not ("http" or "https"))
            {
                error = L10n.T("PAC 脚本地址无效，需要 http:// 或 https://");
            }
        }

        return new GlobalProxySettings(
            mode,
            manual,
            bypass,
            system ?? (mode == ProxyMode.System ? SystemProxy.Detect() : SystemProxyInfo.None),
            error,
            pacUrl);
    }
}

/// <summary>
/// 全局代理决策中心。优先级：按任务代理 → 代理规则（ProxyRouter）→ 全局模式（手动 / 系统）。
/// 设置页每次保存都调用 <see cref="Apply(SiphonConfig)"/>，引擎随后按 URL 求值。
/// </summary>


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
            SystemProxy.Detect(force: true), current.ManualError, current.PacUrl);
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

        // PAC 模式：按 URL 求值用户脚本（PacResolver：Node.js 优先，缺失时内置解释器）。
        if (settings.Mode == ProxyMode.Pac)
        {
            return await ResolvePacAsync(settings, url, targetHost ?? "", cancellationToken).ConfigureAwait(false);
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

    /// <summary>
    /// PAC 模式核心求值：脚本缓存 10 分钟后刷新；求值失败退化为直连（不阻断下载），
    /// 并把失败原因写进 Source 供日志/诊断。
    /// </summary>
    private static async Task<ProxyDecision> ResolvePacAsync(
        GlobalProxySettings settings, string url, string host, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.PacUrl))
        {
            return new ProxyDecision(null, "direct", "pac-no-url");
        }

        try
        {
            var resolver = await GetPacResolverAsync(settings.PacUrl, cancellationToken).ConfigureAwait(false);
            var decision = await resolver.ResolveAsync(url, host, cancellationToken).ConfigureAwait(false);
            if (decision.IsDirect)
            {
                return new ProxyDecision(null, "direct", "pac");
            }

            var proxyUrl = decision.Kind switch
            {
                "socks" => $"socks5://{decision.Host}:{decision.Port}",
                _ => $"http://{decision.Host}:{decision.Port}"
            };
            return new ProxyDecision(proxyUrl, decision.Kind == "socks" ? "socks" : "http", "pac");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return new ProxyDecision(null, "direct", "pac-error");
        }
    }

    private static readonly object PacGate = new();
    private static PacResolver? _pac;
    private static string _pacUrl = "";
    private static DateTimeOffset _pacFetchedAt = DateTimeOffset.MinValue;
    private const int PacRefreshMinutes = 10;

    private static async Task<PacResolver> GetPacResolverAsync(string pacUrl, CancellationToken cancellationToken)
    {
        lock (PacGate)
        {
            if (_pac is not null && _pacUrl == pacUrl &&
                DateTimeOffset.UtcNow - _pacFetchedAt < TimeSpan.FromMinutes(PacRefreshMinutes))
            {
                return _pac;
            }
        }

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var script = await client.GetStringAsync(pacUrl, cancellationToken).ConfigureAwait(false);
        var resolver = new PacResolver(script);
        lock (PacGate)
        {
            _pac = resolver;
            _pacUrl = pacUrl;
            _pacFetchedAt = DateTimeOffset.UtcNow;
        }

        return resolver;
    }
}

/// <summary>本地接口 / CLI：system-proxy（探测系统代理，或按 URL 求值）。</summary>

