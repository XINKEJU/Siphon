using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Siphon.Core;

// ---------------------------------------------------------------------------
// B21 — 站点适配：Google Drive / Mediafire / Rapidgator / Dropbox / OneDrive / 直链
// ---------------------------------------------------------------------------

/// <summary>站点适配器解析出的一个可下载链接。</summary>
public sealed record SiteLink(string Url, string? Name, long? Size, string? Kind);

/// <summary>宿主页面到直链的解析器。实现必须无状态，全部使用 HttpClient + 正则/XDocument。</summary>
public interface ISiteAdapter
{
    string Name { get; }

    bool CanHandle(Uri uri);

    Task<IReadOnlyList<SiteLink>> ResolveAsync(Uri uri, HttpClient client, CancellationToken ct);
}

/// <summary>注册表解析结果。</summary>
public sealed record SiteResolution(string Adapter, IReadOnlyList<SiteLink> Links);

internal static class SiteHtml
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant;

    public static string? FirstMatch(string html, string pattern, int group = 1)
    {
        var match = Regex.Match(html, pattern, Options);
        return match.Success && match.Groups.Count > group ? Decode(match.Groups[group].Value) : null;
    }

    public static string? Title(string html) =>
        FirstMatch(html, @"<title[^>]*>(.*?)</title>");

    public static string? Meta(string html, string property)
    {
        var escaped = Regex.Escape(property);
        return FirstMatch(html, $@"<meta[^>]*property\s*=\s*""{escaped}""[^>]*content\s*=\s*""([^""]*)""")
            ?? FirstMatch(html, $@"<meta[^>]*content\s*=\s*""([^""]*)""[^>]*property\s*=\s*""{escaped}""")
            ?? FirstMatch(html, $@"<meta[^>]*name\s*=\s*""{escaped}""[^>]*content\s*=\s*""([^""]*)""");
    }

    public static string? InputValue(string html, string name)
    {
        var escaped = Regex.Escape(name);
        return FirstMatch(html, $@"<input[^>]*name\s*=\s*""{escaped}""[^>]*value\s*=\s*""([^""]*)""")
            ?? FirstMatch(html, $@"<input[^>]*value\s*=\s*""([^""]*)""[^>]*name\s*=\s*""{escaped}""");
    }

    public static string? AttributeById(string html, string id, string attribute)
    {
        var escapedId = Regex.Escape(id);
        var escapedAttr = Regex.Escape(attribute);
        return FirstMatch(html, $@"<[a-z][^>]*\bid\s*=\s*""{escapedId}""[^>]*{escapedAttr}\s*=\s*""([^""]*)""")
            ?? FirstMatch(html, $@"<[a-z][^>]*{escapedAttr}\s*=\s*""([^""]*)""[^>]*\bid\s*=\s*""{escapedId}""");
    }

    public static List<string> LinksContaining(string html, string needle, string attribute = "href")
    {
        var escaped = Regex.Escape(needle);
        var pattern = $@"{Regex.Escape(attribute)}\s*=\s*""([^""]*{escaped}[^""]*)""";
        var result = new List<string>();
        foreach (Match match in Regex.Matches(html, pattern, Options))
        {
            result.Add(Decode(match.Groups[1].Value));
        }

        return result;
    }

    public static string Decode(string value)
    {
        var text = value.Trim();
        var entities = new (string Key, string Value)[]
        {
            ("&amp;", "&"), ("&quot;", "\""), ("&#34;", "\""), ("&apos;", "'"),
            ("&#39;", "'"), ("&lt;", "<"), ("&gt;", ">"), ("&nbsp;", " "), ("&#32;", " ")
        };
        foreach (var entity in entities)
        {
            text = text.Replace(entity.Key, entity.Value, StringComparison.OrdinalIgnoreCase);
        }

        return text.Trim();
    }

    public static string StripSuffix(string value, params string[] suffixes)
    {
        var result = value;
        foreach (var suffix in suffixes)
        {
            var index = result.LastIndexOf(suffix, StringComparison.OrdinalIgnoreCase);
            if (index >= 0)
            {
                result = result[..index];
            }
        }

        return result.Trim();
    }
}

