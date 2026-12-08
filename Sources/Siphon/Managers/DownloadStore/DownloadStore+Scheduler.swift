import Foundation

// MARK: - 调度：引擎路由与并发槽位

extension DownloadStore {
    /// 任务 → 引擎：yt-dlp 任务走专用引擎，其余按协议路由。
    func engine(for task: DownloadTask) -> (any DownloadEngine)? {
        if task.ytdlp { return ytdlpEngine }
        if task.gallerydl { return galleryEngine }
        return engines[task.protocol]
    }

    /// 浏览器接管前的同步可行性判断。必须在 HTTP 应答里给出结论：一旦回了
    /// `ok`，浏览器就会取消自己的下载，之后任何失败都等于把文件丢掉。
    /// 这里只判断能瞬间确定的部分（scheme 是否认识、当前有没有对应引擎）；
    /// `normalize()` 网关解析失败等异步错误仍发生在应答之后，属于已知限制。
    public func canAcceptBrowserURL(_ raw: String) -> Bool {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty,
              let url = URL(string: trimmed),
              let scheme = url.scheme?.lowercased(),
              URISchemes.all.contains(scheme) else { return false }
        return engines[DownloadProtocol.detect(from: url)] != nil
    }

    /// Record a scheduling failure without writing through a stale index. A task
    /// that was paused or removed while its engine was starting keeps that state.
    func markTaskError(_ id: UUID, _ message: String) {
        guard let i = tasks.firstIndex(where: { $0.id == id }),
              tasks[i].state == .pending || tasks[i].state == .active else { return }
        tasks[i].state = .error
        tasks[i].errorDescription = message
        broadcastTask(tasks[i])
        SystemPresence.shared.refresh(tasks: tasks)
    }

    /// Start pending tasks up to available slots (queue-aware). A task that was already
    /// submitted is *resumed*, never re-submitted. Re-entrant calls (engine callbacks
    /// arrive while we are awaiting `submit`) are coalesced into one follow-up pass.
    func schedule() async {
        // 全局下载时段之外一律不启动新任务。tick() 仍会在时段重新开启后触发
        // 调度；若不在这里拦截，时段外的 pending 任务会被每个 tick 启动一次、
        // 再被下一个 tick 暂停，形成周期性的偷偷下载。
        if scheduleWindow.isValid, !scheduleWindow.contains() { return }
        if isScheduling { needsReschedule = true; return }
        isScheduling = true
        defer {
            isScheduling = false
            if needsReschedule {
                needsReschedule = false
                Task { await self.schedule() }
            }
        }

        let slots = max(0, queues.globalConcurrent - tasks.filter { $0.state == .active }.count)
        let ids = queues.nextToStart(from: tasks, slots: slots)
        let activeByQueue = Dictionary(grouping: tasks.filter { $0.state == .active }) {
            $0.queueName
        }.mapValues(\.count)
        var startingByQueue: [String: Int] = [:]
        // 独占带宽生效时只允许 Boost 任务占用新槽位。
        let boostID = tasks.first(where: { $0.boost && $0.state == .active })?.id
        let now = Date()
        for id in ids {
            if let boostID, boostID != id { continue }
            guard let i = tasks.firstIndex(where: { $0.id == id }) else { continue }
            // 任务级定时：到点前保持 pending，不占用连接；15 秒 tick 会再次调度。
            if let startAt = tasks[i].startAt, startAt > now { continue }
            // Copy the task value: every await below lets UI code mutate `tasks`
            // (pause/remove/reorder). A cached index is therefore unsafe.
            let task = tasks[i]
            guard let eng = engine(for: task) else {
                markTaskError(id, "没有可处理 \(task.protocol.displayName) 的引擎")
                continue
            }
            if let attemptIndex = tasks.firstIndex(where: { $0.id == id }) {
                tasks[attemptIndex].lastAttemptAt = Date()
            }
            do {
                if submitted.contains(id) {
                    // aria2 的 submitted 标记可能指向一个已经失效的 GID（adopt
                    // 未匹配、aria2 在 restartAria2 之外重启）。resume() 找不到
                    // GID 会静默返回，任务却会被标成 active，永远卡在“下载中”。
                    if task.protocol.transport == .aria2, aria2?.hasSession(for: id) != true {
                        submitted.remove(id)
                        try await eng.submit(task)
                        submitted.insert(id)
                    } else {
                        await eng.resume(id)
                    }
                } else {
                    try await eng.submit(task)
                    submitted.insert(id)
                }
                // The task may have been paused, removed or failed by an engine
                // callback while we awaited. Never write through the old index.
                guard tasks.first(where: { $0.id == id })?.state == .pending else {
                    if !tasks.contains(where: { $0.id == id }) {
                        submitted.remove(id)
                        await eng.remove(id)
                    }
                    continue
                }
                // Re-apply the saved per-task cap, folded under the queue's
                // aggregate cap (shared evenly among its running tasks).
                let cap = effectiveCap(for: task,
                                       activeInQueue: activeByQueue[task.queueName] ?? 0,
                                       starting: startingByQueue[task.queueName] ?? 0)
                if let cap {
                    await eng.setTaskSpeedLimit(id, bytesPerSec: cap)
                }
                guard let finalIndex = tasks.firstIndex(where: { $0.id == id }),
                      tasks[finalIndex].state == .pending else { continue }
                tasks[finalIndex].state = .active
                startingByQueue[task.queueName, default: 0] += 1
            } catch {
                markTaskError(id, error.localizedDescription)
                if !tasks.contains(where: { $0.id == id }) {
                    submitted.remove(id)
                    await eng.remove(id)
                }
            }
        }
    }

