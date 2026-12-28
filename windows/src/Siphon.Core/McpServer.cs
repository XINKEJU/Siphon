using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>
/// MCP Server（默认 127.0.0.1:17802，JSON-RPC 2.0 over HTTP）。
///
/// 工具直接映射到同一个 <see cref="DownloadManager"/>，因此 MCP 客户端与 UI / REST / CLI
/// 看到的是同一份任务状态。安全模型与本地 REST 一致：
/// - 只绑定回环地址并校验 Host；
/// - 除 /health 与 server card 外都要求 Bearer 令牌；
/// - 不返回 CORS 头。
/// </summary>
public sealed class McpServer : IDisposable
{
    public const int DefaultPort = 17802;
    public const string ProtocolVersion = "2024-11-05";

    private readonly DownloadManager _manager;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptTask;
    private bool _disposed;

    public McpServer(DownloadManager manager, int port = DefaultPort)
    {
        _manager = manager;
        Port = port;
        _listener = new TcpListener(IPAddress.Loopback, port);
    }

    public int Port { get; }

    public bool IsRunning => _acceptTask is { IsCompleted: false };

    public void Start()
    {
        _ = LocalAuthToken.Current();
        _listener.Start();
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        SiphonLog.Info(L10n.T("MCP Server 已启动：127.0.0.1:{0}/mcp", Port));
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

                var (status, body, contentType) = await DispatchAsync(request, cancellationToken)
                    .ConfigureAwait(false);
                await WriteResponseAsync(stream, status, body, contentType, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 服务停止。
            }
            catch (Exception ex)
            {
                SiphonLog.Exception(L10n.T("MCP 请求处理失败"), ex);
                try
                {
                    using var stream = client.GetStream();
                    await WriteResponseAsync(stream, "500 Internal Server Error",
                        Json.ToJson(new { error = ex.Message }), "application/json; charset=utf-8",
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // 客户端已断开。
                }
            }
        }
    }

    private async Task<(string Status, string Body, string ContentType)> DispatchAsync(HttpRequest request,
        CancellationToken cancellationToken)
    {
        if (!IsLocalHost(request.Headers))
        {
            return (Status403, "", JsonContentType);
        }

        if (request.Method == "GET" && request.Path is "/health" or "/ping")
        {
            return ("200 OK", Json.ToJson(new { ok = true, server = "siphon-mcp", port = Port }),
                JsonContentType);
        }

        if (request.Method == "GET" && request.Path is "/.well-known/mcp/server-card.json"
            or "/.well-known/mcp.json" or "/mcp/card")
        {
            return ("200 OK", Json.ToJson(ServerCard()), JsonContentType);
        }

        if (request.Method != "POST" || request.Path is not ("/mcp" or "/"))
        {
            return (Status405, Json.ToJson(new { error = L10n.T("仅支持 POST /mcp") }), JsonContentType);
        }

        if (!request.Headers.TryGetValue("Authorization", out var authorization) ||
            !LocalAuthToken.Verify(authorization))
        {
            return (Status401, Json.ToJson(new { error = "missing or invalid token" }), JsonContentType);
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(Encoding.UTF8.GetString(request.Body));
        }
        catch
        {
            return ("200 OK", RpcError(null, -32700, "Parse error"), JsonContentType);
        }

        if (node is not JsonObject message)
        {
            return ("200 OK", RpcError(null, -32600, "Invalid Request"), JsonContentType);
        }

        var id = message["id"]?.DeepClone();
        var method = message["method"]?.GetValue<string>() ?? "";
        var parameters = message["params"] as JsonObject ?? new JsonObject();

        // 通知（没有 id）按 MCP 规范不需要响应体。
        if (message["id"] is null)
        {
            return ("202 Accepted", "", JsonContentType);
        }

        try
        {
            var result = method switch
            {
                "initialize" => InitializeResult(),
                "ping" => new JsonObject(),
                "tools/list" => ToolsListResult(),
                "tools/call" => await CallToolAsync(parameters, cancellationToken).ConfigureAwait(false),
                _ => null
            };

            return result is null
                ? ("200 OK", RpcError(id, -32601, $"Method not found: {method}"), JsonContentType)
                : ("200 OK", RpcResult(id, result), JsonContentType);
        }
        catch (Exception ex)
        {
            return ("200 OK", RpcError(id, -32603, ex.Message), JsonContentType);
        }
    }

