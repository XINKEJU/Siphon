import Foundation
import CryptoKit
import os
import OSLog


// MARK: - segment coordinator (dynamic splitting + work stealing)

final class SegmentCoordinator: @unchecked Sendable {
    /// Sentinel end for downloads whose total size is unknown.
    static let unknownEnd: Int64 = Int64(1) << 62

    struct Part {
        let start: Int64
        var cursor: Int64   // next byte to fetch+write
        var end: Int64      // inclusive
    }

    private let lock = NSLock()
    private var pending: [Part] = []
    private var active: [Part] = []
    private let minSplit: Int64
    private let stealThreshold: Int64
    private var rampTarget = 2                    // slow start: 2 → 4 → …
    private var lastRamp = Date()
    private(set) var peakConnections = 0
    private var serverIgnoredRanges = false
    private var fatal: Error?
    /// Per-part retry counters keyed by `start`; a retry without byte progress counts.
    private var retries: [Int64: Int] = [:]
    /// No-progress retries tolerated per part before the download is failed.
    /// Injected from `DownloadDefaults.maxTries` (Options → 连接).
    private let maxRetriesPerPart: Int
    /// Per-segment throughput history (FluxDown speed_history model): EWMA of the
    /// observed write rate per active part, keyed by `Part.start`. Drives the
    /// steal policy: work migrates from slow to fast connections.
    private struct SpeedSample {
        var ewma: Double = 0
        var windowBytes: Int64 = 0
        var windowStart = Date()
    }
    private var speeds: [Int64: SpeedSample] = [:]

    var effectiveCap: Int = 8
    var activeConnections: Int { lock.lock(); defer { lock.unlock() }; return active.count }
    var isDrained: Bool { lock.lock(); defer { lock.unlock() }; return pending.isEmpty && active.isEmpty }
    /// Pool-wide stop flag, read under the same lock that sets it. Workers must
    /// check this *before* claim(), not just after a nil claim, so one fatal
    /// worker cannot leave the rest of the pool spinning forever.
    var isStopped: Bool { lock.lock(); defer { lock.unlock() }; return fatal != nil || serverIgnoredRanges }
    var hasServerIgnoredRanges: Bool { lock.lock(); defer { lock.unlock() }; return serverIgnoredRanges }
    var fatalError: Error? { lock.lock(); defer { lock.unlock() }; return fatal }
    var remainingBytes: Int64 {
        lock.lock(); defer { lock.unlock() }
        return (pending + active).reduce(Int64(0)) { $0 + ($1.end + 1 - $1.cursor) }
    }

    /// 一致性快照：按起始字节排序，未知总大小的分段用 `end = -1` 表示。
    func snapshot() -> [SegmentSnapshot] {
        lock.lock(); defer { lock.unlock() }
        return (pending + active)
            .sorted { $0.start < $1.start }
            .map { SegmentSnapshot(start: $0.start,
                                   end: $0.end == Self.unknownEnd ? -1 : $0.end,
                                   cursor: $0.cursor,
                                   speed: Int64(speeds[$0.start]?.ewma ?? 0)) }
    }

    init(parts: [Part], maxConnections: Int, minSplit: Int64, stealThreshold: Int64,
         maxRetriesPerPart: Int = DownloadDefaults.maxTries) {
        self.pending = parts.filter { $0.cursor <= $0.end }
        self.minSplit = minSplit
        self.stealThreshold = stealThreshold
        self.maxRetriesPerPart = max(1, maxRetriesPerPart)
        self.rampTarget = min(2, max(1, maxConnections))
        self.effectiveCap = max(1, maxConnections)
    }

    private func remaining(_ p: Part) -> Int64 { p.end + 1 - p.cursor }

    /// Slow-start tick: double the ramp target every interval, capped.
    private func tickRamp() {
        guard Date().timeIntervalSince(lastRamp) >= 2.0, rampTarget < effectiveCap else { return }
        lastRamp = Date()
        rampTarget = min(effectiveCap, rampTarget * 2)
    }