internal sealed record SiteDocument(string? Html, Uri FinalUri, bool IsBinary, string? FileName, long? Length);

internal static class SiteFetch
{
    public const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
        "(KHTML, like Gecko) Chrome/122.0 Safari/537.36";

    public static async Task<string> GetStringAsync(Uri uri, HttpClient client, CancellationToken ct)
    {
        var document = await GetDocumentAsync(uri, client, ct).ConfigureAwait(false);
        return document.Html ?? "";
    }

    /// <summary>
    /// 取页面内容，同时保留「重定向后的最终地址」和「响应是否已经是文件本体」。
    /// MediaFire 等站点现在常常直接 302 到文件，此时页面上根本没有下载按钮，
    /// 只看 HTML 会误判成「未找到链接」。
    /// </summary>
    public static async Task<SiteDocument> GetDocumentAsync(Uri uri, HttpClient client, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        using var response = await client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"站点返回 HTTP {(int)response.StatusCode}：{uri}");
        }

        var finalUri = response.RequestMessage?.RequestUri ?? uri;
        var media = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
        var fileName = response.Content.Headers.ContentDisposition?.FileNameStar
                       ?? response.Content.Headers.ContentDisposition?.FileName;
        fileName = fileName?.Trim('"');
        var length = response.Content.Headers.ContentLength;

        var isMarkup = media.Length == 0
                       || media is "text/html" or "application/xhtml+xml" or "text/plain";
        if (!isMarkup)
        {
            return new SiteDocument(null, finalUri, true, fileName, length);
        }

        var html = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return new SiteDocument(html, finalUri, false, fileName, length);
    }
}

/// <summary>Google Drive：从确认页/分享页提取 ID 与 confirm token。</summary>
public sealed class GoogleDriveAdapter : ISiteAdapter
{
    public string Name => "google-drive";

    private static readonly string[] Hosts = { "drive.google.com", "docs.google.com", "drive.usercontent.google.com" };

    public bool CanHandle(Uri uri) => SiteAdapterRegistry.MatchesHost(uri, Hosts);

    public async Task<IReadOnlyList<SiteLink>> ResolveAsync(Uri uri, HttpClient client, CancellationToken ct)
    {
        var html = await SiteFetch.GetStringAsync(uri, client, ct).ConfigureAwait(false);
        return new[] { Parse(html, uri) };
    }

    internal static SiteLink Parse(string html, Uri uri)
    {
        var id = ExtractFileId(uri) ?? SiteHtml.FirstMatch(html, @"drive\.google\.com/file/d/([A-Za-z0-9_-]+)");
        if (string.IsNullOrEmpty(id))
        {
            throw new InvalidOperationException("Google Drive：未找到文件 ID（链接可能已失效或需要登录）");
        }

        var rawName = SiteHtml.Meta(html, "og:title") ?? SiteHtml.Title(html) ?? "";
        var name = SiteHtml.StripSuffix(rawName, " - Google Drive", " - Google Docs", " - Google Sheets",
            " - Google Slides", " - Google 云端硬盘");
        var confirm = SiteHtml.InputValue(html, "confirm") ?? "t";
        var url = "https://drive.usercontent.google.com/download?id=" + Uri.EscapeDataString(id) +
                  "&export=download&confirm=" + Uri.EscapeDataString(confirm);
        return new SiteLink(url, name.Length == 0 ? null : name, null, "google-drive");
    }

    private static string? ExtractFileId(Uri uri)
    {
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        var fromQuery = query["id"];
        if (!string.IsNullOrWhiteSpace(fromQuery))
        {
            return fromQuery;
        }

        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i + 1 < parts.Length; i++)
        {
            if (parts[i].Equals("d", StringComparison.OrdinalIgnoreCase) &&
                !parts[i + 1].Equals("view", StringComparison.OrdinalIgnoreCase) &&
                !parts[i + 1].Equals("edit", StringComparison.OrdinalIgnoreCase))
            {
                return parts[i + 1];
            }
        }

        if (parts.Length >= 2 && parts[0].Equals("file", StringComparison.OrdinalIgnoreCase))
        {
            return parts[1];
        }

