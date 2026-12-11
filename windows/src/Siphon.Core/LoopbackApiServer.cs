using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Siphon.Core;

/// <summary>
/// 本地回环控制接口（默认 127.0.0.1:17801）。
///
/// 用 TcpListener 手写最小 HTTP/1.1，而不是 HttpListener：
/// HttpListener 在 Windows 上默认需要 URL ACL，非管理员运行会 503。
///
/// 安全模型与 macOS 版一致：
/// - 只绑定 127.0.0.1；
/// - 校验 Host，拒绝 DNS rebinding；
/// - 除 GET /ping 外都要 Bearer token；
/// - 不返回 CORS 头，网页无法读取响应。
/// </summary>
public sealed class LoopbackApiServer : IDisposable
{
    public const int DefaultPort = 17801;

    private readonly DownloadManager _manager;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, IdempotencyEntry> _idempotency = new(StringComparer.Ordinal);
    private Task? _acceptTask;
    private bool _disposed;

    private const int IdempotencyTtlMinutes = 60;
    private const int IdempotencyMaxEntries = 512;

    public LoopbackApiServer(DownloadManager manager, int port = DefaultPort)
    {
        _manager = manager;
        Port = port;
        _listener = new TcpListener(IPAddress.Loopback, port);
    }

    public int Port { get; }

    public bool IsRunning => _acceptTask is { IsCompleted: false };

