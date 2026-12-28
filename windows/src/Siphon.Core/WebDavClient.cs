using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
namespace Siphon.Core;


/// <summary>WebDAV PROPFIND 目录列举与 GET 下载。</summary>
public sealed record WebDavEntry(string Name, string Href, bool IsDirectory, long Size, string? LastModified);


public sealed class WebDavClient
{
    private readonly HttpClient _http;
    private readonly string? _authorization;
    private readonly string? _cookie;

    public WebDavClient(HttpClient? httpClient = null, string? user = null, string? password = null, string? cookie = null)
    {
        _http = httpClient ?? new HttpClient();
        _authorization = string.IsNullOrEmpty(user)
            ? null
            : "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password ?? ""}"));
        _cookie = cookie;
    }

    private void ApplyHeaders(HttpRequestMessage request)
    {
        if (_authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", _authorization);
        }

        if (!string.IsNullOrWhiteSpace(_cookie))
        {
            request.Headers.TryAddWithoutValidation("Cookie", _cookie);
        }
    }

    public async Task<IReadOnlyList<WebDavEntry>> ListAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            throw new FormatException(L10n.T("无效的 WebDAV URL：{0}", url));
        }

        using var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), uri);
        request.Headers.TryAddWithoutValidation("Depth", "1");
        request.Content = new StringContent(
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<propfind xmlns=\"DAV:\"><prop><resourcetype/><getcontentlength/>" +
            "<displayname/><getlastmodified/></prop></propfind>",
            Encoding.UTF8, "application/xml");
        ApplyHeaders(request);

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new IOException(L10n.T("列出 WebDAV 目录失败：HTTP {0}", (int)response.StatusCode));
        }

        var xml = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var all = Parse(xml, uri);
        var basePath = uri.AbsolutePath.EndsWith('/') ? uri.AbsolutePath : uri.AbsolutePath + "/";
        return all.Where(entry =>
        {
            if (!Uri.TryCreate(entry.Href, UriKind.RelativeOrAbsolute, out var resolved))
            {
                return false;
            }

            var absolute = resolved.IsAbsoluteUri ? resolved : new Uri(uri, resolved);
            var path = absolute.AbsolutePath.EndsWith('/') ? absolute.AbsolutePath : absolute.AbsolutePath + "/";
            return !string.Equals(path, basePath, StringComparison.Ordinal);
        }).ToArray();
    }

    public async Task<byte[]> DownloadAsync(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyHeaders(request);
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new IOException(L10n.T("WebDAV 下载失败：HTTP {0}", (int)response.StatusCode));
        }

        return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    /// <summary>解析 RFC 4918 multistatus（支持 DAV: 前缀与默认命名空间）。</summary>
    public static IReadOnlyList<WebDavEntry> Parse(string xml, Uri baseUrl)
    {
        var result = new List<WebDavEntry>();
        var document = XDocument.Parse(xml);
        foreach (var response in document.Descendants().Where(e => e.Name.LocalName == "response"))
        {
            var href = Child(response, "href") ?? "";
            var displayName = Child(response, "displayname") ?? "";
            var sizeText = Child(response, "getcontentlength");
            var modified = Child(response, "getlastmodified");
            var isDirectory = response.Descendants().Any(e => e.Name.LocalName == "collection");
            long.TryParse(sizeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size);

            string name;
            if (displayName.Length > 0)
            {
                name = displayName;
            }
            else
            {
                var last = href.TrimEnd('/').Split('/').LastOrDefault() ?? href;
                try
                {
                    name = Uri.UnescapeDataString(last);
                }
                catch (UriFormatException)
                {
                    name = last;
                }
            }

            result.Add(new WebDavEntry(name, href, isDirectory, size, string.IsNullOrEmpty(modified) ? null : modified));
        }

        return result;
    }

    private static string? Child(XElement parent, string localName) =>
        parent.Descendants().FirstOrDefault(e => e.Name.LocalName == localName)?.Value.Trim();
}

/// <summary>AWS Signature Version 4（header 签名与预签名 GET）。</summary>


public sealed class WebDavListService : IFeatureService
{
    public string Name => "webdav-list";
    public string Description => L10n.T("PROPFIND 列出 WebDAV 目录条目");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var url = FeatureResult.String(args, "url");
        var user = args.TryGetPropertyValue("user", out var userNode) ? userNode?.GetValue<string>() : null;
        var password = args.TryGetPropertyValue("password", out var passwordNode) ? passwordNode?.GetValue<string>() : null;
        if (string.IsNullOrWhiteSpace(url))
        {
            return FeatureResult.Fail(L10n.T("url 不能为空"));
        }

        try
        {
            var client = new WebDavClient(null, user, password);
            var entries = await client.ListAsync(url, cancellationToken).ConfigureAwait(false);
            var array = new JsonArray();
            foreach (var entry in entries)
            {
                array.Add(new JsonObject
                {
                    ["name"] = entry.Name,
                    ["href"] = entry.Href,
                    ["isDirectory"] = entry.IsDirectory,
                    ["size"] = entry.Size,
                    ["lastModified"] = entry.LastModified
                });
            }

            return FeatureResult.Ok(node => node["entries"] = array);
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

