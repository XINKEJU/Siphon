using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>C20：网盘解锁后得到的直链。</summary>
public sealed record DebridLink(string Url, string FileName, long Size, string Expires);

public sealed record DebridAccount(string Username, bool IsPremium, string Expires);

public sealed record DebridProviderInfo(string Id, string DisplayName, string SignupUrl);

/// <summary>
/// C20：五家 Debrid 服务提供商。
///
/// API key 优先取参数，其次读 %LOCALAPPDATA%\Siphon\debrid-keys.json（owner-only DACL）。
/// 所有网络错误、缺 key、鉴权失败、响应无法解析都明确抛出，不返回伪造的成功直链。
/// magnet 的处理按各家 API 走“添加任务 → 等待就绪 → 取文件 → unlock”流程。
/// </summary>
public sealed class DebridService
{
    private const string Agent = "siphon";
    private const int PollAttempts = 20;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public static IReadOnlyList<DebridProviderInfo> Providers { get; } = new[]
    {
        new DebridProviderInfo("real-debrid", "Real-Debrid", "https://real-debrid.com"),
        new DebridProviderInfo("premiumize", "Premiumize", "https://premiumize.me"),
        new DebridProviderInfo("alldebrid", "AllDebrid", "https://alldebrid.com"),
        new DebridProviderInfo("torbox", "TorBox", "https://torbox.app"),
        new DebridProviderInfo("debrid-link", "Debrid-Link", "https://debrid-link.com"),
        new DebridProviderInfo("mega-debrid", "Mega-Debrid", "https://www.mega-debrid.eu")
    };

    public string KeysPath => Path.Combine(SiphonPaths.Root, "debrid-keys.json");

