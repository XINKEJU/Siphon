using System.Text.Json.Serialization;

namespace Siphon.Core;

/// <summary>
/// 跨平台 tasks.json 单行磁盘契约（shared/contracts/task-record.v1.json）。
/// 与内存 <see cref="DownloadTask"/> 刻意分离：磁盘 state 使用六态引擎名，
/// 而 REST/UI 使用五态投影；协议字段为 proto、队列字段为 queueName。
/// </summary>
public sealed class TaskRecord
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("destination")] public string Destination { get; set; } = "";
    [JsonPropertyName("proto")] public string Proto { get; set; } = "https";
    [JsonPropertyName("state")] public string State { get; set; } = "pending";
    [JsonPropertyName("queueName")] public string QueueName { get; set; } = "Default";
    [JsonPropertyName("downloaded")] public long Downloaded { get; set; }
    [JsonPropertyName("total")] public long Total { get; set; }
    [JsonPropertyName("uploaded")] public long? Uploaded { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("lastAttemptAt")] public DateTimeOffset? LastAttemptAt { get; set; }
    [JsonPropertyName("completedAt")] public DateTimeOffset? CompletedAt { get; set; }
    [JsonPropertyName("createdAt")] public DateTimeOffset? CreatedAt { get; set; }
    [JsonPropertyName("origin")] public string? Origin { get; set; }
    [JsonPropertyName("options")] public Dictionary<string, string>? Options { get; set; }
    [JsonPropertyName("checksum")] public string? Checksum { get; set; }
    [JsonPropertyName("mirrors")] public List<string>? Mirrors { get; set; }
    [JsonPropertyName("speedLimit")] public long? SpeedLimit { get; set; }
    [JsonPropertyName("priority")] public int? Priority { get; set; }
    [JsonPropertyName("category")] public string? Category { get; set; }
    [JsonPropertyName("note")] public string? Note { get; set; }
    [JsonPropertyName("wasActive")] public bool? WasActive { get; set; }

    // ---- Windows 扩展字段（契约 additionalProperties: true，跨端读器必须忽略未知字段）----
    [JsonPropertyName("etaSeconds")] public double? EtaSeconds { get; set; }
    [JsonPropertyName("peers")] public int Peers { get; set; }
    [JsonPropertyName("engine")] public string? Engine { get; set; }
    [JsonPropertyName("conflictPolicy")] public string? ConflictPolicy { get; set; }
    [JsonPropertyName("preferredEngine")] public string? PreferredEngine { get; set; }
    [JsonPropertyName("engineGid")] public string? EngineGid { get; set; }
    [JsonPropertyName("retryCount")] public int RetryCount { get; set; }
    [JsonPropertyName("proxy")] public string? Proxy { get; set; }
    [JsonPropertyName("ytDlpOptions")] public string? YtDlpOptions { get; set; }
    [JsonPropertyName("postData")] public string? PostData { get; set; }
    [JsonPropertyName("torrentFile")] public string? TorrentFile { get; set; }
    [JsonPropertyName("metalinkFile")] public string? MetalinkFile { get; set; }

    // ---- 旧版 Windows tasks.json 字段兼容读取 ----
    [JsonPropertyName("protocol")] public string? LegacyProtocol { get; set; }
    [JsonPropertyName("queue")] public string? LegacyQueue { get; set; }

    public static TaskRecord FromTask(DownloadTask task)
    {
        // 契约要求：私有窗口 Cookie 与 Authorization 不得落盘。
        Dictionary<string, string>? options = null;
        if (task.Headers.Count > 0)
        {
            options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in task.Headers)
            {
                if (key.Equals("cookie", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("authorization", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                options[key] = value;
            }

            if (options.Count == 0)
            {
                options = null;
            }
        }

        return new TaskRecord
        {
            Id = task.Id.ToString(),
            Name = task.Name,
            Source = task.Source,
            Destination = task.Destination,
            Proto = task.Protocol,
            State = TaskStateContract.ToPersisted(task.State),
            QueueName = task.Queue,
            Downloaded = task.Downloaded,
            Total = task.Total,
            Uploaded = task.Uploaded,
            Error = task.Error,
            LastAttemptAt = task.LastAttemptAt,
            CompletedAt = task.CompletedAt,
            CreatedAt = task.CreatedAt,
            Origin = task.Origin,
            Options = options,
            Checksum = task.Checksum,
            Mirrors = task.Mirrors.Count > 0 ? new List<string>(task.Mirrors) : null,
            SpeedLimit = task.SpeedLimitBytes > 0 ? task.SpeedLimitBytes : null,
            Priority = task.Priority,
            Category = task.Category,
            Note = task.Note,
            WasActive = task.WasActive,
            EtaSeconds = task.EtaSeconds,
            Peers = task.Peers,
            Engine = task.Engine,
            ConflictPolicy = task.ConflictPolicy,
            PreferredEngine = task.PreferredEngine,
            EngineGid = task.EngineGid,
            RetryCount = task.RetryCount,
            Proxy = task.Proxy,
            YtDlpOptions = task.YtDlpOptions,
            PostData = task.PostData,
            TorrentFile = task.TorrentFile,
            MetalinkFile = task.MetalinkFile
        };
    }

    public DownloadTask ToTask()
    {
        var task = new DownloadTask
        {
            Name = Name,
            Source = Source,
            Destination = Destination,
            Protocol = !string.IsNullOrWhiteSpace(Proto) ? Proto : (LegacyProtocol ?? "https"),
            State = TaskStateContract.FromPersisted(State),
            Queue = !string.IsNullOrWhiteSpace(QueueName) ? QueueName : (LegacyQueue ?? "Default"),
            Downloaded = Downloaded,
            Total = Total,
            Uploaded = Uploaded,
            Error = Error,
            LastAttemptAt = LastAttemptAt,
            CompletedAt = CompletedAt,
            CreatedAt = CreatedAt ?? DateTimeOffset.Now,
            Origin = Origin,
            Checksum = Checksum,
            Mirrors = Mirrors is { Count: > 0 } ? new List<string>(Mirrors) : new List<string>(),
            SpeedLimitBytes = SpeedLimit ?? 0,
            Priority = Priority ?? 0,
            Category = Category,
            Note = Note,
            WasActive = WasActive ?? false,
            EtaSeconds = EtaSeconds,
            Peers = Peers,
            Engine = Engine,
            ConflictPolicy = string.IsNullOrWhiteSpace(ConflictPolicy) ? "rename" : ConflictPolicy,
            PreferredEngine = PreferredEngine,
            EngineGid = EngineGid,
            RetryCount = RetryCount,
            Proxy = Proxy,
            YtDlpOptions = YtDlpOptions,
            PostData = PostData,
            TorrentFile = TorrentFile,
            MetalinkFile = MetalinkFile
        };

        if (Guid.TryParse(Id, out var id))
        {
            task.Id = id;
        }

        if (Options is { Count: > 0 })
        {
            foreach (var (key, value) in Options)
            {
                task.Headers[key] = value;
            }
        }

        return task;
    }
}

/// <summary>
/// 六态持久化与五态投影之间的唯一映射入口（shared/contracts/state-machine.v1.md）。
/// </summary>
public static class TaskStateContract
{
    public static string ToPersisted(DownloadState state) => state switch
    {
        DownloadState.Queued => "pending",
        DownloadState.Downloading => "active",
        DownloadState.Stopped => "paused",
        DownloadState.Complete => "completed",
        DownloadState.Error => "error",
        DownloadState.Removed => "removed",
        _ => "pending"
    };

    public static DownloadState FromPersisted(string? state) => state switch
    {
        // 兼容旧版 Windows tasks.json 的五态字符串与首字母大写枚举。
        "pending" or "queued" or "Queued" => DownloadState.Queued,
        "active" or "downloading" or "Downloading" => DownloadState.Downloading,
        "paused" or "stopped" or "Stopped" => DownloadState.Stopped,
        "completed" or "complete" or "Complete" => DownloadState.Complete,
        "error" or "Error" => DownloadState.Error,
        "removed" or "Removed" => DownloadState.Removed,
        _ => DownloadState.Queued
    };

    /// <summary>用户可见五态投影：removed 与 paused 同投影为 stopped。</summary>
    public static string ToUserVisible(DownloadState state) => state switch
    {
        DownloadState.Queued => "queued",
        DownloadState.Downloading => "downloading",
        DownloadState.Stopped or DownloadState.Removed => "stopped",
        DownloadState.Complete => "complete",
        DownloadState.Error => "error",
        _ => "unknown"
    };

    public static bool IsTerminal(DownloadState state)
        => state is DownloadState.Complete or DownloadState.Removed;

    public static bool IsUserTerminal(DownloadState state)
        => state == DownloadState.Complete;
}
