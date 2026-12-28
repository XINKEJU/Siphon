using System.Net.Http;

namespace Siphon.Core;

/// <summary>
/// G09：把站点适配器接到真实下载流程。
///
/// 此前 <see cref="SiteAdapterRegistry"/> 只注册了一个 <c>site-resolve</c> 能力，下载主流程
/// 从不调用 —— 用户粘贴 Google Drive / Dropbox 分享页仍然只会下到一个 HTML。
///
/// 规则：
/// 1. 只有「具体站点」适配器参与，通用 <c>direct</c> 适配器不参与，否则每个 http 任务
///    都要先抓一遍页面，既慢又容易被站点限流；
/// 2. 解析失败一律保留原始地址 —— 站点改版不该让下载直接失败；
/// 3. 解析出的第一个链接作为主地址，其余进 Mirrors，由既有的故障转移链路复用。
/// </summary>
public static class SiteLinkResolver
{
    /// <summary>该 URL 是否属于需要预解析的具体站点。</summary>
    public static bool TryGetSite(Uri uri, out string adapter)
    {
        adapter = "";
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https"))
        {
            return false;
        }

        ISiteAdapter? found;
        try
        {
            found = SiteAdapterRegistry.AdapterFor(uri);
        }
        catch
        {
            return false;
        }

        if (found is null || string.Equals(found.Name, "direct", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        adapter = found.Name;
        return true;
    }

    /// <summary>
    /// 解析直链。未命中站点或解析失败时返回原地址，调用方无需区分。
    /// 走与下载一致的代理与出站绑定，避免代理环境下页面抓不到。
    /// </summary>
    public static async Task<(string Source, IReadOnlyList<string> Mirrors, string Adapter)> ResolveAsync(
        string url, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !TryGetSite(uri, out var adapter))
        {
            return (url, Array.Empty<string>(), "");
        }

        ProxyDecision decision;
        try
        {
            decision = GlobalProxy.ResolveStatic(url, uri.Host);
        }
        catch
        {
            decision = ProxyDecision.Direct;
        }

        var webProxy = SystemProxy.CreateWebProxy(decision.ProxyUrl);
        using var client = new HttpClient(OutboundBinding.CreateHandler(webProxy))
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        try
        {
            var resolution = await SiteAdapterRegistry.ResolveAsync(url, client, cancellationToken)
                .ConfigureAwait(false);
            var links = resolution.Links
                .Select(link => (link.Url ?? "").Trim())
                .Where(link => link.Length > 0 && Uri.TryCreate(link, UriKind.Absolute, out _))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (links.Count == 0)
            {
                return (url, Array.Empty<string>(), resolution.Adapter);
            }

            return (links[0], links.Skip(1).ToArray(), resolution.Adapter);
        }
        catch (Exception ex)
        {
            SiphonLog.Warn(L10n.T("站点直链解析失败（{0}），保留原地址：{1}", adapter, ex.Message));
            return (url, Array.Empty<string>(), adapter);
        }
    }
}