    /// <summary>从参数或 owner-only 的 debrid-keys.json 读取 key；没有就返回 null。</summary>
    public static string? ReadKey(string provider, string? explicitKey = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitKey))
        {
            return explicitKey.Trim();
        }

        var normalized = NormalizeProvider(provider);
        if (normalized is null)
        {
            return null;
        }

        SiphonPaths.EnsureCreated();
        var path = Path.Combine(SiphonPaths.Root, "debrid-keys.json");
        if (!File.Exists(path))
        {
            return null;
        }

        LocalAuthToken.RestrictToCurrentUser(path);
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject keys)
            {
                return null;
            }

            if (keys.TryGetPropertyValue(normalized, out var node) && node is not null)
            {
                var value = node.ToString().Trim();
                return value.Length == 0 ? null : value;
            }

            return null;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(L10n.T("读取 debrid-keys.json 失败（请检查 JSON 格式）：{0}", ex.Message));
        }
    }

    /// <summary>删除某家 provider 的已存 API Key；返回是否确实删除了条目。</summary>
    public bool RemoveKey(string provider)
    {
        var normalized = NormalizeProvider(provider)
            ?? throw new ArgumentException(L10n.T("未知 Debrid 服务提供商：{0}", provider));
        SiphonPaths.EnsureCreated();
        if (!File.Exists(KeysPath))
        {
            return false;
        }

        LocalAuthToken.RestrictToCurrentUser(KeysPath);
        if (JsonNode.Parse(File.ReadAllText(KeysPath)) is not JsonObject keys ||
            !keys.Remove(normalized))
        {
            return false;
        }

        var temp = KeysPath + ".tmp";
        File.WriteAllText(temp, keys.ToJsonString(), new UTF8Encoding(false));
        File.Move(temp, KeysPath, overwrite: true);
        LocalAuthToken.RestrictToCurrentUser(KeysPath);
        return true;
    }

    /// <summary>把 key 写入 owner-only 文件，便于 CLI 首次配置与本地自测。</summary>
    public void SetKey(string provider, string apiKey)
    {
        var normalized = NormalizeProvider(provider)
            ?? throw new ArgumentException(L10n.T("未知 Debrid 服务提供商：{0}", provider));
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException(L10n.T("apiKey 不能为空"));
        }

        SiphonPaths.EnsureCreated();
        var keys = new JsonObject();
        if (File.Exists(KeysPath))
        {
            LocalAuthToken.RestrictToCurrentUser(KeysPath);
            try
            {
                if (JsonNode.Parse(File.ReadAllText(KeysPath)) is JsonObject existing)
                {
                    foreach (var pair in existing)
                    {
                        keys[pair.Key] = pair.Value?.DeepClone();
                    }
                }
            }
            catch
            {
                // 损坏文件重建，避免把错误内容继续传播。
            }
        }

        keys[normalized] = apiKey.Trim();
        var temp = KeysPath + ".tmp";
        File.WriteAllText(temp, keys.ToJsonString(), new UTF8Encoding(false));
        File.Move(temp, KeysPath, overwrite: true);
        LocalAuthToken.RestrictToCurrentUser(KeysPath);
    }

    /// <summary>magnet（或普通链接）→ 直链列表。</summary>
    public async Task<IReadOnlyList<DebridLink>> UnlockAsync(
        string provider, string magnet, string? apiKey, CancellationToken cancellationToken)
    {
        var id = RequireProvider(provider);
        var key = RequireKey(id, apiKey);
        if (string.IsNullOrWhiteSpace(magnet))
        {
            throw new ArgumentException(L10n.T("magnet 不能为空"));
        }

        var input = magnet.Trim();
        if (!input.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase) &&
            id != "debrid-link" && id != "mega-debrid")
        {
            return await UnrestrictDirectAsync(id, key, input, cancellationToken).ConfigureAwait(false);
        }

        return id switch
        {
            "real-debrid" => await RealDebridUnlockAsync(key, magnet.Trim(), cancellationToken).ConfigureAwait(false),
            "premiumize" => await PremiumizeUnlockAsync(key, magnet.Trim(), cancellationToken).ConfigureAwait(false),
            "alldebrid" => await AllDebridUnlockAsync(key, magnet.Trim(), cancellationToken).ConfigureAwait(false),
            "torbox" => await TorBoxUnlockAsync(key, magnet.Trim(), cancellationToken).ConfigureAwait(false),
            "debrid-link" => await DebridLinkUnlockAsync(key, magnet.Trim(), cancellationToken).ConfigureAwait(false),
            "mega-debrid" => await MegaDebridUnlockAsync(key, magnet.Trim(), cancellationToken).ConfigureAwait(false),
            _ => throw new ArgumentException(L10n.T("未知 Debrid 服务提供商：{0}", provider))
        };
    }

    public async Task<DebridAccount> StatusAsync(
        string provider, string? apiKey, CancellationToken cancellationToken)
    {
        var id = RequireProvider(provider);
        var key = RequireKey(id, apiKey);
        var json = id switch
        {
            "real-debrid" => await SendJsonAsync(HttpMethod.Get, "https://api.real-debrid.com/rest/1.0/user", key, null, null, cancellationToken).ConfigureAwait(false),
            "premiumize" => await SendJsonAsync(HttpMethod.Get, "https://www.premiumize.me/api/account/info", key, null, null, cancellationToken).ConfigureAwait(false),
            "alldebrid" => await SendJsonAsync(HttpMethod.Get, $"https://api.alldebrid.com/v4/user?agent={Agent}", key, null, null, cancellationToken).ConfigureAwait(false),
            "torbox" => await SendJsonAsync(HttpMethod.Get, "https://api.torbox.app/v1/api/user/me", key, null, null, cancellationToken).ConfigureAwait(false),
            "debrid-link" => await SendJsonAsync(HttpMethod.Get, "https://debrid-link.com/api/v2/account/infos", key, null, null, cancellationToken).ConfigureAwait(false),
            _ => throw new ArgumentException(L10n.T("未知 Debrid 服务提供商：{0}", provider))
        };

        if (id == "mega-debrid")
        {
            // Mega-Debrid 无独立账户端点：connectUser 返回 email + vip_end（免费账号不返回 token）。
            var (token, info) = await MegaDebridConnectAsync(key, cancellationToken).ConfigureAwait(false);
            return new DebridAccount(
                Str(info, "email") ?? "Mega-Debrid",
                !string.IsNullOrWhiteSpace(token),
                Str(info, "vip_end") ?? "");
        }

        return id switch
        {
            "real-debrid" => new DebridAccount(
                Str(json, "username") ?? "Real-Debrid",
                string.Equals(Str(json, "type"), "premium", StringComparison.OrdinalIgnoreCase),
                Str(json, "expiration") ?? ""),
            "premiumize" => new DebridAccount(
                Str(json, "customer_id") ?? "Premiumize",
                (Long(json, "premium_until") ?? 0) > DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Str(json, "premium_until") ?? ""),
            "alldebrid" => ParseWrappedAccount(json, "AllDebrid", "isPremium", "premiumUntil"),
            "torbox" => ParseWrappedAccount(json, "TorBox", "plan", "premium_expires_at"),
            _ => ParseWrappedAccount(json, "Debrid-Link", "accountType", "premiumLeft")
        };
    }

    /// <summary>列出各家当前的种子/transfer（供 UI 展示）。</summary>
    public async Task<JsonNode?> ListAsync(
        string provider, string? apiKey, CancellationToken cancellationToken)
    {
        var id = RequireProvider(provider);
        var key = RequireKey(id, apiKey);
        if (id == "mega-debrid")
        {
            var json = await MegaDebridApiAsync(key, "getTorrents", null, cancellationToken).ConfigureAwait(false);
            return json["torrents"]?.DeepClone();
        }

        var json2 = id switch
        {
            "real-debrid" => await SendJsonAsync(HttpMethod.Get, "https://api.real-debrid.com/rest/1.0/torrents?offset=0&limit=50", key, null, null, cancellationToken).ConfigureAwait(false),
            "premiumize" => await SendJsonAsync(HttpMethod.Get, "https://www.premiumize.me/api/transfer/list", key, null, null, cancellationToken).ConfigureAwait(false),
            "alldebrid" => await SendJsonAsync(HttpMethod.Get, $"https://api.alldebrid.com/v4/magnet/status?agent={Agent}", key, null, null, cancellationToken).ConfigureAwait(false),
            "torbox" => await SendJsonAsync(HttpMethod.Get, "https://api.torbox.app/v1/api/torrents/mylist", key, null, null, cancellationToken).ConfigureAwait(false),
            "debrid-link" => await SendJsonAsync(HttpMethod.Get, "https://debrid-link.com/api/v2/seedbox/list", key, null, null, cancellationToken).ConfigureAwait(false),
            _ => throw new ArgumentException(L10n.T("未知 Debrid 服务提供商：{0}", provider))
        };

        return id switch
        {
            "alldebrid" => json2["data"]?.DeepClone(),
            "torbox" => json2["data"]?.DeepClone(),
            "debrid-link" => json2["value"]?.DeepClone(),
            "premiumize" => json2["transfers"]?.DeepClone(),
            _ => json2
        };
    }

    // MARK: - Real-Debrid

    private async Task<IReadOnlyList<DebridLink>> RealDebridUnlockAsync(
        string key, string magnet, CancellationToken cancellationToken)
    {
        var response = await SendJsonAsync(
            HttpMethod.Post,
            "https://api.real-debrid.com/rest/1.0/torrents/addMagnet",
            key,
            Form(("magnet", magnet)),
            null,
            cancellationToken).ConfigureAwait(false);
        var torrentId = Str(response, "id")
            ?? throw new InvalidOperationException(L10n.T("Real-Debrid addMagnet 响应缺少 id"));
        var info = await SendJsonAsync(
            HttpMethod.Get,
            $"https://api.real-debrid.com/rest/1.0/torrents/info/{Uri.EscapeDataString(torrentId)}",
            key, null, null, cancellationToken).ConfigureAwait(false);
        var files = info["files"] as JsonArray
            ?? throw new InvalidOperationException(L10n.T("Real-Debrid torrent info 缺少 files"));
        var selected = string.Join(",", files.Select(f => Str(f as JsonObject, "id")).Where(x => !string.IsNullOrWhiteSpace(x)));
        if (!string.IsNullOrWhiteSpace(selected))
        {
            await SendJsonAsync(
                HttpMethod.Post,
                $"https://api.real-debrid.com/rest/1.0/torrents/selectFiles/{Uri.EscapeDataString(torrentId)}",
                key,
                Form(("files", selected)),
                null,
                cancellationToken).ConfigureAwait(false);
        }

        var links = await PollAsync(async ct =>
        {
            var current = await SendJsonAsync(
                HttpMethod.Get,
                $"https://api.real-debrid.com/rest/1.0/torrents/info/{Uri.EscapeDataString(torrentId)}",
                key, null, null, ct).ConfigureAwait(false);
            var array = current["links"] as JsonArray;
            return array is { Count: > 0 } ? array : null;
        }, "Real-Debrid", cancellationToken).ConfigureAwait(false);

        var result = new List<DebridLink>();
        foreach (var link in links)
        {
            var hostLink = link?.ToString();
            if (string.IsNullOrWhiteSpace(hostLink))
            {
                continue;
            }

            var unlocked = await SendJsonAsync(
                HttpMethod.Post,
                "https://api.real-debrid.com/rest/1.0/unrestrict/link",
                key,
                Form(("link", hostLink)),
                null,
                cancellationToken).ConfigureAwait(false);
            var download = Str(unlocked, "download");
            if (!string.IsNullOrWhiteSpace(download))
            {
                result.Add(new DebridLink(download, Str(unlocked, "filename") ?? "", Long(unlocked, "filesize") ?? 0, ""));
            }
        }

        return result;
    }

    // MARK: - Premiumize

    private async Task<IReadOnlyList<DebridLink>> PremiumizeUnlockAsync(
        string key, string magnet, CancellationToken cancellationToken)
    {
        var created = await SendJsonAsync(
            HttpMethod.Post,
            "https://www.premiumize.me/api/transfer/create",
            key,
            Form(("src", magnet)),
            null,
            cancellationToken).ConfigureAwait(false);
        var transferId = Str(created, "id");
        if (string.IsNullOrWhiteSpace(transferId))
        {
            throw new InvalidOperationException(L10n.T("Premiumize transfer/create 响应缺少 id：") + Str(created, "message"));
        }

        var files = await PollAsync(async ct =>
        {
            var list = await SendJsonAsync(
                HttpMethod.Get, "https://www.premiumize.me/api/transfer/list", key, null, null, ct)
                .ConfigureAwait(false);
            var transfers = list["transfers"] as JsonArray;
            var transfer = transfers?.OfType<JsonObject>()
                .FirstOrDefault(t => Str(t, "id") == transferId);
            if (transfer is null)
            {
                return null;
            }

            var status = Str(transfer, "status") ?? "";
            var candidates = transfer["files"] as JsonArray;
            if (candidates is { Count: > 0 } &&
                (status is "finished" or "seeding" ||
                 (int.TryParse(Str(transfer, "progress"), out var progress) && progress >= 100)))
            {
                return candidates;
            }

            return null;
        }, "Premiumize", cancellationToken).ConfigureAwait(false);

        var result = new List<DebridLink>();
        foreach (var file in files.OfType<JsonObject>())
        {
            var source = Str(file, "link") ?? Str(file, "path") ?? Str(file, "name");
            if (string.IsNullOrWhiteSpace(source))
            {
                continue;
            }

            var direct = await SendJsonAsync(
                HttpMethod.Post,
                "https://www.premiumize.me/api/transfer/directdl",
                key,
                Form(("src", source)),
                null,
                cancellationToken).ConfigureAwait(false);
            foreach (var content in (direct["content"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                var url = Str(content, "link");
                if (!string.IsNullOrWhiteSpace(url))
                {
                    result.Add(new DebridLink(url, Str(content, "path") ?? Str(file, "name") ?? "", Long(content, "size") ?? 0, ""));
                }
            }
        }

        return result;
    }

    // MARK: - AllDebrid

    private async Task<IReadOnlyList<DebridLink>> AllDebridUnlockAsync(
        string key, string magnet, CancellationToken cancellationToken)
    {
        var uploaded = await SendJsonAsync(
            HttpMethod.Post,
            $"https://api.alldebrid.com/v4/magnet/upload?agent={Agent}",
            key,
            Form(("magnets[]", magnet)),
            null,
            cancellationToken).ConfigureAwait(false);
        var magnets = uploaded["data"]?["magnets"] as JsonArray;
        var magnetId = Str(magnets?.FirstOrDefault() as JsonObject, "id")
            ?? throw new InvalidOperationException(L10n.T("AllDebrid magnet/upload 响应缺少 id"));

        var files = await PollAsync(async ct =>
        {
            var status = await SendJsonAsync(
                HttpMethod.Get,
                $"https://api.alldebrid.com/v4/magnet/status?agent={Agent}&id={Uri.EscapeDataString(magnetId)}",
                key, null, null, ct).ConfigureAwait(false);
            var magnets = status["data"]?["magnets"] as JsonArray;
            var candidates = magnets?.FirstOrDefault()?["files"] as JsonArray;
            return candidates is { Count: > 0 } ? candidates : null;
        }, "AllDebrid", cancellationToken).ConfigureAwait(false);

        var result = new List<DebridLink>();
        foreach (var file in files.OfType<JsonObject>())
        {
            var link = Str(file, "link");
            if (string.IsNullOrWhiteSpace(link))
            {
                continue;
            }

            var unlocked = await SendJsonAsync(
                HttpMethod.Post,
                $"https://api.alldebrid.com/v4/link/unlock?agent={Agent}",
                key,
                Form(("link", link)),
                null,
                cancellationToken).ConfigureAwait(false);
            var direct = unlocked["data"]?["link"]?.ToString();
            if (!string.IsNullOrWhiteSpace(direct))
            {
                result.Add(new DebridLink(direct, Str(file, "name") ?? "", Long(file, "size") ?? 0, ""));
            }
        }

        return result;
    }

    // MARK: - TorBox

    private async Task<IReadOnlyList<DebridLink>> TorBoxUnlockAsync(
        string key, string magnet, CancellationToken cancellationToken)
    {
        var created = await SendJsonAsync(
            HttpMethod.Post,
            "https://api.torbox.app/v1/api/torrents/createtorrent",
            key,
            Form(("magnet", magnet)),
            null,
            cancellationToken).ConfigureAwait(false);
        var torrentId = Str(created["data"], "id") ?? Str(created, "id")
            ?? throw new InvalidOperationException(L10n.T("TorBox createtorrent 响应缺少 id"));

        var files = await PollAsync(async ct =>
        {
            var info = await SendJsonAsync(
                HttpMethod.Get,
                $"https://api.torbox.app/v1/api/torrents/gettorrentinfo?torrent_id={Uri.EscapeDataString(torrentId)}",
                key, null, null, ct).ConfigureAwait(false);
            var candidates = info["data"]?["files"] as JsonArray;
            if (candidates is null || candidates.Count == 0)
            {
                return null;
            }

            return candidates.Any(f => !string.IsNullOrWhiteSpace(Str(f as JsonObject, "download_url")))
                ? candidates
                : null;
        }, "TorBox", cancellationToken).ConfigureAwait(false);

        var result = new List<DebridLink>();
        foreach (var file in files.OfType<JsonObject>())
        {
            var url = Str(file, "download_url");
            if (!string.IsNullOrWhiteSpace(url))
            {
                result.Add(new DebridLink(url, Str(file, "name") ?? "", Long(file, "size") ?? 0, ""));
            }
        }

        return result;
    }

    // MARK: - Debrid-Link

    private async Task<IReadOnlyList<DebridLink>> DebridLinkUnlockAsync(
        string key, string magnet, CancellationToken cancellationToken)
    {
        JsonObject created;
        if (magnet.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
        {
            created = await SendJsonAsync(
                HttpMethod.Post,
                "https://debrid-link.com/api/v2/seedbox/add",
                key,
                null,
                new JsonObject { ["url"] = magnet },
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            created = await SendJsonAsync(
                HttpMethod.Post,
                "https://debrid-link.com/api/v2/downloader/add",
                key,
                null,
                new JsonObject { ["url"] = magnet },
                cancellationToken).ConfigureAwait(false);
        }

        var value = created["value"];
        if (value is null)
        {
            throw new InvalidOperationException(L10n.T("Debrid-Link 响应缺少 value：") + Str(created, "error"));
        }

        if (value is JsonObject single && !string.IsNullOrWhiteSpace(Str(single, "downloadUrl")))
        {
            return new[] { new DebridLink(
                Str(single, "downloadUrl")!, Str(single, "name") ?? "", Long(single, "size") ?? 0, "") };
        }

        if (value is JsonArray immediate)
        {
            return immediate.OfType<JsonObject>()
                .Where(f => !string.IsNullOrWhiteSpace(Str(f, "downloadUrl")))
                .Select(f => new DebridLink(Str(f, "downloadUrl")!, Str(f, "name") ?? "", Long(f, "size") ?? 0, ""))
                .ToList();
        }

        var torrentId = Str(value as JsonObject, "id")
            ?? throw new InvalidOperationException(L10n.T("Debrid-Link seedbox/add 响应缺少 id"));
        var files = await PollAsync(async ct =>
        {
            var list = await SendJsonAsync(
                HttpMethod.Get,
                $"https://debrid-link.com/api/v2/seedbox/list?ids={Uri.EscapeDataString(torrentId)}",
                key, null, null, ct).ConfigureAwait(false);
            var torrents = list["value"] as JsonArray;
            var candidates = torrents?.FirstOrDefault()?["files"] as JsonArray;
            return candidates is { Count: > 0 } &&
                   candidates.Any(f => !string.IsNullOrWhiteSpace(Str(f as JsonObject, "downloadUrl")))
                ? candidates
                : null;
        }, "Debrid-Link", cancellationToken).ConfigureAwait(false);

        return files.OfType<JsonObject>()
            .Where(f => !string.IsNullOrWhiteSpace(Str(f, "downloadUrl")))
            .Select(f => new DebridLink(Str(f, "downloadUrl")!, Str(f, "name") ?? "", Long(f, "size") ?? 0, ""))
            .ToList();
    }

    // MARK: - Mega-Debrid

    /// <summary>Mega-Debrid 进程内 token 缓存（官方 token 到下次 connectUser 前一直有效）。</summary>
    private static string? _megaToken;

    /// <summary>把已存凭据解析为可用 token：JSON 对象（login/password）→ 登录换 token（进程内缓存）；纯字符串 → 直接当 token 用。</summary>
    private async Task<string> MegaDebridTokenAsync(string stored, CancellationToken cancellationToken)
    {
        if (JsonNode.Parse(stored) is not JsonObject cred ||
            string.IsNullOrWhiteSpace(Str(cred, "login")) || string.IsNullOrWhiteSpace(Str(cred, "password")))
        {
            // 兼容直接存 token 的写法；token 失效时无法自动重连，调用方会收到明确错误。
            _megaToken = stored.Trim();
            return stored.Trim();
        }

        if (_megaToken is { } cached)
        {
            return cached;
        }

        var (token, _) = await MegaDebridConnectRawAsync(
            Str(cred, "login")!, Str(cred, "password")!, cancellationToken).ConfigureAwait(false);
        _megaToken = token;
        return token;
    }

    private async Task<(string Token, JsonObject Info)> MegaDebridConnectAsync(
        string stored, CancellationToken cancellationToken)
    {
        var token = await MegaDebridTokenAsync(stored, cancellationToken).ConfigureAwait(false);
        var login = "";
        var password = "";
        if (JsonNode.Parse(stored) is JsonObject cred)
        {
            login = Str(cred, "login") ?? "";
            password = Str(cred, "password") ?? "";
        }

        // 无独立账户端点：凭据模式重新 connectUser 取 email/vip_end（免费账号不返回 token，报明确错误）。
        if (login.Length == 0 || password.Length == 0)
        {
            throw new InvalidOperationException(L10n.T("Mega-Debrid 需要账号密码登录（debrid-keys.json 中存 {\"login\":…, \"password\":…}），不接受静态 token"));
        }

        var (_, info) = await MegaDebridConnectRawAsync(login, password, cancellationToken).ConfigureAwait(false);
        return (token, info);
    }

    private async Task<(string Token, JsonObject Info)> MegaDebridConnectRawAsync(
        string login, string password, CancellationToken cancellationToken)
    {
        // 官方文档要求 login/password 不做 URL 编码直接拼在 query 上。
        var url = $"https://www.mega-debrid.eu/api.php?action=connectUser&login={login}&password={password}";
        var json = await MegaSendAsync(HttpMethod.Get, url, null, null, cancellationToken).ConfigureAwait(false);
        var token = Str(json, "token");
        if (string.IsNullOrWhiteSpace(token))
        {
            // 免费账号：官方规定返回 vip_end 而不发 token，解锁接口也不可用。
            throw new InvalidOperationException(L10n.T("Mega-Debrid 登录未返回 token（免费账号不可用 API，需 Premium 会员）：") + (Str(json, "response_text") ?? Snippet(json.ToJsonString())));
        }

        _megaToken = token;
        return (token, json);
    }

    /// <summary>统一带 token 重试的 Mega-Debrid 调用：token 失效自动重新登录一次。</summary>
    private async Task<JsonObject> MegaDebridApiAsync(
        string stored, string action, Dictionary<string, string>? form, CancellationToken cancellationToken,
        JsonObject? jsonBody = null)
    {
        var token = await MegaDebridTokenAsync(stored, cancellationToken).ConfigureAwait(false);
        var json = await MegaSendAsync(
            form is null && jsonBody is null ? HttpMethod.Get : HttpMethod.Post,
            $"https://www.mega-debrid.eu/api.php?action={action}&token={token}",
            form, jsonBody, cancellationToken).ConfigureAwait(false);
        var code = Str(json, "response_code") ?? "";
        var text = Str(json, "response_text") ?? "";
        if (code != "ok" && text.Contains("Token", StringComparison.OrdinalIgnoreCase))
        {
            // token 失效：凭据模式重登一次；纯 token 模式直接报错。
            var login = "";
            var password = "";
            if (JsonNode.Parse(stored) is JsonObject cred && !string.IsNullOrWhiteSpace(Str(cred, "login")))
            {
                login = Str(cred, "login")!;
                password = Str(cred, "password") ?? "";
                _megaToken = null;
                token = await MegaDebridTokenAsync(stored, cancellationToken).ConfigureAwait(false);
                json = await MegaSendAsync(
                    form is null && jsonBody is null ? HttpMethod.Get : HttpMethod.Post,
                    $"https://www.mega-debrid.eu/api.php?action={action}&token={token}",
                    form, jsonBody, cancellationToken).ConfigureAwait(false);
            }
        }

        if (Str(json, "response_code") is { } final && final != "ok")
        {
            throw new InvalidOperationException(L10n.T("Mega-Debrid {0} 失败：{1}", action, Str(json, "response_text") ?? Snippet(json.ToJsonString())));
        }

        return json;
    }

    private async Task<IReadOnlyList<DebridLink>> MegaDebridUnlockAsync(
        string stored, string input, CancellationToken cancellationToken)
    {
        if (input.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
        {
            // magnet → uploadTorrent → getTorrent 轮询 → ub_link（官方 Torrent Converter：20 个并发上限、500 GB 上限）。
            var uploaded = await MegaDebridApiAsync(stored, "uploadTorrent", Form(("magnet", input)), cancellationToken).ConfigureAwait(false);
            var hash = Str(uploaded["newTorrent"], "hash")
                ?? throw new InvalidOperationException(L10n.T("Mega-Debrid uploadTorrent 响应缺少 hash"));
            var links = await PollAsync(async ct =>
            {
                var status = await MegaDebridApiAsync(stored, "getTorrent", Form(("hash", hash)), ct).ConfigureAwait(false);
                var info = status["status"] as JsonObject;
                var ubLink = Str(info, "ub_link");
                var state = Str(info, "status") ?? "";
                return !string.IsNullOrWhiteSpace(ubLink) || state is "complete" or "Complete"
                    ? new JsonArray { (JsonNode?)ubLink ?? state }
                    : null;
            }, "Mega-Debrid", cancellationToken).ConfigureAwait(false);
            var first = links.FirstOrDefault()?.ToString() ?? "";
            return string.IsNullOrWhiteSpace(first) || first == "complete" || first == "Complete"
                ? throw new InvalidOperationException(L10n.T("Mega-Debrid 种子转换完成但未返回下载链接"))
                : (IReadOnlyList<DebridLink>)new[] { new DebridLink(first, "", 0, "") };
        }

        // 普通链接 → getLink（POST link）→ debridLink。
        var unlocked = await MegaDebridApiAsync(stored, "getLink", Form(("link", input)), cancellationToken).ConfigureAwait(false);
        var direct = Str(unlocked, "debridLink");
        return string.IsNullOrWhiteSpace(direct)
            ? Array.Empty<DebridLink>()
            : new[] { new DebridLink(direct!, "", 0, "") };
    }

    /// <summary>Mega-Debrid 专用发送：不用 Bearer 头，response_code!=ok 交由调用方判定。</summary>
    private async Task<JsonObject> MegaSendAsync(
        HttpMethod method, string url,
        Dictionary<string, string>? form, JsonObject? json,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, url);
        if (form is not null)
        {
            request.Content = new FormUrlEncodedContent(form);
        }
        else if (json is not null)
        {
            request.Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(L10n.T("请求 {0} 超时", url));
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(L10n.T("网络请求失败（{0}）：{1}", url, ex.Message));
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(L10n.T("服务返回错误 HTTP {0}：{1}", (int)response.StatusCode, Snippet(body)));
            }

            try
            {
                return JsonNode.Parse(body) as JsonObject
                    ?? throw new InvalidOperationException(L10n.T("响应不是 JSON 对象：") + Snippet(body));
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException(L10n.T("响应无法解析：") + ex.Message);
            }
        }
    }

    // MARK: - common helpers

    /// <summary>普通主机直链的解锁路径（非 magnet）。</summary>
    private async Task<IReadOnlyList<DebridLink>> UnrestrictDirectAsync(
        string id, string key, string link, CancellationToken cancellationToken)
    {
        JsonObject json;
        switch (id)
        {
            case "real-debrid":
                json = await SendJsonAsync(HttpMethod.Post,
                    "https://api.real-debrid.com/rest/1.0/unrestrict/link", key,
                    Form(("link", link)), null, cancellationToken).ConfigureAwait(false);
                var rdUrl = Str(json, "download");
                return string.IsNullOrWhiteSpace(rdUrl)
                    ? Array.Empty<DebridLink>()
                    : new[] { new DebridLink(rdUrl!, Str(json, "filename") ?? "", Long(json, "filesize") ?? 0, "") };

            case "alldebrid":
                json = await SendJsonAsync(HttpMethod.Post,
                    $"https://api.alldebrid.com/v4/link/unlock?agent={Agent}", key,
                    Form(("link", link)), null, cancellationToken).ConfigureAwait(false);
                var adUrl = Str(json["data"], "link");
                return string.IsNullOrWhiteSpace(adUrl)
                    ? Array.Empty<DebridLink>()
                    : new[] { new DebridLink(adUrl!, "", 0, "") };

            case "premiumize":
                json = await SendJsonAsync(HttpMethod.Post,
                    "https://www.premiumize.me/api/transfer/directdl", key,
                    Form(("src", link)), null, cancellationToken).ConfigureAwait(false);
                return (json["content"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                    .Select(content => Str(content, "link"))
                    .Where(url => !string.IsNullOrWhiteSpace(url))
                    .Select(url => new DebridLink(url!, Str(json, "path") ?? "", Long(json, "size") ?? 0, ""))
                    .ToList();

            case "torbox":
                json = await SendJsonAsync(HttpMethod.Post,
                    "https://api.torbox.app/v1/api/webdl/createwebdownload", key,
                    Form(("url", link)), null, cancellationToken).ConfigureAwait(false);
                var tbUrl = Str(json["data"], "download_url") ?? Str(json, "download_url");
                return string.IsNullOrWhiteSpace(tbUrl)
                    ? Array.Empty<DebridLink>()
                    : new[] { new DebridLink(tbUrl!, "", 0, "") };

            default:
                throw new ArgumentException(L10n.T("未知 Debrid 服务提供商：{0}", id));
        }
    }

    /// <summary>供服务层把别名（rd/ad/dl 等）归一到正式 id。</summary>
    public static string? Normalize(string? provider) => NormalizeProvider(provider);

    private async Task<JsonArray> PollAsync(
        Func<CancellationToken, Task<JsonArray?>> probe, string provider, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < PollAttempts; attempt++)
        {
            var result = await probe(cancellationToken).ConfigureAwait(false);
            if (result is not null)
            {
                return result;
            }

            if (attempt < PollAttempts - 1)
            {
                await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException(
            L10n.T("{0} 任务在 {1:0} 秒内未就绪；请稍后用 debrid-status / list 查询后再试", provider, PollAttempts * PollInterval.TotalSeconds));
    }

    private async Task<JsonObject> SendJsonAsync(
        HttpMethod method,
        string url,
        string apiKey,
        Dictionary<string, string>? form,
        JsonObject? json,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);
        if (form is not null)
        {
            request.Content = new FormUrlEncodedContent(form);
        }
        else if (json is not null)
        {
            request.Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(L10n.T("请求 {0} 超时", url));
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(L10n.T("网络请求失败（{0}）：{1}", url, ex.Message));
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is 401 or 403)
            {
                throw new InvalidOperationException(L10n.T("Token 无效或已过期（HTTP ") + (int)response.StatusCode + "）");
            }

            if ((int)response.StatusCode == 429)
            {
                throw new InvalidOperationException(L10n.T("流量额度已用尽（HTTP 429）"));
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(L10n.T("服务返回错误 HTTP {0}：{1}", (int)response.StatusCode, Snippet(body)));
            }

            try
            {
                return JsonNode.Parse(body) as JsonObject
                    ?? throw new InvalidOperationException(L10n.T("响应不是 JSON 对象：") + Snippet(body));
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException(L10n.T("响应无法解析：") + ex.Message);
            }
        }
    }

    private static string RequireKey(string providerId, string? explicitKey)
        => ReadKey(providerId, explicitKey)
           ?? throw new InvalidOperationException(
               L10n.T("尚未填写 {0} 的 API key（请传 apiKey 或写入 {1}）", providerId, Path.Combine(SiphonPaths.Root, "debrid-keys.json")));

    private static string RequireProvider(string provider)
        => NormalizeProvider(provider)
           ?? throw new ArgumentException(L10n.T("未知 Debrid 服务提供商：{0}（可选：{1}）", provider, string.Join(", ", Providers.Select(p => p.Id))));

    private static string? NormalizeProvider(string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider))
        {
            return null;
        }

        var value = provider.Trim().ToLowerInvariant().Replace("_", "-");
        return value switch
        {
            "real-debrid" or "realdebrid" or "rd" => "real-debrid",
            "premiumize" or "premiumize.me" or "pm" => "premiumize",
            "alldebrid" or "ad" => "alldebrid",
            "torbox" or "tb" => "torbox",
            "debrid-link" or "debridlink" or "dl" => "debrid-link",
            "mega-debrid" or "megadebrid" or "mega" or "md" => "mega-debrid",
            _ => null
        };
    }

    private static DebridAccount ParseWrappedAccount(
        JsonObject json, string fallbackName, string premiumKey, string expiresKey)
    {
        var body = json["data"] as JsonObject ?? json["value"] as JsonObject ?? json;
        var user = body["user"] as JsonObject ?? body;
        var username = Str(user, "username") ?? Str(user, "email") ?? fallbackName;
        var premium = Long(user, premiumKey) is { } number
            ? number > 0
            : bool.TryParse(Str(user, premiumKey), out var flag) && flag;
        return new DebridAccount(username, premium, Str(user, expiresKey) ?? "");
    }

    private static Dictionary<string, string> Form(params (string Key, string Value)[] pairs)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in pairs)
        {
            result[key] = value;
        }

        return result;
    }

    private static string? Str(JsonNode? node, string key)
        => node is JsonObject obj && obj.TryGetPropertyValue(key, out var value) && value is not null
            ? value.ToString()
            : null;

    private static long? Long(JsonNode? node, string key)
        => long.TryParse(Str(node, key), out var value) ? value : null;

    private static string Snippet(string body)
        => body.Length <= 200 ? body : body[..200] + "…";
}