    /// A worker asks for work. May split an active part's tail. The victim is
    /// the part with the longest projected time-to-finish (remaining / observed
    /// speed) so a stalled source donates work to a faster connection; before
    /// any speed sample exists this degrades to "largest remaining".
    func claim() -> Part? {
        lock.lock(); defer { lock.unlock() }
        tickRamp()
        guard fatal == nil, !serverIgnoredRanges else { return nil }
        if !pending.isEmpty {
            let p = pending.removeFirst()
            active.append(p)
            peakConnections = max(peakConnections, active.count)
            return p
        }
        // Slow start beyond the first connection: steal from the slowest part.
        guard active.count < rampTarget, active.count < effectiveCap else { return nil }
        // A size-unknown sentinel part (end == unknownEnd) must never be split:
        // its "remaining" is a fictitious 2^62, and cutting it produces writes at
        // astronomical offsets (EFBIG). Unknown sizes stay single-stream until EOF.
        let splittable = active.indices.filter {
            active[$0].end != Self.unknownEnd && remaining(active[$0]) >= stealThreshold * 2
        }
        guard let idx = pickVictim(among: splittable) else { return nil }
        var victim = active[idx]
        let rem = remaining(victim)
        let cut = victim.cursor + rem / 2
        guard cut - victim.cursor >= minSplit, victim.end + 1 - cut >= minSplit else { return nil }
        let stolen = Part(start: cut, cursor: cut, end: victim.end)
        victim.end = cut - 1
        active[idx] = victim
        active.append(stolen)
        peakConnections = max(peakConnections, active.count)
        return stolen
    }

    /// Index of the active part to steal from, or nil when nothing qualifies.
    private func pickVictim(among indices: [Int]) -> Int? {
        guard !indices.isEmpty else { return nil }
        guard !speeds.isEmpty else {
            return indices.max(by: { remaining(active[$0]) < remaining(active[$1]) })
        }
        let known = speeds.values.map(\.ewma).filter { $0 > 0 }.sorted()
        let fallback = known.isEmpty ? 0 : known[known.count / 2]
        func timeLeft(_ i: Int) -> Double {
            let s = speeds[active[i].start]?.ewma ?? fallback
            return Double(remaining(active[i])) / max(s, 65_536)
        }
        return indices.max(by: { timeLeft($0) < timeLeft($1) })
    }

    /// Approve a write of `requested` bytes at `offset`; returns the approved count
    /// (may be smaller if the part was split mid-flight, or 0 if nothing is ours).
    /// Also feeds the per-part speed history.
    func approveWrite(offset: Int64, requested: Int64) -> Int64 {
        lock.lock(); defer { lock.unlock() }
        guard let idx = active.firstIndex(where: { offset >= $0.cursor && offset <= $0.end }) else {
            return 0
        }
        let approved = min(requested, active[idx].end + 1 - offset)
        if approved > 0 {
            active[idx].cursor = offset + approved
            noteSpeed(active[idx].start, bytes: approved)
        }
        if remaining(active[idx]) <= 0 {
            speeds.removeValue(forKey: active[idx].start)
            active.remove(at: idx)
        }
        return approved
    }

    /// EWMA update for one part's observed throughput (2 s measurement windows).
    private func noteSpeed(_ key: Int64, bytes: Int64) {
        var s = speeds[key] ?? SpeedSample()
        s.windowBytes += bytes
        let dt = Date().timeIntervalSince(s.windowStart)
        if dt >= 2.0, s.windowBytes > 0 {
            let inst = Double(s.windowBytes) / dt
            s.ewma = s.ewma == 0 ? inst : s.ewma * 0.7 + inst * 0.3
            s.windowBytes = 0
            s.windowStart = Date()
        }
        speeds[key] = s
    }

    /// Worker finished streaming to `offset` without error.
    func completePart(through offset: Int64) {
        lock.lock(); defer { lock.unlock() }
        if let idx = active.firstIndex(where: { $0.cursor <= offset && offset <= $0.end + 1 }) {
            if remaining(active[idx]) <= 0 {
                speeds.removeValue(forKey: active[idx].start)
                active.remove(at: idx)
            }
        }
    }

    /// EOF on a size-unknown single stream: retire its sentinel part outright.
    func completeUnknownPart() {
        lock.lock(); defer { lock.unlock() }
        for idx in active.indices.reversed() where active[idx].end == Self.unknownEnd {
            speeds.removeValue(forKey: active[idx].start)
            active.remove(at: idx)
        }
        pending.removeAll { $0.end == Self.unknownEnd }
    }