    public void Start()
    {
        // 启动即发布令牌文件，浏览器网关 / CLI 才能在不接触网络的情况下拿到它。
        _ = LocalAuthToken.Current();
        _listener.Start();
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public void Stop()
    {
        _cts.Cancel();
        try
        {
            _listener.Stop();
        }
        catch
        {
            // 已停止。
        }

        try
        {
            _acceptTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // 取消导致的异常忽略。
        }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, cancellationToken), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                using var stream = client.GetStream();
                var request = await ReadRequestAsync(stream, cancellationToken).ConfigureAwait(false);
                if (request is null)
                {
                    return;
                }

                // SSE 是长连接，不能走普通的 Content-Length 响应路径。
                if (request.Method == "GET" && request.Path == "/events")
                {
                    if (!IsLocalHost(request.Headers))
                    {
                        await WriteResponseAsync(stream, "403 Forbidden", Error("invalid_host", "invalid host"),
                            cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (!request.Headers.TryGetValue("Authorization", out var sseAuth) ||
                        !LocalAuthToken.Verify(sseAuth))
                    {
                        await WriteResponseAsync(stream, "401 Unauthorized",
                            Error("unauthorized", "missing or invalid token"), cancellationToken)
                            .ConfigureAwait(false);
                        return;
                    }

                    await HandleEventsAsync(stream, cancellationToken).ConfigureAwait(false);
                    return;
                }

                var (status, body) = await DispatchAsync(request, cancellationToken).ConfigureAwait(false);
                await WriteResponseAsync(stream, status, body, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 服务停止。
            }
            catch (Exception ex)
            {
                try
                {
                    using var stream = client.GetStream();
                    await WriteResponseAsync(stream, "500 Internal Server Error",
                        Error("internal_error", ex.Message), CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // 客户端已断开。
                }
            }
        }
    }

    private async Task<(string Status, string Body)> DispatchAsync(HttpRequest request,
        CancellationToken cancellationToken)
    {
        if (!IsLocalHost(request.Headers))
        {
            return ("403 Forbidden", Error("invalid_host", "invalid host"));
        }

        if (request.Method == "GET" && request.Path == "/ping")
        {
            return ("200 OK", Json.ToJson(new { ok = true, app = "Siphon", version = "0.6.2", port = Port }));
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
                version = "0.6.2",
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

    private object ConfigPayload() => new
    {
        ok = true,
        globalConcurrent = _manager.Config.GlobalConcurrent,
        speedLimit = _manager.Config.SpeedLimit,
        downloadDirectory = _manager.Config.DownloadDirectory,
        conflictPolicy = _manager.Config.ConflictPolicy,
        queueRunning = _manager.Config.QueueRunning,
        idleLimitEnabled = _manager.Config.IdleLimitEnabled,
        idleLimit = _manager.Config.IdleSpeedLimit,
        idleThresholdMinutes = _manager.Config.IdleThresholdMinutes,
        hourlyQuotaEnabled = _manager.Config.HourlyQuotaEnabled,
        hourlyQuota = _manager.Config.HourlyQuota,
        schedulerEnabled = _manager.Config.SchedulerEnabled,
        schedulerMode = _manager.Config.SchedulerMode,
        schedulerStart = _manager.Config.SchedulerStartTime,
        schedulerStop = _manager.Config.SchedulerStopTime,
        schedulerOnceAt = _manager.Config.SchedulerOnceAt,
        webhookUrl = _manager.Config.WebhookUrl,
        webhookOnComplete = _manager.Config.WebhookOnComplete,
        webhookOnError = _manager.Config.WebhookOnError,
        clickNLoadEnabled = _manager.Config.ClickNLoadEnabled,
        ytDlpPath = _manager.Config.YtDlpPath,
        galleryDlPath = _manager.Config.GalleryDlPath,
        // 2026-12-11：把 B13/新 G07/G09 的设置也暴露出来，避免 REST 看不到实际生效值。
        proxyMode = _manager.Config.ProxyMode,
        proxyUrl = _manager.Config.ProxyUrl,
        proxyBypass = _manager.Config.ProxyBypass,
        outboundInterface = _manager.Config.OutboundInterface,
        dnsMode = _manager.Config.DnsMode,
        dnsEndpoint = _manager.Config.DnsEndpoint,
        dnsFallbackToSystem = _manager.Config.DnsFallbackToSystem,
        dnsStatus = DnsRouting.Describe(),
        resolveSiteLinks = _manager.Config.ResolveSiteLinks,
        mirrorFailoverEnabled = _manager.Config.MirrorFailoverEnabled,
        mirrorAttemptTimeoutSeconds = _manager.Config.MirrorAttemptTimeoutSeconds,
        // 队列层级与策略：回归脚本靠它做「改动前快照 → 结束后精确还原」。
        // 键名与 POST /config 接受的形状保持一致，快照才能原样写回。
        queueParents = _manager.Config.QueueParents,
        queuePolicies = _manager.Config.QueuePolicies.ToDictionary(
            pair => pair.Key,
            pair => new
            {
                mode = pair.Value.Mode,
                maxConcurrent = pair.Value.MaxConcurrent,
                windowStart = pair.Value.WindowStart,
                windowStop = pair.Value.WindowStop,
                hourlyQuota = pair.Value.HourlyQuota
            })
    };

    private static object TaskSummary(DownloadTask task) => new
    {
        id = task.Id.ToString(),
        name = task.Name,
        url = task.Source,
        state = StateText(task.State),
        priority = task.Priority,
        downloaded = task.Downloaded,
        total = task.Total,
        speed = Math.Round(task.Speed),
        etaSeconds = task.EtaSeconds.HasValue ? Math.Round(task.EtaSeconds.Value, 1) : (double?)null,
        queue = task.Queue
    };

    private static object TaskDetail(DownloadTask task) => new
    {
        id = task.Id.ToString(),
        name = task.Name,
        url = task.Source,
        state = StateText(task.State),
        queue = task.Queue,
        priority = task.Priority,
        destination = task.Destination,
        downloaded = task.Downloaded,
        total = task.Total,
        speed = Math.Round(task.Speed),
        etaSeconds = task.EtaSeconds.HasValue ? Math.Round(task.EtaSeconds.Value, 1) : (double?)null,
        peers = task.Peers,
        error = task.Error ?? "",
        engine = task.Engine ?? "",
        gid = task.EngineGid ?? "",
        proxy = MaskProxy(task.Proxy),
        mirrors = task.Mirrors.ToArray(),
        createdAt = task.CreatedAt.ToString("O"),
        completedAt = task.CompletedAt?.ToString("O")
    };

    /// <summary>回环 API 只给本机进程看，但口令没有暴露的必要，统一打码。</summary>
    private static string MaskProxy(string? proxy)
    {
        if (string.IsNullOrWhiteSpace(proxy))
        {
            return "";
        }

        return Uri.TryCreate(proxy, UriKind.Absolute, out var uri) && uri.UserInfo.Length > 0
            ? proxy.Replace(uri.UserInfo, "***:***", StringComparison.Ordinal)
            : proxy;
    }

    public static string StateText(DownloadState state) => state switch
    {
        DownloadState.Queued => "queued",
        DownloadState.Downloading => "downloading",
        DownloadState.Stopped => "stopped",
        DownloadState.Complete => "complete",
        DownloadState.Error => "error",
        _ => "unknown"
    };

    private static bool IsTorrentProtocol(string protocol)
        => protocol is "torrent" or "bittorrent" or "magnet";

    private static (string Status, string Body) Ok(object payload)
        => ("200 OK", Json.ToJson(payload));

    private static string Error(string code, string message)
        => Json.ToJson(new { ok = false, code, error = message });

    /// <summary>视频浮钮按 why 区分失败原因，普通 Error 的 code 字段它读不到。</summary>
    private static string BrowserVideoFailure(string why, string error)
        => Json.ToJson(new { ok = false, why, error });

    private static bool IsHttpUrl(string? value)
        => !string.IsNullOrWhiteSpace(value) &&
           Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) &&
           uri.Scheme is "http" or "https";

    /// <summary>yt-dlp 结果里挑一个可下载直链；优先合并流，其次 mp4，再退第一个。</summary>
    private static string? FirstPlayableUrl(JsonObject? info)
    {
        if (info is null)
        {
            return null;
        }

        if (IsHttpUrl(GetString(info, "directUrl")))
        {
            return GetString(info, "directUrl")!.Trim();
        }

        if (info["formats"] is not JsonArray formats)
        {
            return null;
        }

        string? fallback = null;
        foreach (var element in formats)
        {
            if (element is not JsonObject format || !IsHttpUrl(GetString(format, "url")))
            {
                continue;
            }

            var address = GetString(format, "url")!.Trim();
            if (string.Equals(GetString(format, "ext"), "mp4", StringComparison.OrdinalIgnoreCase))
            {
                return address;
            }
            fallback ??= address;
        }
        return fallback;
    }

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

    private static async Task<HttpRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new MemoryStream();
        var temp = new byte[8192];
        var headerEnd = -1;

        while (headerEnd < 0)
        {
            var read = await stream.ReadAsync(temp.AsMemory(0, temp.Length), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                return null;
            }

            buffer.Write(temp, 0, read);
            if (buffer.Length > 8 * 1024 * 1024)
            {
                return null;
            }

            headerEnd = FindHeaderEnd(buffer.GetBuffer(), (int)buffer.Length);
        }

        var raw = buffer.GetBuffer();
        var headerText = Encoding.UTF8.GetString(raw, 0, headerEnd);
        var lines = headerText.Split("\r\n");
        var requestLine = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (requestLine.Length < 2)
        {
            return null;
        }

        var method = requestLine[0];
        var target = requestLine[1];
        var path = target;
        var query = "";
        var queryIndex = target.IndexOf('?');
        if (queryIndex >= 0)
        {
            path = target[..queryIndex];
            query = target[(queryIndex + 1)..];
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        var contentLength = 0;
        if (headers.TryGetValue("Content-Length", out var lengthText))
        {
            int.TryParse(lengthText, out contentLength);
        }

        if (contentLength < 0 || contentLength > 16 * 1024 * 1024)
        {
            return null;
        }

        var bodyStart = headerEnd + 4;
        var body = new byte[contentLength];
        var available = (int)buffer.Length - bodyStart;
        var copied = Math.Min(available, contentLength);
        if (copied > 0)
        {
            Array.Copy(raw, bodyStart, body, 0, copied);
        }

        while (copied < contentLength)
        {
            var read = await stream.ReadAsync(body.AsMemory(copied, contentLength - copied), cancellationToken)
                .ConfigureAwait(false);
            if (read <= 0)
            {
                return null;
            }

            copied += read;
        }

        return new HttpRequest(method, path, query, headers, body);
    }

    private static int FindHeaderEnd(byte[] buffer, int length)
    {
        for (var i = 0; i + 3 < length; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static string? GetIdempotencyKey(HttpRequest request)
    {
        if (request.Method != "POST" || request.Path is not ("/add" or "/browser/add"))
        {
            return null;
        }

        return request.Headers.TryGetValue("Idempotency-Key", out var key) &&
               !string.IsNullOrWhiteSpace(key)
            ? key.Trim()
            : null;
    }

    private static string Fingerprint(HttpRequest request)
        => Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(request.Path + "\n" + Convert.ToBase64String(request.Body))));

    private void StoreIdempotency(string key, string fingerprint, (string Status, string Body) result)
    {
        _idempotency[key] = new IdempotencyEntry(
            fingerprint, result.Status, result.Body,
            DateTimeOffset.UtcNow.AddMinutes(IdempotencyTtlMinutes));

        if (_idempotency.Count <= IdempotencyMaxEntries)
        {
            return;
        }

        foreach (var old in _idempotency
                     .OrderBy(pair => pair.Value.Expires)
                     .Take(_idempotency.Count - IdempotencyMaxEntries))
        {
            _idempotency.TryRemove(old.Key, out _);
        }
    }

    private async Task HandleEventsAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var header = "HTTP/1.1 200 OK\r\n"
                     + "Content-Type: text/event-stream; charset=utf-8\r\n"
                     + "Cache-Control: no-cache\r\n"
                     + "Connection: keep-alive\r\n"
                     + "X-Accel-Buffering: no\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

        var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        EventHandler onChange = (_, _) =>
        {
            var payload = Json.ToJson(new
            {
                ok = true,
                tasks = _manager.GetSnapshot().Select(TaskSummary).ToList()
            });
            channel.Writer.TryWrite($"event: tasks\r\ndata: {payload}\r\n\r\n");
        };
        _manager.Changed += onChange;

        try
        {
            await WriteSseFrameAsync(stream, "event: ready\r\ndata: {\"ok\":true}\r\n\r\n", cancellationToken)
                .ConfigureAwait(false);

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            while (!linked.IsCancellationRequested)
            {
                var read = channel.Reader.WaitToReadAsync(linked.Token).AsTask();
                var heartbeat = Task.Delay(TimeSpan.FromSeconds(15), linked.Token);
                var winner = await Task.WhenAny(read, heartbeat).ConfigureAwait(false);
                if (winner == heartbeat)
                {
                    await WriteSseFrameAsync(stream, ": ping\r\n\r\n", linked.Token).ConfigureAwait(false);
                    continue;
                }

                if (!await read.ConfigureAwait(false))
                {
                    break;
                }

                while (channel.Reader.TryRead(out var frame))
                {
                    await WriteSseFrameAsync(stream, frame, linked.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 客户端断开或服务停止。
        }
        catch (IOException)
        {
            // 客户端断开。
        }
        finally
        {
            _manager.Changed -= onChange;
            channel.Writer.TryComplete();
        }
    }

    private static async Task WriteSseFrameAsync(NetworkStream stream, string frame,
        CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(frame);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteResponseAsync(NetworkStream stream, string status, string body,
        CancellationToken cancellationToken)
    {
        var payload = Encoding.UTF8.GetBytes(body);
        var header = $"HTTP/1.1 {status}\r\n"
                     + "Content-Type: application/json; charset=utf-8\r\n"
                     + $"Content-Length: {payload.Length}\r\n"
                     + "Cache-Control: no-store\r\n"
                     + "Connection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
        _cts.Dispose();
    }

    private sealed record HttpRequest(
        string Method,
        string Path,
        string Query,
        Dictionary<string, string> Headers,
        byte[] Body);

    private sealed record IdempotencyEntry(
        string Fingerprint,
        string Status,
        string Body,
        DateTimeOffset Expires);
}