using System.Collections.Concurrent;
using System.Text.Json.Nodes;
namespace Siphon.Core;
public sealed partial class DownloadManager : IAsyncDisposable{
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
                SiphonLog.Info(L10n.T("队列「{0}」配额已关闭，恢复 {1} 个任务", name, resumed));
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
                SiphonLog.Info(L10n.T("队列「{0}」策略已清除，恢复 {1} 个任务", name, resumed));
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
                SiphonLog.Warn(L10n.T("队列层级里有 {0} 条关系成环或自指，已移除", removed));
            }
        }

        RaiseChanged();
        return true;
    }
    /// <summary>G05：队列的层级视图（名字 + 深度，父在子前）。</summary>
    public IReadOnlyList<(string Name, int Depth)> GetQueueTree()
        => QueueTree.Flatten(GetQueues(), Config);
    /// <summary>队列名（P0 只有 Default，但保留 rest/CLI 的完整形状）。</summary>
    public IReadOnlyList<string> GetQueues()
    {
        lock (_gate)
        {
            // G05：父队列即使没有任务也要出现在列表里，否则导航树会缺一层。
            return QueueTree.All(_tasks.Values.Select(t => t.Queue), Config);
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
            SiphonLog.Info(L10n.T("检测到系统休眠/挂起结束，重新评估调度器与限额状态"));
        }

        var changed = false;
        try
        {
            // H14：RSS 轮询——有启用的源时每 15 分钟真实抓取并入队（fire-and-forget，异常不外抛）。
            if (nowUtc - _lastRssPollUtc >= RssManager.PollInterval && RssFeedStore.Load().Any(feed => feed.Enabled))
            {
                _lastRssPollUtc = nowUtc;
                _ = _rssManager.CheckAllAsync(force: false)
                    .ContinueWith(static task => SiphonLog.Warn(L10n.T("RSS 轮询异常：{0}", task.Exception?.GetBaseException().Message)),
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
                    ? L10n.T("空闲 {0:0.#} 分钟，切换到空闲限速 {1}", idle.TotalMinutes, Config.IdleSpeedLimit)
                    : L10n.T("恢复用户输入，还原常驻限速"));
                changed = true;
            }

            changed |= UpdateQuota();
            changed |= EvaluateScheduler(wokeFromSleep);
            ArmRtcWakeTimer();
        }
        catch (Exception ex)
        {
            SiphonLog.Exception(L10n.T("自动化检查失败"), ex);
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
                SiphonLog.Info(L10n.T("每小时配额已用尽（{0} / ", TaskNaming.FormatBytes(_quotaUsedBytes)) +
                               L10n.T("{0}），暂停活动任务至下一个整点", TaskNaming.FormatBytes(limit)));

                foreach (var task in _tasks.Values.Where(t => t.State == DownloadState.Downloading))
                {
                    task.State = DownloadState.Stopped;
                    task.WasActive = false;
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
                SiphonLog.Info(L10n.T("队列「{0}」每小时配额已用尽（{1} / ", queue, TaskNaming.FormatBytes(queueUsed)) +
                               L10n.T("{0}），仅暂停该队列（含子队列），其他队列继续", TaskNaming.FormatBytes(queueLimit)));

                // 子树范围一次性算好，避免在循环里反复走层级。
                var subtree = new HashSet<string>(QueueTree.Subtree(Config, queue), StringComparer.OrdinalIgnoreCase);
                foreach (var task in _tasks.Values.Where(t =>
                             t.State == DownloadState.Downloading &&
                             subtree.Contains(QueueTree.Normalize(t.Queue))))
                {
                    task.State = DownloadState.Stopped;
                    task.WasActive = false;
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
            SiphonLog.Info(L10n.T("队列配额重置，恢复 {0} 个此前被队列配额暂停的任务", resumedCount));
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
                    task.WasActive = false;
                    _dirty = true;
                    resumed++;
                }
            }

            _quotaPaused.Clear();
            _quotaExhausted = false;
        }

        if (resumed > 0)
        {
            SiphonLog.Info(L10n.T("配额重置，恢复 {0} 个此前被配额暂停的任务", resumed));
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
            task.WasActive = false;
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
            _schedulerState = L10n.T("未启用");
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
                    _schedulerState = L10n.T("启动时已启动队列");
                    SiphonLog.Info(L10n.T("调度器：启动时启动队列"));
                    StartQueue();
                    return true;
                }

                return false;

            case "once":
                if (!DateTime.TryParse(Config.SchedulerOnceAt, out var onceAt))
                {
                    _schedulerState = L10n.T("一次性时间格式无效（需要 yyyy-MM-dd HH:mm）");
                    return false;
                }

                if (_schedulerOnceFired)
                {
                    _schedulerState = L10n.T("已在 {0:yyyy-MM-dd HH:mm} 启动队列", onceAt);
                    return false;
                }

                if (string.Equals(Config.SchedulerOnceDone, Config.SchedulerOnceAt,
                        StringComparison.Ordinal))
                {
                    _schedulerOnceFired = true;
                    _schedulerState = L10n.T("一次性调度已完成（{0:yyyy-MM-dd HH:mm}）", onceAt);
                    return false;
                }

                if (now >= onceAt)
                {
                    _schedulerOnceFired = true;
                    Config.SchedulerOnceDone = Config.SchedulerOnceAt;
                    Config.Save();
                    _schedulerState = L10n.T("已在 {0:yyyy-MM-dd HH:mm} 启动队列", onceAt);
                    SiphonLog.Info(L10n.T("调度器：一次性启动（{0:yyyy-MM-dd HH:mm}）", onceAt));
                    StartQueue();
                    return true;
                }

                _schedulerState = L10n.T("等待 {0:yyyy-MM-dd HH:mm}", onceAt);
                return false;

            default:
                if (!TryParseTimeOfDay(Config.SchedulerStartTime, out var start) ||
                    !TryParseTimeOfDay(Config.SchedulerStopTime, out var stop) ||
                    start == stop)
                {
                    _schedulerState = L10n.T("每日开始/停止时间格式无效（需要 HH:mm，且二者不能相同）");
                    return false;
                }

                var time = now.TimeOfDay;
                var within = start < stop
                    ? time >= start && time < stop
                    : time >= start || time < stop;

                if (within && !_schedulerWindowActive)
                {
                    _schedulerWindowActive = true;
                    _schedulerState = L10n.T("运行窗口 {0:hh\\:mm}–{1:hh\\:mm}", start, stop);
                    SiphonLog.Info(L10n.T("调度器：进入运行窗口 {0:hh\\:mm}–{1:hh\\:mm}", start, stop) +
                                   (wokeFromSleep ? L10n.T("（休眠恢复补判定）") : ""));
                    StartQueue();
                    return true;
                }

                if (!within && _schedulerWindowActive)
                {
                    _schedulerWindowActive = false;
                    _schedulerState = L10n.T("窗口外（{0:hh\\:mm}–{1:hh\\:mm}）", start, stop);
                    SiphonLog.Info(L10n.T("调度器：离开运行窗口，停止队列"));
                    StopQueue();
                    return true;
                }

                _schedulerState = within
                    ? L10n.T("运行窗口 {0:hh\\:mm}–{1:hh\\:mm}", start, stop)
                    : L10n.T("窗口外（{0:hh\\:mm}–{1:hh\\:mm}）", start, stop);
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
                return L10n.T("已完成");
            }

            return DateTime.TryParse(Config.SchedulerOnceAt, out var onceAt)
                ? $"{onceAt:yyyy-MM-dd HH:mm}"
                : "";
        }

        if (Config.SchedulerMode == "startup")
        {
            return L10n.T("下一次启动");
        }

        if (!TryParseTimeOfDay(Config.SchedulerStartTime, out var start) ||
            !TryParseTimeOfDay(Config.SchedulerStopTime, out var stop))
        {
            return "";
        }

        return _schedulerWindowActive
            ? L10n.T("停止于 {0:hh\\:mm}", stop)
            : L10n.T("开始于 {0:hh\\:mm}", start);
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
            _rtcState = L10n.T("未设置（当前模式无唤醒点）");
            return;
        }

        var due = new DateTimeOffset(next.Value);
        if (_wakeTimer.Arm(due.ToUniversalTime(), out var error))
        {
            _rtcDue = next;
            _rtcState = L10n.T("已设置 {0:yyyy-MM-dd HH:mm:ss}", next);
            SiphonLog.Info(L10n.T("RTC 定时唤醒已设置：{0:yyyy-MM-dd HH:mm:ss}", next));
        }
        else
        {
            // 记录 due 避免每秒重复尝试与刷屏；修改调度设置可重新尝试。
            _rtcDue = next;
            _rtcState = L10n.T("设置失败：{0}", error);
            SiphonLog.Warn(L10n.T("RTC 定时唤醒设置失败：{0}", error));
        }
    }
    private static bool TryParseTimeOfDay(string? text, out TimeSpan value)
    {
        return TimeSpan.TryParseExact((text ?? "").Trim(), new[] { @"hh\:mm", @"h\:mm" },
            System.Globalization.CultureInfo.InvariantCulture, out value)
            || TimeSpan.TryParse((text ?? "").Trim(), System.Globalization.CultureInfo.InvariantCulture,
                out value);
    }
}
