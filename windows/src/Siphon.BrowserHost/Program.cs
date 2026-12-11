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

    // 视频移交会触发 yt-dlp 解析站点，远比普通下载移交慢。扩展侧对视频给了
    // 45 秒，这里也必须有对应的耐心，否则解析稍慢就被 AuthedAsync 当成 status 0
    // （连接失败）→ why=not-running，浮钮错报「Siphon 未响应」。
    private static readonly HttpClient VideoHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(60)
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

        // 扩展的视频浮钮按 MDM 协议发 `{video:true, url, …}`，不带 type。
        // 旧实现落到下面的「有 url」分支，把视频页按普通下载交给 /browser/add：
        // 存下来的是 HTML，按钮却收到 ok。先归一化到显式 type 再分发。
        if (type.Length == 0 && IsTrue(message["video"]))
        {
            var videoMessage = (JsonObject)message.DeepClone();
            videoMessage["type"] = "video";
            return await HandleAsync(videoMessage).ConfigureAwait(false);
        }

        switch (type)
        {
            case "ping":
            {
                var ping = await RequestAsync(HttpMethod.Get, "/ping", null).ConfigureAwait(false);
                if (ping.Status != 200)
                {
                    // 浏览器在应用尚未启动时也会探测：这里唤醒应用并重探，
                    // 否则扩展弹窗一直显示「未连接」，用户以为网关坏了。
                    StartAppIfNeeded();
                    ping = await RequestAsync(HttpMethod.Get, "/ping", null).ConfigureAwait(false);
                }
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
                // 视频浮钮会带上 src / referrer / cookieJar / userAgent 等上下文，
                // 只挑四个字段转发会让 yt-dlp 解析失败，直链回退也无地址可用。
                // 整个消息原样投递（多余字段应用端会忽略），并允许唤醒应用。
                var payload = (JsonObject)message.DeepClone();
                payload.Remove("type");
                var result = await HandoffCallAsync("/browser/video", payload, VideoHttp).ConfigureAwait(false);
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
            // 服务Worker 常在系统尚未启动应用时醒来；hello 失败后扩展缓存不到
            // 规则，shouldIntercept 一律放行，浏览器下载再也不会交给 Siphon。
            // 与真正的下载移交一样，这里也要能唤醒应用。
            var result = await HandoffCallAsync("/rules", message).ConfigureAwait(false);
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
            var videoMessage = (JsonObject)message.DeepClone();
            videoMessage["type"] = "video";
            return await HandleAsync(videoMessage).ConfigureAwait(false);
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

    private static async Task<ApiResult> HandoffCallAsync(string path, JsonNode body, HttpClient? client = null)
    {
        client ??= Http;
        var result = await AuthedAsync(HttpMethod.Post, path, body, client).ConfigureAwait(false);
        if (!result.Ok && result.Status == 0)
        {
            StartAppIfNeeded();
            _cachedToken = null;
            result = await AuthedAsync(HttpMethod.Post, path, body, client).ConfigureAwait(false);
        }

        return result;
    }

    private static async Task<ApiResult> AuthedAsync(HttpMethod method, string path, JsonNode? body,
        HttpClient? client = null)
    {
        client ??= Http;
        var token = CurrentToken();
        var response = await RequestAsync(method, path, body, token, client).ConfigureAwait(false);
        if (response.Status == 401)
        {
            _cachedToken = null;
            token = CurrentToken();
            response = await RequestAsync(method, path, body, token, client).ConfigureAwait(false);
        }

        if (response.Status == 0)
        {
            return new ApiResult(0, false, "not-running", "Siphon 未运行或本地控制接口未开启", null);
        }

        // 应用会为非 2xx 附带细分 why（no-ytdlp / drm / unresolved / site_excluded），
        // 视频浮钮靠它把「未安装 yt-dlp」「版权保护」等分别显示出来。401 仍统一为令牌
        // 问题；其余状态码一律优先保留应用自己的 why，绝不覆盖成 refused，否则扩展
        // 只能显示笼统的「发送失败」，用户看不出真正原因。
        var appWhy = response.Node?["why"]?.ToString() ?? "";
        if (response.Status is 401 or 403 && string.IsNullOrEmpty(appWhy))
        {
            return new ApiResult(response.Status, false, "not-running", "本地令牌无效，请在 Siphon 中确认本地控制接口已开启",
                null);
        }

        var ok = response.Status is >= 200 and < 300;
        var why = ok ? "" : !string.IsNullOrEmpty(appWhy) ? appWhy
            : response.Status >= 500 ? "not-running" : "refused";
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
        string? token = null, HttpClient? client = null)
    {
        client ??= Http;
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
            using var response = await client.SendAsync(request).ConfigureAwait(false);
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