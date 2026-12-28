using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
namespace Siphon.Core;


/// <summary>RFC 2397 data: URI 解码结果。</summary>
public sealed record DataUriPayload(byte[] Bytes, string MimeType);


public static class DataUriCodec
{
    /// <summary>解码 data:[&lt;mediatype&gt;][;base64],&lt;data&gt;，支持百分号与 base64 两种形式。</summary>
    public static bool TryDecode(string uri, out DataUriPayload payload, out string error)
    {
        payload = null!;
        error = "";
        if (string.IsNullOrWhiteSpace(uri) || !uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            error = L10n.T("不是 data: URI");
            return false;
        }

        var comma = uri.IndexOf(',');
        if (comma < 0)
        {
            error = L10n.T("data: URI 缺少逗号分隔符");
            return false;
        }

        var meta = uri[5..comma].ToLowerInvariant();
        var body = uri[(comma + 1)..];
        var semicolon = meta.IndexOf(';');
        var mime = (semicolon >= 0 ? meta[..semicolon] : meta).Trim();
        if (mime.Length == 0)
        {
            mime = "text/plain";
        }

        byte[] bytes;
        if (meta.Contains(";base64", StringComparison.Ordinal))
        {
            var builder = new StringBuilder(body.Length);
            foreach (var c in body)
            {
                if (char.IsWhiteSpace(c))
                {
                    continue;
                }

                builder.Append(c is '-' ? '+' : c is '_' ? '/' : c);
            }

            var base64 = builder.ToString();
            var remainder = base64.Length % 4;
            if (remainder == 2)
            {
                base64 += "==";
            }
            else if (remainder == 3)
            {
                base64 += "=";
            }
            else if (remainder == 1)
            {
                error = L10n.T("data: URI 的 base64 内容无效");
                return false;
            }

            try
            {
                bytes = Convert.FromBase64String(base64);
            }
            catch (FormatException)
            {
                error = L10n.T("data: URI 的 base64 内容无效");
                return false;
            }
        }
        else
        {
            try
            {
                bytes = Encoding.UTF8.GetBytes(Uri.UnescapeDataString(body));
            }
            catch (UriFormatException)
            {
                error = L10n.T("data: URI 的百分号编码无效");
                return false;
            }
        }

        payload = new DataUriPayload(bytes, mime);
        return true;
    }

    public static byte[] Decode(string uri)
    {
        if (!TryDecode(uri, out var payload, out var error))
        {
            throw new FormatException(error);
        }

        return payload.Bytes;
    }

    public static string Encode(byte[] data, string mimeType = "application/octet-stream") =>
        $"data:{mimeType};base64,{Convert.ToBase64String(data)}";
}

/// <summary>file:// 与 data: URI 的本地落盘引擎。</summary>


public sealed class DataDecodeService : IFeatureService
{
    public string Name => "data-decode";
    public string Description => L10n.T("解码 data: URI（base64 或百分号编码）并落盘");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var uri = FeatureResult.String(args, "uri");
        var dest = FeatureResult.String(args, "dest");
        if (string.IsNullOrWhiteSpace(uri) || string.IsNullOrWhiteSpace(dest))
        {
            return FeatureResult.Fail(L10n.T("uri 与 dest 不能为空"));
        }

        try
        {
            if (!DataUriCodec.TryDecode(uri, out var payload, out var error))
            {
                return FeatureResult.Fail(error);
            }

            var directory = Path.GetDirectoryName(Path.GetFullPath(dest));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllBytesAsync(dest, payload.Bytes, cancellationToken).ConfigureAwait(false);
            return FeatureResult.Ok(node =>
            {
                node["bytes"] = (long)payload.Bytes.Length;
                node["mime"] = payload.MimeType;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