        return null;
    }
}

/// <summary>Mediafire：下载按钮 href 或页面中的直链。</summary>
public sealed class MediafireAdapter : ISiteAdapter
{
    public string Name => "mediafire";

    public bool CanHandle(Uri uri) => SiteAdapterRegistry.MatchesHost(uri, "mediafire.com", "*.mediafire.com");

    public async Task<IReadOnlyList<SiteLink>> ResolveAsync(Uri uri, HttpClient client, CancellationToken ct)
    {
        var document = await SiteFetch.GetDocumentAsync(uri, client, ct).ConfigureAwait(false);
        if (document.IsBinary)
        {
            // 服务端直接 302 到文件本体：最终地址就是直链，文件名取 Content-Disposition。
            return new[]
            {
                new SiteLink(document.FinalUri.AbsoluteUri,
                    string.IsNullOrWhiteSpace(document.FileName) ? null : document.FileName,
                    document.Length, "mediafire")
            };
        }

        try
        {
            return new[] { Parse(document.Html ?? "", uri) };
        }
        catch (InvalidOperationException) when (!Equals(document.FinalUri, uri))
        {
            // 页面没解析出链接但发生了重定向，退化为使用最终地址。
            return new[]
            {
                new SiteLink(document.FinalUri.AbsoluteUri,
                    string.IsNullOrWhiteSpace(document.FileName) ? null : document.FileName,
                    document.Length, "mediafire")
            };
        }
    }

    internal static SiteLink Parse(string html, Uri uri)
    {
        var candidate = SiteHtml.AttributeById(html, "downloadButton", "href")
            ?? SiteHtml.LinksContaining(html, ".mediafire.com").FirstOrDefault()
            ?? SiteHtml.LinksContaining(html, "/download/").FirstOrDefault();
        if (string.IsNullOrWhiteSpace(candidate))
        {
            throw new InvalidOperationException("Mediafire：未找到下载链接（可能需要登录或文件已删除）");
        }

        var direct = new Uri(uri, candidate).AbsoluteUri;
        var rawName = SiteHtml.Meta(html, "og:title") ?? SiteHtml.Title(html) ?? "";
        var name = SiteHtml.StripSuffix(rawName, " | MediaFire", " - MediaFire");
        return new SiteLink(direct, name.Length == 0 ? null : name, null, "mediafire");
    }
}

/// <summary>Rapidgator：下载按钮/令牌链接。</summary>
public sealed class RapidgatorAdapter : ISiteAdapter
{
    public string Name => "rapidgator";

    public bool CanHandle(Uri uri) => SiteAdapterRegistry.MatchesHost(uri, "rapidgator.net", "rapidgator.com");

    public async Task<IReadOnlyList<SiteLink>> ResolveAsync(Uri uri, HttpClient client, CancellationToken ct)
    {
        var document = await SiteFetch.GetDocumentAsync(uri, client, ct).ConfigureAwait(false);
        if (document.IsBinary)
        {
            return new[]
            {
                new SiteLink(document.FinalUri.AbsoluteUri,
                    string.IsNullOrWhiteSpace(document.FileName) ? null : document.FileName,
                    document.Length, "rapidgator")
            };
        }

        try
        {
            return new[] { Parse(document.Html ?? "", uri) };
        }
        catch (InvalidOperationException) when (!Equals(document.FinalUri, uri))
        {
            return new[]
            {
                new SiteLink(document.FinalUri.AbsoluteUri,
                    string.IsNullOrWhiteSpace(document.FileName) ? null : document.FileName,
                    document.Length, "rapidgator")
            };
        }
    }

    internal static SiteLink Parse(string html, Uri uri)
    {
        var candidate = SiteHtml.AttributeById(html, "dl_link", "href")
            ?? SiteHtml.LinksContaining(html, "/files/").FirstOrDefault()
            ?? SiteHtml.LinksContaining(html, "/download/").FirstOrDefault();
        if (string.IsNullOrWhiteSpace(candidate))
        {
            throw new InvalidOperationException("Rapidgator：未解析到下载链接（免费下载可能需要等待或验证码）");
        }

        var direct = new Uri(uri, candidate).AbsoluteUri;
        var rawName = SiteHtml.Title(html) ?? "";
        var name = SiteHtml.StripSuffix(rawName, " - Rapidgator", " - rapidgator.net", " | Rapidgator");
        return new SiteLink(direct, name.Length == 0 ? null : name, null, "rapidgator");
    }
}

