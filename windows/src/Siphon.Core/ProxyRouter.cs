using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
namespace Siphon.Core;


/// <summary>一条代理规则：pattern 匹配完整 URL 或主机名，支持 * / ? 通配符。</summary>
public sealed record ProxyRule(string Pattern, string Kind, string Host, int Port, int Priority = 0)
{
    public bool IsValid => !string.IsNullOrWhiteSpace(Pattern) &&
                           Kind is "direct" or "http" or "socks" &&
                           (Kind == "direct" || (!string.IsNullOrWhiteSpace(Host) && Port is > 0 and <= 65535));
}

/// <summary>ProxyRouter 的路由结果。</summary>


/// <summary>ProxyRouter 的路由结果。</summary>
public sealed record ProxySelection(string Kind, string? Host, int Port)
{
    public string? Proxy => Host is null ? null : $"{Host}:{Port}";
    public bool IsDirect => Kind == "direct";
}

/// <summary>
/// 按 URL / 域名规则选择直连、HTTP 代理或 SOCKS 代理。
/// 规则保存到 %LOCALAPPDATA%\Siphon\proxy-rules.json，回环地址永远直连。
/// </summary>


/// <summary>
/// 按 URL / 域名规则选择直连、HTTP 代理或 SOCKS 代理。
/// 规则保存到 %LOCALAPPDATA%\Siphon\proxy-rules.json，回环地址永远直连。
/// </summary>
public sealed class ProxyRouter
{
    private const string Direct = "direct";

    private static readonly Lazy<ProxyRouter> SharedLazy = new(() => new ProxyRouter());
    public static ProxyRouter Shared => SharedLazy.Value;

    private readonly object _gate = new();
    private readonly string _rulesFile = Path.Combine(SiphonPaths.Root, "proxy-rules.json");
    private List<ProxyRule> _rules = new();

    public ProxyRouter()
    {
        Load();
    }

    public IReadOnlyList<ProxyRule> Rules
    {
        get
        {
            lock (_gate)
            {
                return _rules.ToArray();
            }
        }
    }

