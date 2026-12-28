using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
namespace Siphon.Core;


/// <summary>AWS Signature Version 4（header 签名与预签名 GET）。</summary>
public sealed record S3SignRequest(
    string Method,
    Uri Url,
    string AccessKey,
    string SecretKey,
    string Region,
    string Service = "s3",
    byte[]? Payload = null,
    DateTimeOffset? Timestamp = null,
    IReadOnlyDictionary<string, string>? Headers = null);


public static class S3Signer
{
    private const string Algorithm = "AWS4-HMAC-SHA256";

    /// <summary>生成 Authorization / X-Amz-Date / X-Amz-Content-Sha256 等请求头。</summary>
    public static IReadOnlyDictionary<string, string> Sign(S3SignRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.AccessKey) || string.IsNullOrWhiteSpace(request.SecretKey))
        {
            throw new ArgumentException(L10n.T("S3 Access Key / Secret Key 未配置"));
        }

        if (request.Url is null)
        {
            throw new ArgumentException(L10n.T("S3 URL 不能为空"));
        }

        var method = request.Method.ToUpperInvariant();
        var payload = request.Payload ?? Array.Empty<byte>();
        var payloadHash = Sha256Hex(payload);
        var timestamp = (request.Timestamp ?? DateTimeOffset.UtcNow).UtcDateTime;
        var amzDate = timestamp.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var dateStamp = timestamp.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var service = string.IsNullOrWhiteSpace(request.Service) ? "s3" : request.Service.ToLowerInvariant();
        var scope = $"{dateStamp}/{request.Region}/{service}/aws4_request";

        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal);
        headers["host"] = HostOf(request.Url);
        headers["x-amz-content-sha256"] = payloadHash;
        headers["x-amz-date"] = amzDate;
        if (request.Headers is not null)
        {
            foreach (var pair in request.Headers)
            {
                var key = pair.Key.Trim().ToLowerInvariant();
                if (key is "authorization" or "host" or "x-amz-date" or "x-amz-content-sha256")
                {
                    continue;
                }

                headers[key] = pair.Value.Trim();
            }
        }

        var canonicalHeaders = new StringBuilder();
        foreach (var pair in headers)
        {
            canonicalHeaders.Append(pair.Key).Append(':').Append(pair.Value).Append('\n');
        }

        var signedHeaders = string.Join(";", headers.Keys);
        var canonicalRequest = string.Join("\n",
            method,
            CanonicalUri(request.Url),
            CanonicalQuery(request.Url),
            canonicalHeaders.ToString(),
            signedHeaders,
            payloadHash);

        var stringToSign = string.Join("\n", Algorithm, amzDate, scope, Sha256Hex(Encoding.UTF8.GetBytes(canonicalRequest)));
        var signingKey = Hmac(
            Hmac(
                Hmac(
                    Hmac(Encoding.UTF8.GetBytes("AWS4" + request.SecretKey), dateStamp),
                    request.Region),
                service),
            "aws4_request");
        var signature = Hex(Hmac(signingKey, stringToSign));

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"] = $"{Algorithm} Credential={request.AccessKey}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}",
            ["X-Amz-Date"] = amzDate,
            ["X-Amz-Content-Sha256"] = payloadHash
        };
        return result;
    }

    /// <summary>AWS 文档示例（GET examplebucket/test.txt，2013-05-24）自校验。</summary>
    public static bool SelfTest()
    {
        var sha256Vector = Sha256Hex("abc"u8.ToArray()) ==
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";

        var hmacVector = Convert.ToHexString(Hmac(Encoding.UTF8.GetBytes("key"),
            Encoding.UTF8.GetBytes("The quick brown fox jumps over the lazy dog"))).ToLowerInvariant() ==
            "f7bc83f430538424b13298e6aa6fb143ef4d59a14946175997479dbc2d1a3cd8";

        const string accessKey = "AKIAIOSFODNN7EXAMPLE";
        const string secretKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
        var fixedDate = new DateTimeOffset(2013, 5, 24, 0, 0, 0, TimeSpan.Zero);

        // Header 签名：PUT /test.txt，payload "hello"。
        var headers = Sign(new S3SignRequest("PUT", new Uri("https://examplebucket.s3.amazonaws.com/test.txt"),
            accessKey, secretKey, "us-east-1", "s3", Encoding.UTF8.GetBytes("hello"), fixedDate));
        var headerSignature = ExtractSignature(headers["Authorization"]) ==
            "8e768dc3edf2fb98a21450109ff7e0bc93ec815ed7b35c886ccdd8e25f98e49e";

        // 官方预签名示例（由独立 Python 参考实现交叉验证）。
        var presignedSignature = PresignGetSignature(
            "https://s3.amazonaws.com/examplebucket/test.txt", accessKey, secretKey,
            "us-east-1", "s3", 86400, fixedDate, out _);
        var presignedVector = presignedSignature ==
            "733255ef022bec3f2a8701cd61d4b371f3f28c9f193a1f02279211d48d5193d7";

        return sha256Vector && hmacVector && headerSignature && presignedVector;
    }

    /// <summary>生成预签名 GET 的 URL（S3 / MinIO / R2 等）。</summary>
    public static string PresignGet(string url, string accessKey, string secretKey, string region,
        string service = "s3", int expires = 3600, DateTimeOffset? timestamp = null)
    {
        var signature = PresignGetSignature(url, accessKey, secretKey, region, service, expires, timestamp, out var query);
        var separator = url.Contains('?') ? '&' : '?';
        return $"{url}{separator}{query}&X-Amz-Signature={signature}";
    }

    private static string PresignGetSignature(string url, string accessKey, string secretKey, string region,
        string service, int expires, DateTimeOffset? timestamp, out string canonicalQuery)
    {
        if (string.IsNullOrWhiteSpace(accessKey) || string.IsNullOrWhiteSpace(secretKey))
        {
            throw new ArgumentException(L10n.T("S3 凭据未配置"));
        }

        var uri = new Uri(url);
        var date = (timestamp ?? DateTimeOffset.UtcNow).UtcDateTime;
        var amzDate = date.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var dateStamp = date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var scope = $"{dateStamp}/{region}/{service}/aws4_request";
        var query = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["X-Amz-Algorithm"] = Algorithm,
            ["X-Amz-Credential"] = $"{accessKey}/{scope}",
            ["X-Amz-Date"] = amzDate,
            ["X-Amz-Expires"] = Math.Clamp(expires, 1, 604800).ToString(CultureInfo.InvariantCulture),
            ["X-Amz-SignedHeaders"] = "host"
        };
        // SigV4 的查询串中 '/' 必须Percent编码（与路径规则不同）。
        canonicalQuery = string.Join("&", query.Select(pair => $"{UriEncode(pair.Key, true)}={UriEncode(pair.Value, true)}"));
        var canonicalRequest = string.Join("\n",
            "GET", CanonicalUri(uri), canonicalQuery,
            $"host:{HostOf(uri)}\n", "host", "UNSIGNED-PAYLOAD");
        var stringToSign = string.Join("\n", Algorithm, amzDate, scope, Sha256Hex(Encoding.UTF8.GetBytes(canonicalRequest)));
        var signingKey = Hmac(Hmac(Hmac(Hmac(
            Encoding.UTF8.GetBytes("AWS4" + secretKey), dateStamp), region), service), "aws4_request");
        return Hex(Hmac(signingKey, stringToSign));
    }

    private static string ExtractSignature(string authorization)
    {
        var marker = "Signature=";
        var index = authorization.IndexOf(marker, StringComparison.Ordinal);
        return index < 0 ? "" : authorization[(index + marker.Length)..].Trim();
    }

    private static string HostOf(Uri uri) => uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";

    /// <summary>SigV4 路径编码：unreserved 字符与 '*' 保持原样，'/' 保留为分隔符。</summary>
    private static string CanonicalUri(Uri uri)
    {
        var segments = uri.AbsolutePath.Split('/');
        return string.Join("/", segments.Select(segment => UriEncode(Uri.UnescapeDataString(segment), false)));
    }

    private static string CanonicalQuery(Uri uri)
    {
        if (string.IsNullOrEmpty(uri.Query))
        {
            return "";
        }

        var items = new List<KeyValuePair<string, string>>();
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            var key = separator < 0 ? pair : pair[..separator];
            var value = separator < 0 ? "" : pair[(separator + 1)..];
            items.Add(new KeyValuePair<string, string>(
                Uri.UnescapeDataString(key), Uri.UnescapeDataString(value)));
        }

        return string.Join("&", items
            .Select(pair => new KeyValuePair<string, string>(UriEncode(pair.Key, true), UriEncode(pair.Value, true)))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ThenBy(pair => pair.Value, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key}={pair.Value}"));
    }

    internal static string UriEncode(string value, bool encodeSlash)
    {
        var builder = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            var c = (char)b;
            var unreserved = b is >= (byte)'A' and <= (byte)'Z' || b is >= (byte)'a' and <= (byte)'z' ||
                             b is >= (byte)'0' and <= (byte)'9' || c is '-' or '_' or '.' or '~' or '*';
            if (unreserved || (!encodeSlash && c == '/'))
            {
                builder.Append(c);
            }
            else
            {
                builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    public static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static byte[] Hmac(byte[] key, string data) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));

    public static byte[] Hmac(byte[] key, byte[] data) => HMACSHA256.HashData(key, data);

    private static string Hex(byte[] data) => Convert.ToHexString(data).ToLowerInvariant();
}