// MARK: - IFeatureService 服务

public sealed class DebridUnlockService : IFeatureService
{
    public string Name => "debrid-unlock";
    public string Description => L10n.T("用 Debrid 服务把 magnet/链接解锁为直链列表");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var provider = FeatureResult.String(args, "provider");
        var magnet = FeatureResult.String(args, "magnet");
        try
        {
            var service = new DebridService();
            var links = await service.UnlockAsync(
                provider, magnet, NullIfEmpty(FeatureResult.String(args, "apiKey")), cancellationToken)
                .ConfigureAwait(false);
            var array = new JsonArray();
            foreach (var link in links)
            {
                array.Add(new JsonObject
                {
                    ["url"] = link.Url,
                    ["fileName"] = link.FileName,
                    ["size"] = link.Size,
                    ["expires"] = link.Expires
                });
            }

            return FeatureResult.Ok(node =>
            {
                node["provider"] = DebridService.Normalize(provider) ?? provider;
                node["links"] = array;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

public sealed class DebridStatusService : IFeatureService
{
    public string Name => "debrid-status";
    public string Description => L10n.T("查询 Debrid 账户状态（并列出当前种子/transfer）");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var provider = FeatureResult.String(args, "provider");
        try
        {
            var service = new DebridService();
            var account = await service.StatusAsync(
                provider, NullIfEmpty(FeatureResult.String(args, "apiKey")), cancellationToken)
                .ConfigureAwait(false);
            var list = await service.ListAsync(
                provider, NullIfEmpty(FeatureResult.String(args, "apiKey")), cancellationToken)
                .ConfigureAwait(false);
            return FeatureResult.Ok(node =>
            {
                node["provider"] = provider;
                node["status"] = new JsonObject
                {
                    ["username"] = account.Username,
                    ["isPremium"] = account.IsPremium,
                    ["expires"] = account.Expires
                };
                node["transfers"] = list;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

public sealed class DebridProvidersService : IFeatureService
{
    public string Name => "debrid-providers";
    public string Description => L10n.T("列出支持的 Debrid 服务提供商与注册地址");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var array = new JsonArray();
        foreach (var provider in DebridService.Providers)
        {
            array.Add(new JsonObject
            {
                ["id"] = provider.Id,
                ["displayName"] = provider.DisplayName,
                ["signupUrl"] = provider.SignupUrl
            });
        }

        return Task.FromResult(FeatureResult.Ok(node => node["providers"] = array));
    }
}
