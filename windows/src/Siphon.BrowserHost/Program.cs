using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Siphon.Core;

namespace Siphon.BrowserHost;

/// <summary>
/// Chrome / Edge Native Messaging 网关。
///
/// 浏览器用「4 字节小端长度 + UTF-8 JSON」的帧通过 stdin/stdout 与本进程通信；
/// 本进程再以 Bearer token 转发到应用的本机 17801 接口。令牌只从
/// %LOCALAPPDATA%\Siphon\local-api-token 读取，绝不通过网络传递。
/// </summary>
internal static class Program
{
    private const string Endpoint = "http://127.0.0.1:17801";
    private const int MaxInboundBytes = 4 * 1024 * 1024;
    private const int MaxOutboundBytes = 1024 * 1024;

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(8)
    };

    private static string? _cachedToken;

    private static async Task<int> Main()
    {
        try
        {
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            using var writeGate = new SemaphoreSlim(1, 1);

            while (true)
            {
                var message = await ReadMessageAsync(input).ConfigureAwait(false);
                if (message is null)
                {
                    return 0;
                }

                if (IsVideoMessage(message))
                {
                    // 0.6.2：视频解析可能调用 yt-dlp 并耗时数秒，不能阻塞其他浏览器消息。
                    _ = Task.Run(async () =>
                    {
                        var reply = await HandleAsync(message).ConfigureAwait(false);
                        await writeGate.WaitAsync().ConfigureAwait(false);
                        try
                        {
                            await WriteMessageAsync(output, reply).ConfigureAwait(false);
                        }
                        finally
                        {
                            writeGate.Release();
                        }
                    });
                    continue;
                }

                var reply = await HandleAsync(message).ConfigureAwait(false);
                await writeGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    await WriteMessageAsync(output, reply).ConfigureAwait(false);
                }
                finally
                {
                    writeGate.Release();
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Siphon gateway: {ex.Message}");
            return 1;
        }
    }

    private static bool IsVideoMessage(JsonNode message)
        => message["type"]?.ToString() == "video" || IsTrue(message["video"]) ||
           (message["action"]?.ToString() == "video");

    private static async Task<JsonNode> HandleAsync(JsonNode message)
    {
        var type = message["type"]?.ToString() ?? "";

        switch (type)
        {
            case "ping":
            {
                var ping = await RequestAsync(HttpMethod.Get, "/ping", null).ConfigureAwait(false);
                if (ping.Status != 200)
                {
                    return NotRunning();
                }

                if (CurrentToken() is null)
                {
                    return Failure("not-running", "未找到本地令牌文件，请在 Siphon 中开启本地控制接口");
                }

                return new JsonObject { ["ok"] = true, ["app"] = "Siphon" };
            }
            case "recent":
                return await RecentAsync().ConfigureAwait(false);
            case "video":
            {
                var payload = new JsonObject();
                Copy(message, payload, "url");
                Copy(message, payload, "pageUrl");
                Copy(message, payload, "title");
                Copy(message, payload, "headers");
                var result = await AuthedAsync(HttpMethod.Post, "/browser/video", payload).ConfigureAwait(false);
                return result.Ok
                    ? result.Node ?? new JsonObject { ["ok"] = true }
                    : Failure(result.Why, result.Error);
            }
            case "add":
            {
                var payload = new JsonObject();
                Copy(message, payload, "url");
                Copy(message, payload, "name");
                Copy(message, payload, "headers");
                Copy(message, payload, "checksum");
                var result = await HandoffCallAsync("/add", payload).ConfigureAwait(false);
                return result.Ok
                    ? new JsonObject { ["ok"] = true }
                    : Failure(result.Why, result.Error);
            }
        }

        // MDM 扩展不发送 type，靠键名区分消息类型。
        if (IsTrue(message["hello"]) || IsTrue(message["rules"]))
        {
            var result = await AuthedAsync(HttpMethod.Post, "/rules", message).ConfigureAwait(false);
            return result.Ok ? result.Node ?? new JsonObject { ["ok"] = true } : Failure(result.Why, result.Error);
        }

        if (message["recent"] is not null)
        {
            return await RecentAsync().ConfigureAwait(false);
        }

        if (message["downloadAct"] is JsonNode act)
        {
            var result = await AuthedAsync(HttpMethod.Post, "/act", act).ConfigureAwait(false);
            return result.Ok ? result.Node ?? new JsonObject { ["ok"] = true } : Failure(result.Why, result.Error);
        }

        if (message["url"] is JsonNode url && url.GetValueKind() == System.Text.Json.JsonValueKind.String)
        {
            var result = await HandoffCallAsync("/browser/add", message).ConfigureAwait(false);
            return result.Ok
                ? new JsonObject { ["ok"] = true }
                : Failure(result.Why, result.Error);
        }

        if (message["action"]?.ToString() == "video")
        {
            return await HandleAsync(new JsonObject { ["type"] = "video", ["url"] = message["url"]?.DeepClone(),
                ["pageUrl"] = message["pageUrl"]?.DeepClone(), ["title"] = message["title"]?.DeepClone(),
                ["headers"] = message["headers"]?.DeepClone() }).ConfigureAwait(false);
        }

        if (message["action"]?.ToString() == "recent")
        {
            return await RecentAsync().ConfigureAwait(false);
        }

        return new JsonObject { ["ok"] = false, ["error"] = "unknown message" };
    }

    private static async Task<JsonNode> RecentAsync()
    {
        var result = await AuthedAsync(HttpMethod.Get, "/recent", null).ConfigureAwait(false);
        if (!result.Ok)
        {
            return Failure(result.Why, result.Error);
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["recent"] = result.Node?["recent"]?.DeepClone() ?? new JsonArray()
        };
    }

    private static async Task<ApiResult> HandoffCallAsync(string path, JsonNode body)
    {
        var result = await AuthedAsync(HttpMethod.Post, path, body).ConfigureAwait(false);
        if (!result.Ok && result.Status == 0)
        {
            StartAppIfNeeded();
            _cachedToken = null;
            result = await AuthedAsync(HttpMethod.Post, path, body).ConfigureAwait(false);
        }

        return result;
    }

    private static async Task<ApiResult> AuthedAsync(HttpMethod method, string path, JsonNode? body)
    {
        var token = CurrentToken();
        var response = await RequestAsync(method, path, body, token).ConfigureAwait(false);
        if (response.Status == 401)
        {
            _cachedToken = null;
            token = CurrentToken();
            response = await RequestAsync(method, path, body, token).ConfigureAwait(false);
        }

        if (response.Status == 0)
        {
            return new ApiResult(0, false, "not-running", "Siphon 未运行或本地控制接口未开启", null);
        }

        if (response.Status is 401 or 403)
        {
            return new ApiResult(response.Status, false, "not-running", "本地令牌无效，请在 Siphon 中确认本地控制接口已开启",
                null);
        }

        var ok = response.Status is >= 200 and < 300;
        var why = ok ? "" : response.Status >= 500 ? "not-running" : "refused";
        var error = response.Node?["error"]?.ToString()
                    ?? (ok ? "" : $"Siphon 返回 HTTP {response.Status}");
        return new ApiResult(response.Status, ok, why, error, response.Node);
    }

    private static string? CurrentToken()
    {
        if (_cachedToken is not null)
        {
            return _cachedToken;
        }

        var overrideToken = Environment.GetEnvironmentVariable("SIPHON_LOCAL_API_TOKEN");
        if (!string.IsNullOrWhiteSpace(overrideToken))
        {
            _cachedToken = overrideToken.Trim();
            return _cachedToken;
        }

        _cachedToken = LocalAuthToken.ReadExisting();
        return _cachedToken;
    }

    private static async Task<Response> RequestAsync(HttpMethod method, string path, JsonNode? body,
        string? token = null)
    {
        using var request = new HttpRequestMessage(method, Endpoint + path);
        if (!string.IsNullOrEmpty(token))
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        }

        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(Json.Options), Encoding.UTF8, "application/json");
        }

        try
        {
            using var response = await Http.SendAsync(request).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            JsonNode? node = null;
            try
            {
                node = text.Length == 0 ? null : JsonNode.Parse(text);
            }
            catch
            {
                // 非 JSON 响应按状态码处理。
            }

            return new Response((int)response.StatusCode, node);
        }
        catch
        {
            return new Response(0, null);
        }
    }

    private static void StartAppIfNeeded()
    {
        if (Environment.GetEnvironmentVariable("SIPHON_NM_NO_AUTOSTART") == "1")
        {
            return;
        }

        if (RequestAsync(HttpMethod.Get, "/ping", null).GetAwaiter().GetResult().Status == 200)
        {
            return;
        }

        var exe = LocateAppExecutable();
        if (exe is null)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory
            });
        }
        catch
        {
            return;
        }

        for (var i = 0; i < 40; i++)
        {
            Thread.Sleep(200);
            if (RequestAsync(HttpMethod.Get, "/ping", null).GetAwaiter().GetResult().Status == 200)
            {
                return;
            }
        }
    }

    private static string? LocateAppExecutable()
    {
        var baseDir = AppContext.BaseDirectory;

        var direct = Path.Combine(baseDir, "Siphon.exe");
        if (File.Exists(direct))
        {
            return direct;
        }

        // 开发树：windows/src/Siphon.BrowserHost/bin/... 向上找到 windows/，再找应用输出。
        var dir = new DirectoryInfo(baseDir);
        for (var depth = 0; depth < 7 && dir is not null; depth++)
        {
            var sibling = Path.Combine(dir.FullName, "Siphon.exe");
            if (File.Exists(sibling))
            {
                return sibling;
            }

            var srcRoot = Path.Combine(dir.FullName, "src", "Siphon.Windows", "bin");
            if (Directory.Exists(srcRoot))
            {
                foreach (var candidate in Directory.EnumerateFiles(srcRoot, "Siphon.exe", SearchOption.AllDirectories))
                {
                    return candidate;
                }
            }

            dir = dir.Parent;
        }

        return null;
    }

    private static JsonObject NotRunning()
        => new() { ["ok"] = false, ["why"] = "not-running", ["error"] = "Siphon 未运行或本地控制接口未开启" };

    private static JsonObject Failure(string why, string error)
        => new() { ["ok"] = false, ["why"] = why, ["error"] = error };

    private static void Copy(JsonNode from, JsonObject to, string name)
    {
        if (from[name] is { } node)
        {
            to[name] = node.DeepClone();
        }
    }

    private static bool IsTrue(JsonNode? node)
    {
        if (node is null)
        {
            return false;
        }

        return node.GetValueKind() switch
        {
            System.Text.Json.JsonValueKind.True => true,
            System.Text.Json.JsonValueKind.String => bool.TryParse(node.GetValue<string>(), out var parsed) && parsed,
            System.Text.Json.JsonValueKind.Number => node.GetValue<double>() != 0,
            _ => false
        };
    }

    private static async Task<JsonNode?> ReadMessageAsync(Stream input)
    {
        var header = new byte[4];
        var headerRead = await ReadExactAsync(input, header, 4).ConfigureAwait(false);
        if (headerRead < 4)
        {
            return null;
        }

        var length = BitConverter.ToInt32(header, 0);
        if (length < 0 || length > MaxInboundBytes)
        {
            return null;
        }

        var body = new byte[length];
        if (await ReadExactAsync(input, body, length).ConfigureAwait(false) < length)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(Encoding.UTF8.GetString(body));
        }
        catch
        {
            return null;
        }
    }

    private static async Task WriteMessageAsync(Stream output, JsonNode message)
    {
        var payload = Encoding.UTF8.GetBytes(message.ToJsonString(Json.Options));
        if (payload.Length > MaxOutboundBytes)
        {
            payload = Encoding.UTF8.GetBytes(new JsonObject { ["ok"] = false, ["error"] = "response too large" }
                .ToJsonString());
        }

        var header = BitConverter.GetBytes(payload.Length);
        await output.WriteAsync(header).ConfigureAwait(false);
        await output.WriteAsync(payload).ConfigureAwait(false);
        await output.FlushAsync().ConfigureAwait(false);
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, int count)
    {
        var offset = 0;
        while (offset < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset)).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            offset += read;
        }

        return offset;
    }

    private sealed record Response(int Status, JsonNode? Node);

    private sealed record ApiResult(int Status, bool Ok, string Why, string Error, JsonNode? Node);
}