import Foundation

// MARK: - EngineDelegate 回调

extension DownloadStore {
    public func engineDidUpdate(taskID: UUID, progress: DownloadProgress) {
        let i: Int?
        if let cached = indexByID[taskID], cached < tasks.count, tasks[cached].id == taskID {
            i = cached
        } else {
            i = tasks.firstIndex(where: { $0.id == taskID })
            indexByID = Dictionary(uniqueKeysWithValues: tasks.enumerated().map { ($1.id, $0) })
        }
        guard let i else { return }
        // 持久化传输统计：只累计本次会话新增的字节（首次见到该任务时以当前值为基线）。
        let previous = statsLastBytes[taskID] ?? progress.downloadedBytes
        if progress.downloadedBytes > previous {
            let delta = progress.downloadedBytes - previous
            TransferStats.shared.addDownloaded(delta)
            noteQuota(bytes: delta)
        }
        statsLastBytes[taskID] = progress.downloadedBytes
        // A paused/completed engine can keep reporting its last sampled speed
        // (aria2's poll does). Clear it so the table stops showing a live rate
        // and ETA for a task that is not transferring anything.
        if tasks[i].state == .active {
            tasks[i].progress = progress
        } else {
            var settled = progress
            settled.speedBytesPerSec = 0
            settled.uploadSpeedBytesPerSec = nil
            tasks[i].progress = settled
        }
        // Feed the streaming server: it may only serve up to the bytes the engine
        // reports as downloaded (preallocated `.part` files are full-size from byte 0).
        PreviewRegistry.shared.update(taskID: taskID,
                                      downloaded: progress.downloadedBytes,
                                      total: progress.totalBytes)
        guard tasks[i].state == .active else { return }
        let now = Date()
        if now.timeIntervalSince(lastProgressPush[taskID] ?? .distantPast) >= 1 {
            lastProgressPush[taskID] = now
            broadcastTask(tasks[i])
            SystemPresence.shared.refresh(tasks: tasks)
        }
    }

    public func engineDidChangeState(taskID: UUID, state: DownloadState, error: Error?) {
        guard let i = tasks.firstIndex(where: { $0.id == taskID }) else { return }
        // A checksum failure was already surfaced; keep polling reports of "complete"
        // from silently clearing it again.
        if checksumFailed.contains(taskID), state != .error, state != .removed { return }
        // Aria2's poll() reports the current state every tick; skip the per-second
        // reschedule + full JSON re-encode when nothing actually changed.
        guard tasks[i].state != state else {
            if let error { tasks[i].errorDescription = error.localizedDescription }
            return
        }
        // Only real transitions reach here (aria2 polls the same state every
        // second), so the progress window's event tab stays meaningful.
        let eventText: String
        switch state {
        case .pending: eventText = MDMI18n.t("已加入队列")
        case .active: eventText = MDMI18n.t("开始下载")
        case .paused: eventText = MDMI18n.t("已暂停")
        case .completed: eventText = MDMI18n.t("下载完成")
        case .error: eventText = MDMI18n.t("失败：%@", error?.localizedDescription ?? "")
        case .removed: eventText = MDMI18n.t("已移除")
        }
        TaskEventLog.shared.record(eventText, taskID: taskID)
        // MDM's one retry: when a site refuses the clicked link itself (a one-time
        // link the browser already used), go on from the address the browser's
        // own download had reached. Other sites lose the old cookies.
        if state == .error, retryWithFinalURL(index: i) { return }
        // Engines that move bytes through an external process cannot verify inline.
        // Hold the completion transition until the store's own hash check finishes.
        if state == .completed, needsPostCompletionChecksum(tasks[i]) {
            // 引擎在校验期间可能重复上报 completed（aria2 轮询每秒一次）。
            // 必须等哈希结果再发布完成，否则归档/Webhook/完成动作会提前触发，
            // 随后校验失败又把任务改回 error。
            guard !checksumVerifying.contains(taskID) else { return }
            checksumVerifying.insert(taskID)
            let spec = tasks[i].checksum ?? ""
            let destination = tasks[i].destination
            Task {
                let outcome: ChecksumPolicy.Outcome = await Task.detached(priority: .utility) {
                    var isDirectory: ObjCBool = false
                    guard FileManager.default.fileExists(atPath: destination.path,
                                                         isDirectory: &isDirectory),
                          !isDirectory.boolValue else {
                        // Multi-file torrents / missing files have no single hash.
                        // Report "unverifiable" instead of claiming success.
                        return .unverifiable
                    }
                    do {
                        return try ChecksumVerifier.verify(fileAt: destination, spec: spec)
                            ? .verified : .mismatched
                    } catch {
                        // An unreadable file or an unsupported spec is a failure,
                        // never a silent pass.
                        return .mismatched
                    }
                }.value
                checksumVerifying.remove(taskID)
                // The list may have shifted (insert/remove) while hashing.
                guard let index = tasks.firstIndex(where: { $0.id == taskID }) else { return }
                switch outcome {
                case .verified:
                    checksumUnverified.remove(taskID)
                    applyState(index: index, state: .completed, error: nil)
                case .mismatched:
                    checksumFailed.insert(taskID)
                    // Quarantine the bad single file: leaving it at the real
                    // destination would let a retry treat it as already done.
                    Self.quarantineCorruptFile(at: destination)
                    applyState(index: index, state: .error,
                               error: NetFailure.checksumMismatch)
                case .unverifiable:
                    checksumUnverified.insert(taskID)
                    tasks[index].errorDescription = "校验和未验证"
                    applyState(index: index, state: .completed, error: nil)
                }
            }
            return
        }
        applyState(index: i, state: state, error: error)
    }

