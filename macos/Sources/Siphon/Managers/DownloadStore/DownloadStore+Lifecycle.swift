import Foundation
import AppKit
import Combine

// MARK: - 生命周期（启动 / 停止 / aria2 / 后台定时器）

extension DownloadStore {
    /// Idempotent: `.task` modifiers can fire more than once, and Settings can request
    /// a restart. Registering engines twice would create duplicate RPC polling loops
    /// and replace live engine instances (losing their in-flight task state).
    public func start() async {
        guard !didStart else { return }
        didStart = true
        // 只有 aria2 会在 stop()/start() 之间真正重启：旧 GID 全部失效，
        // 需要把任务放回 pending 并重新 submit。原生 / curl / system 引擎实例
        // 在下面被复用，它们的 Job 和 submitted 标记仍然有效；若一并清空，
        // 同一目标会被新旧两个引擎实例同时写入。
        if didStartBefore {
            let aria2IDs = Set(tasks
                .filter { $0.protocol.transport == .aria2 }
                .map(\.id))
            submitted.subtract(aria2IDs)
            for i in tasks.indices
            where tasks[i].state == .active && tasks[i].protocol.transport == .aria2 {
                tasks[i].state = .pending
            }
        }
        didStartBefore = true

        // stop() 只真正关闭了 aria2；原生引擎的下载任务仍由原对象持有。
        // 这里复用已有实例，避免 old job 变孤儿、重新 submit 造成重复写入。
        if engines.isEmpty {
            let nativeEngines: [any DownloadEngine] = [
                HLSEngine(), DASHEngine(), ED2KEngine(),
                CurlEngine(), SystemTransferEngine(), LocalEngine(),
                HTTPDownloadEngine()
            ]
            for engine in nativeEngines {
                engine.delegate = self
                for p in engine.supportedProtocols { engines[p] = engine }
            }
        }
        ytdlpEngine.delegate = self
        galleryEngine.delegate = self
        await startAria2()
        // Engines are new objects after a restart: replay the persisted manual
        // and turtle caps instead of relying on a settings-change callback.
        applyEffectiveGlobalLimit()
        restoreIntegrations()
        startSchedulerTick()
        startFeedPolling()
        startSpeedTimer()
        // BitTorrent tracker auto-subscription: push merged trackers into aria2 and
        // keep them refreshed (Motrix tracker-manager model).
        TrackerManager.shared.onUpdate = { [weak self] trackers in
            Task { await self?.aria2?.applyBtTracker(trackers) }
        }
        TrackerManager.shared.start()
        autoResumeInterrupted()
    }

    /// 1 Hz sample of aggregate throughput for the live sparkline.
    func startSpeedTimer() {
        guard speedTimer == nil else { return }
        speedTimer = Timer.publish(every: 1, on: .main, in: .common)
            .autoconnect()
            .sink { [weak self] _ in
                guard let self else { return }
                var h = self.speedHistory
                h.append(self.aggregateSpeed)
                if h.count > self.speedHistoryMax { h.removeFirst() }
                self.speedHistory = h
            }
    }

    public func restartAria2() async {
        let wasActive = tasks.filter { $0.state == .active }.map(\.id)
        Aria2Bootstrap.shared.stop()
        await startAria2()
        // adoptPersistedSessions calls forcePauseAll on every session GID, so
        // restarting the engine used to leave previously active tasks paused
        // in aria2 while the UI still claimed "downloading". Re-arm them; if a
        // GID could not be adopted, schedule() submits a fresh one instead.
        for id in wasActive where tasks.first(where: { $0.id == id })?.state == .active {
            // The new aria2 instance only knows the GIDs it adopted from the
            // session file. For anything it did not adopt, drop the submitted
            // flag so schedule() re-adds the download instead of calling
            // resume() on a GID that does not exist in this instance.
            if let task = tasks.first(where: { $0.id == id }),
               task.protocol.transport == .aria2,
               aria2?.hasSession(for: id) != true {
                submitted.remove(id)
            }
            resume(id)
        }
    }