    private JsonObject InitializeResult() => new()
    {
        ["protocolVersion"] = ProtocolVersion,
        ["capabilities"] = new JsonObject
        {
            ["tools"] = new JsonObject { ["listChanged"] = false }
        },
        ["serverInfo"] = new JsonObject
        {
            ["name"] = "siphon",
            ["version"] = "0.5.0"
        }
    };

    /// <summary>
    /// 跨平台 MCP 工具名清单（与 macOS MCPServer.swift / Rust mcp.rs 一致），
    /// 外加 MDM 0.6.1 的第 8 个工具 <c>download_video</c>（macOS / Rust 待跟进）。
    /// </summary>
    public static readonly string[] ToolNames =
    {
        "add_download", "download_video", "list_tasks", "pause_task", "resume_task", "remove_task",
        "start_queue", "stop_queue"
    };

    private JsonObject ToolsListResult() => new()
    {
        ["tools"] = new JsonArray
        {
            Tool("add_download", L10n.T("添加一个下载任务（http/https/magnet/torrent URL）。"), Schema(
                ("url", "string", L10n.T("下载地址"), true),
                ("name", "string", L10n.T("文件名，可省略"), false),
                ("dir", "string", L10n.T("保存目录，可省略"), false),
                ("category", "string", L10n.T("分类键，可省略"), false),
                ("queue", "string", L10n.T("队列名，可省略"), false))),
            Tool("download_video", L10n.T("把视频页交给 yt-dlp 引擎下载，可指定画质、字幕、音轨语言、片段与直播录制。"), Schema(
                ("url", "string", L10n.T("视频页地址"), true),
                ("quality", "string", L10n.T("画质档位：best / 2160p / 1440p / 1080p / 720p / 480p，或手写的 -f 表达式"), false),
                ("subs", "string", L10n.T("字幕语言码，逗号分隔；all=全部"), false),
                ("subs_only", "boolean", L10n.T("只下载字幕，不下载视频"), false),
                ("embed_subs", "boolean", L10n.T("把字幕嵌入视频（需 ffmpeg）"), false),
                ("audio_lang", "string", L10n.T("音轨语言偏好，如 zh / en"), false),
                ("section_start", "string", L10n.T("片段起点（HH:MM:SS 或秒）"), false),
                ("section_end", "string", L10n.T("片段终点"), false),
                ("chapters", "string", L10n.T("章节关键字，逗号分隔"), false),
                ("live", "boolean", L10n.T("直播录制"), false),
                ("name", "string", L10n.T("文件名，可省略"), false),
                ("dir", "string", L10n.T("保存目录，可省略"), false),
                ("queue", "string", L10n.T("队列名，可省略"), false))),
            Tool("list_tasks", L10n.T("列出全部下载任务及其状态、进度与速度。"), Schema(
                ("state", "string", L10n.T("按状态筛选"), false),
                ("queue", "string", L10n.T("按队列筛选"), false),
                ("category", "string", L10n.T("按分类筛选"), false),
                ("query", "string", L10n.T("名称/来源关键字"), false))),
            Tool("pause_task", L10n.T("按任务 ID 暂停下载。"), Schema(("id", "string", L10n.T("任务 ID"), true))),
            Tool("resume_task", L10n.T("按任务 ID 继续下载。"), Schema(("id", "string", L10n.T("任务 ID"), true))),
            Tool("remove_task", L10n.T("按任务 ID 删除任务。"), Schema(("id", "string", L10n.T("任务 ID"), true))),
            Tool("start_queue", L10n.T("启动队列调度。"), Schema()),
            Tool("stop_queue", L10n.T("停止队列调度并暂停活动任务。"), Schema())
        }
    };

