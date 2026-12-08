import Foundation
import CryptoKit
import os

extension HTTPDownloadEngine {

    func transfer(_ job: Job, destination finalURL: URL) async -> TransferOutcome {
        let task = job.task
        let out = writingURL(for: finalURL)
        // Stale multi-NIC temp files from a crashed session are garbage: the
        // tail is re-planned (or fetched natively) on resume.
        let dir = out.deletingLastPathComponent()
        if let stale = try? FileManager.default.contentsOfDirectory(
            at: dir, includingPropertiesForKeys: nil) {
            for f in stale where f.lastPathComponent.hasPrefix(".siphon-mnic-")
                    && f.lastPathComponent.hasSuffix(".part") {
                try? FileManager.default.removeItem(at: f)
            }
        }

        // Per-host overrides (AB DM PerHostSettingsManager): merge any custom
        // User-Agent into the headers actually sent for this transfer.
        let perHost = PerHostSettings.shared.rule(for: job.source.host ?? "")
        var headers = Self.wireHeaders(task.options)
        if let ua = perHost?.userAgent, !ua.isEmpty {
            headers["User-Agent"] = ua
        }
        // Credentials were issued for `task.source`. A mirror on another site must
        // not receive them; redirects are re-scoped per hop by the session delegate.
        job.effectiveHeaders = CredentialScope.headers(headers, from: task.source, to: job.source)

        // Probe remote size / range support / validators. A form the browser posted
        // again is a single POST: probing with HEAD/Range would not describe it.
        var info = ProbeInfo()
        if job.postBody == nil {
            do { info = try await probe(url: job.source, headers: job.effectiveHeaders,
                                        task: task) }
            catch { dbg("probe failed: \(error)"); return .failed(error) }
        } else if let expected = Self.expectedSize(task), expected > 0 {
            info.total = expected
            info.knownTotal = true
        }
        // The browser already knew the size: use it when our probe could not.
        if info.total == 0, let expected = Self.expectedSize(task) {
            info.total = expected
            info.knownTotal = true
        }
        dbg("probe total=\(info.total) canRange=\(info.canRange) etag=\(info.etag ?? "nil")")

        // Disk space precheck (FluxDown disk_space.rs): fail with a clear error
        // instead of dying at 99%.
        if info.total > 0 {
            let existing: Int64 = ((try? FileManager.default.attributesOfItem(
                atPath: out.path))?[.size] as? NSNumber)?.int64Value ?? 0
            let needed = info.total - existing
            if let fs = try? FileManager.default.attributesOfFileSystem(
                forPath: out.deletingLastPathComponent().path),
               let free = (fs[.systemFreeSize] as? NSNumber)?.int64Value,
               free < needed {
                return .failed(NetFailure.unknown("磁盘空间不足：需要约 \(needed / 1_048_576) MB"))
            }
        }

        // Conditional GET (aria2 --conditional-get): the destination file
        // already exists from an earlier download. Ask the server whether it
        // changed since the file's mtime — 304 means the local copy is current:
        // finish the task without transferring. A pending sidecar means this is
        // a real resume, so the check is skipped then.
        if job.postBody == nil,
           let mtime = try? FileManager.default.attributesOfItem(
                atPath: finalURL.path)[.modificationDate] as? Date,
           Sidecar.load(for: out)?.parts.isEmpty != false {
            var cond = job.effectiveHeaders
            cond["If-Modified-Since"] = Self.httpDate(mtime)
            if await notModified(url: job.source, headers: cond, task: task) {
                dbg("conditional-get: 304, local file is current")
                let existing = fileSize(finalURL) ?? 0
                var p = DownloadProgress()
                p.totalBytes = existing; p.downloadedBytes = existing
                await delegate?.engineDidUpdate(taskID: task.id, progress: p)
                return .completed
            }
        }

        // Already complete on disk? The output file is PRE-ALLOCATED to the full
        // size (truncate), so file size alone proves nothing. Only the explicit
        // `completed` marker (written after every byte landed, before publish)
        // may short-circuit — 否则「预分配后崩溃」的零填充 .part、以及多网卡
        // 头段完成但尾段尚未拼接的状态，都会被当成品发布。
        if info.total > 0, fileSize(out) == info.total {
            let sc = Sidecar.load(for: out)
            if let sc, sc.completed == true {
                dbg("short-circuit: sidecar marks the transfer complete")
                var p = DownloadProgress()
                p.totalBytes = info.total; p.downloadedBytes = info.total
                await delegate?.engineDidUpdate(taskID: task.id, progress: p)
                // Publish first, then clear the sidecar — and never delete the
                // existing destination before the replacement succeeds.
                if out != finalURL {
                    do {
                        if FileManager.default.fileExists(atPath: finalURL.path) {
                            _ = try FileManager.default.replaceItemAt(finalURL, withItemAt: out)
                        } else {
                            try FileManager.default.moveItem(at: out, to: finalURL)
                        }
                    } catch {
                        return .failed(error)
                    }
                }
                Sidecar.clear(for: out)
                return .completed
            }
            if let sc {
                dbg("size matches but sidecar has \(sc.parts.count) pending part(s) — resuming")
            } else {
                dbg("size matches but sidecar is missing — interrupted preallocation, restarting")
            }
        }

        // --- resume validation: pin the remote file identity ---
        var sidecar = Sidecar.load(for: out)
        // A form POST has no usable Range: resuming the old cursor would write
        // the top of the response at the wrong offset. Post it again instead.
        if job.postBody != nil, sidecar != nil {
            Sidecar.clear(for: out)
            try? FileManager.default.removeItem(at: out)
            sidecar = nil
        }
        if let sc = sidecar {
            // Sidecar sanity: every recorded cursor must be backed by bytes on
            // disk (preallocated file when the size is known, high-water mark
            // otherwise). A cursor beyond the file size means the sidecar was
            // written by a buggy build — discard it rather than resume into
            // astronomical offsets.
            let unchanged = sc.total == info.total
                && sc.etag == info.etag && sc.lastModified == info.lastModified
                && (fileSize(out) ?? 0) >= maxPartCursor(sc)
            if !unchanged {
                // Remote changed or sidecar is junk: start over, cleanly.
                Sidecar.clear(for: out)
                try? FileManager.default.removeItem(at: out)
                sidecar = nil
            }
        }

        let canRange = info.canRange
        // Multi-source segment distribution (aria2 hybrid multi-source): when
        // the task carries mirrors and the primary is range-capable, probe each
        // mirror and keep those serving the same file. Workers then pull
        // different ranges from different sources, weighted by observed speed
        // (MirrorSelector). Credentials are re-scoped per mirror origin.
        var endpoints = [MirrorEndpoint(url: job.source, headers: job.effectiveHeaders)]
        if canRange, info.total >= Self.mirrorProbeMinSize, !task.mirrors.isEmpty {
            let probed = await Self.probeMirrors(task.mirrors, primary: job.source,
                                                 primaryEtag: info.etag, total: info.total,
                                                 baseHeaders: headers)
            endpoints += probed
            dbg("mirror probe: \(probed.count)/\(task.mirrors.count) usable")
        }

        // Known-zero-length body: there is nothing for the coordinator to
        // observe — a 0-byte part never advances `cursor`, so the worker loop
        // would spin forever. Publish an empty file and complete immediately.
        if info.knownTotal, info.total == 0 {
            dbg("probe: known 0-byte body, completing immediately")
            if !FileManager.default.fileExists(atPath: finalURL.path) {
                FileManager.default.createFile(atPath: finalURL.path, contents: nil)
            }
            try? FileManager.default.removeItem(at: out)
            Sidecar.clear(for: out)
            Sidecar.clear(for: finalURL)
            let p = DownloadProgress()
            await delegate?.engineDidUpdate(taskID: task.id, progress: p)
            return .completed
        }

        var parts: [SegmentCoordinator.Part]
        var multiNicTail: SecondaryPath?
        // Rebuild parts defensively: reject inverted ranges and rows that reach
        // past the size the server reports now. If nothing survives, fall
        // through to a fresh full-range split rather than handing the
        // coordinator an empty or out-of-bounds part list.
        let resumedParts: [SegmentCoordinator.Part] = {
            guard canRange, let sc = sidecar else { return [] }
            return sc.parts.compactMap { row -> SegmentCoordinator.Part? in
                guard row.count >= 3 else { return nil }
                let start = row[0], cursor = row[1], end = row[2]
                guard start >= 0, cursor >= start, end >= cursor else { return nil }
                guard info.total <= 0 || end <= info.total - 1 else { return nil }
                return SegmentCoordinator.Part(start: start, cursor: cursor, end: end)
            }
        }()
        if !resumedParts.isEmpty {
            parts = resumedParts
            // A multi-NIC download's curl half lives outside the sidecar; a
            // resumed task must re-claim the uncovered tail natively.
            let covered = parts.map { $0.end }.max() ?? -1
            if info.total > 0, covered >= 0, covered < info.total - 1 {
                parts.append(SegmentCoordinator.Part(start: covered + 1, cursor: covered + 1,
                                                     end: info.total - 1))
            }
        } else if canRange, info.total >= Self.minSplit * 2 {
            // Multi-NIC aggregation: with ≥2 usable interfaces and a large
            // download, curl on a second interface pulls the tail half while the
            // native engine handles the head half (FluxDown multi_nic model).
            if let tail = Self.planSecondaryPath(url: job.source,
                                                 headers: job.effectiveHeaders,
                                                 total: info.total,
                                                 directory: out.deletingLastPathComponent()) {
                multiNicTail = tail
                parts = [SegmentCoordinator.Part(start: 0, cursor: 0,
                                                 end: tail.range.lowerBound - 1)]
                dbg("multi-NIC: \(tail.range.lowerBound)..<\(tail.range.upperBound) via \(tail.interface)")
            } else {
                parts = [SegmentCoordinator.Part(start: 0, cursor: 0, end: info.total - 1)]
            }
        } else {
            // Single stream — either the server has no ranges or the size is unknown;
            // unknown sizes use a sentinel end so approveWrite never truncates early.
            let end = info.total > 0 ? info.total - 1 : SegmentCoordinator.unknownEnd
            parts = [SegmentCoordinator.Part(start: 0, cursor: 0, end: end)]
        }

        // Resume accounting: bytes already on disk from previous sessions count
        // toward progress; otherwise a successful resume reports incompleteBody.
        let alreadyWritten = parts.reduce(Int64(0)) { $0 + max(0, $1.cursor - $1.start) }

        // 磁盘空间预检：稀疏文件不占真实空间，若等到写到一半才 ENOSPC，
        // 所有已下字节都会作废。已知总大小时在启动连接前先挡住。
        do {
            try DiskSpaceGuard.ensureCapacity(total: info.total,
                                              alreadyWritten: alreadyWritten,
                                              directory: out.deletingLastPathComponent())
        } catch {
            dbg("disk precheck failed: \(error.localizedDescription)")
            return .failed(error)
        }

        // Create the output ONLY when missing: createFile *overwrites* an existing
        // file, which would wipe everything a resume is about to continue.
        if !FileManager.default.fileExists(atPath: out.path) {
            FileManager.default.createFile(atPath: out.path, contents: nil)
        }
        let handle: FileHandle
        do { handle = try FileHandle(forWritingTo: out) }
        catch {
            httpEngineLog.error("cannot open segment destination \(out.path, privacy: .private): \(error.localizedDescription, privacy: .public)")
            return .failed(error)
        }
        defer { try? handle.close() }
        if canRange && info.total > 0 {
            if (fileSize(out) ?? 0) == 0 {
                // 新建文件时申请真实磁盘块，减少碎片并尽早暴露空间问题。
                DiskSpaceGuard.preallocate(handle, total: info.total)
            }
            try? handle.truncate(atOffset: UInt64(info.total))
            // 此时文件已经是最终大小，但一个字节都还没写。立即落一份续传
            // sidecar，缩小「崩溃后无 sidecar」的窗口；否则重启后只能整包重下。
            Sidecar.save(DownloadSidecar(total: info.total, etag: info.etag,
                                         lastModified: info.lastModified,
                                         parts: parts.map { [$0.start, $0.cursor, $0.end] }),
                         for: out)
        }

        // 每任务并发连接数（默认 8，Options → Connection 可设 1...32，
        // 解锁后最高 128）。上限由「每段至少 1 MiB」+「CPU 核数」共同决定，
        // 不是简单的体积分档：见 `SegmentAdvisor`。
        let requested = max(1, min(DownloadDefaults.maxAllowedConnections,
                                   job.task.connections))
        let advice = SegmentAdvisor.recommend(totalBytes: info.total,
                                              serverSupportsRange: canRange,
                                              requested: requested)
        let requestedConnections = advice.connections
        if requestedConnections != requested {
            dbg("connections \(requested) → \(requestedConnections)：\(advice.reason)")
        }
        let coordinator = SegmentCoordinator(parts: parts,
                                             maxConnections: requestedConnections,
                                             minSplit: Self.minSplit,
                                             stealThreshold: Self.stealThreshold)
        // Slow start: honour a learned per-domain cap and a positive hint ramp.
        let host = job.source.host ?? ""
        var cap = DomainConnPolicy.shared.effectiveMax(host: host,
                                                       requested: requestedConnections)
        // 主机健康度熔断：反复失败或历史吞吐很差时先降到 1~2 条连接。
        cap = HostHealthStore.shared.suggestedConnections(host: host, requested: cap)
        coordinator.effectiveCap = cap
        // Without byte ranges a second connection would replay the response from
        // its start into the tail of the file. One stream only.
        if !canRange { coordinator.effectiveCap = 1 }
        // Per-host connection cap / speed limit overrides (AB DM per-host model).
        if let ph = perHost {
            coordinator.effectiveCap = max(1, min(coordinator.effectiveCap, ph.maxConnections))
            if ph.speedLimitBytesPerSec > 0 {
                job.throttle.setLimit(ph.speedLimitBytesPerSec)
            }
        }
        let tracker = ProgressTracker()
        tracker.written = alreadyWritten
        let sidecarSaver = SidecarSaver(destination: out, coordinator: coordinator,
                                        etag: info.etag, lastModified: info.lastModified,
                                        total: info.total)
        let sizePlan = SizePlan(total: info.total)
        dbg("transfer: about to report active")
        await report(.active, for: task.id)
        dbg("transfer: active reported")

        var resumeFailure = sidecar?.resumeAttempts ?? 0
        coordinators.withLock { $0[task.id] = coordinator }
        let result = await coordinateWorkers(job, url: job.source, handle: handle,
                                             coordinator: coordinator, tracker: tracker,
                                             total: info.total, canRange: canRange,
                                             sidecarSaver: sidecarSaver,
                                             sizePlan: sizePlan,
                                             endpoints: endpoints)
        _ = coordinators.withLock { $0.removeValue(forKey: task.id) }

        // Persist learnings for the domain.
        if case .done = result {
            DomainConnPolicy.shared.recordSuccess(host: host,
                                                  connections: coordinator.peakConnections)
        }

        let finalTotal = sizePlan.plannedTotal
        dbg("pool result: \(result) written=\(tracker.written)/\(finalTotal) peak=\(coordinator.peakConnections) remaining=\(coordinator.remainingBytes)")
        if let tail = multiNicTail {
            var nativeDone = false
            if case .done = result { nativeDone = true }
            if job.cancelled || !nativeDone { tail.cancel() }
        }
        if job.cancelled {
            sidecarSaver.forceSave()
            dbg("cancelled mid-transfer")
            return .failed(CancellationError())
        }
        switch result {
        case .done:
            // Join the multi-NIC tail: splice curl's output into the preallocated
            // file, or fall back to a native pass over the same ranges.
            if let tail = multiNicTail {
                let ok = await tail.awaitCompletion()
                if ok, splice(fileAt: tail.tmp, into: handle,
                              at: tail.range.lowerBound, expected: Int64(tail.range.count),
                              tracker: tracker) {
                    try? FileManager.default.removeItem(at: tail.tmp)
                    dbg("multi-NIC tail spliced (\(tail.range.count) bytes)")
                } else {
                    try? FileManager.default.removeItem(at: tail.tmp)
                    dbg("multi-NIC tail failed; native fallback pass")
                    // Head parts are 100% done here: persist the main sidecar
                    // now and keep the tail's bookkeeping in a separate file,
                    // so a crash mid-tail never clobbers head progress.
                    sidecarSaver.forceSave()
                    let tailDest = URL(fileURLWithPath: out.path + ".tail-meta")
                    let tailParts = [SegmentCoordinator.Part(
                        start: tail.range.lowerBound, cursor: tail.range.lowerBound,
                        end: tail.range.upperBound - 1)]
                    let tailCoord = SegmentCoordinator(parts: tailParts,
                                                       maxConnections: requestedConnections,
                                                       minSplit: Self.minSplit,
                                                       stealThreshold: Self.stealThreshold)
                    let tailTracker = ProgressTracker()
                    let tailSaver = SidecarSaver(destination: tailDest, coordinator: tailCoord,
                                                 etag: info.etag, lastModified: info.lastModified,
                                                 total: info.total)
                    _ = await coordinateWorkers(job, url: job.source, handle: handle,
                                                    coordinator: tailCoord, tracker: tailTracker,
                                                    total: info.total, canRange: true,
                                                    sidecarSaver: tailSaver, sizePlan: sizePlan,
                                                    endpoints: endpoints)
                    Sidecar.clear(for: tailDest)
                    if let f = tailCoord.fatalError { return .failed(f) }
                    guard tailCoord.remainingBytes == 0 else {
                        return .failed(NetFailure.incompleteBody)
                    }
                    writeQueue.sync { tracker.written += Int64(tail.range.count) }
                }
            }
            if tracker.written != finalTotal && finalTotal > 0 {
                return .failed(NetFailure.incompleteBody)
            }
            diagnostics.withLock { $0.segmentCount = coordinator.peakConnections }
            // 先写“已完成”标记，再发布。若发布失败/进程被杀，下一次运行
            // 可以凭标记安全重试 .part → 成品的重命名，而不是整包重下。
            sidecarSaver.markCompleted()
            // Publish: .part → final name. Never delete the existing file first:
            // if the replacement fails (disk full, permissions), the old file
            // must survive and the caller must see the error.
            if out != finalURL {
                do {
                    if FileManager.default.fileExists(atPath: finalURL.path) {
                        _ = try FileManager.default.replaceItemAt(finalURL, withItemAt: out)
                    } else {
                        try FileManager.default.moveItem(at: out, to: finalURL)
                    }
                } catch {
                    return .failed(error)
                }
            }
            // 发布成功后再清 sidecar：保留带 completed 标记的 sidecar，
            // 重命名失败或发布前崩溃时下次可以安全重试发布，而不是整包重下。
            Sidecar.clear(for: out)
            // Options → Save to: keep the server's Last-Modified as the file's
            // creation date, as MDM's "Set file creation date" does.
            if DownloadDefaults.setServerCreationDate,
               let raw = info.lastModified,
               let date = Self.httpDateFormatter.date(from: raw) {
                try? FileManager.default.setAttributes(
                    [.creationDate: date], ofItemAtPath: finalURL.path)
            }
            var p = DownloadProgress()
            p.totalBytes = finalTotal > 0 ? finalTotal : tracker.written
            p.downloadedBytes = tracker.written
            await delegate?.engineDidUpdate(taskID: task.id, progress: p)
            return .completed
        case .serverIgnoredRanges:
            // Server advertises ranges but sends 200 full bodies: downgrade to one
            // non-range stream (HyperDM's 200-fallback), counting circuit trips.
            resumeFailure += 1
            if resumeFailure > Self.maxResumeAttempts {
                Sidecar.clear(for: out)
                return .failed(NetFailure.resumeUnsupported)
            }
            Sidecar.clear(for: out)
            try? FileManager.default.removeItem(at: out)
            let fresh = Job(task)
            fresh.cancelled = job.cancelled
            fresh.throttle = job.throttle
            fresh.sourceOverride = job.sourceOverride
            fresh.mirrorIndex = job.mirrorIndex
            // 必须复用当前 run Task 的 handle：否则 pause() 查到的 Job 没有
            // handle，会立即报 paused 而不等待旧传输退出；紧接着 resume()
            // 会启动第二个 writer，同时写同一个 .part。
            fresh.handle = job.handle
            jobsState.withLock { $0[task.id] = fresh }
            let outcome = await transfer(fresh, destination: finalURL)
            // pause() 只能看到 jobsState 里的 fresh；把取消状态回传给外层 Job，
            // 让 runWithChecksumRetry 走 paused 分支，而不是把暂停误报成错误。
            if fresh.cancelled { job.cancelled = true }
            return outcome
        case .fatal(let error):
            return .failed(error)
        }
    }

}