    func startAria2() async {
        aria2Ready = false
        do {
            try await Aria2Bootstrap.shared.start()
            let engine = Aria2Engine(endpoint: Aria2Bootstrap.shared.rpcURL,
                                     secret: Aria2Bootstrap.shared.rpcSecret)
            engine.delegate = self
            engine.startPolling()
            aria2 = engine
            // aria2 handles only the P2P family (BT / Magnet / Metalink / SFTP);
            // every other protocol is owned by the native / curl / system engines.
            for p in engine.supportedProtocols { engines[p] = engine }
            aria2Status = "已连接 aria2（用于 BT/Magnet/Metalink/SFTP）"
            aria2Ready = true
            startupError = nil
            Task { await engine.setGlobalConcurrent(queues.globalConcurrent) }
            // aria2 reloaded its session file (--input-file): re-bind the persisted
            // GIDs to the restored tasks and keep them paused until the user resumes.
            let sourcesByTask = Dictionary(tasks.map { ($0.id, $0.source.absoluteString) },
                                           uniquingKeysWith: { a, _ in a })
            let adopted = await engine.adoptPersistedSessions(sourcesByTask)
            submitted.formUnion(adopted)
            // Apply persisted seeding preferences (0 = unlimited) once aria2 is up.
            let ratio = UserDefaults.standard.double(forKey: PreferenceKey.seedRatio)
            let time = UserDefaults.standard.integer(forKey: PreferenceKey.seedTime)
            let upload = Self.storedGlobalUploadLimit
            Task {
                await self.aria2?.applySeedRatio(ratio)
                await self.aria2?.applySeedTime(time)
                // `max-overall-upload-limit` lives in aria2's own config, so it
                // has to be re-pushed after every restart.
                try? await self.torrentBackend?
                    .setGlobalUploadLimit(upload == 0 ? nil : upload)
            }
        } catch {
            aria2Status = "aria2 不可用（应用未正确打包 aria2c，BT/Magnet/Metalink/SFTP 暂不可用）"
            aria2Ready = false
            startupError = error.localizedDescription
        }
    }

    /// Hand tasks that were running at the last shutdown back to the scheduler.
    /// Called after every engine is registered (aria2 has also re-bound its
    /// persisted GIDs by then), so a resumed task continues from the engine's own
    /// resume state: aria2 session GID, `.part` sidecar, or segment sidecar.
    func autoResumeInterrupted() {
        let ids = interruptedIDs
        interruptedIDs.removeAll()
        // 默认关闭（opt-in）：以前默认开启，导致应用每次启动（例如浏览器把下载
        // 交给本应用而拉起进程时）都会自动把上次没下完的任务全部重新跑一遍，
        // 用户看到的就是「一打开浏览器就开始下载一堆东西」。需要时可在
        // 设置 → 自动化 里手动打开，或直接点「全部继续」。
        // `bool(forKey:)` 也会读取 NSArgumentDomain，命令行开关照常生效。
        let enabled = UserDefaults.standard.bool(forKey: PreferenceKey.autoResumeInterrupted)
        guard enabled, !ids.isEmpty else { return }
        for id in ids where tasks.first(where: { $0.id == id })?.state == .paused {
            resume(id)
        }
    }

    public func stop() {
        Aria2Bootstrap.shared.stop()
        aria2?.suspendPolling()
        aria2Ready = false
        aria2Status = "已停止"
        // Every start() re-creates these; leaving the old subscriptions alive
        // made a second start tick twice (double scheduling / speed samples).
        schedulerTimer?.cancel(); schedulerTimer = nil
        speedTimer?.cancel(); speedTimer = nil
        feedRefreshTimer?.cancel(); feedRefreshTimer = nil
        if let wakeObserver {
            NSWorkspace.shared.notificationCenter.removeObserver(wakeObserver)
            self.wakeObserver = nil
        }
        didStart = false   // allow a clean re-start if the window reappears
    }
}