    private static JsonObject Tool(string name, string description, JsonObject schema) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = schema
    };

    private static JsonObject Schema(params (string Name, string Type, string Description, bool Required)[] fields)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var (name, type, description, isRequired) in fields)
        {
            properties[name] = new JsonObject
            {
                ["type"] = type,
                ["description"] = description
            };
            if (isRequired)
            {
                required.Add(name);
            }
        }

        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties
        };
        if (required.Count > 0)
        {
            schema["required"] = required;
        }

        return schema;
    }

    private async Task<JsonObject> CallToolAsync(JsonObject parameters, CancellationToken cancellationToken)
    {
        var name = parameters["name"]?.GetValue<string>() ?? "";
        var arguments = parameters["arguments"] as JsonObject ?? new JsonObject();

        // 兼容 0.6.4 及更早 Windows 客户端的 siphon_ 前缀调用名。
        var canonical = name.StartsWith("siphon_", StringComparison.Ordinal)
            ? name["siphon_".Length..]
            : name;

        JsonNode payload;
        switch (canonical)
        {
            case "list_tasks":
            {
                var tasks = _manager.GetSnapshot().AsEnumerable();
                var state = Str(arguments, "state");
                var queue = Str(arguments, "queue");
                var category = Str(arguments, "category");
                var query = Str(arguments, "query");
                if (!string.IsNullOrWhiteSpace(state) && state != "all")
                {
                    tasks = tasks.Where(t => TaskStateContract.ToUserVisible(t.State) == state);
                }

                if (!string.IsNullOrWhiteSpace(queue))
                {
                    tasks = tasks.Where(t => string.Equals(t.Queue, queue, StringComparison.OrdinalIgnoreCase));
                }

                if (!string.IsNullOrWhiteSpace(category))
                {
                    tasks = tasks.Where(t => string.Equals(t.Category, category, StringComparison.OrdinalIgnoreCase));
                }

                if (!string.IsNullOrWhiteSpace(query))
                {
                    tasks = tasks.Where(t => t.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                             t.Source.Contains(query, StringComparison.OrdinalIgnoreCase));
                }

                payload = new JsonObject
                {
                    ["tasks"] = JsonSerializer.SerializeToNode(tasks.Select(TaskSummary), Json.Options)
                };
                break;
            }

            case "add_download":
            {
                var url = Str(arguments, "url");
                if (string.IsNullOrWhiteSpace(url))
                {
                    throw new ArgumentException(L10n.T("缺少 url"));
                }

                var task = _manager.Add(url, new AddOptions
                {
                    Name = Str(arguments, "name"),
                    Directory = Str(arguments, "dir"),
                    Category = Str(arguments, "category"),
                    Queue = Str(arguments, "queue")
                });
                payload = new JsonObject
                {
                    ["id"] = task.Id.ToString(),
                    ["name"] = task.Name,
                    ["destination"] = task.Destination
                };
                break;
            }

            case "download_video":
            {
                // L12：视频页直接按参数建成 yt-dlp 任务。服务端没有界面，所以不等同 MDM 的
                // "打开 Download video 窗口"，而是把窗口里的选项都做成参数。
                var url = Str(arguments, "url");
                if (string.IsNullOrWhiteSpace(url))
                {
                    throw new ArgumentException(L10n.T("缺少 url"));
                }

                var options = new YtDlpTaskOptions
                {
                    Quality = Str(arguments, "quality"),
                    SubsLang = Str(arguments, "subs"),
                    SubsOnly = Flag(arguments, "subs_only"),
                    EmbedSubs = Flag(arguments, "embed_subs"),
                    AudioLang = Str(arguments, "audio_lang"),
                    SectionStart = Str(arguments, "section_start"),
                    SectionEnd = Str(arguments, "section_end"),
                    Chapters = Str(arguments, "chapters"),
                    Live = Flag(arguments, "live")
                };
                var task = _manager.Add(url, new AddOptions
                {
                    Name = Str(arguments, "name"),
                    Directory = Str(arguments, "dir"),
                    Category = Str(arguments, "category"),
                    Queue = Str(arguments, "queue"),
                    Engine = "ytdlp",
                    YtDlpOptions = options.ToJson()
                });
                var argv = YtDlpOptionsBuilder.BuildArguments(options);
                payload = new JsonObject
                {
                    ["id"] = task.Id.ToString(),
                    ["name"] = task.Name,
                    ["destination"] = task.Destination,
                    ["args"] = new JsonArray(argv.Select(a => (JsonNode)JsonValue.Create(a)).ToArray())
                };
                break;
            }

            case "pause_task":
                _manager.Pause(RequireId(arguments));
                payload = new JsonObject { ["ok"] = true };
                break;

            case "resume_task":
                _manager.Resume(RequireId(arguments));
                payload = new JsonObject { ["ok"] = true };
                break;

            case "remove_task":
                _manager.Remove(RequireId(arguments));
                payload = new JsonObject { ["ok"] = true };
                break;

            case "start_queue":
                _manager.StartQueue();
                payload = new JsonObject { ["ok"] = true };
                break;

            case "stop_queue":
                _manager.StopQueue();
                payload = new JsonObject { ["ok"] = true };
                break;

            case "get_status":
            {
                var totals = _manager.GetTotals();
                payload = new JsonObject
                {
                    ["queueRunning"] = _manager.QueueRunning,
                    ["downloading"] = totals.Downloading,
                    ["waiting"] = totals.Waiting,
                    ["totalSpeed"] = Math.Round(totals.TotalSpeed),
                    ["automation"] = JsonSerializer.SerializeToNode(_manager.GetAutomationStatus(), Json.Options)
                };
                break;
            }

            case "set_config":
            {
                if (arguments["globalConcurrent"] is { } concurrent)
                {
                    _manager.SetGlobalConcurrent(concurrent.GetValue<int>());
                }

                if (arguments["speedLimit"] is { } speedLimit)
                {
                    _manager.SetSpeedLimit(speedLimit.ToString());
                }

                if (arguments["downloadDirectory"] is { } directory)
                {
                    _manager.SetDownloadDirectory(directory.ToString());
                }

                payload = new JsonObject
                {
                    ["ok"] = true,
                    ["globalConcurrent"] = _manager.Config.GlobalConcurrent,
                    ["speedLimit"] = _manager.Config.SpeedLimit,
                    ["downloadDirectory"] = _manager.Config.DownloadDirectory
                };
                break;
            }

            default:
                throw new InvalidOperationException(L10n.T("未知工具：{0}", name));
        }

        await Task.CompletedTask.ConfigureAwait(false);
        var text = payload.ToJsonString(Json.Options);
        return new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text
                }
            },
            ["isError"] = false
        };
    }

    private static object TaskSummary(DownloadTask task) => new
    {
        id = task.Id.ToString(),
        name = task.Name,
        url = task.Source,
        state = LocateState(task.State),
        downloaded = task.Downloaded,
        total = task.Total,
        speed = Math.Round(task.Speed),
        queue = task.Queue,
        destination = task.Destination,
        error = task.Error ?? ""
    };

    private static string LocateState(DownloadState state) => state switch
    {
        DownloadState.Queued => "queued",
        DownloadState.Downloading => "downloading",
        DownloadState.Stopped => "stopped",
        DownloadState.Complete => "complete",
        DownloadState.Error => "error",
        _ => "unknown"
    };

    private static string Str(JsonObject node, string name)
        => node[name]?.ToString() ?? "";

    /// <summary>MCP 客户端对布尔参数的写法不统一：接受 true / "true" / "1"。</summary>
    private static bool Flag(JsonObject node, string name)
    {
        if (node[name] is not JsonValue value)
        {
            return false;
        }

        if (value.TryGetValue<bool>(out var flag))
        {
            return flag;
        }

        return value.TryGetValue<string>(out var text) && text.Trim() is "true" or "1";
    }

    private static Guid RequireId(JsonObject node)
    {
        var raw = Str(node, "id");
        return Guid.TryParse(raw, out var id) ? id : throw new ArgumentException(L10n.T("缺少合法 id"));
    }

    private static string RpcResult(JsonNode? id, JsonNode result) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["result"] = result
    }.ToJsonString(Json.Options);

    private static string RpcError(JsonNode? id, int code, string message) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message
        }
    }.ToJsonString(Json.Options);

    private object ServerCard() => new
    {
        name = "siphon",
        version = "0.5.0",
        protocolVersion = ProtocolVersion,
        transport = "http-jsonrpc",
        endpoint = $"http://127.0.0.1:{Port}/mcp",
        authentication = "Authorization: Bearer <local-api-token>",
        tools = ToolNames
    };

    private const string Status401 = "401 Unauthorized";
    private const string Status403 = "403 Forbidden";
    private const string Status405 = "405 Method Not Allowed";
    private const string JsonContentType = "application/json; charset=utf-8";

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
        var queryIndex = target.IndexOf('?');
        if (queryIndex >= 0)
        {
            path = target[..queryIndex];
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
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

        return new HttpRequest(method, path, headers, body);
    }

    private static int FindHeaderEnd(byte[] buffer, int length)
    {
        for (var i = 0; i + 3 < length; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' &&
                buffer[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static async Task WriteResponseAsync(NetworkStream stream, string status, string body,
        string contentType, CancellationToken cancellationToken)
    {
        var payload = Encoding.UTF8.GetBytes(body);
        var header = $"HTTP/1.1 {status}\r\n"
                     + $"Content-Type: {contentType}\r\n"
                     + $"Content-Length: {payload.Length}\r\n"
                     + "Cache-Control: no-store\r\n"
                     + "Connection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
        if (payload.Length > 0)
        {
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }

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
        Dictionary<string, string> Headers,
        byte[] Body);
}
