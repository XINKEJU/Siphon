using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Xml.Linq;
namespace Siphon.Core;

/// <summary>DashSupport 公共 API 与服务层共用的 HTTP 客户端与段下载实现。</summary>
public static class DashSupportHttpClient
{
    private static readonly HttpClient DefaultClient = CreateClient();

    /// <summary>G02：HLS/DASH 下载作用域里解析过代理时用它，否则复用默认连接池。</summary>
    public static HttpClient Client => ProxyHttpScope.Active ?? DefaultClient;

    public static async Task<byte[]> GetRangeAsync(HttpClient http, Uri uri, long offset, long length,
        IReadOnlyDictionary<string, string>? headers, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Range = new RangeHeaderValue(offset, offset + length - 1);
        ApplyHeaders(request, headers);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                L10n.T("HTTP {0} {1}：抓取 {2} @{3}+{4} 失败", (int)response.StatusCode, response.ReasonPhrase, uri, offset, length));
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
        return memory.ToArray();
    }

    public static async Task<byte[]> GetBytesAsync(HttpClient http, Uri uri,
        IReadOnlyDictionary<string, string>? headers, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        ApplyHeaders(request, headers);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}：{uri}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
        return memory.ToArray();
    }

    /// <summary>下载一个计划段：有字节区间时用 Range 并信任响应长度校验。</summary>
    public static async Task<byte[]> DownloadSegmentAsync(DashSegment segment, Uri baseForRelative,
        IReadOnlyDictionary<string, string>? headers, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(segment.Url, UriKind.Absolute, out var uri))
        {
            uri = new Uri(baseForRelative, segment.Url);
        }

        return segment.RangeLength >= 0 && segment.RangeOffset >= 0
            ? await GetRangeAsync(Client, uri, segment.RangeOffset, segment.RangeLength, headers, cancellationToken)
                .ConfigureAwait(false)
            : await GetBytesAsync(Client, uri, headers, cancellationToken).ConfigureAwait(false);
    }

    private static void ApplyHeaders(HttpRequestMessage request, IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null)
        {
            return;
        }

        foreach (var pair in headers)
        {
            if (!string.IsNullOrWhiteSpace(pair.Key))
            {
                request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
            }
        }
    }

    private static HttpClient CreateClient()
    {
        // B13：分片请求同样遵守出站绑定。
        return new HttpClient(OutboundBinding.CreateHandler())
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }
}
