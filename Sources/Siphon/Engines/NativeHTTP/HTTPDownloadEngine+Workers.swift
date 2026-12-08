import Foundation
import CryptoKit
import os
import OSLog

// 分段工作池：慢启动分段的领取/调度、镜像探测、多网卡尾段与拼接。
extension HTTPDownloadEngine {

    enum PoolResult {
        case done
        case serverIgnoredRanges
        case fatal(Error)
    }

    /// Worker pool: each worker loops claim → stream → approve writes. Slow start
    /// is enforced inside `coordinator.claim` via the ramping target, so a fixed
    /// task pool naturally opens connections gradually.
    func coordinateWorkers(_ job: Job, url: URL, handle: FileHandle,
                                   coordinator: SegmentCoordinator, tracker: ProgressTracker,
                                   total: Int64, canRange: Bool,
                                   sidecarSaver: SidecarSaver,
                                   sizePlan: SizePlan,
                                   endpoints: [MirrorEndpoint]) async -> PoolResult {
        let workers = max(1, coordinator.effectiveCap)
        dbg("coordinateWorkers: spawning \(workers) workers, cap=\(coordinator.effectiveCap)")
        await withTaskGroup(of: Void.self) { group in
            for _ in 0..<workers {
                group.addTask { [weak self] in
                    guard let self else { return }
                    await self.workerLoop(job, url: url, handle: handle,
                                          coordinator: coordinator, tracker: tracker,
                                          total: total, canRange: canRange,
                                          sidecarSaver: sidecarSaver,
                                          sizePlan: sizePlan,
                                          endpoints: endpoints)
                }
            }
            // Wait for every worker to finish (they exit when no work remains).
            for await _ in group { }
        }

        if let f = coordinator.fatalError { return .fatal(f) }
        if coordinator.hasServerIgnoredRanges { return .serverIgnoredRanges }
        if coordinator.remainingBytes > 0 && !job.cancelled { return .fatal(NetFailure.incompleteBody) }
        return .done
    }

    /// Weighted least-connections source choice (aria2 URI selection): highest
    /// observed speed with an active-connection penalty, so a fast mirror gets
    /// most workers but usage spreads as connections pile up. Untested sources
    /// score 0 and are tried in list order (primary first).
    static func pickEndpoint(_ endpoints: [MirrorEndpoint], usage: inout [URL: Int]) -> MirrorEndpoint {
        guard endpoints.count > 1 else { return endpoints[0] }
        let chosen = endpoints.min { a, b in
            let sa = MirrorSelector.shared.score(a.url) / Double(1 + (usage[a.url] ?? 0))
            let sb = MirrorSelector.shared.score(b.url) / Double(1 + (usage[b.url] ?? 0))
            return sa > sb
        } ?? endpoints[0]
        usage[chosen.url, default: 0] += 1
        return chosen
    }

    /// HEAD-probe mirrors concurrently; keep only those that answer and serve a
    /// file of the same size (and, when both sides expose an ETag, the same one).
    static func probeMirrors(_ mirrors: [URL], primary: URL, primaryEtag: String?,
                             total: Int64,
                             baseHeaders: [String: String]) async -> [MirrorEndpoint] {
        await withTaskGroup(of: MirrorEndpoint?.self) { group in
            for m in mirrors where m != primary {
                group.addTask {
                    let h = CredentialScope.headers(baseHeaders, from: primary, to: m)
                    var req = URLRequest(url: m, cachePolicy: .reloadIgnoringLocalCacheData)
                    req.timeoutInterval = DownloadDefaults.connectionTimeout
                    req.httpMethod = "HEAD"
                    for (k, v) in h where !["dir", "out"].contains(k.lowercased()) {
                        req.setValue(v, forHTTPHeaderField: k)
                    }
                    guard let (_, resp) = try? await URLSession.shared.data(for: req),
                          let http = resp as? HTTPURLResponse,
                          (200...299).contains(http.statusCode) else { return nil }
                    let t = Int64(http.value(forHTTPHeaderField: "Content-Length") ?? "0") ?? 0
                    if t > 0, total > 0, t != total { return nil }
                    let etag = http.value(forHTTPHeaderField: "ETag")
                    if let etag, let primaryEtag, !etag.isEmpty, !primaryEtag.isEmpty, etag != primaryEtag {
                        return nil
                    }
                    return MirrorEndpoint(url: m, headers: h)
                }
            }
            var out: [MirrorEndpoint] = []
            for await e in group { if let e { out.append(e) } }
            return out
        }
    }

