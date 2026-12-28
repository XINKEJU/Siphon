using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
namespace Siphon.Core;
public sealed partial class LoopbackApiServer : IDisposable{
    private async Task<(string Status, string Body)> DispatchAsync(HttpRequest request,
        CancellationToken cancellationToken)
    {
        if (!IsLocalHost(request.Headers))
        {
            return ("403 Forbidden", Error("invalid_host", "invalid host"));
        }

        if (request.Method == "GET" && request.Path == "/ping")
        {
            return ("200 OK", Json.ToJson(new { ok = true, app = "Siphon", version = "0.6.3", port = Port }));
        }

        if (!request.Headers.TryGetValue("Authorization", out var authorization) || !LocalAuthToken.Verify(authorization))
        {
            return ("401 Unauthorized", Error("unauthorized", "missing or invalid token"));
        }

        var idempotencyKey = GetIdempotencyKey(request);
        if (idempotencyKey is { Length: > 200 })
        {
            return ("400 Bad Request", Error("invalid_params", "Idempotency-Key too long"));
        }

        var fingerprint = idempotencyKey is null ? null : Fingerprint(request);
        if (idempotencyKey is not null && fingerprint is not null &&
            _idempotency.TryGetValue(idempotencyKey, out var cached))
        {
            if (cached.Expires <= DateTimeOffset.UtcNow)
            {
                _idempotency.TryRemove(idempotencyKey, out _);
            }
            else if (!string.Equals(cached.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                return ("409 Conflict", Error("idempotency_conflict",
                    "Idempotency-Key was already used with a different request"));
            }
            else
            {
                return (cached.Status, cached.Body);
            }
        }

        try
        {
            var result = await RouteAsync(request, cancellationToken).ConfigureAwait(false);
            if (idempotencyKey is not null && fingerprint is not null &&
                result.Status.StartsWith("2", StringComparison.Ordinal))
            {
                StoreIdempotency(idempotencyKey, fingerprint, result);
            }

            return result;
        }
        catch (KeyNotFoundException ex)
        {
            return ("404 Not Found", Error("not_found", ex.Message));
        }
        catch (NotSupportedException ex)
        {
            return ("400 Bad Request", Error("unsupported", ex.Message));
        }
        catch (ArgumentException ex)
        {
            return ("400 Bad Request", Error("invalid_params", ex.Message));
        }
        catch (Exception ex)
        {
            return ("400 Bad Request", Error("failed", ex.Message));
        }
    }
    private async Task<(string Status, string Body)> RouteAsync(HttpRequest request,
        CancellationToken cancellationToken)
    {
        var method = request.Method;
        var path = request.Path;

        if (method == "GET" && path == "/schema")
        {
            var schema = new
            {
                ok = true,
                version = 1,
                schema = new
                {
                    name = "Siphon local API",
                    states = new[] { "queued", "downloading", "stopped", "complete", "error" },
                    endpoints = new[]
                    {
                        "GET /ping", "GET /tasks", "GET /tasks/{id}", "POST /add",
                        "POST /pause", "POST /resume", "POST /remove",
                        "POST /pause-all", "POST /resume-all", "POST /remove-completed",
                        "GET /config", "POST /config", "GET /queues", "POST /queue",
                        "POST /priority", "GET /recent", "POST /browser/add", "POST /act",
                        "GET /automation", "POST /webhook/test", "GET /events",
                        "GET /features", "POST /feature/{name}"
                    }
                }
            };
            return Ok((object)schema);
        }

        if (method == "GET" && path == "/features")
        {
            return Ok(new
            {
                ok = true,
                count = FeatureRegistry.All.Count,
                features = FeatureRegistry.All.Select(s => new { name = s.Name, description = s.Description })
                    .ToArray()
            });
        }

        if (method == "POST" && path.StartsWith("/feature/", StringComparison.Ordinal))
        {
            var name = Uri.UnescapeDataString(path["/feature/".Length..]);
            var args = ParseBody(request.Body) as JsonObject ?? new JsonObject();
            var result = await FeatureRegistry.InvokeAsync(name, args, cancellationToken).ConfigureAwait(false);
            var failed = result["ok"]?.GetValue<bool>() == false;
            return (failed ? "400 Bad Request" : "200 OK", Json.ToJson(result));
        }

        if (method == "GET" && path == "/tasks")
        {
            var filters = ParseQuery(request.Query);
            var tasks = _manager.GetSnapshot().AsEnumerable();

            if (filters.TryGetValue("state", out var state) && !string.IsNullOrWhiteSpace(state) && state != "all")
            {
                tasks = tasks.Where(t => StateText(t.State) == state);
            }

            if (filters.TryGetValue("queue", out var queue) && !string.IsNullOrWhiteSpace(queue))
            {
                tasks = tasks.Where(t => string.Equals(t.Queue, queue, StringComparison.OrdinalIgnoreCase));
            }

            if (filters.TryGetValue("category", out var category) && !string.IsNullOrWhiteSpace(category))
            {
                tasks = tasks.Where(t => string.Equals(TaskNaming.CategoryKey(t.Name, t.Category), category,
                    StringComparison.OrdinalIgnoreCase));
            }

            if (filters.TryGetValue("query", out var query) && !string.IsNullOrWhiteSpace(query))
            {
                tasks = tasks.Where(t =>
                    t.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    t.Source.Contains(query, StringComparison.OrdinalIgnoreCase));
            }

            var list = tasks.Select(TaskSummary).ToList();
            return Ok(new { ok = true, tasks = list });
        }

        if (method == "GET" && path.StartsWith("/tasks/", StringComparison.Ordinal))
        {
            var raw = path["/tasks/".Length..];
            if (!Guid.TryParse(raw, out var id) || _manager.Find(id) is not { } task)
            {
                return ("404 Not Found", Error("not_found", "task not found"));
            }

            return Ok(new { ok = true, task = TaskDetail(task) });
        }

        if (method == "GET" && path == "/torrents")
        {
            var torrents = _manager.GetSnapshot()
                .Where(t => IsTorrentProtocol(t.Protocol))
                .Select(t => new
                {
                    id = t.Id.ToString(),
                    name = t.Name,
                    url = t.Source,
                    state = StateText(t.State),
                    downloaded = t.Downloaded,
                    total = t.Total,
                    peers = t.Peers,
                    queue = t.Queue,
                    engine = t.Engine ?? ""
                })
                .ToList();

            return Ok(new { ok = true, torrents });
        }

        if (method == "GET" && path.StartsWith("/torrents/", StringComparison.Ordinal))
        {
            var raw = path["/torrents/".Length..];
            if (!Guid.TryParse(raw, out var id) || _manager.Find(id) is not { } task ||
                !IsTorrentProtocol(task.Protocol))
            {
                return ("404 Not Found", Error("not_found", "torrent task not found"));
            }

            var files = await _manager.GetTorrentFilesAsync(id, cancellationToken).ConfigureAwait(false);
            return Ok(new
            {
                ok = true,
                torrent = new
                {
                    id = task.Id.ToString(),
                    name = task.Name,
                    url = task.Source,
                    state = StateText(task.State),
                    downloaded = task.Downloaded,
                    total = task.Total,
                    peers = task.Peers,
                    destination = task.Destination,
                    engine = task.Engine ?? "",
                    gid = task.EngineGid ?? ""
                },
                files
            });
        }

        if (method == "POST" && path == "/torrent/select")
        {
            var json = ParseBody(request.Body);
            if (!Guid.TryParse(GetString(json, "id"), out var id))
            {
                throw new ArgumentException("missing id");
            }

            var indexes = new List<int>();
            if (json["indexes"] is JsonArray array)
            {
                foreach (var node in array)
                {
                    if (node is not null && int.TryParse(node.ToString(), out var index) && index > 0)
                    {
                        indexes.Add(index);
                    }
                }
            }

            if (indexes.Count == 0)
            {
                throw new ArgumentException("missing file indexes");
            }

            await _manager.SelectTorrentFilesAsync(id, indexes, cancellationToken).ConfigureAwait(false);
            return Ok(new { ok = true, count = indexes.Count });
        }

        if (method == "POST" && path == "/torrent/rename")
        {
            var json = ParseBody(request.Body);
            if (!Guid.TryParse(GetString(json, "id"), out var id) ||
                json["index"] is null || !int.TryParse(json["index"]!.ToJsonString(), out var index) ||
                string.IsNullOrWhiteSpace(GetString(json, "newPath")))
            {
                throw new ArgumentException("missing id, index or newPath");
            }

            try
            {
                await _manager.RenameTorrentFileAsync(id, index, GetString(json, "newPath")!,
                    cancellationToken).ConfigureAwait(false);
                return Ok(new { ok = true });
            }
            catch (NotSupportedException ex)
            {
                // 与 macOS RESTRouter 一致：后端不支持映射为 upstream_failure。
                return ("502 Bad Gateway", Error("upstream_failure", ex.Message));
            }
        }

        if (method == "POST" && path == "/torrent/recheck")
        {
            var json = ParseBody(request.Body);
            if (!Guid.TryParse(GetString(json, "id"), out var id))
            {
                throw new ArgumentException("missing id");
            }

            try
            {
                await _manager.RecheckTorrentAsync(id, cancellationToken).ConfigureAwait(false);
                return Ok(new { ok = true });
            }
            catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
            {
                return ("409 Conflict", Error("conflict", ex.Message));
            }
            catch (Exception ex)
            {
                return ("502 Bad Gateway", Error("upstream_failure", ex.Message));
            }
        }

        if (method == "POST" && path == "/torrent/seeding")
        {
            var json = ParseBody(request.Body);
            if (!Guid.TryParse(GetString(json, "id"), out var id))
            {
                throw new ArgumentException("missing id");
            }

            double? ratio = json["seedRatio"] is not null && double.TryParse(
                json["seedRatio"]!.ToJsonString(), out var r) ? r : null;
            int? minutes = json["seedMinutes"] is not null && int.TryParse(
                json["seedMinutes"]!.ToJsonString(), out var m) ? m : null;
            long? upload = json["uploadBytesPerSec"] is not null && long.TryParse(
                json["uploadBytesPerSec"]!.ToJsonString(), out var u) ? u : null;

            await _manager.SetTorrentSeedingAsync(id, ratio, minutes, upload).ConfigureAwait(false);
            return Ok(new { ok = true, seedRatio = ratio, seedMinutes = minutes, uploadBytesPerSec = upload });
        }

        if (method == "POST" && path == "/video/info")
        {
            var json = ParseBody(request.Body);
            var url = GetString(json, "url") ?? GetString(json, "pageUrl") ?? "";
            var video = await VideoInfo.ResolveAsync(url, _manager.Config.YtDlpPath, cancellationToken)
                .ConfigureAwait(false);
            if (!video.Ok || video.Info is null)
            {
                return ("400 Bad Request", Error("video_unavailable", video.Why ?? "unknown"));
            }

            return Ok(new { ok = true, why = "", video = video.Info });
        }

        if (method == "POST" && path == "/browser/video")
        {
            // 与 macOS 的 mdmBrowserVideoAsync 对齐：解析视频页后必须真正入队，
            // 只返回 meta 会让浮钮显示「已发送」却没有任何下载任务。
            var json = ParseBody(request.Body);
            var url = GetString(json, "url") ?? GetString(json, "pageUrl") ?? "";
            if (string.IsNullOrWhiteSpace(url))
            {
                return ("400 Bad Request", BrowserVideoFailure("refused", "missing url"));
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (GetString(json, "cookies") is { Length: > 0 } cookies)
            {
                headers["Cookie"] = cookies;
            }
            var referrer = GetString(json, "referrer") ?? GetString(json, "pageUrl") ?? "";
            if (referrer.Length > 0)
            {
                headers["Referer"] = referrer;
            }
            if (GetString(json, "userAgent") is { Length: > 0 } userAgent)
            {
                headers["User-Agent"] = userAgent;
            }
            if (GetHeaders(json) is { } explicitHeaders)
            {
                foreach (var (key, value) in explicitHeaders)
                {
                    headers[key] = value;
                }
            }

            var video = await VideoInfo.ResolveAsync(url, _manager.Config.YtDlpPath, cancellationToken)
                .ConfigureAwait(false);
            var candidate = FirstPlayableUrl(video.Info);
            var via = "yt-dlp";

            // yt-dlp 读不了页面时，元素的 src 仍可能是可直接下载的字节地址。
            if (string.IsNullOrWhiteSpace(candidate) &&
                IsHttpUrl(GetString(json, "src") ?? ""))
            {
                candidate = GetString(json, "src");
                via = "src";
            }

            if (string.IsNullOrWhiteSpace(candidate))
            {
                var why = video.Why?.StartsWith("no-ytdlp", StringComparison.OrdinalIgnoreCase) == true
                    ? "no-ytdlp"
                    : video.Why is not null && video.Why.Contains("drm", StringComparison.OrdinalIgnoreCase)
                        ? "drm"
                        : "unresolved";
                return ("400 Bad Request", BrowserVideoFailure(why, video.Why ?? "视频页中没有可下载的媒体"));
            }

            if (IsSiteExcluded(candidate))
            {
                return ("403 Forbidden", BrowserVideoFailure("site_excluded", "该站点已被用户规则排除接管"));
            }

            var task = _manager.Add(candidate, new AddOptions
            {
                Headers = headers,
                Note = "浏览器视频按钮",
                Priority = 1,
                Proxy = GetString(json, "proxy") ?? GetString(json, "Siphon.Proxy")
            });
            return Ok(new { ok = true, why = "", via, count = 1, id = task.Id.ToString() });
        }

        if (method == "POST" && path == "/add")
        {
            var json = ParseBody(request.Body);
            var urls = new List<string>();
            if (json["urls"] is JsonArray array)
            {
                foreach (var node in array)
                {
                    var value = node?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        urls.Add(value);
                    }
                }
            }
            else if (GetString(json, "url") is { Length: > 0 } single)
            {
                urls.Add(single);
            }

            if (urls.Count == 0)
            {
                throw new ArgumentException("missing url");
            }

            var options = new AddOptions
            {
                Name = GetString(json, "name"),
                Directory = GetString(json, "dir"),
                Category = GetString(json, "category"),
                Queue = GetString(json, "queue"),
                Later = GetBool(json, "later"),
                Checksum = GetString(json, "checksum"),
                Note = GetString(json, "note"),
                Priority = GetInt(json, "priority") ?? 0,
                Headers = GetHeaders(json),
                Engine = GetString(json, "engine"),
                Proxy = GetString(json, "proxy") ?? GetString(json, "Siphon.Proxy"),
                Mirrors = ReadMirrors(json)
            };

            var created = urls.Select(url => _manager.Add(url, options)).ToList();
            if (created.Count == 1)
            {
                return Ok(new { ok = true, id = created[0].Id.ToString(), count = 1 });
            }

            return Ok(new { ok = true, count = created.Count, ids = created.Select(t => t.Id.ToString()).ToArray() });
        }

        if (method == "POST" && path == "/browser/add")
        {
            var json = ParseBody(request.Body);
            var url = GetString(json, "url");
            if (string.IsNullOrWhiteSpace(url))
            {
                throw new ArgumentException("missing url");
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (GetString(json, "cookies") is { Length: > 0 } cookies)
            {
                headers["Cookie"] = cookies;
            }

            if (GetString(json, "referrer") is { Length: > 0 } referrer)
            {
                headers["Referer"] = referrer;
            }

            if (GetString(json, "userAgent") is { Length: > 0 } userAgent)
            {
                headers["User-Agent"] = userAgent;
            }

            var options = new AddOptions
            {
                Name = GetString(json, "filename") ?? GetString(json, "name"),
                Headers = headers,
                Proxy = GetString(json, "proxy") ?? GetString(json, "Siphon.Proxy")
            };

            // D6：excludedSites 规则真实参与接管判断——命中排除站点直接拒绝。
            if (IsSiteExcluded(url))
            {
                return ("403 Forbidden", Error("site_excluded", "该站点已被用户规则排除接管（excludedSites）"));
            }
            var task = _manager.Add(url, options);
            return Ok(new { ok = true, id = task.Id.ToString() });
        }

        if (method == "POST" && path == "/act")
        {
            var json = ParseBody(request.Body);
            var act = GetString(json, "act") ?? "";
            var ids = ReadIds(json);
            var supported = act is "pause" or "resume" or "start" or "remove" or "delete"
                or "start_queue" or "stop_queue" or "pause_all" or "resume_all" or "remove_completed";

            if (!supported)
            {
                return Ok(new { ok = true, act = new { done = false, why = "unsupported" } });
            }

            PerformAction(act, ids);
            return Ok(new { ok = true, act = new { done = true } });
        }

        if (method == "POST" && path is "/pause" or "/resume" or "/remove")
        {
            var json = ParseBody(request.Body);
            if (!Guid.TryParse(GetString(json, "id"), out var id))
            {
                throw new ArgumentException("missing id");
            }

            switch (path)
            {
                case "/pause": _manager.Pause(id); break;
                case "/resume": _manager.Resume(id); break;
                case "/remove": _manager.Remove(id); break;
            }

            return Ok(new { ok = true });
        }

        if (method == "POST" && path == "/pause-all")
        {
            _manager.PauseAll();
            return Ok(new { ok = true });
        }

        if (method == "POST" && path == "/resume-all")
        {
            _manager.ResumeAll();
            return Ok(new { ok = true });
        }

        if (method == "POST" && path == "/remove-completed")
        {
            var count = _manager.RemoveCompleted();
            return Ok(new { ok = true, removed = count });
        }

        if (method == "POST" && path == "/priority")
        {
            var json = ParseBody(request.Body);
            if (!Guid.TryParse(GetString(json, "id"), out var id) || GetInt(json, "priority") is not { } priority)
            {
                throw new ArgumentException("missing id or priority");
            }

            _manager.SetPriority(id, priority);
            return Ok(new { ok = true });
        }

        if (method == "GET" && path == "/config")
        {
            return Ok(ConfigPayload());
        }

        if (method == "POST" && path == "/config")
        {
            var json = ParseBody(request.Body);
            if (GetInt(json, "globalConcurrent") is { } concurrent)
            {
                _manager.SetGlobalConcurrent(concurrent);
            }

            if (GetString(json, "speedLimit") is { } speedLimit)
            {
                _manager.SetSpeedLimit(speedLimit);
            }

            if (GetString(json, "downloadDirectory") is { Length: > 0 } directory)
            {
                _manager.SetDownloadDirectory(directory);
            }

            if (GetString(json, "conflictPolicy") is { Length: > 0 } policy)
            {
                _manager.SetConflictPolicy(policy);
            }

            if (json["idleLimitEnabled"] is not null || json["idleLimit"] is not null ||
                json["idleThresholdMinutes"] is not null)
            {
                _manager.SetIdleLimit(
                    GetBool(json, "idleLimitEnabled"),
                    GetString(json, "idleLimit") ?? _manager.Config.IdleSpeedLimit,
                    GetInt(json, "idleThresholdMinutes") ?? _manager.Config.IdleThresholdMinutes);
            }

            if (json["hourlyQuotaEnabled"] is not null || json["hourlyQuota"] is not null)
            {
                _manager.SetHourlyQuota(
                    GetBool(json, "hourlyQuotaEnabled"),
                    GetString(json, "hourlyQuota") ?? _manager.Config.HourlyQuota);
            }

            if (json["schedulerEnabled"] is not null || json["schedulerMode"] is not null ||
                json["schedulerStart"] is not null || json["schedulerStop"] is not null ||
                json["schedulerOnceAt"] is not null)
            {
                _manager.SetScheduler(
                    GetBool(json, "schedulerEnabled"),
                    GetString(json, "schedulerMode") ?? _manager.Config.SchedulerMode,
                    GetString(json, "schedulerStart") ?? _manager.Config.SchedulerStartTime,
                    GetString(json, "schedulerStop") ?? _manager.Config.SchedulerStopTime,
                    GetString(json, "schedulerOnceAt") ?? _manager.Config.SchedulerOnceAt);
            }

            if (json["ytDlpPath"] is not null || json["galleryDlPath"] is not null)
            {
                _manager.SetExternalTools(
                    GetString(json, "ytDlpPath") ?? _manager.Config.YtDlpPath,
                    GetString(json, "galleryDlPath") ?? _manager.Config.GalleryDlPath);
            }

            if (json["themeId"] is not null || json["themeMode"] is not null || json["uiScale"] is not null)
            {
                _manager.SetTheme(
                    GetString(json, "themeId") ?? _manager.Config.ThemeId,
                    GetString(json, "themeMode") ?? _manager.Config.ThemeMode,
                    GetDouble(json, "uiScale") ?? _manager.Config.UiScale);
            }

            if (json["clickNLoadEnabled"] is not null || json["clickNLoadPassword"] is not null)
            {
                _manager.SetClickNLoad(
                    json["clickNLoadEnabled"] is null
                        ? _manager.Config.ClickNLoadEnabled
                        : GetBool(json, "clickNLoadEnabled"),
                    GetString(json, "clickNLoadPassword") ?? _manager.Config.ClickNLoadPassword);
            }

            if (json["webhookUrl"] is not null || json["webhookSecret"] is not null)
            {
                _manager.SetWebhook(
                    GetString(json, "webhookUrl") ?? _manager.Config.WebhookUrl,
                    GetString(json, "webhookSecret") ?? _manager.Config.WebhookSecret,
                    json["webhookOnComplete"] is null
                        ? _manager.Config.WebhookOnComplete
                        : GetBool(json, "webhookOnComplete"),
                    json["webhookOnError"] is null
                        ? _manager.Config.WebhookOnError
                        : GetBool(json, "webhookOnError"));
            }

            // 回归脚本要能改代理 / 绑定 / DNS / 队列层级与策略——这些值此前只能通过设置页写入，
            // /config 读得到却写不进去，导致自动化无法覆盖 G01/G05/G06/G07。
            if (json["proxyMode"] is not null || json["proxyUrl"] is not null || json["proxyBypass"] is not null)
            {
                _manager.SetProxy(
                    GetString(json, "proxyMode") ?? _manager.Config.ProxyMode,
                    GetString(json, "proxyUrl") ?? _manager.Config.ProxyUrl,
                    GetString(json, "proxyBypass") ?? _manager.Config.ProxyBypass);
            }

            if (json["outboundInterface"] is not null &&
                _manager.SetOutboundInterface(GetString(json, "outboundInterface") ?? "") is { } ifaceError)
            {
                return ("400 Bad Request", Error("invalid_outbound_interface", ifaceError));
            }

            if (json["dnsMode"] is not null || json["dnsEndpoint"] is not null ||
                json["dnsFallbackToSystem"] is not null)
            {
                var fallback = json["dnsFallbackToSystem"] is null
                    ? _manager.Config.DnsFallbackToSystem
                    : GetBool(json, "dnsFallbackToSystem");
                var dnsError = _manager.SetDns(
                    GetString(json, "dnsMode") ?? _manager.Config.DnsMode,
                    GetString(json, "dnsEndpoint") ?? _manager.Config.DnsEndpoint,
                    fallback);
                if (dnsError is not null)
                {
                    return ("400 Bad Request", Error("invalid_dns", dnsError));
                }
            }

            if (json["resolveSiteLinks"] is not null)
            {
                _manager.SetResolveSiteLinks(GetBool(json, "resolveSiteLinks"));
            }

            if (json["mirrorFailoverEnabled"] is not null || json["mirrorAttemptTimeoutSeconds"] is not null)
            {
                _manager.SetMirrorFailover(
                    json["mirrorFailoverEnabled"] is null
                        ? _manager.Config.MirrorFailoverEnabled
                        : GetBool(json, "mirrorFailoverEnabled"),
                    GetInt(json, "mirrorAttemptTimeoutSeconds") ?? _manager.Config.MirrorAttemptTimeoutSeconds);
            }

            // {"BT/电影": "BT"} 设父队列，值传空串表示上提为根。
            if (json["queueParents"] is JsonObject parents)
            {
                foreach (var pair in parents)
                {
                    _manager.SetQueueParent(pair.Key, pair.Value?.GetValue<string>() ?? "");
                }
            }

            // {"BT": {"hourlyQuota": "1M"}} 覆盖策略；值为 null 表示移除该队列策略。
            if (json["queuePolicies"] is JsonObject policies)
            {
                foreach (var pair in policies)
                {
                    if (pair.Value is null)
                    {
                        _manager.ClearQueuePolicy(pair.Key);
                        continue;
                    }

                    if (pair.Value is not JsonObject node)
                    {
                        continue;
                    }

                    _manager.SetQueuePolicy(pair.Key, new QueuePolicy
                    {
                        Mode = GetString(node, "mode") ?? "parallel",
                        MaxConcurrent = GetInt(node, "maxConcurrent") ?? 0,
                        WindowStart = GetString(node, "windowStart") ?? "",
                        WindowStop = GetString(node, "windowStop") ?? "",
                        HourlyQuota = GetString(node, "hourlyQuota") ?? ""
                    });
                }
            }

            return Ok(ConfigPayload());
        }

        if (method == "GET" && path == "/automation")
        {
            return Ok(new { ok = true, status = _manager.GetAutomationStatus() });
        }

        if (method == "POST" && path == "/webhook/test")
        {
            var json = ParseBody(request.Body);
            var result = await _manager.SendTestWebhookAsync(
                GetString(json, "url"), GetString(json, "secret")).ConfigureAwait(false);
            return Ok(new
            {
                ok = result.Ok,
                statusCode = result.StatusCode,
                error = result.Error ?? "",
                blocked = result.Blocked
            });
        }

        if (method == "GET" && path == "/queues")
        {
            // G05/G06：按层级与真实策略输出，不再回填全局并发、sequential 恒 false 这类假值。
            var policies = _manager.Config.QueuePolicies;
            var quotas = _manager.GetAutomationStatus().QueueQuotas;
            var queues = _manager.GetQueueTree().Select(entry =>
            {
                policies.TryGetValue(entry.Name, out var policy);
                var quota = quotas.FirstOrDefault(q =>
                    string.Equals(q.Queue, entry.Name, StringComparison.OrdinalIgnoreCase));
                return new
                {
                    name = entry.Name,
                    depth = entry.Depth,
                    parent = QueueTree.ParentOf(_manager.Config, entry.Name) ?? "",
                    maxConcurrent = policy is { MaxConcurrent: > 0 }
                        ? policy.MaxConcurrent
                        : _manager.Config.GlobalConcurrent,
                    sequential = string.Equals(policy?.Mode, "sequential", StringComparison.OrdinalIgnoreCase),
                    priority = 0,
                    speedLimit = "",
                    startHour = -1,
                    endHour = -1,
                    windowStart = policy?.WindowStart ?? "",
                    windowStop = policy?.WindowStop ?? "",
                    hourlyQuota = policy?.HourlyQuota ?? "",
                    quotaLimitBytes = quota?.LimitBytes ?? 0,
                    quotaUsedBytes = quota?.UsedBytes ?? 0,
                    quotaExhausted = quota?.Exhausted ?? false
                };
            }).ToList();

            return Ok(new { ok = true, globalConcurrent = _manager.Config.GlobalConcurrent, queues });
        }

        if (method == "POST" && path == "/queue")
        {
            var json = ParseBody(request.Body);
            switch (GetString(json, "action"))
            {
                case "start_queue": _manager.StartQueue(); break;
                case "stop_queue": _manager.StopQueue(); break;
                default: throw new ArgumentException("unknown queue action");
            }

            return Ok(new { ok = true });
        }

        if (method == "GET" && path == "/recent")
        {
            var recent = _manager.GetSnapshot()
                .Where(t => t.CompletedAt is not null)
                .OrderByDescending(t => t.CompletedAt)
                .Take(60)
                .Select(t => new
                {
                    id = t.Id.ToString(),
                    name = t.Name,
                    url = t.Source,
                    state = StateText(t.State),
                    downloaded = t.Downloaded,
                    total = t.Total,
                    completedAt = t.CompletedAt?.ToString("O")
                })
                .ToList();

            return Ok(new { ok = true, recent });
        }

        if (path == "/rules" && method is "GET" or "POST")
        {
            // 线上格式必须与 macOS BrowserCaptureRules.answer 完全一致：扩展按
            // 「空格分隔的扩展名白名单」解析 types，并读取 opened / minKb / torrents /
            // excludedAddresses / videoLookup / panelSize / videoIntent。旧实现把 types
            // 发成协议名数组（http/https/ftp…），扩展解析后与任何扩展名都不匹配，
            // 于是 shouldIntercept 对每个下载都返回 false —— 表现为「完全不接管」。
            var config = _manager.Config;
            IEnumerable<string> whitelist = config.CaptureExtensions.Count == 0
                ? BrowserCaptureTypes.Default
                : config.CaptureExtensions;
            var minKb = config.CaptureMinSize <= 0
                ? 0
                : (int)Math.Ceiling(config.CaptureMinSize / 1024.0);
            var excludedSites = string.Join(
                " ",
                config.ExcludedSites
                    .Select(site => (site ?? "").Trim().TrimStart('.').ToLowerInvariant())
                    .Where(site => site.Length > 0));

            return Ok(new
            {
                ok = true,
                version = "0.6.3",
                types = string.Join(" ", whitelist.Select(t => t.Trim().TrimStart('.').ToUpperInvariant())),
                capture = true,
                excludedSites,
                excludedAddresses = Array.Empty<string>(),
                opened = true,
                minKb,
                torrents = true,
                videoLookup = true,
                panelSize = 1.0,
                // 能力声明而非设置：页面浮钮会发 {video:true} 到 POST /browser/video，
                // 缺少该字段时扩展拒绝发送（否则旧应用会把视频当普通下载存下 HTML）。
                videoIntent = true
            });
        }

        if (method == "POST" && path == "/extension-seen")
        {
            var json = ParseBody(request.Body);
            return Ok(new
            {
                ok = true,
                seen = new
                {
                    browser = GetString(json, "browser") ?? "unknown",
                    version = GetString(json, "version") ?? ""
                }
            });
        }

        return ("404 Not Found", Error("not_found", "not found"));
    }
    /// <summary>
    /// D6：判断 URL 是否命中 excludedSites 排除规则（域名后缀匹配，大小写不敏感）。
    /// </summary>
    private bool IsSiteExcluded(string url)
    {
        var excluded = _manager.Config.ExcludedSites;
        if (excluded is not { Count: > 0 })
        {
            return false;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        foreach (var raw in excluded)
        {
            var site = raw.Trim().TrimStart('.').ToLowerInvariant();
            if (site.Length == 0)
            {
                continue;
            }

            if (host == site || host.EndsWith("." + site, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
    private void PerformAction(string act, IReadOnlyList<string> ids)
    {
        switch (act)
        {
            case "pause_all": _manager.PauseAll(); return;
            case "resume_all": _manager.ResumeAll(); return;
            case "remove_completed": _manager.RemoveCompleted(); return;
            case "start_queue": _manager.StartQueue(); return;
            case "stop_queue": _manager.StopQueue(); return;
        }

        foreach (var raw in ids)
        {
            if (!Guid.TryParse(raw, out var id))
            {
                continue;
            }

            switch (act)
            {
                case "pause": _manager.Pause(id); break;
                case "resume":
                case "start": _manager.Resume(id); break;
                case "remove":
                case "delete": _manager.Remove(id); break;
            }
        }
    }
}
