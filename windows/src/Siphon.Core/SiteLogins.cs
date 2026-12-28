using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>站点登录凭据（MDM D7 / Sites Logins）。主机名统一小写、不带端口。</summary>
public sealed record SiteLogin(string Host, string Username, string Password);

/// <summary>
/// 站点登录表：存 <c>%LOCALAPPDATA%\Siphon\site-logins.json</c>（仅当前用户可读写）。
/// 下载请求命中主机时自动附加 HTTP Basic 头（预认证），避免 401 后重复请求。
/// 文件按修改时间缓存，设置页保存后下一次请求立即生效。
/// </summary>
public static class SiteLogins
{
    private static readonly object Gate = new();
    private static Dictionary<string, SiteLogin>? _cache;
    private static DateTime _cacheStampUtc;

    public static string FilePath => Path.Combine(SiphonPaths.Root, "site-logins.json");

    /// <summary>规范化主机：去协议/端口/路径，转小写。</summary>
    public static string NormalizeHost(string? host)
    {
        var value = (host ?? "").Trim();
        if (value.Length == 0)
        {
            return "";
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
        {
            value = uri.Host;
        }
        else if (value.Contains('/'))
        {
            value = value.Split('/')[0];
        }

        var colon = value.LastIndexOf(':');
        if (colon > 0 && value.IndexOf(':') == colon)
        {
            value = value[..colon];
        }

        return value.Trim().Trim('.').ToLowerInvariant();
    }

    public static IReadOnlyList<SiteLogin> All()
    {
        lock (Gate)
        {
            return Load().Values.OrderBy(item => item.Host, StringComparer.Ordinal).ToList();
        }
    }

    public static SiteLogin? Find(string? host)
    {
        var normalized = NormalizeHost(host);
        if (normalized.Length == 0)
        {
            return null;
        }

        lock (Gate)
        {
            var map = Load();
            if (map.TryGetValue(normalized, out var exact))
            {
                return exact;
            }

            // 支持 *.example.com 形式的子域通配（配置里写 .example.com 或 *.example.com）。
            foreach (var pair in map)
            {
                var pattern = pair.Key;
                if (pattern.StartsWith("*.", StringComparison.Ordinal))
                {
                    pattern = pattern[1..];
                }

                if (pattern.StartsWith(".", StringComparison.Ordinal) &&
                    (normalized.EndsWith(pattern, StringComparison.Ordinal) ||
                     normalized == pattern[1..]))
                {
                    return pair.Value with { Host = normalized };
                }
            }

            return null;
        }
    }

    public static bool TryGetAuthorization(string? host, out string authorization)
    {
        authorization = "";
        var login = Find(host);
        if (login is null)
        {
            return false;
        }

        var raw = Encoding.UTF8.GetBytes($"{login.Username}:{login.Password}");
        authorization = "Basic " + Convert.ToBase64String(raw);
        return true;
    }

    /// <summary>新增或覆盖一条站点登录。返回规范化后的主机名。</summary>
    public static string Set(string host, string username, string password)
    {
        var normalized = NormalizeHost(host);
        if (normalized.Length == 0)
        {
            throw new ArgumentException(L10n.T("主机名不能为空"));
        }

        if (string.IsNullOrEmpty(username))
        {
            throw new ArgumentException(L10n.T("用户名不能为空"));
        }

        lock (Gate)
        {
            var map = Load();
            map[normalized] = new SiteLogin(normalized, username, password ?? "");
            Save(map);
            return normalized;
        }
    }

    public static bool Remove(string host)
    {
        var normalized = NormalizeHost(host);
        lock (Gate)
        {
            var map = Load();
            if (!map.Remove(normalized))
            {
                return false;
            }

            Save(map);
            return true;
        }
    }

    public static string StoragePath => FilePath;

    private static Dictionary<string, SiteLogin> Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                _cache = new Dictionary<string, SiteLogin>(StringComparer.OrdinalIgnoreCase);
                _cacheStampUtc = DateTime.MinValue;
                return _cache;
            }

            var stamp = File.GetLastWriteTimeUtc(FilePath);
            if (_cache is not null && stamp == _cacheStampUtc)
            {
                return _cache;
            }

            _cache = Parse(File.ReadAllText(FilePath, Encoding.UTF8));
            _cacheStampUtc = stamp;
            return _cache;
        }
        catch
        {
            _cache = new Dictionary<string, SiteLogin>(StringComparer.OrdinalIgnoreCase);
            return _cache;
        }
    }

    private static Dictionary<string, SiteLogin> Parse(string json)
    {
        var map = new Dictionary<string, SiteLogin>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root)
            {
                return map;
            }

            foreach (var pair in root)
            {
                if (pair.Value is not JsonObject entry)
                {
                    continue;
                }

                var host = NormalizeHost(pair.Key);
                var username = entry["username"]?.ToString() ?? "";
                var password = entry["password"]?.ToString() ?? "";
                if (host.Length > 0 && username.Length > 0)
                {
                    map[host] = new SiteLogin(host, username, password);
                }
            }
        }
        catch
        {
            // 损坏文件按空表处理，不阻断下载。
        }

        return map;
    }

    private static void Save(Dictionary<string, SiteLogin> map)
    {
        SiphonPaths.EnsureCreated();
        var root = new JsonObject();
        foreach (var pair in map)
        {
            root[pair.Key] = new JsonObject
            {
                ["host"] = pair.Value.Host,
                ["username"] = pair.Value.Username,
                ["password"] = pair.Value.Password
            };
        }

        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
        File.Move(temp, FilePath, overwrite: true);
        LocalAuthToken.RestrictToCurrentUser(FilePath);
        _cache = map;
        _cacheStampUtc = File.GetLastWriteTimeUtc(FilePath);
    }
}

/// <summary>站点登录的 CLI / REST 入口（feature site-logins）。</summary>
public sealed class SiteLoginsService : IFeatureService
{
    public string Name => "site-logins";
    public string Description => L10n.T("列出 / 添加 / 删除站点登录（HTTP Basic 自动认证）");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var action = (FeatureResult.String(args, "action") ?? "list").Trim().ToLowerInvariant();
        try
        {
            switch (action)
            {
                case "list":
                {
                    var items = new JsonArray();
                    foreach (var login in SiteLogins.All())
                    {
                        items.Add(new JsonObject
                        {
                            ["host"] = login.Host,
                            ["username"] = login.Username
                        });
                    }

                    return Task.FromResult(FeatureResult.Ok(node => node["logins"] = items));
                }
                case "set":
                {
                    var host = SiteLogins.Set(
                        FeatureResult.String(args, "host") ?? "",
                        FeatureResult.String(args, "username") ?? "",
                        FeatureResult.String(args, "password") ?? "");
                    return Task.FromResult(FeatureResult.Ok(node => node["host"] = host));
                }
                case "remove":
                {
                    var removed = SiteLogins.Remove(FeatureResult.String(args, "host") ?? "");
                    return Task.FromResult(FeatureResult.Ok(node => node["removed"] = removed));
                }
                default:
                    return Task.FromResult(FeatureResult.Fail(
                        L10n.T("未知 action：{0}（可用：list / set / remove）", action), "invalid_argument"));
            }
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }
}
