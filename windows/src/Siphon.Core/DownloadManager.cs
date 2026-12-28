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
    private readonly StreamingEngine _streaming;
    private readonly ExternalToolEngine _external;
    private readonly Aria2Bootstrap _aria2Bootstrap;
    private readonly Aria2Engine _aria2;
    private readonly EngineRouter _router;
    private readonly Timer _ticker;
    private readonly Timer _automationTimer;
    private readonly WebhookNotifier _webhook = new();
    private readonly RtcWakeTimer _wakeTimer = new();
    private readonly RssManager _rssManager;
    private DateTimeOffset _lastRssPollUtc = DateTimeOffset.MinValue;
    private readonly Dictionary<Guid, CancellationTokenSource> _retryTokens = new();

    // C5：空闲限速当前状态与最终生效值。
    private bool _idleActive;
    private long _effectiveLimitBytes;

    // C6：当前自然小时已下载字节、暂停的任务集合。
    private readonly Dictionary<Guid, long> _quotaBytes = new();
    private readonly HashSet<Guid> _quotaPaused = new();
    private long _quotaUsedBytes;
    private string _quotaHour = "";
    private bool _quotaExhausted;

    // G06：每队列独立的每小时配额用量、被队列配额暂停的任务、已耗尽的队列。
    private readonly Dictionary<string, long> _queueQuotaUsed = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Guid> _queueQuotaPaused = new();
    private readonly HashSet<string> _queueQuotaExhausted = new(StringComparer.OrdinalIgnoreCase);

    // C10：调度器运行状态（分钟级判定，窗口内启停各触发一次）。
    private bool _schedulerWindowActive;
    private bool _schedulerOnceFired;
    private bool _schedulerStartupFired;
    private string _schedulerState = "未启用";
    private DateTime _lastAutomationUtc;
    private DateTime? _rtcDue;
    private string _rtcState = "未设置";

    private DateTime _lastTick = DateTime.UtcNow;
    private DateTime _lastSave = DateTime.UtcNow;
    private bool _dirty;
    private int _lastActiveCount;
    private bool _disposed;

    // 借鉴 HyperDM：每个任务一份 EWMA 速度采样器，避免 500ms 窗口的瞬时速度剧烈跳数，
    // 同时给出稳定的 ETA。任务离开下载态即回收。
    private readonly Dictionary<Guid, SpeedEstimator> _speedEstimators = new();

    public DownloadManager(
        SiphonConfig? config = null,
        TaskStore? store = null,
        Aria2Bootstrap? aria2Bootstrap = null)
    {
        Config = config ?? SiphonConfig.Load();
        // B13：启动时把配置里的代理模式同步到全局决策中心，引擎按 URL 求值。
        GlobalProxy.Apply(Config);
        // B13：出站源地址绑定同样在启动时生效，未配置时不改变任何行为。
        OutboundBinding.Apply(Config);
        // G07：自定义 DNS 快照也要在启动时生效；CLI 进程同样走这里。
        DnsRouting.Apply(Config);
        _store = store ?? new TaskStore();
        _native = new NativeHttpEngine();
        _streaming = new StreamingEngine();
        _external = new ExternalToolEngine(() => Config);
        _aria2Bootstrap = aria2Bootstrap ?? new Aria2Bootstrap();
        _effectiveLimitBytes = SiphonConfig.ParseSpeedLimit(Config.SpeedLimit);
        _aria2Bootstrap.MaxOverallDownloadLimitBytes = _effectiveLimitBytes;
        _aria2Bootstrap.MaxTries = Math.Clamp(Config.MaxTries, 1, 100);
        _aria2Bootstrap.RetryWaitSeconds = Math.Clamp(Config.RetryWaitSeconds, 0, 600);
        // H6 / H10 / H13 / D11：新配置在启动时同步到 aria2 引导与归档组件。
        _aria2Bootstrap.MaxOverallUploadLimitBytes = SiphonConfig.ParseSpeedLimit(Config.GlobalUploadLimit);
        _aria2Bootstrap.SequentialDownload = Config.SequentialDownload;
        _aria2Bootstrap.EnableDht = Config.BtDhtEnabled;
        _aria2Bootstrap.EnableLsd = Config.BtLsdEnabled;
        _aria2Bootstrap.EnablePex = Config.BtPexEnabled;
        ArchiveManager.ConfiguredSevenZipPath = string.IsNullOrWhiteSpace(Config.SevenZipPath)
            ? null
            : Config.SevenZipPath.Trim();
        _aria2 = new Aria2Engine(_aria2Bootstrap);
        _router = new EngineRouter(_native, _aria2, _streaming, _external,
            segmentEnabled: () => Config.SegmentDownloadEnabled,
            segmentConcurrency: () => Config.SegmentConcurrency,
            mirrorFailoverEnabled: () => Config.MirrorFailoverEnabled,
            mirrorTimeoutSeconds: () => Config.MirrorAttemptTimeoutSeconds);
        _ticker = new Timer(_ => Tick(), null, 500, 500);
        _automationTimer = new Timer(_ => AutomationTick(), null, 1000, 1000);
        _rssManager = new RssManager(this);
        RssService.ManagerProvider = () => _rssManager;
        _wakeTimer.Elapsed += () =>
        {
            SiphonLog.Info("RTC 定时唤醒触发，补判定调度器");
            // 不在定时器线程里直接改状态，避免与 Arm/Disarm 的线程 join 相互等待。
            _ = Task.Run(AutomationTick);
        };
    }

    /// <summary>任务发生变化（新增、状态、进度）。可能来自任意线程，UI 需要封送到主线程。</summary>
    public event EventHandler? Changed;

    /// <summary>主题/缩放发生变化。可能来自本地接口线程，UI 需要封送到主线程。</summary>
    public event EventHandler? ThemeChanged;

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
                // 旧任务/外部写入的落点可能带正斜杠：进内存前归一化，打开文件与定位目录才可靠。
                if (!string.IsNullOrWhiteSpace(task.Destination))
                {
                    var normalized = SiphonPaths.NormalizePath(task.Destination, task.Destination);
                    if (!string.Equals(normalized, task.Destination, StringComparison.Ordinal))
                    {
                        task.Destination = normalized;
                        _dirty = true;
                    }
                }

                _tasks[task.Id] = task;
                _lastBytes[task.Id] = task.Downloaded;
                _quotaBytes[task.Id] = task.Downloaded;
            }

            _quotaHour = DateTime.Now.ToString("yyyyMMddHH");
        }

        RaiseChanged();
        Schedule();
        ArmRtcWakeTimer();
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

        // 迅雷 / 快车 / QQ 旋风等专用链先还原成真实 URL，避免把包装壳当普通文件下载。
        if (SpecialLinkResolver.TryResolve(source, out var resolved, out var suggestedName))
        {
            source = resolved;
            if (string.IsNullOrWhiteSpace(options.Name) && !string.IsNullOrWhiteSpace(suggestedName))
            {
                options.Name = suggestedName;
            }
        }

        var protocol = TaskNaming.DetectProtocol(source);
        var directory = ExpandDirectory(options.Directory) ?? SiphonPaths.NormalizePath(Config.DownloadDirectory, SiphonPaths.DefaultDownloadDirectory);
        var name = TaskNaming.SanitizeFileName(
            string.IsNullOrWhiteSpace(options.Name) ? InferTaskName(source, protocol) : options.Name.Trim());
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
            YtDlpOptions = options.YtDlpOptions,
            ConflictPolicy = policy,
            SpeedLimitBytes = _effectiveLimitBytes,
            Headers = SanitizeHeaders(options.Headers),
            Proxy = NormalizeProxy(options.Proxy),
            Mirrors = (options.Mirrors ?? new List<string>())
                .Where(m => !string.IsNullOrWhiteSpace(m))
                .Select(m => m.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()
        };

        // E16 / D7：新建任务补默认浏览器 UA 与站点登录预认证头。
        ApplyDefaultUserAgent(task);
        ApplySiteLogin(task);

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

        var directory = ExpandDirectory(options.Directory) ?? SiphonPaths.NormalizePath(Config.DownloadDirectory, SiphonPaths.DefaultDownloadDirectory);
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
            SpeedLimitBytes = _effectiveLimitBytes,
            TorrentFile = torrentPath,
            Headers = SanitizeHeaders(options.Headers),
            Proxy = NormalizeProxy(options.Proxy)
        };

        AddTaskInternal(task, options.Later);
        return task.Clone();
    }

    /// <summary>添加 .metalink 文件：落盘后由 aria2.addMetalink 接管（不会误走 addTorrent）。</summary>
    public DownloadTask AddMetalink(byte[] metalink, string fileName, AddOptions? options = null)
    {
        if (metalink.Length == 0)
        {
            throw new ArgumentException("Metallink 文件为空", nameof(metalink));
        }

        options ??= new AddOptions();
        SiphonPaths.EnsureCreated();

        var taskId = Guid.NewGuid();
        var metalinkPath = Path.Combine(SiphonPaths.TorrentDir, $"{taskId:N}.metalink");
        File.WriteAllBytes(metalinkPath, metalink);

        var directory = ExpandDirectory(options.Directory) ?? SiphonPaths.NormalizePath(Config.DownloadDirectory, SiphonPaths.DefaultDownloadDirectory);
        var rawName = string.IsNullOrWhiteSpace(options.Name)
            ? Path.GetFileNameWithoutExtension(fileName)
            : options.Name.Trim();
        if (string.IsNullOrWhiteSpace(rawName))
        {
            rawName = "metalink-download";
        }

        var name = TaskNaming.SanitizeFileName(rawName);
        var policy = NormalizeConflictPolicy(Config.ConflictPolicy);
        var destination = ResolveDestination(directory, name, policy);

        var task = new DownloadTask
        {
            Id = taskId,
            Name = name,
            Source = $"metalink:{TaskNaming.SanitizeFileName(fileName)}",
            Destination = destination,
            Protocol = "metalink",
            Queue = string.IsNullOrWhiteSpace(options.Queue) ? "Default" : options.Queue.Trim(),
            Priority = options.Priority,
            Category = options.Category,
            Note = options.Note,
            PreferredEngine = "aria2",
            ConflictPolicy = policy,
            SpeedLimitBytes = _effectiveLimitBytes,
            MetalinkFile = metalinkPath,
            Headers = SanitizeHeaders(options.Headers),
            Proxy = NormalizeProxy(options.Proxy)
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
            // C6：新任务从当前字节数起算，后续增量计入当前小时配额。
            _quotaBytes[task.Id] = task.Downloaded;
            _dirty = true;
        }

        TaskEventLog.Append(task.Id, "created",
            $"任务已创建：{task.Name}（{task.Protocol}，{(later ? "已排队" : "已加入队列")}）");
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
        CancellationTokenSource? retry = null;
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var task))
            {
                return;
            }

            if (_retryTokens.Remove(id, out retry))
            {
                task.State = DownloadState.Stopped;
                task.Speed = 0;
                _dirty = true;
            }
            else if (_running.TryGetValue(id, out cts))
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
        retry?.Cancel();
        RaiseChanged();
        SaveSoon();
    }

    public void Resume(Guid id)
    {
        CancellationTokenSource? retry = null;
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var task) || task.State == DownloadState.Complete)
            {
                return;
            }

            _retryTokens.Remove(id, out retry);
            task.State = DownloadState.Queued;
            task.Error = null;
            task.RetryCount = 0;
            _dirty = true;
        }

        retry?.Cancel();
        RaiseChanged();
        Schedule();
    }

    public void Remove(Guid id)
    {
        CancellationTokenSource? cts = null;
        CancellationTokenSource? retry = null;
        string? gid = null;
        lock (_gate)
        {
            if (!_tasks.Remove(id, out var task))
            {
                return;
            }

            _lastBytes.Remove(id);
            _retryTokens.Remove(id, out retry);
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
        retry?.Cancel();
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
                if (task.State is DownloadState.Queued or DownloadState.Downloading or DownloadState.Error)
                {
                    task.State = DownloadState.Stopped;
                    task.Speed = 0;
                    _dirty = true;
                }

                if (_running.TryGetValue(task.Id, out var cts))
                {
                    toCancel.Add(cts);
                }

                if (_retryTokens.Remove(task.Id, out var retry))
                {
                    toCancel.Add(retry);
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
        List<CancellationTokenSource> retries = new();
        lock (_gate)
        {
            foreach (var task in _tasks.Values)
            {
                if (task.State is DownloadState.Stopped or DownloadState.Error)
                {
                    task.State = DownloadState.Queued;
                    task.Error = null;
                    task.RetryCount = 0;
                    _dirty = true;
                    if (_retryTokens.Remove(task.Id, out var retry))
                    {
                        retries.Add(retry);
                    }
                }
            }
        }

        foreach (var retry in retries)
        {
            retry.Cancel();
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
        lock (_gate)
        {
            Config.SpeedLimit = limit ?? "";
            Config.Save();
        }

        ApplyRuntimeSpeedLimit();
        RaiseChanged();
    }

    /// <summary>
    /// 把当前生效限速（空闲限速优先于常驻限速）同步到所有任务与 aria2。
    /// 原生引擎每读一块都读取 SpeedLimitBytes，因此运行中调整即时生效。
    /// </summary>
    private void ApplyRuntimeSpeedLimit()
    {
        long bytes;
        lock (_gate)
        {
            var baseBytes = SiphonConfig.ParseSpeedLimit(Config.SpeedLimit);
            var idleBytes = SiphonConfig.ParseSpeedLimit(Config.IdleSpeedLimit);
            bytes = _idleActive && idleBytes > 0 ? idleBytes : baseBytes;
            _effectiveLimitBytes = bytes;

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
    }

    /// <summary>H6：全局上传限速（aria2 max-overall-upload-limit）。空 / 0 表示不限速。</summary>
    public void SetGlobalUploadLimit(string limit)
    {
        long bytes;
        lock (_gate)
        {
            Config.GlobalUploadLimit = limit ?? "";
            Config.Save();
            bytes = SiphonConfig.ParseSpeedLimit(Config.GlobalUploadLimit);
        }

        _aria2Bootstrap.MaxOverallUploadLimitBytes = bytes;
        if (_aria2Bootstrap.Client is { } client)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await client.ChangeGlobalOptionAsync(
                        new Dictionary<string, string> { ["max-overall-upload-limit"] = bytes.ToString() },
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

    /// <summary>H10：新种子任务默认顺序下载（aria2 stream-piece-selector=inorder）。</summary>
    public void SetSequentialDownload(bool enabled)
    {
        lock (_gate)
        {
            Config.SequentialDownload = enabled;
            Config.Save();
        }

        _aria2Bootstrap.SequentialDownload = enabled;
        RaiseChanged();
    }

    /// <summary>H13：BT 安全开关（DHT / LSD / PEX）。aria2 启动参数生效，改动后下次启动 aria2 时生效。</summary>
    public void SetBtSecurity(bool dht, bool lsd, bool pex)
    {
        lock (_gate)
        {
            Config.BtDhtEnabled = dht;
            Config.BtLsdEnabled = lsd;
            Config.BtPexEnabled = pex;
            Config.Save();
        }

        _aria2Bootstrap.EnableDht = dht;
        _aria2Bootstrap.EnableLsd = lsd;
        _aria2Bootstrap.EnablePex = pex;
        RaiseChanged();
    }

    /// <summary>E16：新建任务默认使用系统默认浏览器的 User-Agent。</summary>
    public void SetDefaultBrowserUserAgent(bool enabled)
    {
        lock (_gate)
        {
            Config.DefaultBrowserUserAgent = enabled;
            Config.Save();
        }

        RaiseChanged();
    }

    /// <summary>D11：归档自动解压、密码与自定义 7z 路径。</summary>
    public void SetArchiveSettings(bool autoExtract, string? password, string? sevenZipPath)
    {
        lock (_gate)
        {
            Config.AutoExtractArchives = autoExtract;
            Config.ArchivePassword = password ?? "";
            Config.SevenZipPath = (sevenZipPath ?? "").Trim();
            Config.Save();
        }

        ArchiveManager.ConfiguredSevenZipPath = string.IsNullOrWhiteSpace(Config.SevenZipPath)
            ? null
            : Config.SevenZipPath;
        RaiseChanged();
    }

    /// <summary>I1：Debrid 自动解锁磁力链接（对每个已配置 Key 的提供商依次尝试）。</summary>
    public void SetDebridAutoUnlock(bool enabled)
    {
        lock (_gate)
        {
            Config.DebridAutoUnlock = enabled;
            Config.Save();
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

    public void SetNotificationsEnabled(bool enabled)
    {
        lock (_gate)
        {
            Config.NotificationsEnabled = enabled;
            Config.Save();
        }

        RaiseChanged();
    }

    /// <summary>B2：开启后新建的 HTTP(S) 任务走多段并发引擎（对齐 macOS 分段下载）。</summary>
    public void SetSegmentDownload(bool enabled)
    {
        lock (_gate)
        {
            Config.SegmentDownloadEnabled = enabled;
            Config.Save();
        }

        RaiseChanged();
    }

    /// <summary>设置分段引擎的同时连接数（1–32）。只影响之后新建的分段任务。</summary>
    public void SetSegmentConcurrency(int concurrency)
    {
        lock (_gate)
        {
            Config.SegmentConcurrency = Math.Clamp(concurrency, 1, 128);
            Config.Save();
        }

        RaiseChanged();
    }

    public void SetAutoCategorize(bool enabled)
    {
        lock (_gate)
        {
            Config.AutoCategorize = enabled;
            Config.Save();
        }

        RaiseChanged();
    }

    /// <summary>
    /// D6：接管规则——文件类型白名单、排除站点与最小体积。三者都写 config.json 并
    /// 立即被 /rules 握手读到，浏览器扩展不需要重启。
    /// </summary>
    public void SetCaptureRules(IEnumerable<string>? extensions, IEnumerable<string>? excludedSites, long minBytes)
    {
        lock (_gate)
        {
            if (extensions is not null)
            {
                Config.CaptureExtensions = extensions
                    .Select(ext => (ext ?? "").Trim().TrimStart('.').ToUpperInvariant())
                    .Where(ext => ext.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            if (excludedSites is not null)
            {
                Config.ExcludedSites = excludedSites
                    .Select(site => (site ?? "").Trim().TrimStart('.').ToLowerInvariant())
                    .Where(site => site.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            Config.CaptureMinSize = Math.Max(0, minBytes);
            Config.Save();
        }

        RaiseChanged();
    }

    public void SetCompletionAction(string action)
    {
        lock (_gate)
        {
            Config.CompletionAction = action;
            Config.Save();
        }

        RaiseChanged();
    }

    public void SetCompletionSound(bool enabled)
    {
        lock (_gate)
        {
            Config.CompletionSound = enabled;
            Config.Save();
        }

        RaiseChanged();
    }

    // ------------------------------------------------------------------
    // C5 空闲限速 / C6 每小时配额 / C10 调度器 / C12 Webhook
    // ------------------------------------------------------------------

    public void SetIdleLimit(bool enabled, string limit, int thresholdMinutes)
    {
        lock (_gate)
        {
            Config.IdleLimitEnabled = enabled;
            Config.IdleSpeedLimit = string.IsNullOrWhiteSpace(limit) ? "256K" : limit.Trim();
            Config.IdleThresholdMinutes = Math.Clamp(thresholdMinutes, 1, 1440);
            Config.Save();
            if (!enabled)
            {
                _idleActive = false;
            }
        }

        ApplyRuntimeSpeedLimit();
        RaiseChanged();
    }

    public void SetHourlyQuota(bool enabled, string quota)
    {
        lock (_gate)
        {
            Config.HourlyQuotaEnabled = enabled;
            Config.HourlyQuota = string.IsNullOrWhiteSpace(quota) ? "2G" : quota.Trim();
            Config.Save();
            if (!enabled)
            {
                _quotaExhausted = false;
            }
        }

        ResumeQuotaPaused();
        RaiseChanged();
    }

    public void SetScheduler(bool enabled, string mode, string startTime, string stopTime, string onceAt)
    {
        lock (_gate)
        {
            Config.SchedulerEnabled = enabled;
            Config.SchedulerMode = (mode ?? "daily").Trim().ToLowerInvariant();
            Config.SchedulerStartTime = (startTime ?? "01:00").Trim();
            Config.SchedulerStopTime = (stopTime ?? "07:00").Trim();
            Config.SchedulerOnceAt = (onceAt ?? "").Trim();
            Config.Save();

            _schedulerWindowActive = false;
            _schedulerOnceFired = false;
            _schedulerStartupFired = false;
            _schedulerState = enabled ? "等待下次判定" : "未启用";
            _rtcDue = null;
        }

        RaiseChanged();
        ArmRtcWakeTimer();
    }

    public void SetAutoRetry(bool enabled, int maxRetries, int delaySeconds)
    {
        lock (_gate)
        {
            Config.AutoRetryEnabled = enabled;
            Config.AutoRetryMax = Math.Clamp(maxRetries, 1, 20);
            Config.AutoRetryDelaySeconds = Math.Clamp(delaySeconds, 1, 3600);
            Config.Save();
        }

        RaiseChanged();
    }

    /// <summary>
    /// B13：保存全局代理模式（direct / system / manual）与手动地址、绕过列表。
    /// 返回归一化后的手动代理 URL（null 表示无效或不适用），供设置页显示提示。
    /// </summary>
    public string? SetProxy(string mode, string manualUrl, string bypass)
    {
        var parsedMode = ProxyModeExtensions.Parse(mode);
        var url = (manualUrl ?? "").Trim();
        var bypassList = (bypass ?? "").Trim();
        var normalized = SystemProxy.NormalizeProxyUrl(url);

        lock (_gate)
        {
            Config.ProxyMode = parsedMode.ToId();
            Config.ProxyUrl = url;
            Config.ProxyBypass = bypassList;
            Config.Save();
        }

        // 切到系统模式时强制重新探测，避免沿用旧的系统代理快照。
        if (parsedMode == ProxyMode.System)
        {
            SystemProxy.Invalidate();
        }

        GlobalProxy.Apply(Config);
        RaiseChanged();
        return parsedMode == ProxyMode.Manual ? normalized : null;
    }

    /// <summary>
    /// B13：保存出站绑定地址（本机 IP 或网卡名；空表示系统默认路由）。
    /// 返回 null 表示已应用，返回字符串表示输入无法解析（原配置保持不变）。
    /// </summary>
    public string? SetOutboundInterface(string value)
    {
        var raw = (value ?? "").Trim();
        var normalized = OutboundBinding.Normalize(raw);
        if (normalized.Length == 0 && raw.Length > 0)
        {
            return $"「{raw}」不是本机地址，也不是已存在的网卡名";
        }

        lock (_gate)
        {
            Config.OutboundInterface = normalized;
            Config.Save();
        }

        OutboundBinding.Apply(Config);
        RaiseChanged();
        return null;
    }

    /// <summary>
    /// G07：保存自定义 DNS。mode 为 system / doh / dot；endpoint 为空表示用默认端点。
    /// 返回 null 表示已应用，返回字符串表示输入不合法（原配置保持不变）。
    /// </summary>
    public string? SetDns(string mode, string endpoint, bool fallbackToSystem)
    {
        var normalizedMode = (mode ?? "system").Trim().ToLowerInvariant();
        if (normalizedMode is not ("system" or "doh" or "dot"))
        {
            return "DNS 模式只能是 system / doh / dot";
        }

        var value = (endpoint ?? "").Trim();
        if (normalizedMode == "doh" && value.Length > 0 &&
            (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
             (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
        {
            return "DoH 端点必须是 http(s):// 地址";
        }

        if (normalizedMode == "dot" && value.Contains("://", StringComparison.Ordinal))
        {
            return "DoT 端点写成 host 或 host:853，不要带协议前缀";
        }

        lock (_gate)
        {
            Config.DnsMode = normalizedMode;
            Config.DnsEndpoint = value;
            Config.DnsFallbackToSystem = fallbackToSystem;
            Config.Save();
        }

        DnsRouting.Apply(Config);
        RaiseChanged();
        return null;
    }

    /// <summary>B14：保存镜像故障转移开关与单镜像超时（秒）。</summary>
    public void SetMirrorFailover(bool enabled, int attemptTimeoutSeconds)
    {
        lock (_gate)
        {
            Config.MirrorFailoverEnabled = enabled;
            Config.MirrorAttemptTimeoutSeconds = Math.Clamp(attemptTimeoutSeconds, 5, 600);
            Config.Save();
        }

        RaiseChanged();
    }

    /// <summary>G09：站点直链解析开关（关闭后分享链接不再尝试换直链）。</summary>
    public void SetResolveSiteLinks(bool enabled)
    {
        if (Config.ResolveSiteLinks == enabled)
        {
            return;
        }

        lock (_gate)
        {
            Config.ResolveSiteLinks = enabled;
            Config.Save();
        }

        RaiseChanged();
    }

    public void SetWebhook(string url, string secret, bool onComplete, bool onError)
    {
        lock (_gate)
        {
            Config.WebhookUrl = (url ?? "").Trim();
            Config.WebhookSecret = secret ?? "";
            Config.WebhookOnComplete = onComplete;
            Config.WebhookOnError = onError;
            Config.Save();
        }

        RaiseChanged();
    }

    /// <summary>0.6.0：BT 做种参数按任务写入 aria2（不修改全局）。</summary>
    public async Task SetTorrentSeedingAsync(Guid id, double? seedRatio, int? seedMinutes, long? uploadBytesPerSec)
    {
        DownloadTask task;
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var found))
            {
                throw new InvalidOperationException($"任务不存在：{id}");
            }

            task = found;
        }

        if (task.Protocol is not ("torrent" or "bittorrent"))
        {
            throw new InvalidOperationException("只有 BT 任务支持做种参数");
        }

        if (seedRatio is not null)
        {
            await _aria2.SetSeedRatioAsync(task, seedRatio).ConfigureAwait(false);
        }

        if (seedMinutes is not null)
        {
            await _aria2.SetSeedTimeAsync(task, seedMinutes).ConfigureAwait(false);
        }

        if (uploadBytesPerSec is not null)
        {
            await _aria2.SetUploadLimitAsync(task, uploadBytesPerSec).ConfigureAwait(false);
        }
    }

    public void SetExternalTools(string? ytDlpPath, string? galleryDlPath)
    {
        lock (_gate)
        {
            Config.YtDlpPath = (ytDlpPath ?? "").Trim();
            Config.GalleryDlPath = (galleryDlPath ?? "").Trim();
            Config.Save();
        }

        RaiseChanged();
    }

    public void SetTheme(string themeId, string mode, double uiScale)
    {
        lock (_gate)
        {
            Config.ThemeId = string.IsNullOrWhiteSpace(themeId) ? "siphon" : themeId.Trim();
            Config.ThemeMode = mode is "light" or "dark" ? mode : "system";
            Config.UiScale = Math.Clamp(uiScale, 1.0, 2.0);
            Config.Save();
        }

        RaiseChanged();
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>E9：切换窗口材质（mica / acrylic / glass / solid），复用主题变更通知刷新窗口。</summary>
    public void SetMaterial(string material)
    {
        var normalized = string.IsNullOrWhiteSpace(material) ? "mica" : material.Trim().ToLowerInvariant();
        if (normalized is not ("mica" or "acrylic" or "glass" or "solid"))
        {
            normalized = "mica";
        }

        lock (_gate)
        {
            Config.Material = normalized;
            Config.Save();
        }

        RaiseChanged();
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetClickNLoad(bool enabled, string password)
    {
        lock (_gate)
        {
            Config.ClickNLoadEnabled = enabled;
            if (!string.IsNullOrWhiteSpace(password))
            {
                Config.ClickNLoadPassword = password.Trim();
            }

            Config.Save();
        }

        RaiseChanged();
    }

    /// <summary>发送一条测试事件；使用与正式事件相同的 SSRF 校验与签名逻辑。</summary>
    public async Task<WebhookResult> SendTestWebhookAsync(string? url = null, string? secret = null)
    {
        var sample = new DownloadTask
        {
            Name = "Webhook 测试",
            Source = "https://example.com/test.bin",
            Destination = Path.Combine(Config.DownloadDirectory, "test.bin"),
            State = DownloadState.Complete,
            Total = 1024,
            Downloaded = 1024,
            CompletedAt = DateTimeOffset.Now
        };

        var target = string.IsNullOrWhiteSpace(url) ? Config.WebhookUrl : url.Trim();
        return await _webhook.SendAsync(target, secret ?? Config.WebhookSecret, "test", sample)
            .ConfigureAwait(false);
    }

    public AutomationStatus GetAutomationStatus()
    {
        var idle = IdleMonitor.GetIdleTime();
        lock (_gate)
        {
            return new AutomationStatus
            {
                IdleLimitEnabled = Config.IdleLimitEnabled,
                IdleActive = _idleActive,
                IdleSeconds = Math.Round(idle.TotalSeconds, 1),
                IdleSpeedLimit = Config.IdleSpeedLimit,
                EffectiveSpeedLimitBytes = _effectiveLimitBytes,
                HourlyQuotaEnabled = Config.HourlyQuotaEnabled,
                HourlyQuota = Config.HourlyQuota,
                QuotaLimitBytes = SiphonConfig.ParseSpeedLimit(Config.HourlyQuota),
                QuotaUsedBytes = _quotaUsedBytes,
                QuotaHour = _quotaHour,
                QuotaExhausted = _quotaExhausted,
                QueueQuotas = BuildQueueQuotaStatus(),
                SchedulerEnabled = Config.SchedulerEnabled,
                SchedulerMode = Config.SchedulerMode,
                SchedulerState = _schedulerState,
                SchedulerNextEvent = NextSchedulerEvent(),
                RtcWakeArmed = _wakeTimer.IsArmed,
                RtcWakeState = _rtcState,
                AutoRetryEnabled = Config.AutoRetryEnabled,
                AutoRetryMax = Config.AutoRetryMax,
                AutoRetryDelaySeconds = Config.AutoRetryDelaySeconds,
                QueueRunning = Config.QueueRunning,
                WebhookUrl = Config.WebhookUrl,
                WebhookOnComplete = Config.WebhookOnComplete,
                WebhookOnError = Config.WebhookOnError
            };
        }
    }

    /// <summary>G06：某队列子树的当前小时用量（自身 + 全部后代）。调用方需已持有 <c>_gate</c>。</summary>
    private long QueueSubtreeUsed(string queue)
    {
        long total = 0;
        foreach (var name in QueueTree.Subtree(Config, queue))
        {
            if (_queueQuotaUsed.TryGetValue(name, out var value))
            {
                total += value;
            }
        }

        return total;
    }

    /// <summary>
    /// G06：该队列本身或其祖先里是否有配额已耗尽。
    /// 父队列配额耗尽必须拦住挂在子队列下的任务，否则换个队列名就能绕过配额。
    /// </summary>
    private bool QueueQuotaBlocked(string queue)
    {
        if (_queueQuotaExhausted.Count == 0)
        {
            return false;
        }

        foreach (var exhausted in _queueQuotaExhausted)
        {
            if (QueueTree.IsSelfOrDescendantOf(Config, queue, exhausted))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>G06：每队列配额快照（调用方需已持有 <c>_gate</c>）。</summary>
    private List<QueueQuotaStatus> BuildQueueQuotaStatus()
    {
        var list = new List<QueueQuotaStatus>();
        foreach (var (queue, policy) in Config.QueuePolicies)
        {
            var limit = SiphonConfig.ParseSpeedLimit(policy?.HourlyQuota ?? "");
            if (limit <= 0)
            {
                continue;
            }

            list.Add(new QueueQuotaStatus(
                queue,
                limit,
                QueueSubtreeUsed(queue),
                _queueQuotaExhausted.Contains(queue)));
        }

        return list.OrderBy(q => q.Queue, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// G05/G06：保存一个队列的策略（模式、并发、时段、配额）与父队列。
    /// 传 <paramref name="parent"/> 为 null 表示不动层级；空串表示上提为根队列。
    /// </summary>
    public bool SetQueuePolicy(string queue, QueuePolicy policy, string? parent = null)
    {
        var name = QueueTree.Normalize(queue);
        if (policy is null)
        {
            throw new ArgumentNullException(nameof(policy));
        }

        lock (_gate)
        {
            Config.QueuePolicies[name] = policy;

            if (parent is not null)
            {
                var parentName = parent.Trim();
                if (parentName.Length == 0 || string.Equals(parentName, name, StringComparison.OrdinalIgnoreCase))
                {
                    Config.QueueParents.Remove(name);
                }
                else
                {
                    Config.QueueParents[name] = parentName;
                }

                QueueTree.Normalize(Config);
            }

            // 队列配额被关掉时立刻解除耗尽，避免要等到下一个整点。
            var limit = SiphonConfig.ParseSpeedLimit(policy.HourlyQuota ?? "");
            var resumed = 0;
            if (limit <= 0)
            {
                _queueQuotaExhausted.Remove(name);
                resumed = ResumeQueueQuotaPaused(name);
            }

            Config.Save();

            if (resumed > 0)
            {
                SiphonLog.Info($"队列「{name}」配额已关闭，恢复 {resumed} 个任务");
            }
        }

        RaiseChanged();
        Schedule();
        return true;
    }

    /// <summary>
    /// 移除一个队列的策略（回归脚本 / 设置页「恢复默认」用）。
    /// 策略消失等同于不限配额，因此顺带恢复此前被队列配额暂停的任务。
    /// </summary>
    public bool ClearQueuePolicy(string queue)
    {
        var name = QueueTree.Normalize(queue);
        lock (_gate)
        {
            var removed = Config.QueuePolicies.Remove(name);
            var resumed = ResumeQueueQuotaPaused(name);
            _queueQuotaExhausted.Remove(name);
            Config.Save();
            if (removed || resumed > 0)
            {
                SiphonLog.Info($"队列「{name}」策略已清除，恢复 {resumed} 个任务");
            }
        }

        RaiseChanged();
        Schedule();
        return true;
    }

    /// <summary>G05：只改父子关系（子 → 父）；空父表示上提到根。</summary>
    public bool SetQueueParent(string queue, string? parent)
    {
        var name = QueueTree.Normalize(queue);
        lock (_gate)
        {
            var parentName = (parent ?? "").Trim();
            if (parentName.Length == 0 || string.Equals(parentName, name, StringComparison.OrdinalIgnoreCase))
            {
                Config.QueueParents.Remove(name);
            }
            else
            {
                Config.QueueParents[name] = parentName;
            }

            var removed = QueueTree.Normalize(Config);
            Config.Save();
            if (removed > 0)
            {
                SiphonLog.Warn($"队列层级里有 {removed} 条关系成环或自指，已移除");
            }
        }

        RaiseChanged();
        return true;
    }

    /// <summary>G05：队列的层级视图（名字 + 深度，父在子前）。</summary>
    public IReadOnlyList<(string Name, int Depth)> GetQueueTree()
        => QueueTree.Flatten(GetQueues(), Config);

    /// <summary>C7：完成后把文件/目录移动到下载目录下的分类子目录，并更新任务落盘路径。</summary>
    /// <summary>
    /// F3：为完成任务写入 sidecar 元数据文件 `&lt;目标&gt;.siphon.json`
    /// （URL、原始名称、尺寸、引擎、校验和、时间戳）；失败静默——sidecar 不影响任务状态。
    /// </summary>
    private void WriteSidecar(DownloadTask task)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(task.Destination) || !File.Exists(task.Destination))
            {
                return;
            }

            var sidecar = new JsonObject
            {
                ["url"] = task.Source,
                ["name"] = task.Name,
                ["destination"] = task.Destination,
                ["size"] = task.Downloaded,
                ["engine"] = task.Engine ?? "",
                ["checksum"] = task.Checksum ?? "",
                ["createdAt"] = task.CreatedAt.ToString("O"),
                ["completedAt"] = (task.CompletedAt ?? DateTimeOffset.Now).ToString("O"),
                ["category"] = task.Category ?? ""
            };

            File.WriteAllText(task.Destination + ".siphon.json", sidecar.ToJsonString(), System.Text.Encoding.UTF8);
        }
        catch
        {
            // sidecar 失败不影响任务完成状态。
        }
    }

    private void TryAutoCategorize(DownloadTask task)
    {
        try
        {
            var category = TaskNaming.CategoryKey(task.Name, task.Category);
            var folder = category switch
            {
                "compressed" => "Compressed",
                "documents" => "Documents",
                "music" => "Music",
                "programs" => "Programs",
                "video" => "Video",
                "torrents" => "Torrents",
                _ => "General"
            };

            var targetDirectory = Path.Combine(Config.DownloadDirectory, folder);
            if (task.Destination.StartsWith(
                    targetDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Directory.CreateDirectory(targetDirectory);

            if (File.Exists(task.Destination))
            {
                var target = TaskNaming.UniquePath(targetDirectory, Path.GetFileName(task.Destination));
                File.Move(task.Destination, target);
                lock (_gate)
                {
                    task.Destination = target;
                    task.Category = category;
                    _dirty = true;
                }

                SiphonLog.Info($"自动归档：{Path.GetFileName(target)} → {folder}");
            }
            else if (Directory.Exists(task.Destination))
            {
                var name = Path.GetFileName(task.Destination.TrimEnd(Path.DirectorySeparatorChar));
                var target = UniqueDirectoryPath(targetDirectory, name);
                Directory.Move(task.Destination, target);
                lock (_gate)
                {
                    task.Destination = target;
                    task.Category = category;
                    _dirty = true;
                }

                SiphonLog.Info($"自动归档目录：{name} → {folder}");
            }
        }
        catch (Exception ex)
        {
            SiphonLog.Exception("自动归档失败", ex);
        }
    }

    private static string UniqueDirectoryPath(string parent, string name)
    {
        var candidate = Path.Combine(parent, name);
        if (!Directory.Exists(candidate))
        {
            return candidate;
        }

        for (var index = 1; index < 10000; index++)
        {
            var next = Path.Combine(parent, $"{name} ({index})");
            if (!Directory.Exists(next))
            {
                return next;
            }
        }

        return Path.Combine(parent, $"{name}-{Guid.NewGuid():N}");
    }

    /// <summary>队列名（P0 只有 Default，但保留 rest/CLI 的完整形状）。</summary>
    public IReadOnlyList<string> GetQueues()
    {
        lock (_gate)
        {
            // G05：父队列即使没有任务也要出现在列表里，否则导航树会缺一层。
            return QueueTree.All(_tasks.Values.Select(t => t.Queue), Config);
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

            // C6：配额耗尽后不再启动新任务，直到下一个自然小时或用户关闭配额。
            if (_quotaExhausted)
            {
                return;
            }

            var runningCount = _running.Count;
            var capacity = Config.GlobalConcurrent - runningCount;
            if (capacity <= 0)
            {
                return;
            }

            // C3：按队列分组应用每队列策略——顺序模式 / 每队列并发上限 / 时段窗口。
            var candidates = new List<DownloadTask>();
            foreach (var group in _tasks.Values
                .Where(t => t.State == DownloadState.Queued && !_running.ContainsKey(t.Id))
                .GroupBy(t => string.IsNullOrWhiteSpace(t.Queue) ? "默认" : t.Queue!))
            {
                if (!QueueWindowOpen(group.Key))
                {
                    continue;
                }

                // G06：该队列（或它的任一祖先）配额用尽时，只跳过这个队列。
                if (QueueQuotaBlocked(group.Key))
                {
                    continue;
                }

                var runningInQueue = _running.Keys
                    .Select(id => _tasks.TryGetValue(id, out var t) ? t : null)
                    .OfType<DownloadTask>()
                    .Count(t => string.IsNullOrWhiteSpace(t.Queue) ? "默认" == group.Key : t.Queue == group.Key);

                Config.QueuePolicies.TryGetValue(group.Key, out var policy);

                int queueCapacity;
                if (policy is not null && string.Equals(policy.Mode, "sequential", StringComparison.OrdinalIgnoreCase))
                {
                    // 顺序模式：该队列有任务在跑就不再启动新的；一次只放行 1 个。
                    if (runningInQueue > 0)
                    {
                        continue;
                    }

                    queueCapacity = 1;
                }
                else if (policy is not null && policy.MaxConcurrent > 0)
                {
                    queueCapacity = policy.MaxConcurrent - runningInQueue;
                    if (queueCapacity <= 0)
                    {
                        continue;
                    }
                }
                else
                {
                    queueCapacity = capacity;
                }

                candidates.AddRange(group
                    .OrderByDescending(t => t.Priority)
                    .ThenBy(t => t.CreatedAt)
                    .Take(Math.Min(queueCapacity, capacity)));
            }

            foreach (var task in candidates)
            {
                var cts = new CancellationTokenSource();
                _running[task.Id] = cts;
                task.State = DownloadState.Downloading;
                task.LastAttemptAt = DateTimeOffset.Now;
                task.Error = null;
                task.Speed = 0;
                task.SpeedLimitBytes = _effectiveLimitBytes;
                _lastBytes[task.Id] = task.Downloaded;
                _dirty = true;
                TaskEventLog.Append(task.Id, "start", $"开始下载（引擎 {task.Engine ?? "待定"}，第 {task.RetryCount + 1} 次尝试）");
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

    /// <summary>
    /// C3：判断指定队列当前是否处于调度时段窗口内。
    /// 未配置窗口（空字符串）表示始终开放；支持跨午夜（开始 &gt; 结束）。
    /// </summary>
    private bool QueueWindowOpen(string queue)
    {
        if (!Config.QueuePolicies.TryGetValue(queue, out var policy) || policy is null)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(policy.WindowStart) || string.IsNullOrWhiteSpace(policy.WindowStop))
        {
            return true;
        }

        if (!TimeOnly.TryParseExact(policy.WindowStart, "HH:mm", out var start)
            || !TimeOnly.TryParseExact(policy.WindowStop, "HH:mm", out var stop))
        {
            return true; // 配置非法时不拦截任务。
        }

        var now = TimeOnly.FromDateTime(DateTime.Now);
        if (start <= stop)
        {
            return now >= start && now <= stop;
        }

        // 跨午夜：23:00-07:00 → now >= 23:00 || now <= 07:00。
        return now >= start || now <= stop;
    }

    /// <summary>
    /// G14：设置单任务代理覆盖。空串或 <c>direct</c> 表示清空（跟随全局）；
    /// 返回 null 表示已保存，返回字符串表示地址无法识别。
    ///
    /// 已经在跑的任务不会被热切换（HttpClient 已建好），新代理从下一次启动/重试开始生效。
    /// </summary>
    public string? SetTaskProxy(Guid id, string? proxy)
    {
        var raw = (proxy ?? "").Trim();
        string? normalized = null;
        if (raw.Length > 0 &&
            !raw.Equals("direct", StringComparison.OrdinalIgnoreCase) &&
            !raw.Equals("none", StringComparison.OrdinalIgnoreCase) &&
            !raw.Equals("system", StringComparison.OrdinalIgnoreCase))
        {
            normalized = SystemProxy.NormalizeProxyUrl(raw);
            if (normalized is null)
            {
                return "代理地址无法识别（示例：http://127.0.0.1:7890 / socks5://127.0.0.1:1080 / direct）";
            }
        }

        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var task))
            {
                return "任务不存在";
            }

            task.Proxy = normalized;
            _dirty = true;
        }

        SaveNow();
        RaiseChanged();
        return null;
    }

    /// <summary>G09：按站点适配器解析直链；结果写回任务，其余候选进 Mirrors。</summary>
    /// <summary>E16：开启后新建任务默认带系统默认浏览器的 User-Agent（任务已显式带 UA 时不覆盖）。</summary>
    private void ApplyDefaultUserAgent(DownloadTask task)
    {
        if (!Config.DefaultBrowserUserAgent ||
            task.Headers.Keys.Any(key => string.Equals(key, "User-Agent", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var ua = OperatingSystem.IsWindows() ? BrowserUserAgent.Detect().Ua : "";
        if (!string.IsNullOrWhiteSpace(ua))
        {
            task.Headers["User-Agent"] = ua;
        }
    }

    /// <summary>D7：为任务来源主机附加站点登录的 HTTP Basic 预认证头（已有 Authorization 时不覆盖）。</summary>
    private static void ApplySiteLogin(DownloadTask task)
    {
        if (string.IsNullOrWhiteSpace(task.Source) ||
            !Uri.TryCreate(task.Source, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
        {
            return;
        }

        if (task.Headers.Keys.Any(key => string.Equals(key, "Authorization", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        if (SiteLogins.TryGetAuthorization(uri.Host, out var authorization) &&
            !string.IsNullOrWhiteSpace(authorization))
        {
            task.Headers["Authorization"] = authorization;
        }
    }

    /// <summary>
    /// I1：磁力 → 直链。对每个已配置 API Key 的 Debrid 提供商依次尝试，第一个成功即采纳；
    /// 全部失败或未配置 Key 时保留原磁力链接，交给 aria2 直接处理，不阻塞任务。
    /// </summary>
    private async Task TryUnlockMagnetAsync(DownloadTask task, CancellationToken cancellationToken)
    {
        foreach (var provider in DebridService.Providers)
        {
            if (string.IsNullOrWhiteSpace(DebridService.ReadKey(provider.Id)))
            {
                continue;
            }

            try
            {
                var links = await new DebridService()
                    .UnlockAsync(provider.Id, task.Source, null, cancellationToken)
                    .ConfigureAwait(false);
                if (links.Count == 0)
                {
                    continue;
                }

                var primary = links[0];
                lock (_gate)
                {
                    task.Source = primary.Url;
                    task.Protocol = TaskNaming.DetectProtocol(primary.Url);
                    foreach (var link in links.Skip(1))
                    {
                        if (!task.Mirrors.Contains(link.Url, StringComparer.OrdinalIgnoreCase))
                        {
                            task.Mirrors.Add(link.Url);
                        }
                    }

                    _dirty = true;
                }

                // I2：直链不下泄——日志只记提供商、任务名与文件名（含字节数），绝不落 URL。
                SiphonLog.Info($"Debrid 解锁成功（{provider.DisplayName}）：{task.Name} → {primary.FileName ?? "(未命名)"}" +
                    (primary.Size > 0 ? $"，{primary.Size} 字节" : ""));
                TaskEventLog.Append(task.Id, "unlock",
                    $"磁力已通过 {provider.DisplayName} 解锁为直链（{primary.FileName ?? "(未命名)"}，"
                    + (primary.Size > 0 ? $"{primary.Size} 字节" : "大小未知") + "），其余链接并入镜像");
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                SiphonLog.Warn($"Debrid 解锁失败（{provider.DisplayName}）：{ex.Message}，尝试下一个提供商");
            }
        }

        SiphonLog.Info("Debrid 自动解锁未得到直链（未配置 Key 或全部失败），按原磁力链接继续");
    }

    /// <summary>D11：下载完成后自动解压归档到同名子目录；任何失败只记日志，不影响任务状态。</summary>
    private async Task TryAutoExtractAsync(DownloadTask task)
    {
        try
        {
            var path = task.Destination;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) ||
                ArchiveManager.KindOf(path) == ArchiveKind.Unknown)
            {
                return;
            }

            var parent = Path.GetDirectoryName(path);
            if (string.IsNullOrWhiteSpace(parent))
            {
                return;
            }

            var output = Path.Combine(parent, ArchiveManager.OutputDirectoryName(path));
            var password = string.IsNullOrWhiteSpace(Config.ArchivePassword) ? null : Config.ArchivePassword;
            var written = await ArchiveManager.ExtractAsync(path, output, password, CancellationToken.None)
                .ConfigureAwait(false);
            SiphonLog.Info($"自动解压完成：{Path.GetFileName(path)} → {output}（{written.Count} 个文件）");
            TaskEventLog.Append(task.Id, "extract",
                $"自动解压完成：{Path.GetFileName(path)} → {ArchiveManager.OutputDirectoryName(path)}（{written.Count} 个文件）");
        }
        catch (Exception ex)
        {
            SiphonLog.Warn($"自动解压失败：{Path.GetFileName(task.Destination)}：{ex.Message}");
            TaskEventLog.Append(task.Id, "extract",
                $"自动解压失败：{Path.GetFileName(task.Destination)}：{ex.Message}");
        }
    }

    private async Task ResolveSiteLinkAsync(DownloadTask task, CancellationToken cancellationToken)
    {
        if (task.Protocol is not ("http" or "https") ||
            !Uri.TryCreate(task.Source, UriKind.Absolute, out var uri) ||
            !SiteLinkResolver.TryGetSite(uri, out var adapter))
        {
            return;
        }

        var (source, mirrors, resolvedAdapter) = await SiteLinkResolver
            .ResolveAsync(task.Source, cancellationToken).ConfigureAwait(false);

        if (string.Equals(source, task.Source, StringComparison.Ordinal))
        {
            return;
        }

        lock (_gate)
        {
            task.Source = source;
            foreach (var mirror in mirrors)
            {
                if (!task.Mirrors.Contains(mirror, StringComparer.OrdinalIgnoreCase))
                {
                    task.Mirrors.Add(mirror);
                }
            }

            _dirty = true;
        }

        var target = Uri.TryCreate(source, UriKind.Absolute, out var resolved) ? resolved.Host : source;
        SiphonLog.Info($"站点直链已解析（{resolvedAdapter}）：{uri.Host} → {target}" +
                       (mirrors.Count > 0 ? $"，另有 {mirrors.Count} 个候选" : ""));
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
            // D7：从站点登录表补 HTTP Basic 预认证头（旧任务 / 重解析后的来源主机也可能命中）。
            lock (_gate)
            {
                ApplySiteLogin(task);
            }

            // I1：开启 Debrid 自动解锁时，磁力任务先用已配置 Key 的网盘换成直链再交给下载引擎。
            if (Config.DebridAutoUnlock && task.Protocol is "magnet")
            {
                await TryUnlockMagnetAsync(task, token).ConfigureAwait(false);
            }

            // G09：具体站点（GDrive / Mediafire / Rapidgator / Dropbox / OneDrive）先把页面解析成直链。
            // 放在 Resolve 之前，这样引擎看到的是真实文件地址；解析失败保留原地址，不阻塞任务。
            if (Config.ResolveSiteLinks)
            {
                await ResolveSiteLinkAsync(task, token).ConfigureAwait(false);
            }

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

            // 0.6.0：可配置重试真正贯通传输层。retryWait 是下限，不覆盖引擎自身的退避。
            var maxAttempts = Config.AutoRetryEnabled ? Math.Clamp(Config.AutoRetryMax, 1, 20) : 1;
            var attempt = 0;
            while (true)
            {
                try
                {
                    await engine.RunAsync(task, progress, token).ConfigureAwait(false);
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException &&
                                           Config.AutoRetryEnabled &&
                                           attempt < maxAttempts - 1 &&
                                           !token.IsCancellationRequested)
                {
                    attempt++;
                    lock (_gate)
                    {
                        task.RetryCount = attempt;
                        task.Error = $"第 {attempt} 次重试：{ex.Message}";
                        _dirty = true;
                    }

                    var delay = Math.Clamp(
                        Math.Max(Config.AutoRetryDelaySeconds, Config.RetryWaitSeconds), 0, 3600);
                    SiphonLog.Warn($"任务 {task.Name} 传输失败，{delay} 秒后第 {attempt} 次重试：{ex.Message}");
                    await Task.Delay(TimeSpan.FromSeconds(delay), token).ConfigureAwait(false);
                }
            }

            lock (_gate)
            {
                if (_removed.Contains(task.Id))
                {
                    return;
                }

                task.RetryCount = 0;
                task.State = DownloadState.Complete;
                task.CompletedAt = DateTimeOffset.Now;
                task.Speed = 0;
                task.Peers = 0;
                task.Error = null;
                TaskEventLog.Append(task.Id, "complete",
                    $"下载完成：{task.Name}（{TaskNaming.FormatBytes(task.Total > 0 ? task.Total : task.Downloaded)}）");
                if (task.Total > 0)
                {
                    task.Downloaded = task.Total;
                }

                // 保留 aria2 GID：已完成种子仍可通过 torrent-info 查询文件列表。
                _lastBytes[task.Id] = task.Downloaded;
                _dirty = true;
            }

            if (Config.AutoCategorize)
            {
                TryAutoCategorize(task);
            }

            // D11：开启自动解压时，下载完成的归档解压到同名子目录；失败只记日志，不改任务状态。
            if (Config.AutoExtractArchives)
            {
                await TryAutoExtractAsync(task).ConfigureAwait(false);
            }

            // F3：.siphon.json 元数据 sidecar（在 AutoCategorize 之后写，路径为最终落点）。
            if (Config.SidecarMetadataEnabled)
            {
                WriteSidecar(task);
            }

            FireWebhook("complete", task);
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                if (!_removed.Contains(task.Id) && task.State == DownloadState.Downloading)
                {
                    task.State = DownloadState.Stopped;
                    TaskEventLog.Append(task.Id, "stopped", "下载被取消/暂停，已停止");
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
                    TaskEventLog.Append(task.Id, "error", $"下载失败：{ex.Message}");
                }

                task.Speed = 0;
                _dirty = true;
            }

            FireWebhook("error", task);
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

    private void FireWebhook(string eventName, DownloadTask task)
    {
        if (string.IsNullOrWhiteSpace(Config.WebhookUrl))
        {
            return;
        }

        if (eventName == "complete" && !Config.WebhookOnComplete)
        {
            return;
        }

        if (eventName == "error" && !Config.WebhookOnError)
        {
            return;
        }

        var snapshot = task.Clone();
        var url = Config.WebhookUrl;
        var secret = Config.WebhookSecret;
        _ = Task.Run(async () =>
        {
            try
            {
                await _webhook.SendAsync(url, secret, eventName, snapshot).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                SiphonLog.Exception("Webhook 异步发送失败", ex);
            }
        });
    }

    /// <summary>C5/C6/C10 每秒判定一次；所有启停都走真实调度方法。</summary>
    private void AutomationTick()
    {
        if (_disposed)
        {
            return;
        }

        var nowUtc = DateTime.UtcNow;
        var wokeFromSleep = _lastAutomationUtc != default &&
                            (nowUtc - _lastAutomationUtc).TotalSeconds > 30;
        _lastAutomationUtc = nowUtc;

        if (wokeFromSleep)
        {
            SiphonLog.Info("检测到系统休眠/挂起结束，重新评估调度器与限额状态");
        }

        var changed = false;
        try
        {
            // H14：RSS 轮询——有启用的源时每 15 分钟真实抓取并入队（fire-and-forget，异常不外抛）。
            if (nowUtc - _lastRssPollUtc >= RssManager.PollInterval && RssFeedStore.Load().Any(feed => feed.Enabled))
            {
                _lastRssPollUtc = nowUtc;
                _ = _rssManager.CheckAllAsync(force: false)
                    .ContinueWith(static task => SiphonLog.Warn($"RSS 轮询异常：{task.Exception?.GetBaseException().Message}"),
                        TaskContinuationOptions.OnlyOnFaulted);
            }

            var idle = IdleMonitor.GetIdleTime();
            var threshold = TimeSpan.FromMinutes(Math.Clamp(Config.IdleThresholdMinutes, 1, 1440));
            var idleActive = Config.IdleLimitEnabled &&
                             SiphonConfig.ParseSpeedLimit(Config.IdleSpeedLimit) > 0 &&
                             idle >= threshold;

            if (idleActive != _idleActive)
            {
                lock (_gate)
                {
                    _idleActive = idleActive;
                }

                ApplyRuntimeSpeedLimit();
                SiphonLog.Info(idleActive
                    ? $"空闲 {idle.TotalMinutes:0.#} 分钟，切换到空闲限速 {Config.IdleSpeedLimit}"
                    : "恢复用户输入，还原常驻限速");
                changed = true;
            }

            changed |= UpdateQuota();
            changed |= EvaluateScheduler(wokeFromSleep);
            ArmRtcWakeTimer();
        }
        catch (Exception ex)
        {
            SiphonLog.Exception("自动化检查失败", ex);
        }

        if (changed)
        {
            RaiseChanged();
        }
    }

    /// <summary>C6：按任务 Downloaded 增量累计当前小时用量，超限后暂停并下小时恢复。</summary>
    private bool UpdateQuota()
    {
        var hourKey = DateTime.Now.ToString("yyyyMMddHH");
        var changed = false;
        var hourRolled = false;
        List<CancellationTokenSource> toCancel = new();
        List<Guid> pauseIds = new();
        var resumedCount = 0;

        lock (_gate)
        {
            if (_quotaHour != hourKey)
            {
                _quotaHour = hourKey;
                _quotaUsedBytes = 0;
                _quotaExhausted = false;
                _queueQuotaUsed.Clear();
                _queueQuotaExhausted.Clear();
                // G06：整点连队列配额一起重置，被队列暂停的任务立刻回到排队。
                resumedCount += ResumeQueueQuotaPaused();
                hourRolled = true;
                foreach (var task in _tasks.Values)
                {
                    _quotaBytes[task.Id] = task.Downloaded;
                }
            }

            foreach (var task in _tasks.Values)
            {
                if (!_quotaBytes.TryGetValue(task.Id, out var previous))
                {
                    _quotaBytes[task.Id] = task.Downloaded;
                    continue;
                }

                if (task.Downloaded > previous)
                {
                    var delta = task.Downloaded - previous;
                    _quotaUsedBytes += delta;
                    // G06：同时按队列累计；队列名归一化，空队列统一记到"默认"。
                    var queue = QueueTree.Normalize(task.Queue);
                    _queueQuotaUsed[queue] = (_queueQuotaUsed.TryGetValue(queue, out var used) ? used : 0) + delta;
                }

                _quotaBytes[task.Id] = task.Downloaded;
            }

            foreach (var stale in _quotaBytes.Keys.Where(id => !_tasks.ContainsKey(id)).ToList())
            {
                _quotaBytes.Remove(stale);
            }

            var limit = SiphonConfig.ParseSpeedLimit(Config.HourlyQuota);
            if (Config.HourlyQuotaEnabled && limit > 0 && _quotaUsedBytes >= limit && !_quotaExhausted)
            {
                _quotaExhausted = true;
                changed = true;
                SiphonLog.Info($"每小时配额已用尽（{TaskNaming.FormatBytes(_quotaUsedBytes)} / " +
                               $"{TaskNaming.FormatBytes(limit)}），暂停活动任务至下一个整点");

                foreach (var task in _tasks.Values.Where(t => t.State == DownloadState.Downloading))
                {
                    task.State = DownloadState.Stopped;
                    task.Speed = 0;
                    _quotaPaused.Add(task.Id);
                    pauseIds.Add(task.Id);
                    if (_running.TryGetValue(task.Id, out var cts))
                    {
                        toCancel.Add(cts);
                    }

                    _dirty = true;
                }
            }
            else if (!Config.HourlyQuotaEnabled || limit <= 0)
            {
                if (_quotaExhausted)
                {
                    _quotaExhausted = false;
                    changed = true;
                }
            }

            // G06：每队列独立配额。只暂停该队列（含子树）的活动任务，其他队列继续。
            foreach (var (queue, policy) in Config.QueuePolicies)
            {
                var queueLimit = SiphonConfig.ParseSpeedLimit(policy?.HourlyQuota ?? "");
                if (queueLimit <= 0)
                {
                    // 队列配额被关掉：解除耗尽标记并立刻恢复此前被它暂停的任务。
                    if (_queueQuotaExhausted.Remove(queue))
                    {
                        resumedCount += ResumeQueueQuotaPaused(queue);
                        changed = true;
                    }

                    continue;
                }

                var queueUsed = QueueSubtreeUsed(queue);
                if (queueUsed < queueLimit)
                {
                    // 配额被调大后用量回落，同样要解除暂停。
                    if (_queueQuotaExhausted.Remove(queue))
                    {
                        resumedCount += ResumeQueueQuotaPaused(queue);
                        changed = true;
                    }

                    continue;
                }

                if (!_queueQuotaExhausted.Add(queue))
                {
                    continue;
                }

                changed = true;
                SiphonLog.Info($"队列「{queue}」每小时配额已用尽（{TaskNaming.FormatBytes(queueUsed)} / " +
                               $"{TaskNaming.FormatBytes(queueLimit)}），仅暂停该队列（含子队列），其他队列继续");

                // 子树范围一次性算好，避免在循环里反复走层级。
                var subtree = new HashSet<string>(QueueTree.Subtree(Config, queue), StringComparer.OrdinalIgnoreCase);
                foreach (var task in _tasks.Values.Where(t =>
                             t.State == DownloadState.Downloading &&
                             subtree.Contains(QueueTree.Normalize(t.Queue))))
                {
                    task.State = DownloadState.Stopped;
                    task.Speed = 0;
                    _queueQuotaPaused.Add(task.Id);
                    pauseIds.Add(task.Id);
                    if (_running.TryGetValue(task.Id, out var cts))
                    {
                        toCancel.Add(cts);
                    }

                    _dirty = true;
                }
            }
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

        if (hourRolled)
        {
            ResumeQuotaPaused();
            changed = true;
        }

        if (resumedCount > 0)
        {
            SiphonLog.Info($"队列配额重置，恢复 {resumedCount} 个此前被队列配额暂停的任务");
            Schedule();
        }

        if (pauseIds.Count > 0 || hourRolled)
        {
            RaiseChanged();
        }

        return changed;
    }

    private void ResumeQuotaPaused()
    {
        var resumed = 0;
        lock (_gate)
        {
            foreach (var id in _quotaPaused)
            {
                if (_tasks.TryGetValue(id, out var task) && task.State == DownloadState.Stopped)
                {
                    task.State = DownloadState.Queued;
                    _dirty = true;
                    resumed++;
                }
            }

            _quotaPaused.Clear();
            _quotaExhausted = false;
        }

        if (resumed > 0)
        {
            SiphonLog.Info($"配额重置，恢复 {resumed} 个此前被配额暂停的任务");
            RaiseChanged();
            Schedule();
        }
    }

    /// <summary>
    /// G06：把被「队列配额」暂停的任务放回排队。调用方必须已持有 <c>_gate</c>。
    /// <paramref name="onlyQueue"/> 为空表示所有队列；返回恢复数量。
    /// </summary>
    private int ResumeQueueQuotaPaused(string? onlyQueue = null)
    {
        if (_queueQuotaPaused.Count == 0)
        {
            return 0;
        }

        var resumed = 0;
        foreach (var id in _queueQuotaPaused.ToList())
        {
            if (!_tasks.TryGetValue(id, out var task) || task.State != DownloadState.Stopped)
            {
                _queueQuotaPaused.Remove(id);
                continue;
            }

            if (onlyQueue is not null && !QueueTree.IsSelfOrDescendantOf(Config, task.Queue, onlyQueue))
            {
                continue;
            }

            task.State = DownloadState.Queued;
            _dirty = true;
            _queueQuotaPaused.Remove(id);
            resumed++;
        }

        return resumed;
    }

    /// <summary>C10：daily 按时间窗口、once 按一次性时间、startup 在启动后启动队列。</summary>
    private bool EvaluateScheduler(bool wokeFromSleep)
    {
        if (!Config.SchedulerEnabled)
        {
            _schedulerState = "未启用";
            _schedulerWindowActive = false;
            return false;
        }

        var now = DateTime.Now;
        switch (Config.SchedulerMode)
        {
            case "startup":
                if (!_schedulerStartupFired)
                {
                    _schedulerStartupFired = true;
                    _schedulerState = "启动时已启动队列";
                    SiphonLog.Info("调度器：启动时启动队列");
                    StartQueue();
                    return true;
                }

                return false;

            case "once":
                if (!DateTime.TryParse(Config.SchedulerOnceAt, out var onceAt))
                {
                    _schedulerState = "一次性时间格式无效（需要 yyyy-MM-dd HH:mm）";
                    return false;
                }

                if (_schedulerOnceFired)
                {
                    _schedulerState = $"已在 {onceAt:yyyy-MM-dd HH:mm} 启动队列";
                    return false;
                }

                if (string.Equals(Config.SchedulerOnceDone, Config.SchedulerOnceAt,
                        StringComparison.Ordinal))
                {
                    _schedulerOnceFired = true;
                    _schedulerState = $"一次性调度已完成（{onceAt:yyyy-MM-dd HH:mm}）";
                    return false;
                }

                if (now >= onceAt)
                {
                    _schedulerOnceFired = true;
                    Config.SchedulerOnceDone = Config.SchedulerOnceAt;
                    Config.Save();
                    _schedulerState = $"已在 {onceAt:yyyy-MM-dd HH:mm} 启动队列";
                    SiphonLog.Info($"调度器：一次性启动（{onceAt:yyyy-MM-dd HH:mm}）");
                    StartQueue();
                    return true;
                }

                _schedulerState = $"等待 {onceAt:yyyy-MM-dd HH:mm}";
                return false;

            default:
                if (!TryParseTimeOfDay(Config.SchedulerStartTime, out var start) ||
                    !TryParseTimeOfDay(Config.SchedulerStopTime, out var stop) ||
                    start == stop)
                {
                    _schedulerState = "每日开始/停止时间格式无效（需要 HH:mm，且二者不能相同）";
                    return false;
                }

                var time = now.TimeOfDay;
                var within = start < stop
                    ? time >= start && time < stop
                    : time >= start || time < stop;

                if (within && !_schedulerWindowActive)
                {
                    _schedulerWindowActive = true;
                    _schedulerState = $"运行窗口 {start:hh\\:mm}–{stop:hh\\:mm}";
                    SiphonLog.Info($"调度器：进入运行窗口 {start:hh\\:mm}–{stop:hh\\:mm}" +
                                   (wokeFromSleep ? "（休眠恢复补判定）" : ""));
                    StartQueue();
                    return true;
                }

                if (!within && _schedulerWindowActive)
                {
                    _schedulerWindowActive = false;
                    _schedulerState = $"窗口外（{start:hh\\:mm}–{stop:hh\\:mm}）";
                    SiphonLog.Info($"调度器：离开运行窗口，停止队列");
                    StopQueue();
                    return true;
                }

                _schedulerState = within
                    ? $"运行窗口 {start:hh\\:mm}–{stop:hh\\:mm}"
                    : $"窗口外（{start:hh\\:mm}–{stop:hh\\:mm}）";
                return false;
        }
    }

    private string NextSchedulerEvent()
    {
        if (!Config.SchedulerEnabled)
        {
            return "";
        }

        if (Config.SchedulerMode == "once")
        {
            if (string.Equals(Config.SchedulerOnceDone, Config.SchedulerOnceAt,
                    StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(Config.SchedulerOnceAt))
            {
                return "已完成";
            }

            return DateTime.TryParse(Config.SchedulerOnceAt, out var onceAt)
                ? $"{onceAt:yyyy-MM-dd HH:mm}"
                : "";
        }

        if (Config.SchedulerMode == "startup")
        {
            return "下一次启动";
        }

        if (!TryParseTimeOfDay(Config.SchedulerStartTime, out var start) ||
            !TryParseTimeOfDay(Config.SchedulerStopTime, out var stop))
        {
            return "";
        }

        return _schedulerWindowActive
            ? $"停止于 {stop:hh\\:mm}"
            : $"开始于 {start:hh\\:mm}";
    }

    /// <summary>C10：计算下一次需要唤醒系统的本地时间；startup 模式不需要 RTC。</summary>
    private DateTime? NextSchedulerBoundary(DateTime now)
    {
        if (!Config.SchedulerEnabled)
        {
            return null;
        }

        if (Config.SchedulerMode == "once")
        {
            if (!DateTime.TryParse(Config.SchedulerOnceAt, out var onceAt) || onceAt <= now)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(Config.SchedulerOnceDone) &&
                string.Equals(Config.SchedulerOnceDone, Config.SchedulerOnceAt, StringComparison.Ordinal))
            {
                return null;
            }

            return onceAt;
        }

        if (Config.SchedulerMode == "startup")
        {
            return null;
        }

        if (!TryParseTimeOfDay(Config.SchedulerStartTime, out var start) ||
            !TryParseTimeOfDay(Config.SchedulerStopTime, out var stop) ||
            start == stop)
        {
            return null;
        }

        var time = now.TimeOfDay;
        var within = start < stop
            ? time >= start && time < stop
            : time >= start || time < stop;

        if (within)
        {
            var stopAt = now.Date + stop;
            if (stopAt <= now)
            {
                stopAt = stopAt.AddDays(1);
            }

            return stopAt;
        }

        var startAt = now.Date + start;
        if (startAt <= now)
        {
            startAt = startAt.AddDays(1);
        }

        return startAt;
    }

    /// <summary>按下一次调度边界设置可唤醒系统的 RTC 定时器。</summary>
    private void ArmRtcWakeTimer()
    {
        if (_disposed)
        {
            return;
        }

        DateTime? next;
        lock (_gate)
        {
            next = NextSchedulerBoundary(DateTime.Now);
        }

        if (next == _rtcDue)
        {
            return;
        }

        if (next is null)
        {
            _wakeTimer.Disarm();
            _rtcDue = null;
            _rtcState = "未设置（当前模式无唤醒点）";
            return;
        }

        var due = new DateTimeOffset(next.Value);
        if (_wakeTimer.Arm(due.ToUniversalTime(), out var error))
        {
            _rtcDue = next;
            _rtcState = $"已设置 {next:yyyy-MM-dd HH:mm:ss}";
            SiphonLog.Info($"RTC 定时唤醒已设置：{next:yyyy-MM-dd HH:mm:ss}");
        }
        else
        {
            // 记录 due 避免每秒重复尝试与刷屏；修改调度设置可重新尝试。
            _rtcDue = next;
            _rtcState = $"设置失败：{error}";
            SiphonLog.Warn($"RTC 定时唤醒设置失败：{error}");
        }
    }

    private static bool TryParseTimeOfDay(string? text, out TimeSpan value)
    {
        return TimeSpan.TryParseExact((text ?? "").Trim(), new[] { @"hh\:mm", @"h\:mm" },
            System.Globalization.CultureInfo.InvariantCulture, out value)
            || TimeSpan.TryParse((text ?? "").Trim(), System.Globalization.CultureInfo.InvariantCulture,
                out value);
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
                            if (!_speedEstimators.TryGetValue(task.Id, out var estimator))
                            {
                                estimator = new SpeedEstimator();
                                _speedEstimators[task.Id] = estimator;
                            }

                            estimator.Decay(TimeSpan.FromSeconds(seconds), halfLifeSeconds: 2d);
                            estimator.AddSample(delta / seconds);
                            task.Speed = estimator.SpeedBytesPerSecond;
                            task.EtaSeconds = estimator.EtaSeconds(task.Downloaded, task.Total);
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

                    task.EtaSeconds = null;
                    _speedEstimators.Remove(task.Id);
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

    /// <summary>
    /// 对齐 macOS Aria2TorrentBackend.recheck：aria2 在恢复时按 check-integrity 校验分片，
    /// 因此设置 check-integrity=true 再 unpause 触发重新校验。
    /// </summary>
    public async Task RecheckTorrentAsync(Guid id, CancellationToken cancellationToken = default)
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

        if (!TaskNaming.RequiresAria2(task.Protocol, task.Source))
        {
            throw new InvalidOperationException("该任务不是种子 / Magnet");
        }

        if (string.IsNullOrWhiteSpace(gid))
        {
            throw new InvalidOperationException("种子任务尚未在 aria2 中启动，无法重新校验");
        }

        var client = _aria2Bootstrap.Client
                     ?? throw new InvalidOperationException("aria2 尚未启动");
        await client.ChangeOptionAsync(gid, new Dictionary<string, string>
        {
            ["check-integrity"] = "true"
        }, cancellationToken).ConfigureAwait(false);
        await client.UnpauseAsync(gid, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 对齐 macOS Aria2TorrentBackend.renameFile：aria2 无单文件重命名 RPC，
    /// 明确抛 NotSupportedException（服务端映射为 upstream_failure / CLI 退出码 1）。
    /// </summary>
    public Task RenameTorrentFileAsync(Guid id, int index, string newPath,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("aria2 不支持种子内单文件重命名（与 macOS aria2 后端一致）");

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

    /// <summary>B7：aria2 getPeers——逐连接 ip:port / 上下行速度 / 客户端 / flags。</summary>
    public async Task<IReadOnlyList<Dictionary<string, object?>>> GetTorrentPeersAsync(Guid id,
        CancellationToken cancellationToken = default)
    {
        var result = new List<Dictionary<string, object?>>();
        DownloadTask? task;
        string? gid;
        lock (_gate)
        {
            _tasks.TryGetValue(id, out task);
            gid = task?.EngineGid;
        }

        if (task is null || string.IsNullOrWhiteSpace(gid) || _aria2Bootstrap.Client is not { } client)
        {
            return result;
        }

        JsonNode? response;
        try
        {
            response = await client.CallAsync("aria2.getPeers", new object[] { gid }, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Aria2Exception)
        {
            return result;
        }

        if (response is not JsonArray peers)
        {
            return result;
        }

        foreach (var peer in peers)
        {
            if (peer is null)
            {
                continue;
            }

            result.Add(new Dictionary<string, object?>
            {
                ["peer"] = peer["ip"]?.GetValue<string>() is { } ip ? $"{ip}:{peer["port"]?.GetValue<string>()}" : "",
                ["client"] = peer["clientVersion"] is { } clientVersion && clientVersion.GetValueKind() == System.Text.Json.JsonValueKind.String
                    ? $"{peer["client"]?.GetValue<string>() ?? ""} {clientVersion.GetValue<string>()}".Trim()
                    : peer["client"]?.GetValue<string>() ?? "",
                ["downloadSpeed"] = ParseLong(peer["downloadSpeed"]),
                ["uploadSpeed"] = ParseLong(peer["uploadSpeed"]),
                ["seeder"] = string.Equals(peer["seeder"]?.ToString(), "true", StringComparison.OrdinalIgnoreCase),
                ["flags"] = peer["flags"]?.GetValue<string>() ?? ""
            });
        }

        return result;
    }

    /// <summary>B7：aria2 tellStatus 的 tracker 列表（announce URL / 状态 / 延迟）。</summary>
    public async Task<IReadOnlyList<Dictionary<string, object?>>> GetTorrentTrackersAsync(Guid id,
        CancellationToken cancellationToken = default)
    {
        var result = new List<Dictionary<string, object?>>();
        DownloadTask? task;
        string? gid;
        lock (_gate)
        {
            _tasks.TryGetValue(id, out task);
            gid = task?.EngineGid;
        }

        if (task is null || string.IsNullOrWhiteSpace(gid) || _aria2Bootstrap.Client is not { } client)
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
            return result;
        }

        if (status?["tracker"] is not JsonArray trackers)
        {
            return result;
        }

        foreach (var tracker in trackers)
        {
            if (tracker is null)
            {
                continue;
            }

            result.Add(new Dictionary<string, object?>
            {
                ["url"] = tracker["announceList"] is JsonArray announce && announce.Count > 0
                    ? announce[0]?.GetValue<string>() ?? ""
                    : "",
                ["status"] = tracker["status"]?.GetValue<string>() ?? "",
                ["seeds"] = ParseLong(tracker["seeder"]),
                ["leeches"] = ParseLong(tracker["completed"]),
                ["nextAnnounce"] = tracker["nextAnnounce"]?.GetValue<string>() ?? ""
            });
        }

        return result;
    }

    /// <summary>
    /// B7：分片位图——TellStatus.bitfield（十六进制，高位在前）+ numPieces。
    /// 返回 bool[numPieces]，true 表示该分片已完成；非 aria2 / 无 GID 返回 null。
    /// </summary>
    public async Task<bool[]?> GetTorrentBitfieldAsync(Guid id, CancellationToken cancellationToken = default)
    {
        DownloadTask? task;
        string? gid;
        lock (_gate)
        {
            _tasks.TryGetValue(id, out task);
            gid = task?.EngineGid;
        }

        if (task is null || string.IsNullOrWhiteSpace(gid) || _aria2Bootstrap.Client is not { } client)
        {
            return null;
        }

        JsonNode? status;
        try
        {
            status = await client.TellStatusAsync(gid, cancellationToken).ConfigureAwait(false);
        }
        catch (Aria2Exception)
        {
            return null;
        }

        var bitfield = status?["bitfield"]?.GetValue<string>();
        if (string.IsNullOrEmpty(bitfield) ||
            status?["numPieces"] is null ||
            !long.TryParse(status["numPieces"]?.ToString(), out var numPieces) ||
            numPieces <= 0)
        {
            return null;
        }

        var pieces = new bool[numPieces];
        var pieceIndex = 0;
        foreach (var hexPair in EnumerateBitfieldBits(bitfield))
        {
            if (pieceIndex >= numPieces)
            {
                break;
            }

            pieces[pieceIndex++] = hexPair;
        }

        return pieces;
    }

    /// <summary>按位展开十六进制 bitfield（每个字节高位在前），逐位产出 true/false。</summary>
    private static IEnumerable<bool> EnumerateBitfieldBits(string bitfield)
    {
        for (var i = 0; i < bitfield.Length; i += 2)
        {
            var hex = bitfield.Substring(i, Math.Min(2, bitfield.Length - i));
            if (!byte.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var value))
            {
                continue;
            }

            for (var bit = 7; bit >= 0; bit--)
            {
                yield return (value & (1 << bit)) != 0;
            }
        }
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

    /// <summary>HLS/DASH 的默认输出扩展名不是播放列表本身，而是拼接后的媒体文件。</summary>
    private static string InferTaskName(string source, string protocol)
    {
        var inferred = TaskNaming.InferName(source);
        if (protocol == "ed2k" && Ed2kUri.TryParse(source, out var link) &&
            !string.IsNullOrWhiteSpace(link.Name))
        {
            inferred = link.Name;
        }

        return protocol switch
        {
            "hls" when inferred.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                => Path.ChangeExtension(inferred, ".ts"),
            "dash" when inferred.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase)
                => Path.ChangeExtension(inferred, ".mp4"),
            _ => inferred
        };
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
        try
        {
            return SiphonPaths.NormalizePath(expanded, Config.DownloadDirectory);
        }
        catch
        {
            return Config.DownloadDirectory;
        }
    }

    private static string SanitizeText(string value)
        => new(value.Where(ch => ch >= 0x20 || ch == '\t').ToArray());

    /// <summary>按任务代理：去除控制字符；direct/system/auto_detect 保持小写标记。</summary>
    private static string? NormalizeProxy(string? proxy)
    {
        if (string.IsNullOrWhiteSpace(proxy))
        {
            return null;
        }

        var value = proxy.Trim();
        if (value is "direct" or "system" or "auto_detect")
        {
            return value;
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" or "socks" or "socks4" or "socks5" &&
            !string.IsNullOrEmpty(uri.Host))
        {
            return value;
        }

        var parts = value.Split(':');
        if (parts.Length == 2 && int.TryParse(parts[1], out var port) && port is > 0 and <= 65535 &&
            !string.IsNullOrWhiteSpace(parts[0]))
        {
            return $"http://{value}";
        }

        // 不猜测无法表达的代理值，避免静默落到错误路由。
        return null;
    }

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
        _automationTimer.Dispose();
        _webhook.Dispose();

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