using System.Reflection;
using System.Text.Json.Nodes;

namespace Siphon.Core.Tests;

/// <summary>
/// P0 第三层·载荷契约：LoopbackApiServer 的纯函数面——五态投影文案、错误封套、
/// 任务摘要/详情字段名、代理打码、HTTP 解析原语、幂等键提取。经反射调私有静态成员，生产代码零改动。
/// </summary>
public class LoopbackApiPayloadTests
{
    private static object? Call(string method, params object?[]? args)
    {
        // 字面量 null 传进 params 时会绑定到数组本身，这里归一成单参数 null。
        var arguments = args ?? new object?[] { null };
        var candidate = typeof(LoopbackApiServer)
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Public)
            .FirstOrDefault(m => m.Name == method && m.GetParameters().Length == arguments.Length)
            ?? throw new InvalidOperationException($"未找到 {method}({arguments.Length} 参数)");
        try
        {
            return candidate.Invoke(null, arguments);
        }
        catch (TargetInvocationException tie)
        {
            throw tie.InnerException ?? tie;
        }
    }

    private static object MakeRequest(string method, string path,
        string query = "", Dictionary<string, string>? headers = null, byte[]? body = null)
    {
        var type = typeof(LoopbackApiServer).GetNestedType("HttpRequest", BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("未找到 HttpRequest 嵌套类型");
        return Activator.CreateInstance(type, method, path, query, headers ?? new(), body ?? Array.Empty<byte>())!;
    }

    private static JsonObject Json(object? value)
        => JsonNode.Parse(value is string text ? text : global::Siphon.Core.Json.ToJson(value))!.AsObject();

    // ---- 五态投影：与 shared/contracts/state-machine.v1.md 的 MDMStatus 对齐 ----

    [Fact]
    public void StateText_MapsFiveUserVisibleStates()
    {
        Assert.Equal("queued", LoopbackApiServer.StateText(DownloadState.Queued));
        Assert.Equal("downloading", LoopbackApiServer.StateText(DownloadState.Downloading));
        Assert.Equal("stopped", LoopbackApiServer.StateText(DownloadState.Stopped));
        Assert.Equal("complete", LoopbackApiServer.StateText(DownloadState.Complete));
        Assert.Equal("error", LoopbackApiServer.StateText(DownloadState.Error));
    }

    [Fact]
    public void StateText_UnknownValueFallsBack()
    {
        Assert.Equal("unknown", LoopbackApiServer.StateText((DownloadState)999));
    }    // ---- 错误封套：{ok:false, code, error} ----

    [Fact]
    public void Error_EnvelopeHasOkCodeAndMessage()
    {
        var node = Json(Call("Error", "unauthorized", "missing or invalid token"));
        Assert.False(node["ok"]!.GetValue<bool>());
        Assert.Equal("unauthorized", node["code"]!.GetValue<string>());
        Assert.Equal("missing or invalid token", node["error"]!.GetValue<string>());
    }

    // ---- 任务摘要 / 详情字段名（CLI / 浏览器网关 / 回归脚本靠这些键名）----

    [Fact]
    public void TaskSummary_ExposesContractKeySet()
    {
        var task = new DownloadTask
        {
            Name = "a.zip",
            Source = "https://example.com/a.zip",
            Queue = "BT",
            Total = 100,
            Downloaded = 50,
            Speed = 1234.6,
            EtaSeconds = 12.34
        };
        var node = Json(Call("TaskSummary", task));
        // etaSeconds 在速度未知时省略（WhenWritingNull），这里任务带 ETA 所以必须出现。
        var expected = new[] { "id", "name", "url", "state", "priority", "downloaded", "total", "speed", "etaSeconds", "queue" };
        foreach (var key in expected)
        {
            Assert.True(node.ContainsKey(key), $"TaskSummary 缺少键 {key}");
        }

        Assert.True(Guid.TryParse(node["id"]!.GetValue<string>(), out _));
        Assert.Equal("queued", node["state"]!.GetValue<string>());
        Assert.Equal("https://example.com/a.zip", node["url"]!.GetValue<string>());
        Assert.Equal("BT", node["queue"]!.GetValue<string>());
        Assert.Equal(50, node["downloaded"]!.GetValue<long>());
        Assert.Equal(100, node["total"]!.GetValue<long>());
        Assert.Equal(1235, node["speed"]!.GetValue<double>()); // Math.Round(1234.6)
        Assert.Equal(12.3, node["etaSeconds"]!.GetValue<double>());
    }

    [Fact]
    public void TaskSummary_EtaSecondsOmittedWhenUnknown()
    {
        var node = Json(Call("TaskSummary", new DownloadTask()));
        Assert.False(node.ContainsKey("etaSeconds"));
    }

    [Fact]
    public void TaskDetail_ExposesContractKeySet()
    {
        var task = new DownloadTask
        {
            Name = "a.zip",
            Source = "https://example.com/a.zip",
            Destination = @"C:\downloads\a.zip",
            Proxy = "http://127.0.0.1:7890",
            Mirrors = { "https://mirror.example/a.zip" }
        };
        var node = Json(Call("TaskDetail", task));
        var expected = new[]
        {
            "id", "name", "url", "state", "queue", "priority", "destination", "downloaded",
            "total", "speed", "peers", "error", "engine", "gid", "proxy",
            "mirrors", "createdAt"
        };
        foreach (var key in expected)
        {
            Assert.True(node.ContainsKey(key), $"TaskDetail 缺少键 {key}");
        }

        Assert.Equal("", node["error"]!.GetValue<string>());
        Assert.Equal("", node["gid"]!.GetValue<string>());
        Assert.Equal(@"C:\downloads\a.zip", node["destination"]!.GetValue<string>());
        Assert.Single(node["mirrors"]!.AsArray());
        // createdAt 是 ISO 8601。
        Assert.True(DateTimeOffset.TryParse(node["createdAt"]!.GetValue<string>(), out _));
    }

    [Fact]
    public void TaskDetail_CompletedAtOmittedWhenNull()
    {
        var node = Json(Call("TaskDetail", new DownloadTask()));
        Assert.False(node.ContainsKey("completedAt"));
        var done = new DownloadTask { CompletedAt = DateTimeOffset.UtcNow };
        var doneNode = Json(Call("TaskDetail", done));
        Assert.True(doneNode.ContainsKey("completedAt"));
    }

    // ---- 代理打码 ----

    [Fact]
    public void MaskProxy_HidesCredentials()
    {
        var masked = (string)Call("MaskProxy", "http://alice:secret@proxy.local:3128")!;
        Assert.Contains("***:***", masked);
        Assert.DoesNotContain("alice", masked);
        Assert.DoesNotContain("secret", masked);
    }

    [Fact]
    public void MaskProxy_PlainProxyUnchanged()
    {
        Assert.Equal("127.0.0.1:7890", Call("MaskProxy", "127.0.0.1:7890"));
        Assert.Equal("http://proxy.local:3128", Call("MaskProxy", "http://proxy.local:3128"));
    }

    [Fact]
    public void MaskProxy_BlankReturnsEmpty()
    {
        Assert.Equal("", Call("MaskProxy", ""));
        Assert.Equal("", Call("MaskProxy", null));
    }

    // ---- 协议判定 ----

    [Fact]
    public void IsTorrentProtocol_MatchesTorrentVariants()
    {
        Assert.True((bool)Call("IsTorrentProtocol", "torrent")!);
        Assert.True((bool)Call("IsTorrentProtocol", "bittorrent")!);
        Assert.True((bool)Call("IsTorrentProtocol", "magnet")!);
        Assert.False((bool)Call("IsTorrentProtocol", "https")!);
        Assert.False((bool)Call("IsTorrentProtocol", "")!);
    }

    [Fact]
    public void IsHttpUrl_OnlyHttpSchemes()
    {
        Assert.True((bool)Call("IsHttpUrl", "https://example.com/a")!);
        Assert.True((bool)Call("IsHttpUrl", "http://example.com/a")!);
        Assert.False((bool)Call("IsHttpUrl", "ftp://example.com/a")!);
        Assert.False((bool)Call("IsHttpUrl", "not a url")!);
        Assert.False((bool)Call("IsHttpUrl", "")!);
        Assert.False((bool)Call("IsHttpUrl", null)!);
    }

    // ---- yt-dlp 结果挑选 ----

    private static JsonObject BuildInfo(params (string Url, string? Ext, string? Direct)[] formats)
    {
        var info = new JsonObject();
        foreach (var f in formats)
        {
            if (f.Direct is not null)
            {
                info["directUrl"] = f.Direct;
            }
        }

        var array = new JsonArray();
        foreach (var f in formats)
        {
            if (f.Url is null)
            {
                continue;
            }

            var format = new JsonObject { ["url"] = f.Url };
            if (f.Ext is not null)
            {
                format["ext"] = f.Ext;
            }

            array.Add(format);
        }

        info["formats"] = array;
        return info;
    }

    [Fact]
    public void FirstPlayableUrl_DirectUrlWins()
    {
        var info = BuildInfo(
            ("http://a/1", "mkv", null),
            (null, null, "https://cdn.example/final.mp4"));
        Assert.Equal("https://cdn.example/final.mp4", Call("FirstPlayableUrl", info));
    }

    [Fact]
    public void FirstPlayableUrl_PrefersMp4()
    {
        var info = BuildInfo(("http://a/1.webm", "webm", null), ("http://a/2.mp4", "mp4", null));
        Assert.Equal("http://a/2.mp4", Call("FirstPlayableUrl", info));
    }

    [Fact]
    public void FirstPlayableUrl_FallsBackToFirstHttpUrl()
    {
        var info = BuildInfo(("http://a/1.mkv", "mkv", null), ("http://a/2.mkv", "mkv", null));
        Assert.Equal("http://a/1.mkv", Call("FirstPlayableUrl", info));
    }

    [Fact]
    public void FirstPlayableUrl_NoUsableFormatReturnsNull()
    {
        Assert.Null(Call("FirstPlayableUrl", BuildInfo()));
        Assert.Null(Call("FirstPlayableUrl", new JsonObject()));
        Assert.Null(Call("FirstPlayableUrl", null));
    }

    // ---- HTTP 解析原语 ----

    [Fact]
    public void FindHeaderEnd_LocatesDoubleCrlf()
    {
        var text = "GET /ping HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\nbody-after";
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        var end = (int)Call("FindHeaderEnd", bytes, bytes.Length)!;
        Assert.Equal(text.IndexOf("\r\n\r\n", StringComparison.Ordinal), end);
    }

    [Fact]
    public void FindHeaderEnd_MissingReturnsMinusOne()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("GET /ping HTTP/1.1\r\nHost: 127.0.0.1\r\n");
        Assert.Equal(-1, Call("FindHeaderEnd", bytes, bytes.Length));
    }

    // ---- 幂等键：所有返回 ok 的 REST POST（automation-contract.v1.md §2）----

    [Fact]
    public void IdempotencyKey_ExtractedForAllPostEndpoints()
    {
        var headers = new Dictionary<string, string> { ["Idempotency-Key"] = "  key-1  " };
        Assert.Equal("key-1", Call("GetIdempotencyKey", MakeRequest("POST", "/add", headers: headers)));
        Assert.Equal("key-1", Call("GetIdempotencyKey", MakeRequest("POST", "/browser/add", headers: headers)));
        Assert.Equal("key-1", Call("GetIdempotencyKey", MakeRequest("POST", "/pause", headers: headers)));

        Assert.Null(Call("GetIdempotencyKey", MakeRequest("GET", "/add", headers: headers)));
        Assert.Null(Call("GetIdempotencyKey", MakeRequest("POST", "/add")));
    }

    [Fact]
    public void Fingerprint_BindsMethodPathAndBody()
    {
        var a = Call("Fingerprint", MakeRequest("POST", "/add", body: System.Text.Encoding.UTF8.GetBytes("{\"url\":\"https://x/1\"}")));
        var same = Call("Fingerprint", MakeRequest("POST", "/add", body: System.Text.Encoding.UTF8.GetBytes("{\"url\":\"https://x/1\"}")));
        var otherBody = Call("Fingerprint", MakeRequest("POST", "/add", body: System.Text.Encoding.UTF8.GetBytes("{\"url\":\"https://x/2\"}")));
        var otherPath = Call("Fingerprint", MakeRequest("POST", "/browser/add", body: System.Text.Encoding.UTF8.GetBytes("{\"url\":\"https://x/1\"}")));
        var otherMethod = Call("Fingerprint", MakeRequest("PUT", "/add", body: System.Text.Encoding.UTF8.GetBytes("{\"url\":\"https://x/1\"}")));
        var expected = IdempotencyStore.Fingerprint("POST", "/add", System.Text.Encoding.UTF8.GetBytes("{\"url\":\"https://x/1\"}"));

        Assert.Equal(expected, a);
        Assert.Equal(a, same);
        Assert.NotEqual(a, otherBody);
        Assert.NotEqual(a, otherPath);
        Assert.NotEqual(a, otherMethod);
    }
}
