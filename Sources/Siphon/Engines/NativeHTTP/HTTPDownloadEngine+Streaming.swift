import Foundation
import CryptoKit
import os
import OSLog

// 单分段流式下载、分片校验与修复。
extension HTTPDownloadEngine {

    // MARK: - single part streaming

    /// Streaming chunk pump for part bodies. `URLSession.AsyncBytes` exposes
    /// byte-wise iteration only, which dominated CPU at high throughput; this
    /// yields network-sized chunks instead. Delegate methods not implemented
    /// here keep URLSession's default behavior (redirect follow, auth reuse),
    /// and the session configuration is copied from the engine's proxied
    /// session so per-host settings still apply.
    final class ChunkedSource: NSObject, URLSessionDataDelegate, @unchecked Sendable {
        let chunks: AsyncThrowingStream<Data, Error>
        private let chunkCont: AsyncThrowingStream<Data, Error>.Continuation
        private var responseCont: CheckedContinuation<URLResponse, Error>?
        private var session: URLSession?
        private var dataTask: URLSessionDataTask?

        private override init() {
            var cont: AsyncThrowingStream<Data, Error>.Continuation!
            chunks = AsyncThrowingStream { cont = $0 }
            chunkCont = cont
            super.init()
            // When the consuming task is cancelled (pause/remove), the stream
            // terminates; kill the underlying dataTask so a stalled read wakes
            // up instead of waiting for data that never comes.
            cont.onTermination = { [weak self] _ in
                self?.dataTask?.cancel()
                self?.invalidate()
            }
        }

        static func connect(request: URLRequest, baseSession: URLSession) async throws
            -> (ChunkedSource, URLResponse) {
            let src = ChunkedSource()
            let session = URLSession(configuration: baseSession.configuration,
                                     delegate: src, delegateQueue: nil)
            src.session = session
            let task = session.dataTask(with: request)
            src.dataTask = task
            let response: URLResponse = try await withCheckedThrowingContinuation { k in
                src.responseCont = k
                task.resume()
            }
            return (src, response)
        }

        func urlSession(_ session: URLSession, dataTask: URLSessionDataTask,
                        didReceive response: URLResponse,
                        completionHandler: @escaping @Sendable (URLSession.ResponseDisposition) -> Void) {
            completionHandler(.allow)
            responseCont?.resume(returning: response)
            responseCont = nil
        }

        func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
            // Split delivery bursts: one giant didReceive (localhost can hand
            // over hundreds of KB at once) would hold a single writeChunk for
            // many seconds under throttling, delaying pause response.
            var start = data.startIndex
            while start < data.endIndex {
                let end = data.index(start, offsetBy: 16 << 10, limitedBy: data.endIndex)
                    ?? data.endIndex
                chunkCont.yield(data[start..<end])
                start = end
            }
        }