/// <summary>Dropbox：把 dl=0 改成 dl=1 得到直链。</summary>
public sealed class DropboxAdapter : ISiteAdapter
{
    public string Name => "dropbox";

    public bool CanHandle(Uri uri) => SiteAdapterRegistry.MatchesHost(uri,
        "dropbox.com", "www.dropbox.com", "dl.dropbox.com", "dl.dropboxusercontent.com");

    public Task<IReadOnlyList<SiteLink>> ResolveAsync(Uri uri, HttpClient client, CancellationToken ct)
    {
        var builder = new UriBuilder(uri);
        var query = System.Web.HttpUtility.ParseQueryString(builder.Query);
        var dl = query["dl"];
        if (dl is null)
        {
            query["dl"] = "1";
        }
        else if (dl == "0")
        {
            query["dl"] = "1";
        }

        builder.Query = query.ToString() ?? "";
        var name = Uri.UnescapeDataString(builder.Path.TrimEnd('/').Split('/').LastOrDefault() ?? "");
        return Task.FromResult<IReadOnlyList<SiteLink>>(new[]
        {
            new SiteLink(builder.Uri.AbsoluteUri, name.Length == 0 ? null : name, null, "dropbox")
        });
    }
}

/// <summary>OneDrive：redir 参数指向真实直链；短链走 HttpClient 重定向。</summary>
public sealed class OneDriveAdapter : ISiteAdapter
{
    public string Name => "onedrive";

    public bool CanHandle(Uri uri) => SiteAdapterRegistry.MatchesHost(uri,
        "1drv.ms", "onedrive.live.com", "www.onedrive.live.com", "onedrive.com", "*.sharepoint.com");

    public async Task<IReadOnlyList<SiteLink>> ResolveAsync(Uri uri, HttpClient client, CancellationToken ct)
    {
        var finalUri = uri;
        if (uri.Host.Equals("1drv.ms", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Equals("onedrive.com", StringComparison.OrdinalIgnoreCase))
        {
            // GET 让 HttpClient 跟随 30x，得到带 redir 的落地页地址。
            await SiteFetch.GetStringAsync(uri, client, ct).ConfigureAwait(false);
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            var redirFromOriginal = query["redir"];
            if (!string.IsNullOrWhiteSpace(redirFromOriginal))
            {
                finalUri = new Uri(uri, Uri.UnescapeDataString(redirFromOriginal));
            }
        }

        var landingQuery = System.Web.HttpUtility.ParseQueryString(finalUri.Query);
        var redir = landingQuery["redir"];
        string direct;
        if (!string.IsNullOrWhiteSpace(redir))
        {
            direct = Uri.UnescapeDataString(redir);
            if (!Uri.TryCreate(direct, UriKind.Absolute, out _))
            {
                throw new InvalidOperationException("OneDrive：redir 参数不是有效 URL");
            }
        }
        else
        {
            var builder = new UriBuilder(finalUri);
            var finalQuery = System.Web.HttpUtility.ParseQueryString(builder.Query);
            finalQuery["download"] = "1";
            builder.Query = finalQuery.ToString() ?? "";
            direct = builder.Uri.AbsoluteUri;
        }

        var name = Uri.UnescapeDataString(finalUri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? "");
        return new[] { new SiteLink(direct, name.Length == 0 ? null : name, null, "onedrive") };
    }
}

/// <summary>直链兜底：非 HTTP(S) 协议或明显的文件路径直接返回。</summary>
public sealed class DirectLinkAdapter : ISiteAdapter
{
    public string Name => "direct";

