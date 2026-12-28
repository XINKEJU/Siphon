using System.Reflection;
using System.Text.Json.Nodes;

namespace Siphon.Core.Tests;

/// <summary>
/// 阶段 4：共享契约防漂移测试。直接读取 shared/contracts/ 下的 JSON 契约文件，
/// 断言 Windows 实现（TaskRecord / TaskStateContract / SidecarContract /
/// AutomationSchema / IdempotencyStore）与契约字段、规则逐条一致。
/// 契约文件变更后这些测试必须同步更新，防止实现悄悄漂移。
/// </summary>
public class SharedContractTests
{
    /// <summary>从仓库根定位 shared/contracts（测试 cwd 可能是 bin 子目录）。</summary>
    private static string ContractsDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "shared", "contracts")))
        {
            dir = dir.Parent;
        }

        if (dir is null)
        {
            throw new InvalidOperationException("找不到 shared/contracts 目录（请从仓库根运行测试）");
        }

        return Path.Combine(dir.FullName, "shared", "contracts");
    }

    private static JsonObject ReadContract(string fileName)
    {
        var path = Path.Combine(ContractsDir(), fileName);
        Assert.True(File.Exists(path), $"契约文件缺失：{path}");
        return JsonNode.Parse(File.ReadAllText(path)) as JsonObject
            ?? throw new InvalidOperationException($"契约文件不是 JSON 对象：{path}");
    }

    // ---- task-record.v1.json：required 字段必须全部可序列化 ----

    [Fact]
    public void TaskRecord_SerializesAllContractRequiredFields()
    {
        var contract = ReadContract("task-record.v1.json");
        var required = contract["required"]!.AsArray().Select(v => v!.GetValue<string>()).ToList();

        // 自定义 runner 的 Equal 对集合是引用比较，这里逐元素断言。
        var expectedRequired = new[] { "id", "name", "source", "destination", "proto", "state", "queueName", "downloaded", "total" };
        Assert.Equal(expectedRequired.Length, required.Count);
        foreach (var field in expectedRequired)
        {
            Assert.True(required.Contains(field), $"契约 required 包含 {field}");
        }

        // 用反射核对 TaskRecord 的 JsonPropertyName 覆盖全部 required 字段。
        var properties = typeof(TaskRecord).GetProperties()
            .Select(p => p.GetCustomAttribute<System.Text.Json.Serialization.JsonPropertyNameAttribute>()?.Name)
            .Where(name => name is not null)
            .ToHashSet();
        foreach (var field in required)
        {
            Assert.True(properties.Contains(field), $"TaskRecord 缺少契约字段 {field}");
        }
    }

    [Fact]
    public void TaskRecord_FromTask_ProducesContractFieldValues()
    {
        var task = new DownloadTask
        {
            Id = Guid.NewGuid(),
            Source = "https://example.com/a.zip",
            Name = "a.zip",
            Destination = @"C:\downloads\a.zip",
            Protocol = "https",
            State = DownloadState.Downloading,
            Queue = "Default",
            Downloaded = 100,
            Total = 200,
            WasActive = true,
            SpeedLimitBytes = 1024
        };

        var record = TaskRecord.FromTask(task);
        var json = System.Text.Json.JsonSerializer.SerializeToNode(record, Json.Options)!.AsObject();

        Assert.Equal("https", json["proto"]!.GetValue<string>());          // 不是 protocol
        Assert.Equal("Default", json["queueName"]!.GetValue<string>());    // 不是 queue
        Assert.Equal("active", json["state"]!.GetValue<string>());         // 六态持久化
        Assert.True(json["wasActive"]!.GetValue<bool>());
        Assert.Equal(1024, json["speedLimit"]!.GetValue<long>());
        Assert.Equal(100, json["downloaded"]!.GetValue<long>());
        Assert.Equal(200, json["total"]!.GetValue<long>());
    }

    // ---- state-machine.v1.md：六态持久化 + 五态投影 + 终态判定 ----

    [Fact]
    public void TaskStateContract_CoversSixPersistedStates()
    {
        var persisted = new[] { "pending", "active", "paused", "completed", "error", "removed" };
        foreach (var state in persisted)
        {
            Assert.Equal(state, TaskStateContract.ToPersisted(TaskStateContract.FromPersisted(state)));
        }
    }

    [Fact]
    public void TaskStateContract_UserProjection_FollowsContract()
    {
        Assert.Equal("queued", TaskStateContract.ToUserVisible(DownloadState.Queued));
        Assert.Equal("downloading", TaskStateContract.ToUserVisible(DownloadState.Downloading));
        Assert.Equal("stopped", TaskStateContract.ToUserVisible(DownloadState.Stopped));
        Assert.Equal("complete", TaskStateContract.ToUserVisible(DownloadState.Complete));
        Assert.Equal("error", TaskStateContract.ToUserVisible(DownloadState.Error));
        Assert.Equal("stopped", TaskStateContract.ToUserVisible(DownloadState.Removed));
    }

    [Fact]
    public void TaskStateContract_TerminalStates_MatchContract()
    {
        // removed 是吸收态，与 completed 一样是持久化终态；用户可见终态只有 complete。
        Assert.True(TaskStateContract.IsTerminal(DownloadState.Complete));
        Assert.True(TaskStateContract.IsTerminal(DownloadState.Removed));
        Assert.False(TaskStateContract.IsTerminal(DownloadState.Queued));
        Assert.False(TaskStateContract.IsTerminal(DownloadState.Downloading));
        Assert.False(TaskStateContract.IsTerminal(DownloadState.Stopped));
        Assert.False(TaskStateContract.IsTerminal(DownloadState.Error));

        Assert.True(TaskStateContract.IsUserTerminal(DownloadState.Complete));
        Assert.False(TaskStateContract.IsUserTerminal(DownloadState.Removed));
    }

    // ---- sidecar.v1.json：parts 为 [start, cursor, end] 且 end 含端点 ----

    [Fact]
    public void SidecarContract_WriteReadRoundtrip_PreservesInclusiveEnd()
    {
        var destination = Path.Combine(Path.GetTempPath(),
            "siphon-sidecar-tests", Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            SidecarContract.Write(destination, total: 1000,
                parts: [(0, 100, 199), (200, 250, 399)],
                etag: "\"abc\"", lastModified: "yesterday", resumeAttempts: 1, completed: false);

            var sidecar = SidecarContract.Read(destination);
            Assert.NotNull(sidecar);
            Assert.Equal(1000, sidecar.Total);
            Assert.Equal(2, sidecar.Parts.Count);
            Assert.Equal((0L, 100L, 199L), sidecar.Parts[0]);
            Assert.Equal((200L, 250L, 399L), sidecar.Parts[1]);
            Assert.Equal(100, sidecar.ContiguousLength()); // cursor + 1：end 含端点
            Assert.Equal("\"abc\"", sidecar.ETag);
            Assert.Equal(1, sidecar.ResumeAttempts);
        }
        finally
        {
            SidecarContract.Delete(destination);
        }
    }

    [Fact]
    public void SidecarContract_RejectsMalformedParts()
    {
        var destination = Path.Combine(Path.GetTempPath(),
            "siphon-sidecar-tests", Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            var path = SidecarContract.PathFor(destination);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            // cursor > end 违反契约 → 视为无续传状态。
            File.WriteAllText(path, """{"version":1,"total":100,"parts":[[0,50,10]]}""");
            Assert.Null(SidecarContract.Read(destination));

            // end >= total 违反契约 → null。
            File.WriteAllText(path, """{"version":1,"total":100,"parts":[[0,10,100]]}""");
            Assert.Null(SidecarContract.Read(destination));

            // 未知版本 → null。
            File.WriteAllText(path, """{"version":2,"total":100,"parts":[[0,10,99]]}""");
            Assert.Null(SidecarContract.Read(destination));
        }
        finally
        {
            SidecarContract.Delete(destination);
        }
    }

    // ---- automation-contract.v1.md：/schema 必须是 draft 2020-12 JSON Schema ----

    [Fact]
    public void AutomationSchema_FollowsDraft2020_12Shape()
    {
        var json = AutomationSchema.Document();

        Assert.Equal("https://json-schema.org/draft/2020-12/schema",
            json["$schema"]!.GetValue<string>());
        Assert.True(json.ContainsKey("acts"));
        Assert.True(json.ContainsKey("mcpTools"));
        Assert.True(json.ContainsKey("configKeys"));
        Assert.True(json.ContainsKey("conflictPolicies"));
        Assert.True(json.ContainsKey("definitions"));

        var acts = json["acts"]!.AsArray().Select(v => v!.GetValue<string>()).ToHashSet();
        foreach (var act in new[] { "pause", "resume", "start_queue", "stop_queue", "remove_completed" })
        {
            Assert.Contains(act, acts);
        }

        // mcpTools：与 MCP server 对齐，包含契约要求的 add_download / list_tasks。
        var mcpTools = json["mcpTools"]!.AsArray().Select(v => v!.GetValue<string>()).ToList();
        Assert.Contains("add_download", mcpTools);
        Assert.Contains("list_tasks", mcpTools);
        Assert.DoesNotContain("siphon_add_download", mcpTools); // 旧前缀名必须移除
    }

    // ---- automation-contract.v1.md：幂等指纹含 METHOD，缓存 256 条并持久化 ----

    [Fact]
    public void IdempotencyStore_FingerprintBindsMethod()
    {
        var body = System.Text.Encoding.UTF8.GetBytes("""{"url":"https://x/1"}""");
        var postAdd = IdempotencyStore.Fingerprint("POST", "/add", body);
        var postPause = IdempotencyStore.Fingerprint("POST", "/pause", body);
        var putAdd = IdempotencyStore.Fingerprint("PUT", "/add", body);

        Assert.NotEqual(postAdd, postPause); // path 参与
        Assert.NotEqual(postAdd, putAdd);    // METHOD 参与（契约 requestHash）
        Assert.Equal(postAdd, IdempotencyStore.Fingerprint("POST", "/add", body));
    }

    [Fact]
    public void IdempotencyStore_ReplayAndConflict_PersistedAcrossInstances()
    {
        var dir = Path.Combine(Path.GetTempPath(), "siphon-idempotency-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, IdempotencyStore.FileName);
        try
        {
            var store = new IdempotencyStore(file);
            var fingerprint = IdempotencyStore.Fingerprint("POST", "/add", "body1"u8.ToArray());
            store.Record("k1", fingerprint, "200 OK", """{"ok":true}""");

            // 命中重放
            var (kind, status, body) = new IdempotencyStore(file).Lookup("k1", fingerprint);
            Assert.Equal("Hit", kind);
            Assert.Equal("200 OK", status);

            // 同 key 不同指纹 → 冲突
            var (conflictKind, _, _) = new IdempotencyStore(file)
                .Lookup("k1", IdempotencyStore.Fingerprint("POST", "/add", "body2"u8.ToArray()));
            Assert.Equal("Conflict", conflictKind);

            // 未记录的 key → Miss
            Assert.Equal("Miss", new IdempotencyStore(file).Lookup("k2", fingerprint).Kind);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void IdempotencyStore_EvictsAt256Entries()
    {
        var store = new IdempotencyStore(null);
        for (var i = 0; i < IdempotencyStore.MaxEntries + 10; i++)
        {
            store.Record($"key-{i}", $"fp-{i}", "200 OK", """{"ok":true}""");
        }

        // 最老的条目被淘汰，最新 256 条保留。
        Assert.Equal("Hit", store.Lookup("key-265", "fp-265").Kind);
        Assert.Equal("Miss", store.Lookup("key-0", "fp-0").Kind);
    }
}
