import Foundation
import CoreGraphics

// MARK: - 限速与任务属性

extension DownloadStore {
    /// Validate before persisting. A non-numeric string used to be stored and
    /// then silently become "unlimited" via `Int64(...)`, leaving the user
    /// believing a cap was active. Keep the previous valid value and surface
    /// an error the settings UI (and the MDM progress panel) can display.
    public func applySpeedLimit(_ text: String) {
        switch SpeedPolicy.parseLimitText(text) {
        case .invalid:
            speedLimitError = "请输入 0 或正整数（字节/秒）；留空表示不限速。"
            return
        case .unlimited:
            speedLimitText = ""
        case .bytesPerSecond(let value):
            speedLimitText = String(value)
            // Remember custom values for the one-click row in Settings. Convert
            // bytes/s → KB/s with rounding; the shared rule drops built-in
            // presets, so they never take a slot away from a custom value.
            if value > 0,
               let next = SpeedLimitRecent.push(speedLimitRecent, Int((value + 512) / 1024)) {
                speedLimitRecent = next
            }
        }
        speedLimitError = nil
        applyEffectiveGlobalLimit()
    }

    /// Persist and push BitTorrent seeding preferences (Gopeed SeedRatio/SeedTime).
    /// `ratio`/`time` of 0 mean unlimited.
    public func applySeedSettings(ratio: Double, time: Int) {
        UserDefaults.standard.set(ratio, forKey: PreferenceKey.seedRatio)
        UserDefaults.standard.set(time, forKey: PreferenceKey.seedTime)
        Task {
            await aria2?.applySeedRatio(ratio)
            await aria2?.applySeedTime(time)
        }
    }

    /// `~0` is Quartz's "any event" sentinel. The failable initializer could
    /// return nil on a future SDK, so keep a safe fallback instead of
    /// force-unwrapping on every idle check.
    static let anyEventType: CGEventType = CGEventType(rawValue: ~0) ?? .null

    /// Whether the user touched the keyboard/mouse in the last minute. MDM treats
    /// that as "at the computer" for its `global_only_active` limit.
    static func userIsActive() -> Bool {
        let idle = CGEventSource.secondsSinceLastEventType(
            .combinedSessionState, eventType: Self.anyEventType)
        return idle < 60
    }

    /// Recompute and push the effective global cap = min(manual, turtle).
    /// Called whenever the manual limit text or the turtle config changes.
    func applyEffectiveGlobalLimit() {
        lastActiveState = Self.userIsActive()
        // A value persisted by an older build may still be malformed; never let
        // it silently turn into "unlimited" without the UI saying so.
        let manual: Int64?
        switch SpeedPolicy.parseLimitText(speedLimitText) {
        case .bytesPerSecond(let value): manual = value
        case .unlimited, .invalid: manual = nil
        }
        let effective = SpeedPolicy.effectiveGlobalLimit(
            manual: manual,
            turtle: turtleConfig.effectiveLimit(),
            onlyWhenActive: limitOnlyWhenActive,
            userIsActive: lastActiveState)
        SpeedLimitController.shared.setLimit(effective)
        Task {
            var seen = Set<ObjectIdentifier>()
            for engine in Array(engines.values) + [ytdlpEngine, galleryEngine] {
                if seen.insert(ObjectIdentifier(engine)).inserted {
                    await engine.setGlobalSpeedLimit(effective)
                }
            }
        }
    }

    /// Hot-updatable per-task speed cap (bytes/s). Effective rate is folded under
    /// the global cap by the engines. Persisted so the cap survives relaunch.
    public func setTaskSpeedLimit(_ id: UUID, _ bytesPerSec: Int64?) {
        if let v = bytesPerSec { taskSpeedLimits[id] = v }
        else { taskSpeedLimits.removeValue(forKey: id) }
        save()
        // The saved cap folds under the queue's aggregate share. The share is
        // divided among active tasks in THIS task's queue only (same accounting
        // as reapplyTaskCaps), not across every active task in the store.
        let effective = tasks.first(where: { $0.id == id }).flatMap { task in
            let activeInQueue = tasks.filter {
                $0.state == .active && $0.queueName == task.queueName
            }.count
            return effectiveCap(for: task,
                                activeInQueue: max(0, activeInQueue - 1),
                                starting: 0)
        }
        Task {
            for engine in Array(engines.values) + [ytdlpEngine, galleryEngine] {
                await engine.setTaskSpeedLimit(id, bytesPerSec: effective)
            }
        }
    }

