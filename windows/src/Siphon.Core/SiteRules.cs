using System.Text.RegularExpressions;

namespace Siphon.Core;

/// <summary>
/// E23：站点规则。按站点后缀给下载套上固定的 User-Agent、附加请求头与代理
/// （MDM Options 的 site rules 口径）：浏览器按某站点的姿势连接（如内网门户、
/// 反爬严格的站点）时不用逐个任务手动填。规则在任务添加时套用；
/// 任务自己的请求头 / 代理优先于规则（只补空缺）。
/// </summary>
public sealed class SiteRule
{
    /// <summary>站点域名后缀（如 "portal.corp.local"、"github.com" 含其子域）。</summary>
    public string Site { get; set; } = "";

    /// <summary>发给这些站点的 User-Agent；空表示不改。</summary>
    public string UserAgent { get; set; } = "";

    /// <summary>附加请求头（Referer / Cookie / Authorization…）；命中任务已有同名头时不覆盖。</summary>
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>这些站点使用的代理（http://host:port 或 socks5://host:port）；空表示跟随全局。</summary>
    public string Proxy { get; set; } = "";

    /// <summary>任务来源主机是否命中规则的站点后缀。</summary>
    public bool Matches(string source)
    {
        if (string.IsNullOrWhiteSpace(Site) ||
            !Uri.TryCreate(source, UriKind.Absolute, out var uri) ||
            string.IsNullOrEmpty(uri.Host))
        {
            return false;
        }

        var host = uri.Host.TrimEnd('.').ToLowerInvariant();
        var domain = Site.Trim().TrimStart('.').ToLowerInvariant();
        return domain.Length > 0 &&
               (host == domain || host.EndsWith("." + domain, StringComparison.Ordinal));
    }
}

/// <summary>站点规则的匹配与套用（纯函数，供 DownloadManager.Tasks 与测试使用）。</summary>
public static class SiteRuleSet
{
    /// <summary>返回第一个命中的规则；没有则 null。</summary>
    public static SiteRule? Match(IReadOnlyList<SiteRule>? rules, string source) =>
        rules?.FirstOrDefault(rule => rule.Matches(source));

    /// <summary>把规则套到任务上：UA / 缺失的头 / 缺失的代理。返回是否套用了规则。</summary>
    public static bool Apply(DownloadTask task, SiteRule? rule)
    {
        if (rule is null)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(rule.UserAgent) && !task.Headers.ContainsKey("User-Agent"))
        {
            task.Headers["User-Agent"] = rule.UserAgent.Trim();
        }

        foreach (var (key, value) in rule.Headers)
        {
            if (!string.IsNullOrWhiteSpace(key) && !task.Headers.ContainsKey(key))
            {
                task.Headers[key] = value;
            }
        }

        if (string.IsNullOrWhiteSpace(task.Proxy) && !string.IsNullOrWhiteSpace(rule.Proxy))
        {
            task.Proxy = rule.Proxy.Trim();
        }

        return true;
    }
}