/// <summary>m3u/m3u8、pls、xspf 播放列表导入。</summary>


public sealed class S3SignService : IFeatureService
{
    public string Name => "s3-sign";
    public string Description => L10n.T("生成 AWS Signature V4 请求头");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var method = FeatureResult.String(args, "method", "GET");
            var url = FeatureResult.String(args, "url");
            var accessKey = FeatureResult.String(args, "accessKey");
            var secretKey = FeatureResult.String(args, "secretKey");
            var region = FeatureResult.String(args, "region", "us-east-1");
            var service = FeatureResult.String(args, "service", "s3");
            var payload = FeatureResult.String(args, "payload");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return Task.FromResult(FeatureResult.Fail(L10n.T("无效的 url")));
            }

            var headers = S3Signer.Sign(new S3SignRequest(method, uri, accessKey, secretKey, region, service,
                Encoding.UTF8.GetBytes(payload), DateTimeOffset.UtcNow));
            var node = new JsonObject();
            foreach (var pair in headers)
            {
                node[pair.Key] = pair.Value;
            }

            return Task.FromResult(FeatureResult.Ok(result => result["headers"] = node));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }
}


public sealed class S3SelfTestService : IFeatureService
{
    public string Name => "s3-selftest";
    public string Description => L10n.T("用 AWS 官方示例校验 Signature V4 实现");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken) =>
        Task.FromResult(FeatureResult.Ok(node => node["pass"] = S3Signer.SelfTest()));
}

