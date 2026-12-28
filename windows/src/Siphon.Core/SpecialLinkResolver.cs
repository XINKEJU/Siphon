using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
namespace Siphon.Core;


/// <summary>迅雷 / 快车 / QQ 旋风专用链与 magnet / 普通 URL 的解析。</summary>
public static class SpecialLinkResolver
{
    private static readonly Regex UrlPattern = new(
        @"(?i)(?:https?|ftp|ftps|ed2k|magnet|thunder|flashget|qqdl)(?::|\?)[^\s""'<>\\\[\]]+",
        RegexOptions.Compiled);

    public static bool TryResolve(string input, out string resolved, out string? name)
    {
        resolved = "";
        name = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var raw = input.Trim();
        var marker = raw.IndexOf("://", StringComparison.Ordinal);

        if (raw.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
        {
            resolved = raw;
            name = NameFromMagnet(raw);
            return true;
        }

        if (marker < 0)
        {
            return false;
        }

        var scheme = raw[..marker].ToLowerInvariant();
        switch (scheme)
        {
            case "thunder":
            case "flashget":
            case "qqdl":
                var payload = raw[(marker + 3)..];
                if (scheme == "flashget")
                {
                    var amp = payload.IndexOf('&');
                    if (amp >= 0)
                    {
                        payload = payload[..amp];
                    }
                }

                var question = payload.IndexOf('?');
                if (question >= 0 && !payload[..question].Contains('='))
                {
                    payload = payload[..question];
                }

                if (!TryBase64(payload, out var decoded))
                {
                    return false;
                }

                var text = Encoding.UTF8.GetString(decoded);
                if (!TryFirstUrl(text, out resolved))
                {
                    return false;
                }

                name = NameFromUrl(resolved);
                return true;

            case "http":
            case "https":
            case "ftp":
            case "ftps":
            case "ed2k":
            case "file":
            case "data":
            case "ipfs":
            case "ipns":
            case "webdav":
            case "webdavs":
            case "rsync":
            case "scp":
            case "s3":
                resolved = raw;
                name = NameFromUrl(raw);
                return true;

            default:
                return false;
        }
    }

    private static bool TryBase64(string payload, out byte[] decoded)
    {
        decoded = Array.Empty<byte>();
        var builder = new StringBuilder();
        foreach (var c in payload)
        {
            if (c == '-') builder.Append('+');
            else if (c == '_') builder.Append('/');
            else if (!char.IsWhiteSpace(c)) builder.Append(c);
        }

        var value = builder.ToString();
        var remainder = value.Length % 4;
        if (remainder == 2) value += "==";
        else if (remainder == 3) value += "=";
        else if (remainder == 1) return false;

        try
        {
            decoded = Convert.FromBase64String(value);
            return decoded.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool TryFirstUrl(string text, out string result)
    {
        result = "";
        var match = UrlPattern.Match(text);
        if (!match.Success)
        {
            return false;
        }

        var candidate = match.Value;
        var trimmed = text.Trim();
        if (trimmed.StartsWith("AA", StringComparison.Ordinal) && trimmed.EndsWith("ZZ", StringComparison.Ordinal) && candidate.EndsWith("ZZ", StringComparison.Ordinal))
        {
            candidate = candidate[..^2];
        }

        candidate = candidate.TrimEnd(',', ';', ')', ']', '}', '"');
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out _))
        {
            return false;
        }

        result = candidate;
        return true;
    }

    private static string? NameFromMagnet(string magnet)
    {
        var match = Regex.Match(magnet, @"(?:[?&])dn=([^&]+)", RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return null;
        }

        var value = Uri.UnescapeDataString(match.Groups[1].Value).Replace('+', ' ');
        return value.Length == 0 ? null : value;
    }

    private static string? NameFromUrl(string url)
    {
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var noQuery = url.Split('?', '#')[0];
        var last = noQuery.TrimEnd('/').Split('/').LastOrDefault();
        if (string.IsNullOrEmpty(last) || last.Equals("ipfs", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            return Uri.UnescapeDataString(last);
        }
        catch (UriFormatException)
        {
            return last;
        }
    }
}

/// <summary>WebDAV PROPFIND 目录列举与 GET 下载。</summary>


public sealed class SpecialLinkService : IFeatureService
{
    public string Name => "special-link";
    public string Description => L10n.T("解码 thunder / flashget / qqdl 专用链，直通 magnet 与普通 URL");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var link = FeatureResult.String(args, "link");
        if (!SpecialLinkResolver.TryResolve(link, out var resolved, out var name))
        {
            return Task.FromResult(FeatureResult.Fail(L10n.T("无法解析专用链")));
        }

        return Task.FromResult(FeatureResult.Ok(node =>
        {
            node["resolved"] = resolved;
            if (name is not null)
            {
                node["name"] = name;
            }
        }));
    }
}