    /// Change a task's scheduling priority (higher = starts sooner).
    public func setTaskPriority(_ id: UUID, _ priority: Int) {
        guard let i = tasks.firstIndex(where: { $0.id == id }) else { return }
        tasks[i].priority = priority
        save()
        broadcastTask(tasks[i])
        Task { await schedule() }
    }

    /// 切换独占带宽。整个任务列表里同时最多只有一个 Boost 任务。
    public func setBoost(_ id: UUID, _ on: Bool) {
        guard tasks.contains(where: { $0.id == id }) else { return }
        for i in tasks.indices {
            tasks[i].boost = on && tasks[i].id == id
        }
        if !on { restoreBoostPaused() }
        save()
        if let i = tasks.firstIndex(where: { $0.id == id }) { broadcastTask(tasks[i]) }
        enforceBoost()
        Task { await schedule() }
    }

    /// 每任务并发连接数（1...128，默认上限 32；Options 可解锁到 128）。
    /// 运行中的任务会在下一次续传/重试时采用新值。
    public func setTaskConnections(_ id: UUID, _ connections: Int) {
        guard let i = tasks.firstIndex(where: { $0.id == id }) else { return }
        tasks[i].connections = min(DownloadDefaults.maxAllowedConnections, max(1, connections))
        save()
        broadcastTask(tasks[i])
    }

    /// 任务级定时开始：`nil` 取消。到点前任务保持 pending，不占用连接。
    public func setTaskStartAt(_ id: UUID, _ startAt: Date?) {
        guard let i = tasks.firstIndex(where: { $0.id == id }) else { return }
        tasks[i].startAt = startAt
        save()
        broadcastTask(tasks[i])
        Task { await schedule() }
    }

    /// 任务级代理，写入 `Siphon.Proxy`（原生引擎与 aria2 都会读）。
    ///
    /// `nil` 或空串表示"跟随全局代理"并移除该选项；`direct` 明确绕过全局代理。
    /// 凭据（user:password@host）只存在任务选项里，与全局代理一致地随任务落盘。
    public func setTaskProxy(_ id: UUID, _ proxy: String?) {
        guard let i = tasks.firstIndex(where: { $0.id == id }) else { return }
        let trimmed = proxy?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        // Drop any casing variant so a stale key cannot shadow the new value.
        tasks[i].options = tasks[i].options.filter {
            $0.key.lowercased() != "siphon.proxy"
        }
        if !trimmed.isEmpty { tasks[i].options["Siphon.Proxy"] = trimmed }
        save()
        broadcastTask(tasks[i])
    }

    /// 当前任务代理（未设置时为 nil，表示跟随全局）。
    public func taskProxy(_ id: UUID) -> String? {
        guard let task = tasks.first(where: { $0.id == id }) else { return nil }
        let raw = task.options.first { $0.key.lowercased() == "siphon.proxy" }?.value
        let trimmed = raw?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        return trimmed.isEmpty ? nil : trimmed
    }

    /// HLS 画质：按 BANDWIDTH 选择；`nil` 为最高画质。下次开始/续传生效。
    public func setHLSBandwidth(_ id: UUID, _ bandwidth: Int?) {
        guard let i = tasks.firstIndex(where: { $0.id == id }) else { return }
        tasks[i].hlsBandwidth = bandwidth
        save()
        broadcastTask(tasks[i])
    }

    /// 读取 HLS 主播放列表里的画质档位（检查器按需调用）。
    public func hlsVariants(for task: DownloadTask)
        async -> [(url: URL, bandwidth: Int)] {
        (try? await HLSEngine.variants(for: task.source, options: task.options)) ?? []
    }

    /// 活跃任务的分段快照（仅原生 HTTP 引擎提供；其他引擎返回空）。
    public func segmentSnapshot(for id: UUID) -> [SegmentSnapshot] {
        guard let task = tasks.first(where: { $0.id == id }),
              let eng = engine(for: task) else { return [] }
        return eng.segmentSnapshot(for: id)
    }
}