    /// Network error: put the un-fetched remainder back into the pending queue.
    /// A retry without byte progress bumps the failure counter (ABD semantics);
    /// too many fruitless retries is a hard stop for the whole download.
    func requeueRemainder(of part: Part) {
        lock.lock(); defer { lock.unlock() }
        speeds.removeValue(forKey: part.start)
        let idx = active.firstIndex(where: { $0.start == part.start && $0.cursor >= part.cursor })
        let remainder: Part?
        if let idx {
            let p = active.remove(at: idx)
            remainder = (p.end + 1 > p.cursor)
                ? Part(start: p.start, cursor: p.cursor, end: p.end) : nil
        } else if part.end + 1 > part.cursor {
            remainder = Part(start: part.start, cursor: part.cursor, end: part.end)
        } else {
            remainder = nil
        }
        // Keep the original `start` on a requeued part: the sidecar's byte
        // accounting (alreadyWritten = Σ cursor−start) relies on start marking
        // the beginning of the covered region. Resetting start to cursor made
        // every pause look like zero progress for the prefix already on disk.
        guard let rem = remainder else { return }
        let progressed = rem.cursor > part.cursor
        if progressed {
            retries[rem.start] = 0
        } else {
            retries[rem.start] = (retries[rem.start] ?? 0) + 1
            if retries[rem.start]! > maxRetriesPerPart, fatal == nil {
                fatal = NetFailure.unknown("同一分段连续 \(maxRetriesPerPart) 次无进展重试失败")
            }
        }
        pending.append(rem)
    }

    func recordFailure(_ failure: NetFailure, attemptedConnections: Int, host: String) {
        switch failure {
        case .httpStatus(403), .httpStatus(429):
            DomainConnPolicy.shared.recordRejection(host: host, attempted: attemptedConnections)
            lock.lock()
            effectiveCap = max(1, attemptedConnections - 1)
            rampTarget = min(rampTarget, effectiveCap)
            lock.unlock()
        default: break
        }
    }

    func flagServerIgnoredRanges() {
        lock.lock(); serverIgnoredRanges = true; lock.unlock()
    }

    /// Append a new tail segment `[from, to]` (inclusive) as pending work.
    /// Used by in-place size expansion when the server reports a larger total
    /// mid-download (FluxDown MAX_SIZE_EXPANSIONS). Returns false if a segment
    /// covering `from` already exists (an overlap would corrupt the file).
    func appendTail(from: Int64, to: Int64) -> Bool {
        lock.lock(); defer { lock.unlock() }
        guard from <= to else { return false }
        let overlaps = (pending + active).contains {
            $0.start <= from && from <= $0.end
        } || (pending + active).contains {
            $0.start <= to && to <= $0.end
        }
        guard !overlaps else { return false }
        pending.append(Part(start: from, cursor: from, end: to))
        return true
    }

    func flagFatal(_ error: Error) {
        lock.lock(); if fatal == nil { fatal = error }; lock.unlock()
    }

    /// 200-to-Range downgrade on the first (single active) connection: the whole
    /// body belongs to that stream.
    func convertToSingleStream(end: Int64) {
        lock.lock(); defer { lock.unlock() }
        pending.removeAll()
        guard let idx = active.indices.first else { return }
        if end == Self.unknownEnd || active[idx].end == Self.unknownEnd {
            active[idx].end = Self.unknownEnd
        } else if end >= active[idx].cursor {
            active[idx].end = end
        }
        // end < cursor 属于非法收缩：保持原值，绝不把分段压成“0 剩余”，
        // 否则又会走到空文件完成路径。
    }

    func isOnlyActiveConnection() -> Bool {
        lock.lock(); defer { lock.unlock() }
        return active.count == 1 && pending.isEmpty
    }

    /// Snapshot all parts for sidecar persistence: [start, cursor, end].
    func snapshot() -> [[Int64]] {
        lock.lock(); defer { lock.unlock() }
        return (pending + active)
            .map { [$0.start, $0.cursor, $0.end] }
            .filter { $0[1] <= $0[2] }
    }
}