    /// Move a single-file failed download aside as `<name>.corrupt` so it is not
    /// mistaken for a valid result and a retry cannot short-circuit on it.
    /// Directories (multi-file torrents) and missing paths are left alone.
    static func quarantineCorruptFile(at url: URL) {
        var isDirectory: ObjCBool = false
        guard FileManager.default.fileExists(atPath: url.path, isDirectory: &isDirectory),
              !isDirectory.boolValue else { return }
        let dir = url.deletingLastPathComponent()
        let base = url.lastPathComponent + ".corrupt"
        var candidate = dir.appendingPathComponent(base)
        var n = 1
        while FileManager.default.fileExists(atPath: candidate.path) {
            candidate = dir.appendingPathComponent("\(base)-\(n)")
            n += 1
        }
        try? FileManager.default.moveItem(at: url, to: candidate)
    }

    /// One-shot fallback to the browser's final URL. Only retried before any byte
    /// was written, and only once — a second failure is a real one.
    func retryWithFinalURL(index i: Int) -> Bool {
        let task = tasks[i]
        func value(_ key: String) -> String? {
            task.options.first { $0.key.lowercased() == key.lowercased() }?.value
        }
        guard value("Siphon.FinalURL.Used") == nil,
              let raw = value("Siphon.FinalURL"),
              let final = URL(string: raw), final != task.source,
              let scheme = final.scheme?.lowercased(),
              scheme == "http" || scheme == "https",
              task.progress.downloadedBytes == 0 else { return false }

        var options = task.options
        options["Siphon.FinalURL.Used"] = "1"
        if final.host != task.source.host {
            for key in options.keys
            where ["cookie", "referer", "authorization"].contains(key.lowercased()) {
                options.removeValue(forKey: key)
            }
        }
        // A preallocated 0-byte file from the failed attempt would make the new
        // source look like a resume; clear it and its sidecars first.
        if let size = (try? FileManager.default.attributesOfItem(
                atPath: task.destination.path))?[.size] as? NSNumber,
           size.int64Value == 0 {
            try? FileManager.default.removeItem(at: task.destination)
            for part in MDMProduct.existingPartURLs(for: task.destination) {
                try? FileManager.default.removeItem(at: part)
            }
        }
        tasks[i].source = final
        tasks[i].options = options
        tasks[i].progress = DownloadProgress()
        tasks[i].errorDescription = nil
        tasks[i].state = .pending
        submitted.remove(task.id)
        save()
        DiagnosticLog.shared.log("fallback \(task.name) → \(final.absoluteString)")
        Task { await schedule() }
        return true
    }