    func workerLoop(_ job: Job, url: URL, handle: FileHandle,
                            coordinator: SegmentCoordinator, tracker: ProgressTracker,
                            total: Int64, canRange: Bool,
                            sidecarSaver: SidecarSaver,
                            sizePlan: SizePlan,
                            endpoints: [MirrorEndpoint]) async {
        var usage: [URL: Int] = [:]
        while !job.cancelled {
            // A fatal error or a server that ignores Range is a pool-wide stop.
            // Without this check the failing worker exits while the others keep
            // spinning on claim()==nil: isDrained stays false because the failed
            // part is still in `active`, so the task hangs forever at 200 ms a tick.
            if coordinator.isStopped { return }
            guard let part = coordinator.claim() else {
                if coordinator.isDrained || coordinator.isStopped { return }
                try? await Task.sleep(nanoseconds: 200_000_000)
                continue
            }
            let endpoint = Self.pickEndpoint(endpoints, usage: &usage)
            dbg("worker claimed part \(part.start)..\(part.end) from \(part.cursor) via \(endpoint.url.host ?? "?")")
            let started = Date()
            do {
                let bytes = try await streamPart(part, url: endpoint.url, headers: endpoint.headers,
                                     handle: handle, tracker: tracker,
                                     total: total, job: job,
                                     coordinator: coordinator, canRange: canRange,
                                     sidecarSaver: sidecarSaver,
                                     sizePlan: sizePlan)
                usage[endpoint.url, default: 0] -= 1
                let elapsed = Date().timeIntervalSince(started)
                MirrorSelector.shared.record(endpoint.url, bytes: bytes, duration: elapsed)
                HostHealthStore.shared.record(host: endpoint.url.host ?? url.host ?? "",
                                              bytes: bytes, duration: elapsed)
                dbg("worker finished part \(part.start)..\(part.end)")
            } catch is CancellationError {
                usage[endpoint.url, default: 0] -= 1
                coordinator.requeueRemainder(of: part)
                return
            } catch {
                usage[endpoint.url, default: 0] -= 1
                MirrorSelector.shared.recordFailure(endpoint.url)
                HostHealthStore.shared.recordFailure(host: endpoint.url.host ?? url.host ?? "")
                let failure = NetFailure.classify(error)
                coordinator.recordFailure(failure, attemptedConnections: coordinator.activeConnections,
                                          host: url.host ?? "")
                if case .serverIgnoredRanges = failure {
                    coordinator.flagServerIgnoredRanges()
                    coordinator.requeueRemainder(of: part)
                    return
                }
                if failure.isFatal {
                    coordinator.flagFatal(failure)
                    return
                }
                // Retry with exponential backoff + jitter; progress resets the count
                // (ABD's downloadFailedRetryOrPause semantics). `retryWait` from
                // Options → 连接 is a floor, never a ceiling: a 429's 2 s backoff
                // must not be shortened to 0 by a user who set a small wait.
                let floor = TimeInterval(DownloadDefaults.retryWait)
                let backoff = failure.retryDelay(jittered: true) ?? 0
                let delay = max(backoff, floor)
                if delay > 0 {
                    try? await Task.sleep(nanoseconds: UInt64(delay * 1_000_000_000))
                }
                coordinator.requeueRemainder(of: part)
            }
        }
    }

    /// Plan a secondary-interface curl path for the tail half of a large
    /// download; nil when disabled, too small, single-homed, or curl is absent.
    static func planSecondaryPath(url: URL, headers: [String: String], total: Int64,
                                  directory: URL) -> SecondaryPath? {
        guard total >= multiNicMinSize,
              UserDefaults.standard.object(forKey: multiNicKey) as? Bool ?? true else { return nil }
        let ifaces = NetworkInterfaces.usableIPv4()
        guard ifaces.count >= 2 else { return nil }
        let mid = total / 2
        return SecondaryPath(url: url, headers: headers,
                             range: mid..<total, directory: directory,
                             interface: ifaces[1])
    }

    /// Copy a completed secondary-path temp file into the preallocated .part at
    /// `offset`, in 1 MiB chunks (never the whole tail in memory). Succeeds only
    /// when exactly `expected` bytes landed.
    func splice(fileAt tmp: URL, into handle: FileHandle, at offset: Int64,
                        expected: Int64, tracker: ProgressTracker) -> Bool {
        guard let src = try? FileHandle(forReadingFrom: tmp) else { return false }
        defer { try? src.close() }
        var written: Int64 = 0
        var failed = false
        writeQueue.sync {
            do {
                try handle.seek(toOffset: UInt64(offset))
                while true {
                    let chunk: Data
                    do { chunk = try src.read(upToCount: 1 << 20) ?? Data() }
                    catch { failed = true; break }
                    if chunk.isEmpty { break }
                    try handle.write(contentsOf: chunk)
                    written += Int64(chunk.count)
                }
            } catch {
                failed = true
            }
            tracker.written += written
        }
        return !failed && written == expected
    }

}
