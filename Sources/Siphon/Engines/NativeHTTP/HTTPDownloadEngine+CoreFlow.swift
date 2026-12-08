import Foundation
import CryptoKit
import os
import OSLog

// 传输主流程：调度协调器、镜像回退、分段落盘。
extension HTTPDownloadEngine {

    // MARK: - core flow

    /// Unfinished data lives at `<dest>.part` (ABD's AppendExtensionToIncomplete
    /// pattern): users never double-click a half-written file, and the atomic
    /// rename on completion is the publish moment.
    func writingURL(for destination: URL) -> URL {
        destination.appendingPathExtension("part")
    }

    func run(_ job: Job) async {
        let task = job.task
        let out = task.destination
        do {
            try FileManager.default.createDirectory(at: out.deletingLastPathComponent(),
                                                   withIntermediateDirectories: true)
        } catch {
            await report(.error, for: task.id, error: error)
            return
        }

        // An already-renamed complete file short-circuits everything. Only a
        // regular file counts, and its size must match a known expectation:
        // `progress.totalBytes` (restored task) or the browser-supplied
        // `Siphon.ExpectedSize`. With no expectation at all the file is not
        // trusted — downloading again is cheaper than treating a stale
        // same-name file as finished (which would fire completion actions).
        let expectedSize: Int64 = {
            if task.progress.totalBytes > 0 { return task.progress.totalBytes }
            if let raw = task.options.first(where: {
                $0.key.caseInsensitiveCompare("Siphon.ExpectedSize") == .orderedSame
            })?.value, let n = Int64(raw), n > 0 { return n }
            return 0
        }()
        if expectedSize > 0,
           Sidecar.load(for: writingURL(for: out)) == nil,
           Sidecar.load(for: out) == nil,
           let attrs = try? FileManager.default.attributesOfItem(atPath: out.path),
           (attrs[.type] as? FileAttributeType) == .typeRegular,
           let size = (attrs[.size] as? NSNumber)?.int64Value,
           size == expectedSize {
            var p = DownloadProgress()
            p.totalBytes = size
            p.downloadedBytes = size
            // 短路路径同样要标记完成：remove()/重试循环都依赖 lastOutcome，
            // 否则「目标文件已存在」的任务会以 nil 收尾，被误判为未完成。
            job.lastOutcome = .completed
            await delegate?.engineDidUpdate(taskID: task.id, progress: p)
            await report(.completed, for: task.id)
            return
        }

        // Multi-CDN failover (FluxDown multi_cdn model): try sources fastest-first
        // by observed speed (aria2 AdaptiveURISelector), then in document order.
        // A hard failure (unreachable host, fatal status, persistent resume
        // failure) advances to the next source.
        let candidates = [task.source] + task.mirrors.filter { $0 != task.source }
        for (index, source) in MirrorSelector.shared.ranked(candidates).enumerated() {
            let attempt = Job(task)
            attempt.cancelled = job.cancelled
            attempt.throttle = job.throttle
            attempt.sourceOverride = source
            attempt.mirrorIndex = index
            // Keep the run-task handle on the attempt: pause()/resume() look the
            // Job up by id and cancel/await that handle. A fresh Job here would
            // carry handle == nil and pause would return while the old run was
            // still streaming.
            attempt.handle = job.handle
            jobsState.withLock { $0[task.id] = attempt }
            await runWithChecksumRetry(attempt, destination: out, failover: index < candidates.count - 1)
            // runWithChecksumRetry reports its own terminal state; stop on success.
            let cur = jobsState.withLock { $0[task.id] }
            if cur?.lastOutcome == .completed || cur?.lastOutcome == .paused {
                return
            }
        }
        // All sources exhausted: the last attempt already reported the final error.
    }

    /// Outer loop: run the transfer; if the task carries a checksum and the
    /// finished file does not match, wipe and re-download exactly once (gopeed's
    /// checksum-aware retry) before reporting a hard error. When `failover` is
    /// true, a hard failure is not reported — the caller advances to the next
    /// mirror — but a checksum mismatch still fails immediately (the bytes are
    /// wrong regardless of source).
    func runWithChecksumRetry(_ job: Job, destination out: URL, failover: Bool) async {
        var checksumRetried = false
        while true {
            let outcome = await transfer(job, destination: out)
            if job.cancelled {
                job.lastOutcome = .paused
                await report(.paused, for: job.task.id)
                return
            }
            switch outcome {
            case .completed:
                // Block-wise verification first (Metalink <pieces>): bad pieces
                // are surgically re-fetched — a corrupted 1 MiB block must not
                // cost a full 4 GB re-download (aria2 ChunkChecksum model).
                if !job.task.pieceHashes.isEmpty, job.task.pieceLength > 0 {
                    var rounds = 0
                    while true {
                        let bad: [Range<Int64>]
                        do { bad = try Self.badPieceRanges(fileAt: out, pieceLength: job.task.pieceLength,
                                                           hashes: job.task.pieceHashes) }
                        catch { break } // unreadable file → whole-file checksum reports it
                        guard !bad.isEmpty else { break }
                        if rounds >= Self.maxPieceRepairRounds {
                            job.lastOutcome = .failed
                            await report(.error, for: job.task.id, error:
                                NetFailure.checksumMismatch)
                            return
                        }
                        rounds += 1
                        dbg("piece verify: \(bad.count) bad piece(s), repair round \(rounds)")
                        guard await repairRanges(job, fileAt: out, ranges: bad) else {
                            job.lastOutcome = .failed
                            await report(.error, for: job.task.id, error:
                                NetFailure.checksumMismatch)
                            return
                        }
                    }
                }
                if let checksum = job.task.checksum, !checksum.isEmpty {
                    let ok = (try? verifyChecksum(fileAt: out, spec: checksum)) ?? false
                    if !ok {
                        if checksumRetried {
                            job.lastOutcome = .failed
                            await report(.error, for: job.task.id, error:
                                NetFailure.checksumMismatch)
                            return
                        }
                        checksumRetried = true
                        try? FileManager.default.removeItem(at: out)
                        Sidecar.clear(for: out)
                        continue // one clean re-download
                    }
                }
                job.lastOutcome = .completed
                HostHealthStore.shared.markHealthy(host: job.source.host ?? "")
                await report(.completed, for: job.task.id)
                return
            case .failed(let error):
                HostHealthStore.shared.recordFailure(host: job.source.host ?? "")
                if failover {
                    job.lastOutcome = .failed
                    // Swallow this source's failure; the caller tries the next
                    // mirror. Wipe the partial file so the next source starts clean.
                    dbg("source \(job.sourceOverride?.absoluteString ?? "?") failed: \(error) — failing over")
                    try? FileManager.default.removeItem(at: out)
                    Sidecar.clear(for: out)
                    return
                }
                job.lastOutcome = .failed
                await report(.error, for: job.task.id, error: error)
                return
            }
        }
    }

    enum TransferOutcome {
        case completed
        case failed(Error)
    }

    /// One full transfer attempt: probe → resume validation → workers → finish.
}
