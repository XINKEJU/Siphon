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
        new DebridProviderInfo("debrid-link", "Debrid-Link", "https://debrid-link.com")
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
            throw new InvalidOperationException($"读取 debrid-keys.json 失败（请检查 JSON 格式）：{ex.Message}");
        }
    }

    /// <summary>删除某家 provider 的已存 API Key；返回是否确实删除了条目。</summary>
    public bool RemoveKey(string provider)
    {
        var normalized = NormalizeProvider(provider)
            ?? throw new ArgumentException($"未知 Debrid 服务提供商：{provider}");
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
            ?? throw new ArgumentException($"未知 Debrid 服务提供商：{provider}");
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException("apiKey 不能为空");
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
            throw new ArgumentException("magnet 不能为空");
        }

        var input = magnet.Trim();
        if (!input.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase) &&
            id != "debrid-link")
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
            _ => throw new ArgumentException($"未知 Debrid 服务提供商：{provider}")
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
            _ => throw new ArgumentException($"未知 Debrid 服务提供商：{provider}")
        };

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
        var json = id switch
        {
            "real-debrid" => await SendJsonAsync(HttpMethod.Get, "https://api.real-debrid.com/rest/1.0/torrents?offset=0&limit=50", key, null, null, cancellationToken).ConfigureAwait(false),
            "premiumize" => await SendJsonAsync(HttpMethod.Get, "https://www.premiumize.me/api/transfer/list", key, null, null, cancellationToken).ConfigureAwait(false),
            "alldebrid" => await SendJsonAsync(HttpMethod.Get, $"https://api.alldebrid.com/v4/magnet/status?agent={Agent}", key, null, null, cancellationToken).ConfigureAwait(false),
            "torbox" => await SendJsonAsync(HttpMethod.Get, "https://api.torbox.app/v1/api/torrents/mylist", key, null, null, cancellationToken).ConfigureAwait(false),
            "debrid-link" => await SendJsonAsync(HttpMethod.Get, "https://debrid-link.com/api/v2/seedbox/list", key, null, null, cancellationToken).ConfigureAwait(false),
            _ => throw new ArgumentException($"未知 Debrid 服务提供商：{provider}")
        };

        return id switch
        {
            "alldebrid" => json["data"]?.DeepClone(),
            "torbox" => json["data"]?.DeepClone(),
            "debrid-link" => json["value"]?.DeepClone(),
            "premiumize" => json["transfers"]?.DeepClone(),
            _ => json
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
            ?? throw new InvalidOperationException("Real-Debrid addMagnet 响应缺少 id");
        var info = await SendJsonAsync(
            HttpMethod.Get,
            $"https://api.real-debrid.com/rest/1.0/torrents/info/{Uri.EscapeDataString(torrentId)}",
            key, null, null, cancellationToken).ConfigureAwait(false);
        var files = info["files"] as JsonArray
            ?? throw new InvalidOperationException("Real-Debrid torrent info 缺少 files");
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
            throw new InvalidOperationException("Premiumize transfer/create 响应缺少 id：" + Str(created, "message"));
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
            ?? throw new InvalidOperationException("AllDebrid magnet/upload 响应缺少 id");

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
            ?? throw new InvalidOperationException("TorBox createtorrent 响应缺少 id");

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
            throw new InvalidOperationException("Debrid-Link 响应缺少 value：" + Str(created, "error"));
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
            ?? throw new InvalidOperationException("Debrid-Link seedbox/add 响应缺少 id");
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
                throw new ArgumentException($"未知 Debrid 服务提供商：{id}");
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
            $"{provider} 任务在 {PollAttempts * PollInterval.TotalSeconds:0} 秒内未就绪；请稍后用 debrid-status / list 查询后再试");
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
            throw new InvalidOperationException($"请求 {url} 超时");
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"网络请求失败（{url}）：{ex.Message}");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is 401 or 403)
            {
                throw new InvalidOperationException("Token 无效或已过期（HTTP " + (int)response.StatusCode + "）");
            }

            if ((int)response.StatusCode == 429)
            {
                throw new InvalidOperationException("流量额度已用尽（HTTP 429）");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"服务返回错误 HTTP {(int)response.StatusCode}：{Snippet(body)}");
            }

            try
            {
                return JsonNode.Parse(body) as JsonObject
                    ?? throw new InvalidOperationException("响应不是 JSON 对象：" + Snippet(body));
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException("响应无法解析：" + ex.Message);
            }
        }
    }

    private static string RequireKey(string providerId, string? explicitKey)
        => ReadKey(providerId, explicitKey)
           ?? throw new InvalidOperationException(
               $"尚未填写 {providerId} 的 API key（请传 apiKey 或写入 {Path.Combine(SiphonPaths.Root, "debrid-keys.json")}）");

    private static string RequireProvider(string provider)
        => NormalizeProvider(provider)
           ?? throw new ArgumentException($"未知 Debrid 服务提供商：{provider}（可选：{string.Join(", ", Providers.Select(p => p.Id))}）");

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
    public string Description => "用 Debrid 服务把 magnet/链接解锁为直链列表";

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
    public string Description => "查询 Debrid 账户状态（并列出当前种子/transfer）";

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
    public string Description => "列出支持的 Debrid 服务提供商与注册地址";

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