    /// Effective per-task cap = min(saved per-task cap, queue share). The queue
    /// limit is divided by the number of tasks that will be active in it once
    /// this task starts; `0` means the queue is unlimited.
    func effectiveCap(for task: DownloadTask, activeInQueue: Int,
                              starting: Int) -> Int64? {
        SpeedPolicy.effectiveTaskCap(saved: taskSpeedLimits[task.id],
                                     queueLimit: queues.queue(named: task.queueName)?.speedLimit ?? 0,
                                     activeInQueue: activeInQueue,
                                     starting: starting)
    }

    /// Recompute caps for every active task after a task pause/completion or
    /// a queue-definition change, so a freed share goes to the remaining tasks.
    func reapplyTaskCaps() async {
        let activeByQueue = Dictionary(grouping: tasks.filter { $0.state == .active }) {
            $0.queueName
        }.mapValues(\.count)
        for task in tasks where task.state == .active {
            guard let eng = engine(for: task) else { continue }
            let cap = effectiveCap(for: task,
                                   activeInQueue: max(0, (activeByQueue[task.queueName] ?? 1) - 1),
                                   starting: 0)
            await eng.setTaskSpeedLimit(task.id, bytesPerSec: cap)
        }
    }

    /// Queue definitions are edited in Settings; re-arm scheduling and caps.
    public func refreshQueueLimits() {
        Task { await reapplyTaskCaps() }
        Task { await schedule() }
        Task { await aria2?.setGlobalConcurrent(queues.globalConcurrent) }
    }

    /// Commit a queue-definition edit from Settings, migrating tasks that
    /// reference a renamed queue. `QueueManager.replaceAll` only rewrites the
    /// definitions; without this migration a renamed queue leaves its pending
    /// tasks permanently invisible to `nextToStart`.
    public func replaceQueues(_ newQueues: [DownloadQueue]) {
        var renames: [String: String] = [:]
        for candidate in newQueues where !candidate.name.isEmpty {
            guard let old = queues.queues.first(where: { $0.id == candidate.id }),
                  old.name != candidate.name,
                  !newQueues.contains(where: { $0.id != candidate.id && $0.name == candidate.name })
            else { continue }
            renames[old.name] = candidate.name
        }
        // A queue removed by a wholesale replace must not strand its tasks:
        // `nextToStart` skips any task whose queue name no longer resolves.
        // The Settings UI deletes through `deleteQueue`, but replaceQueues is a
        // public API (automation/MDM can call it), so it must migrate too.
        let survivingIDs = Set(newQueues.map(\.id))
        let newNames = Set(newQueues.map(\.name))
        // A queue recreated under the same name still resolves, so its tasks
        // must stay put — only genuinely vanished names fall back to Default.
        let removedNames = Set(queues.queues
            .filter { !survivingIDs.contains($0.id) && !newNames.contains($0.name) }
            .map(\.name))
        if !renames.isEmpty || !removedNames.isEmpty {
            for i in tasks.indices {
                let name = tasks[i].queueName
                if removedNames.contains(name) {
                    tasks[i].queueName = "Default"
                } else if let newName = renames[name] {
                    tasks[i].queueName = newName
                }
            }
            save()
        }
        queues.replaceAll(newQueues)
        refreshQueueLimits()
    }

    /// Delete a queue. Tasks reference queues by name, so they must be moved
    /// back to Default first — otherwise `nextToStart` would skip them forever.
    /// The Default queue itself cannot be deleted.
    public func deleteQueue(id: UUID) {
        guard let q = queues.queues.first(where: { $0.id == id }), q.name != "Default" else { return }
        for i in tasks.indices where tasks[i].queueName == q.name {
            tasks[i].queueName = "Default"
        }
        save()
        queues.remove(id)
        refreshQueueLimits()
    }
}