    /// Delegates to the pure `ChecksumPolicy` so the coverage rule is unit-tested.
    func needsPostCompletionChecksum(_ task: DownloadTask) -> Bool {
        ChecksumPolicy.needsPostCompletionChecksum(
            isNative: task.protocol.transport == .native,
            ytdlp: task.ytdlp,
            checksum: task.checksum)
    }

    func applyState(index i: Int, state: DownloadState, error: Error?) {
        tasks[i].state = state
        // Recent ordering uses completion time, so a re-started task drops out
        // of Recent until it finishes again.
        if state == .completed { tasks[i].completedAt = Date() }
        else if state == .pending || state == .active { tasks[i].completedAt = nil }
        if let error { tasks[i].errorDescription = error.localizedDescription }
        if state == .completed {
            // Flag the finished file as an internet download so Gatekeeper applies its
            // first-launch checks (FluxDown mark_of_the_web).
            markDownloadQuarantine(tasks[i].destination)
            // Finder 的「简介 → 更多信息 → 来自何处」由这个 xattr 提供。
            // 下载器不写它，用户事后就再也说不清文件是从哪个地址来的。
            if PresenceDefaults.bool(PresenceDefaults.recordWhereFromsKey, default: true) {
                DownloadOriginMetadata.write(source: tasks[i].source.absoluteString,
                                             referrer: tasks[i].origin,
                                             to: tasks[i].destination)
            }
            // The `.part` file was atomically renamed; an open preview must follow.
            PreviewRegistry.shared.retarget(taskID: tasks[i].id,
                                            fileURL: tasks[i].destination,
                                            totalBytes: tasks[i].progress.totalBytes,
                                            downloadedBytes: tasks[i].progress.downloadedBytes)
            // Auto-extract archives and run any post-processing command (HyperDM model).
            ArchiveManager.shared.handleCompletion(of: tasks[i].destination)
            // Audible completion cue — independent of notification permission.
            SoundEvent.completed.play()
        }
        if state == .error {
            SoundEvent.failed.play()
        }
        // Persist `.error` too: otherwise the last saved record still says
        // "active", and the auto-resume-on-launch feature would retry a task
        // that had already failed.
        if state == .completed { TransferStats.shared.recordCompletion(success: true) }
        else if state == .error { TransferStats.shared.recordCompletion(success: false) }
        if state.isTerminal || state == .error { save() }
        // Task-event webhook: fire on every terminal transition (FluxDown model).
        if state == .completed || state == .error || state == .removed {
            let t = tasks[i]
            DiagnosticLog.shared.log("\(state.rawValue) \(t.name) "
                + "\(t.progress.downloadedBytes)/\(t.progress.totalBytes)"
                + (t.errorDescription.map { " error=\($0)" } ?? ""))
            WebhookManager.shared.deliver(task: .init(
                id: t.id, name: t.name, url: t.source.absoluteString,
                state: state.rawValue,
                downloadedBytes: t.progress.downloadedBytes,
                totalBytes: t.progress.totalBytes,
                error: t.errorDescription))
        }
        broadcastTask(tasks[i])
        SystemPresence.shared.taskStateChanged(tasks[i])
        SystemPresence.shared.refresh(tasks: tasks)
        enforceBoost()
        if state.isTerminal {
            // A finished/paused task frees its share of the queue cap.
            Task { await reapplyTaskCaps() }
        }
        Task { await schedule() }
    }

    /// One SSE frame describing a task. JSON stays single-line so the
    /// `data:` framing in `NativeMessagingServer` cannot be split.
    func broadcastTask(_ task: DownloadTask, stateOverride: String? = nil) {
        guard let server = nativeMessaging else { return }
        let payload: [String: Any] = [
            "id": task.id.uuidString,
            "name": task.name,
            "url": task.source.absoluteString,
            "state": stateOverride ?? task.state.rawValue,
            "downloaded": task.progress.downloadedBytes,
            "total": task.progress.totalBytes,
            "speed": task.progress.speedBytesPerSec,
            "peers": task.progress.connectedPeers,
            "priority": task.priority
        ]
        guard let data = try? JSONSerialization.data(withJSONObject: payload),
              let json = String(data: data, encoding: .utf8) else { return }
        server.broadcast(json)
    }
}
