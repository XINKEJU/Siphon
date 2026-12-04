using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>
/// 下载调度器：任务表、并发队列、暂停/恢复、速度采样与持久化。
/// UI、REST 网关、CLI 都通过它操作同一份任务状态。
/// </summary>
public sealed class DownloadManager : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, DownloadTask> _tasks = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _running = new();
    private readonly Dictionary<Guid, long> _lastBytes = new();
    private readonly HashSet<Guid> _removed = new();
    private readonly TaskStore _store;
    private readonly NativeHttpEngine _native;
    private readonly Aria2Bootstrap _aria2Bootstrap;
    private readonly Aria2Engine _aria2;
    private readonly EngineRouter _router;
    private readonly Timer _ticker;

    private DateTime _lastTick = DateTime.UtcNow;
    private DateTime _lastSave = DateTime.UtcNow;
    private bool _dirty;
    private int _lastActiveCount;
    private bool _disposed;

    public DownloadManager(
        SiphonConfig? config = null,
        TaskStore? store = null,
        Aria2Bootstrap? aria2Bootstrap = null)
    {
        Config = config ?? SiphonConfig.Load();
        _store = store ?? new TaskStore();
        _native = new NativeHttpEngine();
        _aria2Bootstrap = aria2Bootstrap ?? new Aria2Bootstrap();
        _aria2Bootstrap.MaxOverallDownloadLimitBytes = SiphonConfig.ParseSpeedLimit(Config.SpeedLimit);
        _aria2 = new Aria2Engine(_aria2Bootstrap);
        _router = new EngineRouter(_native, _aria2);
        _ticker = new Timer(_ => Tick(), null, 500, 500);
    }

    /// <summary>任务发生变化（新增、状态、进度）。可能来自任意线程，UI 需要封送到主线程。</summary>
    public event EventHandler? Changed;

    public SiphonConfig Config { get; }

    public bool QueueRunning
    {
        get
        {
            lock (_gate)
            {
                return Config.QueueRunning;
            }
        }
    }

    public void Initialize()
    {
        SiphonPaths.EnsureCreated();
        var loaded = _store.Load();
        lock (_gate)
        {
            foreach (var task in loaded)
            {
                _tasks[task.Id] = task;
                _lastBytes[task.Id] = task.Downloaded;
            }
        }

        RaiseChanged();
        Schedule();
    }

    public IReadOnlyList<DownloadTask> GetSnapshot()
    {
        lock (_gate)
        {
            return _tasks.Values
                .OrderBy(t => t.CreatedAt)
                .Select(t => t.Clone())
                .ToList();
        }
    }

    public DownloadTask? Find(Guid id)
    {
        lock (_gate)
        {
            return _tasks.TryGetValue(id, out var task) ? task.Clone() : null;
        }
    }

    public DownloadTask Add(string url, AddOptions? options = null)
    {
        options ??= new AddOptions();
        var source = (url ?? "").Trim();
        if (source.Length == 0)
        {
            throw new ArgumentException("缺少 URL", nameof(url));
        }

        var protocol = TaskNaming.DetectProtocol(source);
        if (protocol == "ed2k")
        {
            // aria2 不支持 eD2K；Windows 版尚未实现对应引擎，明确拒绝而不是静默失败。
            throw new NotSupportedException("eD2K 链接尚未在 Windows 版实现（aria2 不支持该协议）。");
        }

        var directory = ExpandDirectory(options.Directory) ?? Config.DownloadDirectory;
        var name = TaskNaming.SanitizeFileName(
            string.IsNullOrWhiteSpace(options.Name) ? TaskNaming.InferName(source) : options.Name.Trim());
        var policy = NormalizeConflictPolicy(Config.ConflictPolicy);
        var destination = ResolveDestination(directory, name, policy);

        var task = new DownloadTask
        {
            Name = name,
            Source = SanitizeText(source),
            Destination = destination,
            Protocol = protocol,
            Queue = string.IsNullOrWhiteSpace(options.Queue) ? "Default" : options.Queue.Trim(),
            Priority = options.Priority,
            Category = options.Category,
            Checksum = string.IsNullOrWhiteSpace(options.Checksum) ? null : options.Checksum.Trim(),
            Note = options.Note,
            PreferredEngine = options.Engine,
            ConflictPolicy = policy,
            SpeedLimitBytes = SiphonConfig.ParseSpeedLimit(Config.SpeedLimit),
            Headers = SanitizeHeaders(options.Headers)
        };

        AddTaskInternal(task, options.Later);
        return task.Clone();
    }

    /// <summary>添加 .torrent 文件：内容落到任务目录，aria2 通过 addTorrent 接管。</summary>
    public DownloadTask AddTorrent(byte[] torrent, string fileName, AddOptions? options = null)
    {
        if (torrent.Length == 0)
        {
            throw new ArgumentException("种子文件为空", nameof(torrent));
        }

        options ??= new AddOptions();
        SiphonPaths.EnsureCreated();

        var taskId = Guid.NewGuid();
        var torrentPath = Path.Combine(SiphonPaths.TorrentDir, $"{taskId:N}.torrent");
        File.WriteAllBytes(torrentPath, torrent);

        var directory = ExpandDirectory(options.Directory) ?? Config.DownloadDirectory;
        var rawName = string.IsNullOrWhiteSpace(options.Name)
            ? Path.GetFileNameWithoutExtension(fileName)
            : options.Name.Trim();
        if (string.IsNullOrWhiteSpace(rawName))
        {
            rawName = "torrent-download";
        }

        var name = TaskNaming.SanitizeFileName(rawName);
        var policy = NormalizeConflictPolicy(Config.ConflictPolicy);
        var destination = ResolveDestination(directory, name, policy);

        var task = new DownloadTask
        {
            Id = taskId,
            Name = name,
            Source = $"torrent:{TaskNaming.SanitizeFileName(fileName)}",
            Destination = destination,
            Protocol = "torrent",
            Queue = string.IsNullOrWhiteSpace(options.Queue) ? "Default" : options.Queue.Trim(),
            Priority = options.Priority,
            Category = options.Category,
            Note = options.Note,
            PreferredEngine = "aria2",
            ConflictPolicy = policy,
            SpeedLimitBytes = SiphonConfig.ParseSpeedLimit(Config.SpeedLimit),
            TorrentFile = torrentPath,
            Headers = SanitizeHeaders(options.Headers)
        };

        AddTaskInternal(task, options.Later);
        return task.Clone();
    }

    private void AddTaskInternal(DownloadTask task, bool later)
    {
        lock (_gate)
        {
            _tasks[task.Id] = task;
            _lastBytes[task.Id] = task.Downloaded;
            _dirty = true;
        }

        SaveNow();
        RaiseChanged();

        if (!later && Config.QueueRunning)
        {
            Schedule();
        }
    }

    public void Pause(Guid id)
    {
        CancellationTokenSource? cts = null;
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var task))
            {
                return;
            }

            if (_running.TryGetValue(id, out cts))
            {
                task.State = DownloadState.Stopped;
                task.Speed = 0;
                _dirty = true;
            }
            else if (task.State is DownloadState.Queued or DownloadState.Downloading)
            {
                task.State = DownloadState.Stopped;
                task.Speed = 0;
                _dirty = true;
            }
        }

        cts?.Cancel();
        RaiseChanged();
        SaveSoon();
    }

    public void Resume(Guid id)
    {
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var task) || task.State == DownloadState.Complete)
            {
                return;
            }

            task.State = DownloadState.Queued;
            task.Error = null;
            _dirty = true;
        }

        RaiseChanged();
        Schedule();
    }

    public void Remove(Guid id)
    {
        CancellationTokenSource? cts = null;
        string? gid = null;
        lock (_gate)
        {
            if (!_tasks.Remove(id, out var task))
            {
                return;
            }

            _lastBytes.Remove(id);
            if (_running.Remove(id, out cts))
            {
                // 只有仍在运行的引擎需要靠这个集合避免“取消后又被写成完成/错误”。
                _removed.Add(id);
                cts.Cancel();
            }

            gid = task.EngineGid;
            task.EngineGid = null;
            _dirty = true;
        }

        cts?.Cancel();
        if (!string.IsNullOrWhiteSpace(gid))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    if (_aria2Bootstrap.Client is { } client)
                    {
                        await client.RemoveAsync(gid).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // aria2 已停止。
                }
            });
        }

        SaveNow();
        RaiseChanged();
        Schedule();
    }

    public void PauseAll()
    {
        List<CancellationTokenSource> toCancel = new();
        lock (_gate)
        {
            foreach (var task in _tasks.Values)
            {
                if (task.State is DownloadState.Queued or DownloadState.Downloading)
                {
                    task.State = DownloadState.Stopped;
                    task.Speed = 0;
                    _dirty = true;
                }

                if (_running.TryGetValue(task.Id, out var cts))
                {
                    toCancel.Add(cts);
                }
            }
        }

        foreach (var cts in toCancel)
        {
            cts.Cancel();
        }

        RaiseChanged();
        SaveSoon();
    }

    public void ResumeAll()
    {
        lock (_gate)
        {
            foreach (var task in _tasks.Values)
            {
                if (task.State is DownloadState.Stopped or DownloadState.Error)
                {
                    task.State = DownloadState.Queued;
                    task.Error = null;
                    _dirty = true;
                }
            }
        }

        RaiseChanged();
        Schedule();
    }

    public int RemoveCompleted()
    {
        List<Guid> completed;
        lock (_gate)
        {
            completed = _tasks.Values
                .Where(t => t.State == DownloadState.Complete)
                .Select(t => t.Id)
                .ToList();
        }

        foreach (var id in completed)
        {
            Remove(id);
        }

        return completed.Count;
    }

    public void SetPriority(Guid id, int priority)
    {
        lock (_gate)
        {
            if (_tasks.TryGetValue(id, out var task))
            {
                task.Priority = priority;
                _dirty = true;
            }
        }

        RaiseChanged();
        SaveSoon();
        Schedule();
    }

    public void StartQueue()
    {
        lock (_gate)
        {
            Config.QueueRunning = true;
            Config.Save();
        }

        RaiseChanged();
        Schedule();
    }

    public void StopQueue()
    {
        lock (_gate)
        {
            Config.QueueRunning = false;
            Config.Save();
        }

        PauseAll();
    }

    public void SetGlobalConcurrent(int value)
    {
        lock (_gate)
        {
            Config.GlobalConcurrent = Math.Clamp(value, 1, 32);
            Config.Save();
        }

        RaiseChanged();
        Schedule();
    }

    public void SetSpeedLimit(string limit)
    {
        long bytes;
        lock (_gate)
        {
            Config.SpeedLimit = limit ?? "";
            Config.Save();
            bytes = SiphonConfig.ParseSpeedLimit(Config.SpeedLimit);

            // 运行中的原生下载每读一块都会重新读取该值，因此可以即时生效。
            foreach (var task in _tasks.Values)
            {
                task.SpeedLimitBytes = bytes;
            }
        }

        _aria2Bootstrap.MaxOverallDownloadLimitBytes = bytes;
        if (_aria2Bootstrap.Client is { } client)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await client.ChangeGlobalOptionAsync(
                        new Dictionary<string, string> { ["max-overall-download-limit"] = bytes.ToString() },
                        timeout.Token).ConfigureAwait(false);
                }
                catch
                {
                    // aria2 未运行或正在退出；下次启动会带上新参数。
                }
            });
        }

        RaiseChanged();
    }

    public void SetDownloadDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        lock (_gate)
        {
            Config.DownloadDirectory = ExpandDirectory(directory) ?? Config.DownloadDirectory;
            Config.Save();
        }

        RaiseChanged();
    }

    public void SetConflictPolicy(string policy)
    {
        if (string.IsNullOrWhiteSpace(policy))
        {
            return;
        }

        lock (_gate)
        {
            Config.ConflictPolicy = policy;
            Config.Save();
        }

        RaiseChanged();
    }

    /// <summary>队列名（P0 只有 Default，但保留 rest/CLI 的完整形状）。</summary>
    public IReadOnlyList<string> GetQueues()
    {
        lock (_gate)
        {
            return _tasks.Values.Select(t => t.Queue).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public (int Downloading, double TotalSpeed, int Waiting) GetTotals()
    {
        lock (_gate)
        {
            var active = _tasks.Values.Count(t => t.State == DownloadState.Downloading);
            var waiting = _tasks.Values.Count(t => t.State is DownloadState.Queued or DownloadState.Stopped);
            var speed = _tasks.Values.Where(t => t.State == DownloadState.Downloading).Sum(t => t.Speed);
            return (active, speed, waiting);
        }
    }

    public void SaveNow()
    {
        List<DownloadTask> snapshot;
        lock (_gate)
        {
            snapshot = _tasks.Values.ToList();
            _dirty = false;
            _lastSave = DateTime.UtcNow;
        }

        _store.Save(snapshot);
    }

    private void SaveSoon()
    {
        lock (_gate)
        {
            _dirty = true;
        }
    }

    private void Schedule()
    {
        List<DownloadTask> toStart = new();
        lock (_gate)
        {
            if (!Config.QueueRunning)
            {
                return;
            }

            var runningCount = _running.Count;
            var capacity = Config.GlobalConcurrent - runningCount;
            if (capacity <= 0)
            {
                return;
            }

            var candidates = _tasks.Values
                .Where(t => t.State == DownloadState.Queued && !_running.ContainsKey(t.Id))
                .OrderByDescending(t => t.Priority)
                .ThenBy(t => t.CreatedAt)
                .Take(capacity)
                .ToList();

            foreach (var task in candidates)
            {
                var cts = new CancellationTokenSource();
                _running[task.Id] = cts;
                task.State = DownloadState.Downloading;
                task.LastAttemptAt = DateTimeOffset.Now;
                task.Error = null;
                task.Speed = 0;
                task.SpeedLimitBytes = SiphonConfig.ParseSpeedLimit(Config.SpeedLimit);
                _lastBytes[task.Id] = task.Downloaded;
                _dirty = true;
                toStart.Add(task);
            }
        }

        foreach (var task in toStart)
        {
            _ = Task.Run(() => RunTaskAsync(task));
        }

        if (toStart.Count > 0)
        {
            RaiseChanged();
        }
    }

    private async Task RunTaskAsync(DownloadTask task)
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (!_running.TryGetValue(task.Id, out cts))
            {
                return;
            }
        }

        var token = cts.Token;

        try
        {
            var engine = _router.Resolve(task, task.PreferredEngine);
            lock (_gate)
            {
                task.Engine = engine.Name;
            }

            var progress = new ActionProgress(sample =>
            {
                lock (_gate)
                {
                    if (_removed.Contains(task.Id))
                    {
                        return;
                    }

                    task.Downloaded = sample.Downloaded;
                    if (sample.Total > 0)
                    {
                        task.Total = sample.Total;
                    }

                    if (sample.Speed > 0)
                    {
                        task.Speed = sample.Speed;
                    }

                    task.Peers = sample.Peers;
                }
            });

            await engine.RunAsync(task, progress, token).ConfigureAwait(false);

            lock (_gate)
            {
                if (_removed.Contains(task.Id))
                {
                    return;
                }

                task.State = DownloadState.Complete;
                task.CompletedAt = DateTimeOffset.Now;
                task.Speed = 0;
                task.Peers = 0;
                task.Error = null;
                if (task.Total > 0)
                {
                    task.Downloaded = task.Total;
                }

                // 保留 aria2 GID：已完成种子仍可通过 torrent-info 查询文件列表。
                _lastBytes[task.Id] = task.Downloaded;
                _dirty = true;
            }
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                if (!_removed.Contains(task.Id) && task.State == DownloadState.Downloading)
                {
                    task.State = DownloadState.Stopped;
                }

                task.Speed = 0;
                _dirty = true;
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (!_removed.Contains(task.Id))
                {
                    task.State = DownloadState.Error;
                    task.Error = ex.Message;
                }

                task.Speed = 0;
                _dirty = true;
            }
        }
        finally
        {
            lock (_gate)
            {
                _running.Remove(task.Id);
                _removed.Remove(task.Id);
            }

            RaiseChanged();
            SaveSoon();
            Schedule();
        }
    }

    private void Tick()
    {
        if (_disposed)
        {
            return;
        }

        var changed = false;
        var activeCount = 0;
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            var seconds = Math.Max(0.001, (now - _lastTick).TotalSeconds);
            _lastTick = now;

            foreach (var task in _tasks.Values)
            {
                if (task.State == DownloadState.Downloading)
                {
                    activeCount++;
                    if (_lastBytes.TryGetValue(task.Id, out var previous))
                    {
                        var delta = task.Downloaded - previous;
                        if (delta >= 0)
                        {
                            task.Speed = delta / seconds;
                        }

                        _lastBytes[task.Id] = task.Downloaded;
                    }

                    changed = true;
                }
                else
                {
                    if (task.Speed != 0)
                    {
                        task.Speed = 0;
                    }

                    _lastBytes[task.Id] = task.Downloaded;
                }
            }

            if (activeCount != _lastActiveCount)
            {
                _lastActiveCount = activeCount;
                changed = true;
            }

            if (_dirty && (now - _lastSave).TotalSeconds >= 2)
            {
                _lastSave = now;
                _dirty = false;
                changed = true;
                var snapshot = _tasks.Values.ToList();
                _ = Task.Run(() => _store.Save(snapshot));
            }
        }

        if (changed)
        {
            RaiseChanged();
        }
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            // 订阅者异常不能影响调度。
        }
    }

    /// <summary>只对运行中的 torrent 任务调整文件选择；P0 不做种子内部重命名/校验。</summary>
    public async Task SelectTorrentFilesAsync(Guid id, IReadOnlyList<int> indexes,
        CancellationToken cancellationToken = default)
    {
        if (indexes.Count == 0)
        {
            throw new ArgumentException("缺少文件序号");
        }

        DownloadTask? task;
        string? gid;
        lock (_gate)
        {
            _tasks.TryGetValue(id, out task);
            gid = task?.EngineGid;
        }

        if (task is null)
        {
            throw new KeyNotFoundException("任务不存在");
        }

        if (!TaskNaming.RequiresAria2(task.Protocol, task.Source))
        {
            throw new InvalidOperationException("该任务不是种子 / Magnet");
        }

        if (string.IsNullOrWhiteSpace(gid))
        {
            throw new InvalidOperationException("种子任务尚未在 aria2 中启动");
        }

        var client = _aria2Bootstrap.Client
                     ?? throw new InvalidOperationException("aria2 尚未启动");
        await client.ChangeFileSelectionAsync(gid, indexes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>读取 aria2 tellStatus 的文件列表（1 起）；未启动或没有 GID 时返回空列表。</summary>
    public async Task<IReadOnlyList<Dictionary<string, object?>>> GetTorrentFilesAsync(Guid id,
        CancellationToken cancellationToken = default)
    {
        DownloadTask? task;
        string? gid;
        lock (_gate)
        {
            _tasks.TryGetValue(id, out task);
            gid = task?.EngineGid;
        }

        if (task is null)
        {
            throw new KeyNotFoundException("任务不存在");
        }

        var result = new List<Dictionary<string, object?>>();
        if (string.IsNullOrWhiteSpace(gid) || _aria2Bootstrap.Client is not { } client)
        {
            return result;
        }

        JsonNode? status;
        try
        {
            status = await client.TellStatusAsync(gid, cancellationToken).ConfigureAwait(false);
        }
        catch (Aria2Exception)
        {
            // 应用重启后 aria2 可能已不再持有该 GID；返回空列表而不是把查询变成 400。
            return result;
        }

        if (status?["files"] is not JsonArray files)
        {
            return result;
        }

        var index = 1;
        foreach (var file in files)
        {
            if (file is null)
            {
                continue;
            }

            result.Add(new Dictionary<string, object?>
            {
                ["index"] = index++,
                ["path"] = file["path"]?.GetValue<string>() ?? "",
                ["length"] = ParseLong(file["length"]),
                ["completedLength"] = ParseLong(file["completedLength"]),
                ["selected"] = file["selected"]?.ToString() ?? "true"
            });
        }

        return result;
    }

    private static long ParseLong(JsonNode? node)
    {
        if (node is null)
        {
            return 0;
        }

        return node.GetValueKind() == System.Text.Json.JsonValueKind.String
            ? long.TryParse(node.GetValue<string>(), out var parsed) ? parsed : 0
            : node.GetValue<long>();
    }

    /// <summary>把 alts 等未知策略收敛到 P0 支持的 rename / overwrite / skip。</summary>
    private static string NormalizeConflictPolicy(string? policy) => policy?.Trim().ToLowerInvariant() switch
    {
        "overwrite" => "overwrite",
        "skip" => "skip",
        _ => "rename"
    };

    private static string ResolveDestination(string directory, string name, string policy)
    {
        Directory.CreateDirectory(directory);
        var candidate = Path.Combine(directory, name);

        // ask 没有交互 UI，按 rename 处理，但不会静默覆盖用户文件。
        if (policy == "overwrite")
        {
            return candidate;
        }

        if (policy == "skip")
        {
            if (File.Exists(candidate) ||
                File.Exists(candidate + NativeHttpEngine.PartSuffix) ||
                Directory.Exists(candidate))
            {
                throw new InvalidOperationException($"目标已存在，已按冲突策略跳过：{candidate}");
            }

            return candidate;
        }

        return TaskNaming.UniquePath(directory, name);
    }

    private string? ExpandDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        var expanded = Environment.ExpandEnvironmentVariables(directory.Trim());
        if (expanded == "~" || expanded.StartsWith("~/") || expanded.StartsWith("~\\"))
        {
            expanded = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                expanded.Length > 2 ? expanded[2..] : "");
        }

        try
        {
            return Path.GetFullPath(expanded);
        }
        catch
        {
            return Config.DownloadDirectory;
        }
    }

    private static string SanitizeText(string value)
        => new(value.Where(ch => ch >= 0x20 || ch == '\t').ToArray());

    private static Dictionary<string, string> SanitizeHeaders(Dictionary<string, string>? headers)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (headers is null)
        {
            return result;
        }

        foreach (var (key, value) in headers)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            result[SanitizeText(key)] = SanitizeText(value ?? "");
        }

        return result;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _ticker.Dispose();

        List<CancellationTokenSource> toCancel;
        lock (_gate)
        {
            toCancel = _running.Values.ToList();
        }

        foreach (var cts in toCancel)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // 已释放。
            }
        }

        SaveNow();
        await _aria2Bootstrap.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>同步 IProgress：引擎可能在后台线程调用，直接写入任务字段。</summary>
    private sealed class ActionProgress : IProgress<TransferProgress>
    {
        private readonly Action<TransferProgress> _action;

        public ActionProgress(Action<TransferProgress> action)
        {
            _action = action;
        }

        public void Report(TransferProgress value) => _action(value);
    }
}