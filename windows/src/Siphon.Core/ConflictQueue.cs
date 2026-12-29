using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>G9：单个名称冲突的裁决选项。</summary>
public enum ConflictResolution
{
    Overwrite,
    Rename,
    Skip
}

/// <summary>G9：磁盘实况快照（ADR 0014 "disk is the truth"）。</summary>
public sealed record ConflictHit(
    string Directory,
    string Name,
    string Candidate,
    string ExistingPath,
    bool IsDirectory,
    long Size,
    DateTimeOffset ModifiedAt)
{
    public string ConflictPolicyFor(ConflictResolution resolution) => resolution switch
    {
        ConflictResolution.Overwrite => "overwrite",
        ConflictResolution.Skip => "skip",
        _ => "rename"
    };
}

/// <summary>
/// G9：按磁盘实况排队的名称冲突裁决队列。冲突逐条核对磁盘、逐个裁决，
/// 支持「应用到本次全部冲突」的全选策略；不改变既有 rename/overwrite/skip 默认行为。
/// </summary>
public sealed class ConflictQueue
{
    private readonly object _gate = new();
    private readonly List<ConflictHit> _pending = new();

    /// <summary>全选策略（null = 逐条询问）；只作用于当前一轮批量添加。</summary>
    public ConflictResolution? BulkPolicy { get; private set; }

    public IReadOnlyList<ConflictHit> Pending
    {
        get { lock (_gate) { return _pending.ToArray(); } }
    }

    /// <summary>检查磁盘实况：目标文件、残留分片或同名目录任一存在即视为冲突。</summary>
    public static ConflictHit? Inspect(string directory, string name)
    {
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var candidate = Path.Combine(directory, name);
        string? existing = null;
        bool isDirectory = false;
        if (File.Exists(candidate))
        {
            existing = candidate;
        }
        else if (File.Exists(candidate + NativeHttpEngine.PartSuffix))
        {
            existing = candidate + NativeHttpEngine.PartSuffix;
        }
        else if (File.Exists(candidate + ".siphon-seg-part"))
        {
            existing = candidate + ".siphon-seg-part";
        }
        else if (Directory.Exists(candidate))
        {
            existing = candidate;
            isDirectory = true;
        }

        if (existing is null)
        {
            return null;
        }

        try
        {
            var info = new FileInfo(existing);
            return new ConflictHit(directory, name, candidate, existing, isDirectory,
                isDirectory ? 0 : info.Length, info.LastWriteTimeUtc);
        }
        catch (Exception)
        {
            return new ConflictHit(directory, name, candidate, existing, isDirectory, 0, DateTimeOffset.UtcNow);
        }
    }

    /// <summary>仅当 policy 为 ask 且有磁盘冲突时入队并返回命中；否则返回 null。</summary>
    public ConflictHit? Enqueue(string directory, string name, string policy)
    {
        if (!string.Equals(policy, "ask", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var hit = Inspect(directory, name);
        if (hit is null)
        {
            return null;
        }

        lock (_gate)
        {
            _pending.Add(hit);
        }

        return hit;
    }

    /// <summary>取下一个待裁决冲突；若已有全选策略则直接返回无需 UI。</summary>
    public ConflictResolution? NextDecision()
    {
        lock (_gate)
        {
            if (BulkPolicy is { } bulk && _pending.Count > 0)
            {
                _pending.RemoveAt(0);
                return bulk;
            }

            return null;
        }
    }

    /// <summary>裁决队首冲突；applyToAll 记录全选策略并清空剩余队列。</summary>
    public void Decide(ConflictResolution resolution, bool applyToAll = false)
    {
        lock (_gate)
        {
            if (applyToAll)
            {
                BulkPolicy = resolution;
                _pending.Clear();
                return;
            }

            if (_pending.Count > 0)
            {
                _pending.RemoveAt(0);
            }
        }
    }

    public void ResetBulkPolicy()
    {
        lock (_gate)
        {
            BulkPolicy = null;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _pending.Clear();
            BulkPolicy = null;
        }
    }
}

/// <summary>feature conflict-check：G9 按磁盘实况预检冲突，供 CLI / 自动化使用。</summary>
public sealed class ConflictCheckService : IFeatureService
{
    public string Name => "conflict-check";
    public string Description => L10n.T("G9：按磁盘实况预检名称冲突，支持逐个裁决与全选策略");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var directory = FeatureResult.String(args, "directory") ?? "";
        var name = FeatureResult.String(args, "name") ?? "";
        var hit = ConflictQueue.Inspect(directory, name);
        if (hit is null)
        {
            return Task.FromResult(FeatureResult.Ok(node =>
            {
                node["conflict"] = false;
                node["candidate"] = Path.Combine(directory, name);
            }));
        }

        return Task.FromResult(FeatureResult.Ok(node =>
        {
            node["conflict"] = true;
            node["candidate"] = hit.Candidate;
            node["existing"] = hit.ExistingPath;
            node["size"] = hit.Size;
            node["isDirectory"] = hit.IsDirectory;
            node["modifiedAt"] = hit.ModifiedAt.ToString("O");
        }));
    }
}
