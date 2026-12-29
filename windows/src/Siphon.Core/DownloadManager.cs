using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>
/// 下载调度器：任务表、并发队列、暂停/恢复、速度采样与持久化。
/// UI、REST 网关、CLI 都通过它操作同一份任务状态。
/// </summary>
public sealed partial class DownloadManager : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, DownloadTask> _tasks = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _running = new();
    private readonly Dictionary<Guid, long> _lastBytes = new();
    private readonly HashSet<Guid> _removed = new();
    /// <summary>校验和已失败的任务集合：不得被引擎回调改成 completed（state-machine.v1.md §2.2）。</summary>
    private readonly HashSet<Guid> _checksumFailed = new();
    private readonly TaskStore _store;
    private readonly NativeHttpEngine _native;
    private readonly StreamingEngine _streaming;
    private readonly ExternalToolEngine _external;
    private readonly Aria2Bootstrap _aria2Bootstrap;
    private readonly Aria2Engine _aria2;
    private readonly EngineRouter _router;
    /// <summary>H15：监视文件夹（延迟创建；无目录时为 null）。</summary>
    private TorrentFolderWatcher? _torrentWatcher;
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
    private string _schedulerState = L10n.T("未启用");
    private DateTime _lastAutomationUtc;
    private DateTime? _rtcDue;
    private string _rtcState = L10n.T("未设置");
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
        // E22：站点自有证书信任表快照。
        SiteTrust.Apply(Config);
        // G6：站点级 TLS 指纹表快照。
        SiteFingerprintPolicy.Apply(Config);
        // H9：公共 tracker 快照；H15：监视文件夹（新增 .torrent 自动入队）。
        PublicTrackers.Apply(Config);
        // G13：bootstrap 清单快照（内置兜底 + 本地缓存）。
        BootstrapLists.Apply(Config);
        // G7 / G11：B 站深度包与手机推送服务注册管理器实例。
        BilibiliDeepPack.Shared.RegisterManager(this);
        RemoteControlServer.Shared.RegisterManager(this);
        if (Config.WatchDirectories.Count > 0)
        {
            _torrentWatcher = new TorrentFolderWatcher(this, () => Config.WatchDirectories);
        }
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
            mirrorTimeoutSeconds: () => Config.MirrorAttemptTimeoutSeconds,
            ytDlpPath: () => Config.YtDlpPath,
            githubAccelerateEnabled: () => Config.GitHubAccelerate,
            githubMirrorsProvider: () => Config.GitHubMirrors);
        _ticker = new Timer(_ => Tick(), null, 500, 500);
        _automationTimer = new Timer(_ => AutomationTick(), null, 1000, 1000);
        _rssManager = new RssManager(this);
        RssService.ManagerProvider = () => _rssManager;
        _wakeTimer.Elapsed += () =>
        {
            SiphonLog.Info(L10n.T("RTC 定时唤醒触发，补判定调度器"));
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
    /// <summary>
    /// H19：BT/磁力任务超过 5 分钟没有任何字节推进（无 peer 或 peer 不发数据）时
    /// 不再占用全局与队列的并发名额（MDM queue.rs STALL_AFTER 口径）——
    /// 任务继续在后台找 peer，下一个下载同时开始。
    /// </summary>
    private static bool StalledForQueue(DownloadTask task) =>
        task.State == DownloadState.Downloading &&
        task.Protocol is "torrent" or "bittorrent" or "magnet" &&
        task.Speed <= 0 &&
        DateTimeOffset.Now - task.LastProgressAt > TimeSpan.FromMinutes(5);

    private void Schedule()
    {        List<DownloadTask> toStart = new();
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

            var runningCount = _running.Keys
                .Select(id => _tasks.TryGetValue(id, out var runningTask) ? runningTask : null)
                .OfType<DownloadTask>()
                .Count(t => !StalledForQueue(t));
            var capacity = Config.GlobalConcurrent - runningCount;
            if (capacity <= 0)
            {
                return;
            }

            // C3：按队列分组应用每队列策略——顺序模式 / 每队列并发上限 / 时段窗口。
            var candidates = new List<DownloadTask>();
            foreach (var group in _tasks.Values
                .Where(t => t.State == DownloadState.Queued && !_running.ContainsKey(t.Id))
                .GroupBy(t => string.IsNullOrWhiteSpace(t.Queue) ? L10n.T("默认") : t.Queue!))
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
                    .Where(t => !StalledForQueue(t))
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
                // 守卫 1：提交前重新查找索引并确认仍为 pending；防止陈旧候选覆盖 pause/remove。
                if (!_tasks.TryGetValue(task.Id, out var current) ||
                    current.State != DownloadState.Queued || _removed.Contains(task.Id))
                {
                    continue;
                }

                var cts = new CancellationTokenSource();
                _running[task.Id] = cts;
                current.State = DownloadState.Downloading;
                current.WasActive = true;
                current.LastAttemptAt = DateTimeOffset.Now;
                current.LastProgressAt = DateTimeOffset.Now;
                current.Error = null;
                current.Speed = 0;
                current.SpeedLimitBytes = _effectiveLimitBytes;
                _lastBytes[task.Id] = current.Downloaded;
                _dirty = true;
                TaskEventLog.Append(current.Id, "start", L10n.T("开始下载（引擎 {0}，第 {1} 次尝试）", current.Engine ?? L10n.T("待定"), current.RetryCount + 1));
                toStart.Add(current);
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
}