    public void Load()
    {
        try
        {
            if (!File.Exists(_rulesFile))
            {
                lock (_gate)
                {
                    _rules = new List<ProxyRule>();
                }

                return;
            }

            var loaded = JsonSerializer.Deserialize<List<ProxyRuleDto>>(
                File.ReadAllText(_rulesFile, Encoding.UTF8), Json.Options) ?? new List<ProxyRuleDto>();
            lock (_gate)
            {
                _rules = loaded.Where(r => r is not null && !string.IsNullOrWhiteSpace(r.Pattern))
                    .Select(r => new ProxyRule(r!.Pattern, NormalizeKind(r.Kind), r.Host ?? "", r.Port, r.Priority))
                    .Where(r => r.IsValid)
                    .ToList();
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(L10n.T("读取代理规则失败：{0}", ex.Message), ex);
        }
    }

    public void Save()
    {
        lock (_gate)
        {
            Directory.CreateDirectory(SiphonPaths.Root);
            var temp = _rulesFile + ".tmp";
            var dto = _rules.Select(r => new ProxyRuleDto(r.Pattern, r.Kind, r.Host, r.Port, r.Priority)).ToList();
            File.WriteAllText(temp, JsonSerializer.Serialize(dto, Json.Options), new UTF8Encoding(false));
            File.Move(temp, _rulesFile, overwrite: true);
        }
    }

    public IReadOnlyList<ProxyRule> SetRules(IEnumerable<ProxyRule> rules)
    {
        var list = rules.Where(r => r.IsValid).ToList();
        lock (_gate)
        {
            _rules = list;
        }

        Save();
        return Rules;
    }

    public IReadOnlyList<ProxyRule> AddRule(ProxyRule rule)
    {
        if (!rule.IsValid)
        {
            throw new ArgumentException(L10n.T("代理规则无效：需要 pattern、合法 kind，以及 http/socks 的 host:port"), nameof(rule));
        }

        lock (_gate)
        {
            _rules.RemoveAll(r => string.Equals(r.Pattern, rule.Pattern, StringComparison.OrdinalIgnoreCase));
            _rules.Add(rule);
        }

        Save();
        return Rules;
    }

    public bool RemoveRule(string pattern)
    {
        int removed;
        lock (_gate)
        {
            removed = _rules.RemoveAll(r => string.Equals(r.Pattern, pattern, StringComparison.OrdinalIgnoreCase));
        }

        if (removed > 0)
        {
            Save();
        }

        return removed > 0;
    }

    public void Reset() => SetRules(Array.Empty<ProxyRule>());

    /// <summary>按 URL 与 host 匹配第一条规则；回环地址永远直连。</summary>
    public ProxySelection Resolve(string url, string? host = null)
        => TryResolve(url, host) ?? new ProxySelection(Direct, null, 0);

    /// <summary>
    /// 与 <see cref="Resolve"/> 相同的匹配，但「没有规则命中」返回 null，
    /// 便于调用方区分「显式直连规则」和「交给全局代理」。
    /// </summary>
    public ProxySelection? TryResolve(string url, string? host = null)
    {
        var effectiveHost = host;
        if (string.IsNullOrWhiteSpace(effectiveHost) && Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            effectiveHost = uri.Host;
        }

        if (IsLoopback(effectiveHost))
        {
            return new ProxySelection(Direct, null, 0);
        }

        var snapshot = Rules;
        foreach (var rule in snapshot.OrderByDescending(r => r.Priority))
        {
            if (!Matches(rule.Pattern, url) && !Matches(rule.Pattern, effectiveHost ?? ""))
            {
                continue;
            }

            return rule.Kind == Direct
                ? new ProxySelection(Direct, null, 0)
                : new ProxySelection(rule.Kind, rule.Host, rule.Port);
        }

        return null;
    }

    private static bool IsLoopback(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var value = host.Trim().Trim('[', ']').ToLowerInvariant();
        return value is "localhost" or "::1" || value.StartsWith("127.", StringComparison.Ordinal) ||
               value.EndsWith(".local", StringComparison.Ordinal);
    }

    private static bool Matches(string pattern, string value)
    {
        if (string.IsNullOrWhiteSpace(pattern) || string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var regex = Regex.Escape(pattern)
            .Replace("\\*", ".*", StringComparison.Ordinal)
            .Replace("\\?", ".", StringComparison.Ordinal);
        return Regex.IsMatch(value, "^" + regex + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    internal static string NormalizeKind(string? kind) => (kind ?? "").ToLowerInvariant() switch
    {
        "http" or "proxy" or "https" => "http",
        "socks" or "socks5" or "socks4" => "socks",
        _ => Direct
    };

    internal sealed class ProxyRuleDto
    {
        public ProxyRuleDto()
        {
        }

        public ProxyRuleDto(string pattern, string kind, string host, int port, int priority)
        {
            Pattern = pattern;
            Kind = kind;
            Host = host;
            Port = port;
            Priority = priority;
        }

        public string Pattern { get; set; } = "";
        public string Kind { get; set; } = Direct;
        public string Host { get; set; } = "";
        public int Port { get; set; }
        public int Priority { get; set; }
    }
}


public sealed class ProxyRouteService : IFeatureService
{
    public string Name => "proxy-route";
    public string Description => L10n.T("按 URL / 域名规则解析直连、HTTP 或 SOCKS 代理");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var url = FeatureResult.String(args, "url");
        var host = FeatureResult.String(args, "host");
        if (string.IsNullOrWhiteSpace(url) && string.IsNullOrWhiteSpace(host))
        {
            return Task.FromResult(FeatureResult.Fail(L10n.T("url 或 host 至少要提供一个")));
        }

        try
        {
            var selection = ProxyRouter.Shared.Resolve(url, host);
            return Task.FromResult(FeatureResult.Ok(node =>
            {
                node["proxy"] = selection.Proxy;
                node["kind"] = selection.Kind;
                node["host"] = selection.Host;
                node["port"] = selection.Port;
            }));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }
}


public sealed class ProxyRulesService : IFeatureService
{
    public string Name => "proxy-rules";
    public string Description => L10n.T("列出 / 设置 / 添加 / 删除代理规则（持久化到 Siphon 数据目录）");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var action = FeatureResult.String(args, "action", "list").ToLowerInvariant();
        try
        {
            var router = ProxyRouter.Shared;
            switch (action)
            {
                case "list":
                    break;
                case "set":
                    router.SetRules(ParseRules(args));
                    break;
                case "add":
                    var toAdd = ParseRules(args);
                    if (toAdd.Count > 0)
                    {
                        foreach (var rule in toAdd)
                        {
                            router.AddRule(rule);
                        }
                    }
                    else
                    {
                        router.AddRule(new ProxyRule(
                            FeatureResult.String(args, "pattern"),
                            ProxyRouter.NormalizeKind(FeatureResult.String(args, "kind", "direct")),
                            FeatureResult.String(args, "proxyHost"),
                            FeatureResult.Int(args, "port"),
                            FeatureResult.Int(args, "priority")));
                    }

                    break;
                case "remove":
                    var pattern = FeatureResult.String(args, "pattern");
                    if (string.IsNullOrWhiteSpace(pattern))
                    {
                        return Task.FromResult(FeatureResult.Fail(L10n.T("remove 需要 pattern 参数")));
                    }

                    router.RemoveRule(pattern);
                    break;
                case "reset":
                    router.Reset();
                    break;
                default:
                    return Task.FromResult(FeatureResult.Fail(L10n.T("未知 action：{0}", action)));
            }

            var array = new JsonArray();
            foreach (var rule in router.Rules)
            {
                array.Add(new JsonObject
                {
                    ["pattern"] = rule.Pattern,
                    ["kind"] = rule.Kind,
                    ["host"] = rule.Host,
                    ["port"] = rule.Port,
                    ["priority"] = rule.Priority
                });
            }

            return Task.FromResult(FeatureResult.Ok(node =>
            {
                node["rules"] = array;
                node["count"] = array.Count;
            }));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }

    private static List<ProxyRule> ParseRules(JsonObject args)
    {
        var result = new List<ProxyRule>();
        if (!args.TryGetPropertyValue("rules", out var node) || node is not JsonArray array)
        {
            return result;
        }

        foreach (var item in array)
        {
            if (item is not JsonObject obj)
            {
                continue;
            }

            result.Add(new ProxyRule(
                FeatureResult.String(obj, "pattern"),
                ProxyRouter.NormalizeKind(FeatureResult.String(obj, "kind", "direct")),
                FeatureResult.String(obj, "host"),
                FeatureResult.Int(obj, "port"),
                FeatureResult.Int(obj, "priority")));
        }

        return result;
    }
}


/// <summary>0.6.0：检视按任务代理值如何翻译到 aria2 / 原生引擎。</summary>
public sealed class TaskProxyService : IFeatureService
{
    public string Name => "task-proxy";
    public string Description => L10n.T("解析按任务代理（direct/继承/URL/host:port）到 aria2 选项值与全局代理");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken = default)
    {
        var raw = FeatureResult.String(args, "proxy");
        var url = FeatureResult.String(args, "url");
        var aria2 = Aria2Engine.Aria2ProxyOverride(raw);

        ProxyDecision? resolved = null;
        if (aria2 is null && !string.IsNullOrWhiteSpace(url))
        {
            resolved = await GlobalProxy.ResolveAsync(url, null, cancellationToken).ConfigureAwait(false);
        }

        return FeatureResult.Ok(node =>
        {
            node["proxy"] = raw;
            node["aria2"] = aria2 ?? resolved?.ProxyUrl ?? "(inherit)";
            node["bypassGlobal"] = aria2 is "";
            node["source"] = aria2 is null ? resolved?.Source ?? "inherit" : "task";
        });
    }
}