    private static readonly Regex FileLike = new(
        @"\.(zip|rar|7z|tar|gz|bz2|xz|iso|bin|exe|msi|dmg|pkg|apk|mp4|mkv|avi|mov|webm|mp3|flac|wav|m4a|pdf|doc|docx|xls|xlsx|ppt|pptx|txt|jpg|jpeg|png|gif|webp|csv|json|xml|torrent|meta4)(?:$|[?#])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public bool CanHandle(Uri uri)
    {
        if (!uri.IsAbsoluteUri)
        {
            return false;
        }

        if (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return FileLike.IsMatch(uri.AbsolutePath);
    }

    public Task<IReadOnlyList<SiteLink>> ResolveAsync(Uri uri, HttpClient client, CancellationToken ct)
    {
        var name = Uri.UnescapeDataString(uri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? "");
        return Task.FromResult<IReadOnlyList<SiteLink>>(new[]
        {
            new SiteLink(uri.AbsoluteUri, name.Length == 0 ? null : name, null, "direct")
        });
    }
}

/// <summary>站点适配器注册表：首个匹配的适配器生效。</summary>
public static class SiteAdapterRegistry
{
    private static readonly List<ISiteAdapter> Adapters = new()
    {
        new GoogleDriveAdapter(),
        new MediafireAdapter(),
        new RapidgatorAdapter(),
        new DropboxAdapter(),
        new OneDriveAdapter(),
        new DirectLinkAdapter()
    };

    public static IReadOnlyList<ISiteAdapter> Registered => Adapters.ToArray();

    public static void Register(ISiteAdapter adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        Adapters.Insert(0, adapter);
    }

    public static ISiteAdapter? AdapterFor(Uri uri) => Adapters.FirstOrDefault(adapter => adapter.CanHandle(uri));

    public static async Task<SiteResolution> ResolveAsync(string url, HttpClient? client = null, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            throw new FormatException($"无效的 URL：{url}");
        }

        var adapter = AdapterFor(uri)
            ?? throw new NotSupportedException($"不支持的站点：{uri.Host}（没有匹配的站点适配器）");

        var links = await adapter.ResolveAsync(uri, client ?? SharedHttpClient.Value, ct).ConfigureAwait(false);
        if (links.Count == 0)
        {
            throw new InvalidOperationException($"{adapter.Name} 未解析出任何下载链接");
        }

        return new SiteResolution(adapter.Name, links);
    }

    /// <summary>精确主机或 *. 通配；忽略大小写与前导 www.。</summary>
    public static bool MatchesHost(Uri uri, params string[] patterns)
    {
        if (!uri.IsAbsoluteUri)
        {
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal))
        {
            host = host[4..];
        }

        foreach (var pattern in patterns)
        {
            var value = pattern.ToLowerInvariant();
            if (value.StartsWith("www.", StringComparison.Ordinal))
            {
                value = value[4..];
            }

            if (value.StartsWith("*.", StringComparison.Ordinal))
            {
                var suffix = value[2..];
                if (host == suffix || host.EndsWith("." + suffix, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            else if (host == value)
            {
                return true;
            }
        }

        return false;
    }

    private static class SharedHttpClient
    {
        internal static readonly HttpClient Value = new();
    }
}

/// <summary>站点解析服务。</summary>
public sealed class SiteResolveService : IFeatureService
{
    public string Name => "site-resolve";
    public string Description => "把站点页面解析为直链（Google Drive / Mediafire / Rapidgator / Dropbox / OneDrive）";

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var url = FeatureResult.String(args, "url");
        if (string.IsNullOrWhiteSpace(url))
        {
            return FeatureResult.Fail("url 不能为空");
        }

        try
        {
            var resolution = await SiteAdapterRegistry.ResolveAsync(url, null, cancellationToken).ConfigureAwait(false);
            var array = new JsonArray();
            foreach (var link in resolution.Links)
            {
                array.Add(new JsonObject
                {
                    ["url"] = link.Url,
                    ["name"] = link.Name,
                    ["size"] = link.Size,
                    ["kind"] = link.Kind
                });
            }

            return FeatureResult.Ok(node =>
            {
                node["adapter"] = resolution.Adapter;
                node["links"] = array;
            });
        }
        catch (NotSupportedException ex)
        {
            return FeatureResult.Fail(ex.Message, "unsupported");
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}
