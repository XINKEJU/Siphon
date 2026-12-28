using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
namespace Siphon.Core;
public sealed partial class LoopbackApiServer : IDisposable{
    private static JsonNode ParseBody(byte[] body)
    {
        if (body.Length == 0)
        {
            return new JsonObject();
        }

        try
        {
            return JsonNode.Parse(Encoding.UTF8.GetString(body)) ?? new JsonObject();
        }
        catch
        {
            throw new ArgumentException("malformed json");
        }
    }
    private static string? GetString(JsonNode node, string name)
    {
        var value = node[name];
        if (value is null)
        {
            return null;
        }

        try
        {
            return value.GetValueKind() == System.Text.Json.JsonValueKind.String
                ? value.GetValue<string>()
                : value.ToString();
        }
        catch
        {
            return null;
        }
    }
    private static bool GetBool(JsonNode node, string name)
    {
        var value = node[name];
        if (value is null)
        {
            return false;
        }

        try
        {
            return value.GetValueKind() == System.Text.Json.JsonValueKind.True ||
                   (value.GetValueKind() == System.Text.Json.JsonValueKind.String &&
                    bool.TryParse(value.GetValue<string>(), out var parsed) && parsed);
        }
        catch
        {
            return false;
        }
    }
    private static int? GetInt(JsonNode node, string name)
    {
        var value = node[name];
        if (value is null)
        {
            return null;
        }

        try
        {
            if (value.GetValueKind() == System.Text.Json.JsonValueKind.Number)
            {
                return value.GetValue<int>();
            }

            return int.TryParse(value.ToString(), out var parsed) ? parsed : null;
        }
        catch
        {
            return null;
        }
    }
    private static double? GetDouble(JsonNode node, string name)
    {
        var value = node[name];
        if (value is null)
        {
            return null;
        }

        try
        {
            if (value.GetValueKind() == System.Text.Json.JsonValueKind.Number)
            {
                return value.GetValue<double>();
            }

            return double.TryParse(value.ToString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
        }
        catch
        {
            return null;
        }
    }
    private static Dictionary<string, string>? GetHeaders(JsonNode node)
    {
        if (node["headers"] is not JsonObject headers)
        {
            return null;
        }

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in headers)
        {
            if (value is not null)
            {
                result[key] = value.ToString();
            }
        }

        return result;
    }
    /// <summary>B14：请求体里的备用镜像数组；也接受单个字符串。</summary>
    private static List<string>? ReadMirrors(JsonNode node)
    {
        var value = node["mirrors"];
        if (value is JsonArray array)
        {
            var list = new List<string>();
            foreach (var item in array)
            {
                if (item is null)
                {
                    continue;
                }

                var text = item.GetValueKind() == System.Text.Json.JsonValueKind.String
                    ? item.GetValue<string>()
                    : item.ToString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    list.Add(text.Trim());
                }
            }

            return list.Count == 0 ? null : list;
        }

        return GetString(node, "mirrors") is { Length: > 0 } single
            ? new List<string> { single.Trim() }
            : null;
    }
    private static IReadOnlyList<string> ReadIds(JsonNode node)
    {
        var ids = new List<string>();
        var value = node["id"];
        if (value is JsonArray array)
        {
            foreach (var item in array)
            {
                if (item is not null)
                {
                    ids.Add(item.ToString());
                }
            }
        }
        else if (value is not null)
        {
            ids.Add(value.ToString());
        }

        return ids;
    }
    private static bool IsLocalHost(IReadOnlyDictionary<string, string> headers)
    {
        if (!headers.TryGetValue("Host", out var host) || string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var name = host.Trim().ToLowerInvariant();
        if (name.StartsWith('['))
        {
            var end = name.IndexOf(']');
            name = end > 0 ? name[..(end + 1)] : name;
        }
        else
        {
            var colon = name.IndexOf(':');
            if (colon >= 0)
            {
                name = name[..colon];
            }
        }

        return name is "127.0.0.1" or "localhost" or "[::1]" or "::1";
    }
    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query))
        {
            return result;
        }

        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = Uri.UnescapeDataString(pair[..eq]);
            var value = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            result[key] = value;
        }

        return result;
    }
}