        func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
            if let responseCont {
                responseCont.resume(throwing: error ?? URLError(.unknown))
                return
            }
            if let error { chunkCont.finish(throwing: error) } else { chunkCont.finish() }
        }

        func invalidate() {
            session?.invalidateAndCancel()
            session = nil
        }
    }

    func streamPart(_ part: SegmentCoordinator.Part, url: URL,
                            headers: [String: String], handle: FileHandle,
                            tracker: ProgressTracker, total: Int64, job: Job,
                            coordinator: SegmentCoordinator, canRange: Bool,
                            sidecarSaver: SidecarSaver,
                            sizePlan: SizePlan) async throws -> Int64 {
        // No Range header only when the server cannot range at all. A
        // size-unknown part still ranges — open-ended `bytes=N-` — so a
        // resumed unknown-total download continues from its cursor; the old
        // `bytes=N-2^62` sentinel end was an invalid header.
        let singleStream = !canRange
        var req = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData)
        req.timeoutInterval = DownloadDefaults.connectionTimeout
        if singleStream, let body = job.postBody {
            // Form download: replay the browser's POST verbatim.
            req.httpMethod = "POST"
            req.httpBody = body.data(using: .utf8)
            req.setValue(job.postContentType ?? "application/x-www-form-urlencoded",
                         forHTTPHeaderField: "Content-Type")
        } else {
            req.httpMethod = "GET"
        }
        for (k, v) in headers where !["dir", "out"].contains(k.lowercased()) {
            req.setValue(v, forHTTPHeaderField: k)
        }
        if !singleStream {
            if part.end == SegmentCoordinator.unknownEnd {
                req.setValue("bytes=\(part.cursor)-", forHTTPHeaderField: "Range")
            } else {
                req.setValue("bytes=\(part.cursor)-\(part.end)", forHTTPHeaderField: "Range")
            }
        }
        let (source, response) = try await ChunkedSource.connect(
            request: req, baseSession: session(for: url, task: job.task))
        defer { source.invalidate() }
        dbg("stream \(part.cursor)-\(part.end): status \((response as? HTTPURLResponse)?.statusCode ?? -1)")

        if !singleStream, let http = response as? HTTPURLResponse {
            switch http.statusCode {
            case 206:
                // Verify the Content-Range start matches what we asked for; a
                // mismatched stream would silently corrupt the file (ABD's
                // connectAndVerify).
                let cr = http.value(forHTTPHeaderField: "Content-Range") ?? ""
                let rangePart = cr.split(separator: "/").first.map(String.init) ?? ""
                let bounds = rangePart.split(separator: "-").compactMap { Int64($0.trimmingCharacters(in: .whitespaces)) }
                if bounds.count == 2 && bounds[0] != part.cursor {
                    throw NetFailure.rangeMismatch
                }
                // In-place size expansion (FluxDown MAX_SIZE_EXPANSIONS): if the
                // server reports a larger total than we planned, extend the file
                // and append a tail segment instead of failing incomplete.
                if let slash = cr.firstIndex(of: "/") {
                    let denom = String(cr[cr.index(after: slash)...])
                        .trimmingCharacters(in: .whitespaces)
                    if let reported = Int64(denom), reported > sizePlan.plannedTotal {
                        let oldTotal = sizePlan.plannedTotal
                        if let newTotal = sizePlan.expand(to: reported) {
                            try? handle.truncate(atOffset: UInt64(newTotal))
                            _ = coordinator.appendTail(from: oldTotal, to: newTotal - 1)
                            dbg("size expansion: total \(oldTotal) -> \(newTotal) (expansions=\(sizePlan.expansions))")
                        } else {
                            // Expansion budget exhausted: fail explicitly.
                            throw NetFailure.sizeExpansionExhausted
                        }
                    }
                }
            case 200:
                // Ignored our Range header.
                if part.cursor == 0 && coordinator.isOnlyActiveConnection() {
                    // Safe to consume as a full single stream. 总大小未知时
                    // （chunked / Content-Range: …/*）必须保留 unknownEnd：
                    // 传 -1 会让 end 落在 cursor 之前，approveWrite() 拒绝所有
                    // 字节，协调器随即以“剩余 0”报完成，产出一个空文件。
                    coordinator.convertToSingleStream(
                        end: total > 0 ? total - 1 : SegmentCoordinator.unknownEnd)
                } else {
                    throw NetFailure.serverIgnoredRanges
                }
            default:
                throw NetFailure.httpStatus(http.statusCode)
            }
        }

        var buffer = Data()
        var offset = part.cursor
        var byteCount = Int64(0)
        for try await chunk in source.chunks {
            if job.cancelled { throw CancellationError() }
            byteCount += Int64(chunk.count)
            buffer.append(chunk)
            if buffer.count >= Self.flushThreshold {
                let requested = Int64(buffer.count)
                let approved = coordinator.approveWrite(offset: offset, requested: requested)
                if approved == 0 { return byteCount } // tail stolen or part finished elsewhere
                if approved < requested {
                    // Partial approval: our slice ends mid-buffer; the rest of the
                    // buffer belongs to the connection that split us. Write only
                    // what is ours, then exit — the thief continues from the cut.
                    buffer.truncatePrefix(Int(approved))
                }
                try await writeChunk(buffer, at: offset, handle: handle, tracker: tracker,
                                     total: total, job: job, coordinator: coordinator,
                                     sidecarSaver: sidecarSaver)
                offset += approved
                buffer.removeAll(keepingCapacity: true)
                if approved < requested { return byteCount }
            }
        }
        // Cancellation surfaced as a clean stream end, not a throw: stop here so
        // the unwind forceSave records exactly the bytes already on disk.
        if job.cancelled { throw CancellationError() }
        if !buffer.isEmpty {
            let requested = Int64(buffer.count)
            let approved = coordinator.approveWrite(offset: offset, requested: requested)
            if approved > 0 {
                if approved < requested { buffer.truncatePrefix(Int(approved)) }
                try await writeChunk(buffer, at: offset, handle: handle, tracker: tracker,
                                     total: total, job: job, coordinator: coordinator,
                                     sidecarSaver: sidecarSaver)
                offset += approved
            }
        }
        dbg("stream \(part.start): body ended, got \(byteCount) bytes, offset now \(offset)")
        if part.end == SegmentCoordinator.unknownEnd {
            // EOF on a size-unknown stream is the completion signal: remaining
            // is the sentinel, so completePart alone would never retire it.
            coordinator.completeUnknownPart()
        }
        coordinator.completePart(through: offset)
        sidecarSaver.requestSave()
        return byteCount
    }

    func writeChunk(_ data: Data, at offset: Int64, handle: FileHandle,
                            tracker: ProgressTracker, total: Int64, job: Job,
                            coordinator: SegmentCoordinator,
                            sidecarSaver: SidecarSaver) async throws {
        await SpeedLimitController.shared.consume(data.count)
        await job.throttle.consume(data.count)
        let advanced = try flushAndReport(data, at: offset, handle: handle,
                                          tracker: tracker, total: total, taskID: job.task.id)
        if let p = advanced {
            // 低速熔断（aria2 lowest-speed-limit）：持续低于阈值 10 秒就放弃当前来源。
            let limit = LowSpeedPolicy.limit
            if limit > 0 {
                if p.speedBytesPerSec < limit {
                    if let since = job.lowSpeedSince {
                        if Date().timeIntervalSince(since) >= LowSpeedPolicy.sustainedSeconds {
                            throw NetFailure.lowSpeed
                        }
                    } else {
                        job.lowSpeedSince = Date()
                    }
                } else {
                    job.lowSpeedSince = nil
                }
            }
            await delegate?.engineDidUpdate(taskID: job.task.id, progress: p)
        }
        sidecarSaver.maybeSave()
    }

    /// Serialised write + throttled progress snapshot (250 ms window).
    /// Uses the throwing FileHandle APIs exclusively: the legacy `write(_:)` /
    /// `seek(toFileOffset:)` raise NSExceptions, which cannot unwind through a
    /// dispatch barrier sync and abort the process (the 2026-11 crash).
    func flushAndReport(_ data: Data, at offset: Int64, handle: FileHandle,
                                tracker: ProgressTracker, total: Int64,
                                taskID: UUID) throws -> DownloadProgress? {
        // 计数与测速快照全部放进 writeQueue：多个 worker 并发写入时，
        // 在锁外读 written/lastBytes/lastReport 会把速度算成重复的尖峰。
        var progress: DownloadProgress?
        do {
            try writeQueue.sync {
                try handle.seek(toOffset: UInt64(offset))
                try handle.write(contentsOf: data)
                tracker.written += Int64(data.count)
                let now = Date()
                let dt = now.timeIntervalSince(tracker.lastReport)
                guard dt >= 0.25 else { return }
                var p = DownloadProgress()
                p.downloadedBytes = tracker.written
                p.totalBytes = total
                p.speedBytesPerSec = Int64(Double(tracker.written - tracker.lastBytes) / dt)
                tracker.lastBytes = tracker.written
                tracker.lastReport = now
                progress = p
            }
        } catch {
            throw NetFailure.diskWrite("\(error)")
        }
        return progress
    }

    // MARK: - piece verification (aria2 ChunkChecksum model)

    /// Verify each `pieceLength` block of the file against its SHA-1 hex hash.
    /// Returns the byte ranges of bad pieces ([] when all good). Pieces beyond
    /// EOF are ignored (size-unknown downloads).
    static func badPieceRanges(fileAt url: URL, pieceLength: Int64,
                               hashes: [String]) throws -> [Range<Int64>] {
        let size = ((try? FileManager.default.attributesOfItem(atPath: url.path))?[.size]
            as? NSNumber)?.int64Value ?? 0
        guard size > 0 else { return [] }
        let handle = try FileHandle(forReadingFrom: url)
        defer { try? handle.close() }
        var bad: [Range<Int64>] = []
        for (i, hex) in hashes.enumerated() {
            let start = Int64(i) * pieceLength
            guard start < size else { break }
            _ = try handle.seek(toOffset: UInt64(start))
            let data = try handle.read(upToCount: Int(min(pieceLength, size - start))) ?? Data()
            let digest = Insecure.SHA1.hash(data: data)
            let actual = digest.map { String(format: "%02x", $0) }.joined()
            if actual != hex.lowercased() {
                bad.append(start..<min(start + pieceLength, size))
            }
        }
        return bad
    }

    /// Re-download specific byte ranges into an existing (complete-size) file
    /// through the normal coordinator pipeline. Used by piece repair.
    func repairRanges(_ job: Job, fileAt file: URL, ranges: [Range<Int64>]) async -> Bool {
        guard let handle = try? FileHandle(forWritingTo: file) else { return false }
        defer { try? handle.close() }
        let parts = ranges.map {
            SegmentCoordinator.Part(start: $0.lowerBound, cursor: $0.lowerBound,
                                    end: $0.upperBound - 1)
        }
        let coordinator = SegmentCoordinator(parts: parts,
                                             maxConnections: max(1, min(32, job.task.connections)),
                                             minSplit: Self.minSplit,
                                             stealThreshold: Self.stealThreshold)
        let tracker = ProgressTracker()
        let sizePlan = SizePlan(total: Int64(ranges.map { Int($0.count) }.reduce(0, +)))
        let saver = SidecarSaver(destination: file, coordinator: coordinator,
                                 etag: nil, lastModified: nil, total: 0)
        await report(.active, for: job.task.id)
        let result = await coordinateWorkers(job, url: job.source, handle: handle,
                                             coordinator: coordinator, tracker: tracker,
                                             total: 0, canRange: true,
                                             sidecarSaver: saver, sizePlan: sizePlan,
                                             endpoints: [MirrorEndpoint(url: job.source,
                                                                        headers: job.effectiveHeaders)])
        Sidecar.clear(for: file)
        if let f = coordinator.fatalError { dbg("piece repair failed: \(f)"); return false }
        if case .done = result, coordinator.remainingBytes == 0 { return true }
        return false
    }

}

// MARK: - Data helper

private extension Data {
    mutating func truncatePrefix(_ n: Int) {
        if n < count { self = prefix(n) }
    }
}
