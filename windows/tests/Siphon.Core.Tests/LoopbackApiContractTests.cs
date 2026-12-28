using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Siphon.Core.Tests;

/// <summary>
/// P0 第三层·REST 契约：真实 LoopbackApiServer 起在本机回环端口上，
/// 用 HttpClient 逐条验证 /ping、鉴权、Host 防护、/schema 状态枚举、
/// /add→/tasks→/pause→/resume→/remove 的载荷形状与错误码、幂等重放语义。
/// 队列保持停止（QueueRunning=false），无网络出站。
/// </summary>
public class LoopbackApiContractTests
{
    private const string Token = "siphon-contract-test-token";

    private static readonly Lazy<(LoopbackApiServer Server, DownloadManager Manager)> Fixture = new(StartServer);

    private static (LoopbackApiServer, DownloadManager) StartServer()
    {
        Environment.SetEnvironmentVariable("SIPHON_LOCAL_API_TOKEN", Token, EnvironmentVariableTarget.Process);
        var root = Path.Combine(Path.GetTempPath(), "siphon-contract-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var config = new SiphonConfig
        {
            QueueRunning = false,
            GlobalConcurrent = 2,
            NotificationsEnabled = false,
            DownloadDirectory = Path.Combine(root, "downloads")
        };
        var manager = new DownloadManager(config, new TaskStore(Path.Combine(root, "tasks.json")));
        var port = FreePort();
        var server = new LoopbackApiServer(manager, port);
        server.Start();
        return (server, manager);
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static LoopbackApiServer Server => Fixture.Value.Server;
    private static DownloadManager Manager => Fixture.Value.Manager;
    private static string Base => $"http://127.0.0.1:{Server.Port}";

    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { BaseAddress = new Uri(Base) };
        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {Token}");
        return client;
    }

    private static readonly HttpClient AnonymousClient = new() { BaseAddress = new Uri(Base) };

    private static (int Status, JsonObject Body) Send(HttpClient client, string method, string path,
        string? json = null, string? idempotencyKey = null, string? hostOverride = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        if (hostOverride is not null)
        {
            request.Headers.Host = hostOverride;
        }

        using var response = client.SendAsync(request).GetAwaiter().GetResult();
        var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        var node = string.IsNullOrWhiteSpace(text) ? new JsonObject() : JsonNode.Parse(text)!.AsObject();
        return ((int)response.StatusCode, node);
    }

    private static string AddTask(string url)
    {
        var (status, body) = Send(Client, "POST", "/add", $"{{\"url\":\"{url}\"}}");
        Assert.Equal(200, status);
        Assert.True(body["ok"]!.GetValue<bool>());
        return body["id"]!.GetValue<string>();
    }

    private static string GetTaskState(string id)
    {
        var (status, body) = Send(Client, "GET", $"/tasks/{id}");
        Assert.Equal(200, status);
        return body["task"]!["state"]!.GetValue<string>();
    }

    // ---- 鉴权与 Host 防护 ----

    [Fact]
    public void Ping_NoAuthNeededReturnsOk()
    {
        var (status, body) = Send(AnonymousClient, "GET", "/ping");
        Assert.Equal(200, status);
        Assert.True(body["ok"]!.GetValue<bool>());
        Assert.Equal("Siphon", body["app"]!.GetValue<string>());
        Assert.True(body["version"]!.GetValue<string>().Length > 0);
        Assert.Equal(Server.Port, body["port"]!.GetValue<int>());
    }

    [Fact]
    public void Tasks_WithoutTokenIsUnauthorized()
    {
        var (status, body) = Send(AnonymousClient, "GET", "/tasks");
        Assert.Equal(401, status);
        Assert.False(body["ok"]!.GetValue<bool>());
        Assert.Equal("unauthorized", body["code"]!.GetValue<string>());
    }

    [Fact]
    public void Tasks_WrongTokenIsUnauthorized()
    {
        var (status, body) = Send(Client, "GET", "/tasks");
        Assert.Equal(200, status); // 正确令牌畅通
        Assert.True(body["ok"]!.GetValue<bool>());

        using var request = new HttpRequestMessage(HttpMethod.Get, "/tasks");
        request.Headers.Add("Authorization", "Bearer wrong-token");
        using var response = AnonymousClient.SendAsync(request).GetAwaiter().GetResult();
        Assert.Equal(401, (int)response.StatusCode);
    }

    [Fact]
    public void ForeignHost_IsRejectedAsInvalidHost()
    {
        // DNS rebinding 防护：非 127.0.0.1 的 Host 直接 403。
        var (status, body) = Send(AnonymousClient, "GET", "/ping", hostOverride: "evil.example.com");
        Assert.Equal(403, status);
        Assert.Equal("invalid_host", body["code"]!.GetValue<string>());
    }

    // ---- /schema：五态枚举与端点清单 ----

    [Fact]
    public void Schema_StatesMatchContractAndEndpointsListed()
    {
        var (status, body) = Send(Client, "GET", "/schema");
        Assert.Equal(200, status);
        Assert.True(body["ok"]!.GetValue<bool>());
        Assert.Equal("1.0.0", body["version"]!.GetValue<string>());
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", body["$schema"]!.GetValue<string>());
        Assert.True(body["acts"]!.AsArray().Count > 0);
        Assert.Equal(8, body["mcpTools"]!.AsArray().Count);
        Assert.Contains("download_video", body["mcpTools"]!.AsArray().Select(v => v!.GetValue<string>()));
        Assert.True(body["conflictPolicies"]!.AsArray().Count > 0);
        Assert.NotNull(body["definitions"]);

        var schema = body["schema"]!.AsObject();
        var states = schema["states"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Equal("queued,downloading,stopped,complete,error", string.Join(",", states));

        var endpoints = schema["endpoints"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Contains("GET /ping", endpoints);
        Assert.Contains("GET /tasks", endpoints);
        Assert.Contains("POST /add", endpoints);
        Assert.Contains("POST /pause", endpoints);
        Assert.Contains("POST /resume", endpoints);
        Assert.Contains("POST /remove", endpoints);
        Assert.Contains("GET /events", endpoints);
    }

    // ---- /add：任务创建 ----

    [Fact]
    public void Add_ReturnsTaskIdAndCount()
    {
        var url = $"https://contract.example/{Guid.NewGuid():N}.zip";
        var id = AddTask(url);
        Assert.True(Guid.TryParse(id, out _));
    }

    [Fact]
    public void Add_MissingUrlIsInvalidParams()
    {
        var (status, body) = Send(Client, "POST", "/add", "{}");
        Assert.Equal(400, status);
        Assert.Equal("invalid_params", body["code"]!.GetValue<string>());
    }

    [Fact]
    public void Add_MultipleUrlsReturnsAllIds()
    {
        var (status, body) = Send(Client, "POST", "/add",
            "{\"urls\":[\"https://contract.example/m1.zip\",\"https://contract.example/m2.zip\"]}");
        Assert.Equal(200, status);
        Assert.Equal(2, body["count"]!.GetValue<int>());
        Assert.Equal(2, body["ids"]!.AsArray().Count);
    }

    // ---- /tasks/{id}：详情形状 ----

    [Fact]
    public void TaskDetail_HasContractShape()
    {
        var url = $"https://contract.example/detail-{Guid.NewGuid():N}.zip";
        var id = AddTask(url);
        var (status, body) = Send(Client, "GET", $"/tasks/{id}");
        Assert.Equal(200, status);
        var task = body["task"]!.AsObject();
        Assert.Equal(id, task["id"]!.GetValue<string>());
        Assert.Equal(url, task["url"]!.GetValue<string>());
        Assert.Equal("queued", task["state"]!.GetValue<string>());
        Assert.Equal("Default", task["queue"]!.GetValue<string>());
        Assert.Contains("detail-", task["name"]!.GetValue<string>());
        Assert.True(task["destination"]!.GetValue<string>().Length > 0);
        Assert.Equal("", task["proxy"]!.GetValue<string>());
        Assert.True(DateTimeOffset.TryParse(task["createdAt"]!.GetValue<string>(), out _));
    }

    [Fact]
    public void TaskDetail_UnknownIdIsNotFound()
    {
        var (status, body) = Send(Client, "GET", $"/tasks/{Guid.NewGuid()}");
        Assert.Equal(404, status);
        Assert.Equal("not_found", body["code"]!.GetValue<string>());
    }

    // ---- /tasks：摘要形状与过滤 ----

    [Fact]
    public void TaskSummary_HasContractShapeAndStateFilterWorks()
    {
        var url = $"https://contract.example/list-{Guid.NewGuid():N}.zip";
        var id = AddTask(url);

        var (status, body) = Send(Client, "GET", "/tasks");
        Assert.Equal(200, status);
        Assert.True(body["ok"]!.GetValue<bool>());
        var list = body["tasks"]!.AsArray();
        Assert.True(list.Count > 0);
        var summary = list[0]!.AsObject();
        // etaSeconds 仅在速度已知（ETA 非空）时出现，未知时省略。
        foreach (var key in new[] { "id", "name", "url", "state", "priority", "downloaded", "total", "speed", "queue" })
        {
            Assert.True(summary.ContainsKey(key), $"TaskSummary 缺少键 {key}");
        }

        var mine = list.Select(n => n!.AsObject())
            .Single(t => t["url"]!.GetValue<string>() == url);
        Assert.Equal(id, mine["id"]!.GetValue<string>());
        Assert.Equal("queued", mine["state"]!.GetValue<string>());

        var (_, queued) = Send(Client, "GET", "/tasks?state=queued");
        Assert.True(queued["tasks"]!.AsArray().Any(t => t!.AsObject()["id"]!.GetValue<string>() == id));
        var (_, complete) = Send(Client, "GET", "/tasks?state=complete");
        Assert.False(complete["tasks"]!.AsArray().Any(t => t!.AsObject()["id"]!.GetValue<string>() == id));
    }

    // ---- pause / resume / remove：状态迁移走 REST ----

    [Fact]
    public void PauseResumeRemove_TransitionsOverRest()
    {
        var id = AddTask($"https://contract.example/lifecycle-{Guid.NewGuid():N}.zip");

        var (pauseStatus, pauseBody) = Send(Client, "POST", "/pause", $"{{\"id\":\"{id}\"}}");
        Assert.Equal(200, pauseStatus);
        Assert.True(pauseBody["ok"]!.GetValue<bool>());
        Assert.Equal("stopped", GetTaskState(id));

        var (resumeStatus, _) = Send(Client, "POST", "/resume", $"{{\"id\":\"{id}\"}}");
        Assert.Equal(200, resumeStatus);
        Assert.Equal("queued", GetTaskState(id));

        var (removeStatus, _) = Send(Client, "POST", "/remove", $"{{\"id\":\"{id}\"}}");
        Assert.Equal(200, removeStatus);
        var (goneStatus, goneBody) = Send(Client, "GET", $"/tasks/{id}");
        Assert.Equal(404, goneStatus);
        Assert.Equal("not_found", goneBody["code"]!.GetValue<string>());
    }

    [Fact]
    public void Pause_MissingIdIsInvalidParams()
    {
        var (status, body) = Send(Client, "POST", "/pause", "{}");
        Assert.Equal(400, status);
        Assert.Equal("invalid_params", body["code"]!.GetValue<string>());
    }

    // ---- 幂等：同键同体重放、同键异体 409 ----

    [Fact]
    public void Idempotency_SameKeySameBodyReplaysWithoutDuplicate()
    {
        var url = $"https://contract.example/idem-{Guid.NewGuid():N}.zip";
        var json = $"{{\"url\":\"{url}\"}}";
        var key = Guid.NewGuid().ToString("N");

        var (firstStatus, firstBody) = Send(Client, "POST", "/add", json, idempotencyKey: key);
        var (secondStatus, secondBody) = Send(Client, "POST", "/add", json, idempotencyKey: key);

        Assert.Equal(200, firstStatus);
        Assert.Equal(firstStatus, secondStatus);
        Assert.Equal(firstBody.ToJsonString(), secondBody.ToJsonString());

        // 只创建了一个任务。
        var (_, tasks) = Send(Client, "GET", "/tasks");
        var matches = tasks["tasks"]!.AsArray()
            .Count(t => t!.AsObject()["url"]!.GetValue<string>() == url);
        Assert.Equal(1, matches);
    }

    [Fact]
    public void Idempotency_SameKeyDifferentBodyConflicts()
    {
        var key = Guid.NewGuid().ToString("N");
        var (_, _) = Send(Client, "POST", "/add", "{\"url\":\"https://contract.example/c1.zip\"}", idempotencyKey: key);
        var (status, body) = Send(Client, "POST", "/add", "{\"url\":\"https://contract.example/c2.zip\"}", idempotencyKey: key);
        Assert.Equal(409, status);
        Assert.Equal("idempotency_conflict", body["code"]!.GetValue<string>());
    }

    // ---- 未知路由 ----

    [Fact]
    public void UnknownRoute_IsNotFound()
    {
        var (status, body) = Send(Client, "GET", "/definitely-not-a-route");
        Assert.Equal(404, status);
        Assert.Equal("not_found", body["code"]!.GetValue<string>());
        Assert.True(body["ok"]!.GetValue<bool>() == false);
    }
}
