using System.Text;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>
/// C18：MDXP JSON-RPC 2.0 桥。
///
/// 两种后端路径都可用：
/// 1. 构造函数传入 DownloadManager 时直接操作当前进程的任务表（零网络开销）；
/// 2. 传入 null 时通过 127.0.0.1:17801 的本地 API + LocalAuthToken 令牌回环调用，
///    适用于 CLI / 插件宿主等没有 DownloadManager 实例的进程。
/// </summary>
public sealed class MdxpBridge
{
    private const int ParseError = -32700;
    private const int InvalidRequest = -32600;
    private const int MethodNotFound = -32601;
    private const int InvalidParams = -32602;
    private const int InternalError = -32603;
    private const int TaskNotFound = -32004;

    private readonly DownloadManager? _manager;
    private readonly int _loopbackPort;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public MdxpBridge(DownloadManager? manager = null, int loopbackPort = LoopbackApiServer.DefaultPort)
    {
        _manager = manager;
        _loopbackPort = loopbackPort;
    }

    /// <summary>后端类型，便于 status 方法与诊断。</summary>
    public string BackendKind => _manager is null ? "loopback-api" : "in-process";

    /// <summary>处理一条 JSON-RPC 请求文本，返回 JSON-RPC 响应文本。</summary>
    public async Task<string> HandleAsync(string body, CancellationToken cancellationToken)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(body);
        }
        catch (Exception)
        {
            return ErrorResponse(null, ParseError, L10n.T("JSON 解析失败")).ToJsonString();
        }

        if (parsed is not JsonObject request)
        {
            return ErrorResponse(null, InvalidRequest, L10n.T("请求必须是 JSON 对象")).ToJsonString();
        }

        var response = await HandleObjectAsync(request, cancellationToken).ConfigureAwait(false);
        return response.ToJsonString();
    }

    /// <summary>处理已解析的 JSON-RPC 请求对象。</summary>
    public async Task<JsonObject> HandleObjectAsync(JsonObject request, CancellationToken cancellationToken)
    {
        var id = request["id"]?.DeepClone();
        if (Value(request, "jsonrpc") != "2.0" || string.IsNullOrWhiteSpace(Value(request, "method")))
        {
            return ErrorResponse(id, InvalidRequest, L10n.T("缺少 jsonrpc=\"2.0\" 或 method"));
        }

        var method = Value(request, "method");
        var parameters = request["params"] as JsonObject ?? new JsonObject();
        try
        {
            JsonNode result = method switch
            {
                "status" => Status(),
                "tasks.list" => await TasksListAsync(cancellationToken).ConfigureAwait(false),
                "tasks.add" => await TasksAddAsync(parameters, cancellationToken).ConfigureAwait(false),
                "tasks.pause" => await TaskActionAsync(parameters, "pause", cancellationToken).ConfigureAwait(false),
                "tasks.resume" => await TaskActionAsync(parameters, "resume", cancellationToken).ConfigureAwait(false),
                "tasks.remove" => await TaskActionAsync(parameters, "remove", cancellationToken).ConfigureAwait(false),
                "config.get" => await ConfigGetAsync(cancellationToken).ConfigureAwait(false),
                "config.set" => await ConfigSetAsync(parameters, cancellationToken).ConfigureAwait(false),
                _ => throw new MdxpRpcException(MethodNotFound, L10n.T("未知方法：{0}", method))
            };

            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id ?? (JsonNode?)null,
                ["result"] = result
            };
        }
        catch (MdxpRpcException ex)
        {
            return ErrorResponse(id, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            SiphonLog.Exception(L10n.T("[mdxp] 处理失败"), ex);
            return ErrorResponse(id, InternalError, ex.Message);
        }
    }

    private JsonObject Status()
    {
        var running = _manager?.QueueRunning;
        return new JsonObject
        {
            ["ok"] = true,
            ["app"] = "Siphon",
            ["protocol"] = "mdxp/1",
            ["version"] = UpdateChecker.CurrentVersion,
            ["backend"] = BackendKind,
            ["queueRunning"] = running
        };
    }

    private async Task<JsonArray> TasksListAsync(CancellationToken cancellationToken)
    {
        if (_manager is not null)
        {
            var array = new JsonArray();
            foreach (var task in _manager.GetSnapshot())
            {
                array.Add(TaskNode(task));
            }

            return array;
        }

        var response = await CallLocalAsync(HttpMethod.Get, "/tasks", null, cancellationToken).ConfigureAwait(false);
        if (response["tasks"] is JsonArray remote)
        {
            return (JsonArray)remote.DeepClone();
        }

        return new JsonArray();
    }

    private async Task<JsonObject> TasksAddAsync(JsonObject parameters, CancellationToken cancellationToken)
    {
        var url = Value(parameters, "url");
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var parsed) ||
            string.IsNullOrWhiteSpace(parsed.Scheme))
        {
            throw new MdxpRpcException(InvalidParams, L10n.T("缺少合法 url"));
        }

        var name = Value(parameters, "name");
        var queue = Value(parameters, "queue");
        var category = Value(parameters, "category");
        var checksum = Value(parameters, "checksum");
        var priority = int.TryParse(Value(parameters, "priority"), out var p) ? p : 0;
        var later = bool.TryParse(Value(parameters, "later"), out var l) && l;
        var headers = ReadHeaders(parameters["headers"]);

        if (_manager is not null)
        {
            var task = _manager.Add(url, new AddOptions
            {
                Name = NullIfEmpty(name),
                Queue = NullIfEmpty(queue),
                Category = NullIfEmpty(category),
                Checksum = NullIfEmpty(checksum),
                Priority = priority,
                Later = later,
                Headers = headers
            });
            return new JsonObject { ["ok"] = true, ["id"] = task.Id.ToString(), ["count"] = 1 };
        }

        var body = new JsonObject
        {
            ["url"] = url,
            ["name"] = name,
            ["queue"] = queue,
            ["category"] = category,
            ["checksum"] = checksum,
            ["priority"] = priority,
            ["later"] = later
        };
        if (headers is not null)
        {
            var headerNode = new JsonObject();
            foreach (var header in headers)
            {
                headerNode[header.Key] = header.Value;
            }

            body["headers"] = headerNode;
        }

        return await CallLocalAsync(HttpMethod.Post, "/add", body, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonObject> TaskActionAsync(
        JsonObject parameters, string action, CancellationToken cancellationToken)
    {
        var rawId = Value(parameters, "id");
        if (!Guid.TryParse(rawId, out var id))
        {
            throw new MdxpRpcException(InvalidParams, L10n.T("缺少合法任务 id（GUID）"));
        }

        if (_manager is not null)
        {
            if (_manager.Find(id) is null)
            {
                throw new MdxpRpcException(TaskNotFound, L10n.T("任务不存在"));
            }

            switch (action)
            {
                case "pause": _manager.Pause(id); break;
                case "resume": _manager.Resume(id); break;
                case "remove": _manager.Remove(id); break;
            }

            return new JsonObject { ["ok"] = true, ["id"] = rawId };
        }

        try
        {
            await CallLocalAsync(HttpMethod.Get, "/tasks/" + id, null, cancellationToken).ConfigureAwait(false);
        }
        catch (MdxpRpcException ex) when (ex.Code == TaskNotFound)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new MdxpRpcException(InternalError, L10n.T("无法确认任务状态：") + ex.Message);
        }

        var body = new JsonObject
        {
            ["act"] = action,
            ["ids"] = new JsonArray(rawId)
        };
        return await CallLocalAsync(HttpMethod.Post, "/act", body, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonObject> ConfigGetAsync(CancellationToken cancellationToken)
    {
        if (_manager is not null)
        {
            var config = _manager.Config;
            return new JsonObject
            {
                ["ok"] = true,
                ["globalConcurrent"] = config.GlobalConcurrent,
                ["speedLimit"] = config.SpeedLimit,
                ["downloadDirectory"] = config.DownloadDirectory,
                ["conflictPolicy"] = config.ConflictPolicy,
                ["queueRunning"] = _manager.QueueRunning,
                ["idleLimitEnabled"] = config.IdleLimitEnabled,
                ["idleLimit"] = config.IdleSpeedLimit,
                ["idleThresholdMinutes"] = config.IdleThresholdMinutes,
                ["hourlyQuotaEnabled"] = config.HourlyQuotaEnabled,
                ["hourlyQuota"] = config.HourlyQuota,
                ["schedulerEnabled"] = config.SchedulerEnabled,
                ["schedulerMode"] = config.SchedulerMode
            };
        }

        return await CallLocalAsync(HttpMethod.Get, "/config", null, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonObject> ConfigSetAsync(
        JsonObject parameters, CancellationToken cancellationToken)
    {
        if (_manager is not null)
        {
            if (int.TryParse(Value(parameters, "globalConcurrent"), out var concurrent))
            {
                _manager.SetGlobalConcurrent(concurrent);
            }

            if (parameters["speedLimit"] is not null)
            {
                _manager.SetSpeedLimit(Value(parameters, "speedLimit"));
            }

            if (parameters["downloadDirectory"] is not null)
            {
                _manager.SetDownloadDirectory(Value(parameters, "downloadDirectory"));
            }

            if (parameters["conflictPolicy"] is not null)
            {
                _manager.SetConflictPolicy(Value(parameters, "conflictPolicy"));
            }

            if (parameters["queueRunning"] is not null)
            {
                if (bool.TryParse(Value(parameters, "queueRunning"), out var running))
                {
                    if (running) _manager.StartQueue(); else _manager.StopQueue();
                }
                else
                {
                    throw new MdxpRpcException(InvalidParams, L10n.T("queueRunning 必须是布尔值"));
                }
            }

            return await ConfigGetAsync(cancellationToken).ConfigureAwait(false);
        }

        return await CallLocalAsync(HttpMethod.Post, "/config", (JsonObject)parameters.DeepClone(), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<JsonObject> CallLocalAsync(
        HttpMethod method, string path, JsonObject? body, CancellationToken cancellationToken)
    {
        var token = LocalAuthToken.ReadExisting()
            ?? throw new MdxpRpcException(InternalError, L10n.T("本地 API 令牌不存在：请先启动 Siphon 主程序（LoopbackApiServer）"));
        using var request = new HttpRequestMessage(method, $"http://127.0.0.1:{_loopbackPort}{path}");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new MdxpRpcException(InternalError, L10n.T("无法连接本地 API：") + ex.Message);
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode == 404)
            {
                throw new MdxpRpcException(TaskNotFound, L10n.T("任务不存在"));
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new MdxpRpcException(InternalError, L10n.T("本地 API HTTP {0}：{1}", (int)response.StatusCode, text));
            }

            return JsonNode.Parse(text) as JsonObject
                ?? throw new MdxpRpcException(InternalError, L10n.T("本地 API 返回的不是 JSON 对象"));
        }
    }

    private static JsonObject TaskNode(DownloadTask task) => new()
    {
        ["id"] = task.Id.ToString(),
        ["name"] = task.Name,
        ["url"] = task.Source,
        ["state"] = task.State.ToString().ToLowerInvariant(),
        ["priority"] = task.Priority,
        ["downloaded"] = task.Downloaded,
        ["total"] = task.Total,
        ["speed"] = Math.Round(task.Speed),
        ["queue"] = task.Queue,
        ["error"] = task.Error ?? ""
    };

    private static Dictionary<string, string>? ReadHeaders(JsonNode? node)
    {
        if (node is not JsonObject obj || obj.Count == 0)
        {
            return null;
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in obj)
        {
            if (!string.IsNullOrWhiteSpace(pair.Key))
            {
                headers[pair.Key] = Value(obj, pair.Key);
            }
        }

        return headers.Count == 0 ? null : headers;
    }

    private static JsonObject ErrorResponse(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id ?? (JsonNode?)null,
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message
        }
    };

    private static string Value(JsonObject? node, string key)
        => node is not null && node.TryGetPropertyValue(key, out var value) && value is not null
            ? value.ToString()
            : "";

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

public sealed class MdxpRpcException : Exception
{
    public int Code { get; }

    public MdxpRpcException(int code, string message) : base(message) => Code = code;
}

// MARK: - IFeatureService 服务

public sealed class MdxpCallService : IFeatureService
{
    public string Name => "mdxp-call";
    public string Description => L10n.T("执行 MDXP JSON-RPC 2.0 调用（request 字符串或 method+params）");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var requestText = FeatureResult.String(args, "request");
            if (string.IsNullOrWhiteSpace(requestText))
            {
                var method = FeatureResult.String(args, "method");
                if (string.IsNullOrWhiteSpace(method))
                {
                    return FeatureResult.Fail(L10n.T("请提供 request 或 method"));
                }

                var parameters = args["params"] as JsonObject ?? new JsonObject();
                requestText = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 1,
                    ["method"] = method,
                    ["params"] = parameters
                }.ToJsonString();
            }

            var bridge = new MdxpBridge();
            var responseText = await bridge.HandleAsync(requestText, cancellationToken).ConfigureAwait(false);
            var parsed = JsonNode.Parse(responseText) as JsonObject;
            return FeatureResult.Ok(node =>
            {
                node["response"] = responseText;
                node["result"] = parsed;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}
