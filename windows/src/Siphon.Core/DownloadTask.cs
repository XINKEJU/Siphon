using System.Text.Json;

namespace Siphon.Core;

/// <summary>下载任务五态。与 macOS 版 queued/downloading/stopped/complete/error 对齐。</summary>
public enum DownloadState
{
    Queued,
    Downloading,
    Stopped,
    Complete,
    Error
}

/// <summary>
/// 一条下载任务。属性直接映射到 tasks.json 与本地 REST API，
/// 引擎只更新数值字段，调度与持久化由 <see cref="DownloadManager"/> 负责。
/// </summary>
public sealed class DownloadTask
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>界面显示名（默认取 URL 最后一段）。</summary>
    public string Name { get; set; } = "";

    /// <summary>原始 URL / magnet / torrent 文件路径。</summary>
    public string Source { get; set; } = "";

    /// <summary>最终落盘完整路径。</summary>
    public string Destination { get; set; } = "";

    /// <summary>协议标识：http / https / magnet / torrent / metalink。</summary>
    public string Protocol { get; set; } = "https";

    public DownloadState State { get; set; } = DownloadState.Queued;

    public long Downloaded { get; set; }

    public long Total { get; set; }

    /// <summary>由调度器定期采样得到的瞬时速度（字节/秒）。</summary>
    public double Speed { get; set; }

    /// <summary>aria2 报告的连接数 / 做种数；原生引擎为 0。</summary>
    public int Peers { get; set; }

    public string Queue { get; set; } = "Default";

    public int Priority { get; set; }

    public string? Error { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    public DateTimeOffset? CompletedAt { get; set; }

    public DateTimeOffset? LastAttemptAt { get; set; }

    /// <summary>"algorithm:hex" 或裸十六进制（默认 SHA-256）。</summary>
    public string? Checksum { get; set; }

    public string? Note { get; set; }

    public string? Category { get; set; }

    /// <summary>浏览器扩展附加的 Cookie / Referer / User-Agent 等请求头。</summary>
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>本地 .torrent 文件路径（添加种子时落盘，重启后 aria2 仍可读取）。</summary>
    public string? TorrentFile { get; set; }

    /// <summary>当前使用的引擎名（native / aria2），仅用于展示与诊断。</summary>
    public string? Engine { get; set; }

    /// <summary>用户在添加时强制指定的引擎（native / aria2）；为空表示自动路由。</summary>
    public string? PreferredEngine { get; set; }

    /// <summary>aria2 GID；运行期缓存，不写入 tasks.json。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? EngineGid { get; set; }

    public bool IsComplete => State == DownloadState.Complete;

    public double ProgressPercent => Total > 0
        ? Math.Clamp(Downloaded * 100d / Total, 0, 100)
        : State == DownloadState.Complete ? 100 : 0;

    public DownloadTask Clone() => new()
    {
        Id = Id,
        Name = Name,
        Source = Source,
        Destination = Destination,
        Protocol = Protocol,
        State = State,
        Downloaded = Downloaded,
        Total = Total,
        Speed = Speed,
        Peers = Peers,
        Queue = Queue,
        Priority = Priority,
        Error = Error,
        CreatedAt = CreatedAt,
        CompletedAt = CompletedAt,
        LastAttemptAt = LastAttemptAt,
        Checksum = Checksum,
        Note = Note,
        Category = Category,
        Headers = new Dictionary<string, string>(Headers, StringComparer.OrdinalIgnoreCase),
        TorrentFile = TorrentFile,
        Engine = Engine,
        PreferredEngine = PreferredEngine,
        EngineGid = EngineGid
    };
}

/// <summary>添加任务时的可选参数。</summary>
public sealed class AddOptions
{
    public string? Name { get; set; }
    public string? Directory { get; set; }
    public string? Category { get; set; }
    public string? Queue { get; set; }
    public bool Later { get; set; }
    public string? Checksum { get; set; }
    public string? Note { get; set; }
    public int Priority { get; set; }
    public Dictionary<string, string>? Headers { get; set; }

    /// <summary>强制指定引擎（native / aria2）；为空时按协议自动选择。</summary>
    public string? Engine { get; set; }
}

/// <summary>全局配置，持久化到 %LOCALAPPDATA%\Siphon\config.json。</summary>
public sealed class SiphonConfig
{
    public int GlobalConcurrent { get; set; } = 4;
    public string SpeedLimit { get; set; } = "";
    public string DownloadDirectory { get; set; } = SiphonPaths.DefaultDownloadDirectory;
    public string ConflictPolicy { get; set; } = "rename";
    public bool QueueRunning { get; set; } = true;

    public static SiphonConfig Load()
    {
        try
        {
            if (File.Exists(SiphonPaths.ConfigFile))
            {
                var text = File.ReadAllText(SiphonPaths.ConfigFile);
                var loaded = JsonSerializer.Deserialize<SiphonConfig>(text, Json.Options);
                if (loaded is not null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.DownloadDirectory))
                    {
                        loaded.DownloadDirectory = SiphonPaths.DefaultDownloadDirectory;
                    }

                    loaded.GlobalConcurrent = Math.Clamp(loaded.GlobalConcurrent, 1, 32);
                    return loaded;
                }
            }
        }
        catch
        {
            // 配置损坏时回落到默认值，不影响任务列表恢复。
        }

        return new SiphonConfig();
    }

    public void Save()
    {
        try
        {
            SiphonPaths.EnsureCreated();
            var temp = SiphonPaths.ConfigFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Json.Options));
            File.Move(temp, SiphonPaths.ConfigFile, overwrite: true);
        }
        catch
        {
            // 配置写入失败不应中断下载。
        }
    }
}