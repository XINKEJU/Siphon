import Foundation
import AppKit
import Combine

// MARK: - 调度 tick / 时段窗口 / 配额 / Boost / 网络切换

extension DownloadStore {
    /// 15-second tick (HyperDM): enforce the download window and completion actions.
    func startSchedulerTick() {
        if let d = UserDefaults.standard.data(forKey: PreferenceKey.scheduleWindow),
           let w = try? JSONDecoder().decode(ScheduleWindow.self, from: d) {
            scheduleWindow = w
        }
        schedulerTimer = Timer.publish(every: 15, on: .main, in: .common)
            .autoconnect()
            .sink { [weak self] _ in self?.tick() }
        // 睡眠期间 Timer 不走：一醒来就立刻评估时段窗口/限额，而不是等下一个
        // tick。真正的 RTC 唤醒需要 root（pmset schedule wake），此处不做。
        wakeObserver = NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.didWakeNotification, object: nil, queue: .main
        ) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self else { return }
                self.rolloverQuotaIfNeeded()
                self.tick()
            }
        }
    }

    func tick() {
        rolloverQuotaIfNeeded()
        let window = scheduleWindow
        if window.isValid {
            if window.contains() {
                // Reopen: resume everything we auto-paused.
                let ids = autoPausedByWindow
                autoPausedByWindow.removeAll()
                for id in ids where tasks.first(where: { $0.id == id })?.state == .paused {
                    resume(id)
                }
            } else {
                for t in tasks where t.state == .active {
                    autoPausedByWindow.insert(t.id)
                    pause(t.id)
                }
            }
        }
        // 队列自身的时段也必须停掉已在运行的任务：nextToStart 只拦住新任务，
        // 否则窗口结束后该队列里的下载仍会继续跑到完成。
        for t in tasks where t.state == .active {
            guard let q = queues.queue(named: t.queueName) ?? queues.queues.first else { continue }
            if !q.isActive() {
                autoPausedByQueue.insert(t.id)
                pause(t.id)
            }
        }
        if !autoPausedByQueue.isEmpty {
            var toResume: [UUID] = []
            var stale: [UUID] = []
            for id in autoPausedByQueue {
                guard let t = tasks.first(where: { $0.id == id }) else { stale.append(id); continue }
                let q = queues.queue(named: t.queueName) ?? queues.queues.first
                if t.state == .paused, let q, q.isActive() {
                    toResume.append(id)
                } else if t.state != .paused || q == nil {
                    stale.append(id)
                }
            }
            for id in stale { autoPausedByQueue.remove(id) }
            for id in toResume {
                autoPausedByQueue.remove(id)
                resume(id)
            }
        }
        // Keep-awake while anything is active (ABD KeepAwakeManager).
        if tasks.contains(where: { $0.state == .active }) { keepAwake.begin() }
        else { keepAwake.end() }
        // Turtle `.auto`: re-fold the global cap when the quiet-hours window flips,
        // so daytime traffic is released and night traffic re-throttled without a
        // manual toggle.
        if turtleConfig.mode == .auto,
           turtleConfig.effectiveLimit() != lastTurtleEffective {
            lastTurtleEffective = turtleConfig.effectiveLimit()
            applyEffectiveGlobalLimit()
        }
        // "Only while I'm using the computer": crossing the idle threshold
        // re-applies (or lifts) the cap without waiting for a settings change.
        if limitOnlyWhenActive {
            let active = Self.userIsActive()
            if active != lastActiveState {
                lastActiveState = active
                applyEffectiveGlobalLimit()
            }
        }
        // Completion action: only a fully successful batch may trigger it.
        // "No active/pending task" is NOT the same thing — a user who pauses
        // everything (or whose downloads all failed) would get an automatic
        // shutdown/sleep 15 seconds later.
        if completionAction != .none,
           !tasks.isEmpty,
           tasks.allSatisfy({ $0.state == .completed }),
           UserDefaults.standard.object(forKey: PreferenceKey.completionActionFired) == nil {
            UserDefaults.standard.set(true, forKey: PreferenceKey.completionActionFired)
            let action = completionAction
            Task { @MainActor in
                try? await Task.sleep(nanoseconds: 3_000_000_000) // engine teardown grace
                action.run()
            }
        }
        // A queue's time window may have just opened; give pending tasks slots.
        if tasks.contains(where: { $0.state == .pending }) {
            Task { await schedule() }
        }
        persistProgressIfNeeded()
        enforceBoost()
    }

    /// Progress-only persistence, throttled to once per 30 s and skipped when
    /// no active download moved a single byte. Writing the whole list on every
    /// scheduler pass was a steady background cost with no user-visible gain.
    func persistProgressIfNeeded() {
        let now = Date()
        guard now.timeIntervalSince(lastProgressSaveAt) >= 30 else { return }
        let active = tasks.filter { $0.state == .active }
        guard !active.isEmpty else { return }
        let changed = active.contains {
            lastSavedProgress[$0.id] != $0.progress.downloadedBytes
        }
        guard changed else { return }
        lastProgressSaveAt = now
        for t in active { lastSavedProgress[t.id] = t.progress.downloadedBytes }
        save()
    }

    // MARK: - 每小时下载限额（J7）

    static func currentHourBucket() -> Int64 {
        Int64(Date().timeIntervalSince1970 / 3600)
    }

    var hourlyQuotaBytes: Int64 { Int64(hourlyQuotaMB) * 1_048_576 }

    /// Called from the progress path with the bytes added by this tick. Only the
    /// tasks paused *by the quota* are recorded, so the hourly rollover cannot
    /// undo a pause the user asked for.
    func noteQuota(bytes: Int64) {
        guard hourlyQuotaMB > 0, bytes > 0 else { return }
        rolloverQuotaIfNeeded()
        hourlyQuotaUsedBytes += bytes
        guard hourlyQuotaUsedBytes >= hourlyQuotaBytes else { return }
        let active = tasks.filter { $0.state == .active }
        guard !active.isEmpty else { return }
        for task in active {
            quotaPaused.insert(task.id)
            pause(task.id)
        }
        DiagnosticLog.shared.log("hourly quota reached (\(hourlyQuotaMB) MB), paused \(active.count) task(s)")
    }

    func rolloverQuotaIfNeeded() {
        let bucket = Self.currentHourBucket()
        guard bucket != quotaHourBucket else { return }
        quotaHourBucket = bucket
        hourlyQuotaUsedBytes = 0
        resumeQuotaPaused()
    }

    func resumeQuotaPaused() {
        let ids = quotaPaused
        quotaPaused.removeAll()
        for id in ids where tasks.first(where: { $0.id == id })?.state == .paused {
            resume(id)
        }
    }

    /// Boost 独占：被标记的任务处于活动/待启动时，其余活动任务让位暂停；
    /// 独占任务完成、暂停或被移除后，把让位的任务恢复为待启动。
    func enforceBoost() {
        guard let boosted = tasks.first(where: { $0.boost }) else {
            restoreBoostPaused()
            return
        }
        guard boosted.state == .active else {
            restoreBoostPaused()
            return
        }
        for t in tasks where t.id != boosted.id && t.state == .active {
            boostPausedIDs.insert(t.id)
            pause(t.id)
        }
    }

    func restoreBoostPaused() {
        guard !boostPausedIDs.isEmpty else { return }
        let ids = boostPausedIDs
        boostPausedIDs.removeAll()
        for id in ids where tasks.first(where: { $0.id == id })?.state == .paused {
            resume(id)
        }
    }

    public func resetCompletionLatch() {
        UserDefaults.standard.removeObject(forKey: PreferenceKey.completionActionFired)
    }

    // MARK: - 网络变化（断网 / 计费网络）

    /// 断网瞬间让几十条连接各自超时，比主动暂停糟糕得多：进度会留下大量
    /// 半截分片、失败计数还会污染重试策略。这里统一「先停后起」。
    public func handleNetworkChange(_ status: NetworkStatus) {
        let settings = NetworkPolicy.Settings.current
        if let reason = NetworkPolicy.pauseReason(for: status, settings: settings) {
            guard networkPauseReason != reason else { return }
            networkPauseReason = reason
            var paused = 0
            for t in tasks where t.state == .active || t.state == .pending {
                autoPausedByNetwork.insert(t.id)
                pause(t.id)
                paused += 1
            }
            if paused > 0 {
                SystemPresence.shared.showNotice(title: "下载已暂停", body: reason.displayText)
            }
        } else {
            guard networkPauseReason != nil || !autoPausedByNetwork.isEmpty else { return }
            networkPauseReason = nil
            let ids = autoPausedByNetwork
            autoPausedByNetwork.removeAll()
            for id in ids where tasks.first(where: { $0.id == id })?.state == .paused {
                resume(id)
            }
        }
    }
}
