import Foundation

/// Global token-bucket rate limiter for the native (HLS/DASH) engines.
///
/// aria2 has its own `--max-overall-download-limit`, so `DownloadStore` forwards the
/// same value to aria2 over JSON-RPC. For native engines the bucket is consulted
/// before each segment request. `nil` / 0 means unlimited.
public final class SpeedLimitController: @unchecked Sendable {
    public static let shared = SpeedLimitController()

    private let lock = NSLock()
    private var limitBytesPerSec: Int64 = 0
    private var tokens: Double = 0
    private var lastRefill = Date()

    public init() {}

    /// Set the global cap. `nil` clears it.
    public func setLimit(_ bytesPerSec: Int64?) {
        lock.lock(); defer { lock.unlock() }
        limitBytesPerSec = max(0, bytesPerSec ?? 0)
        tokens = Double(limitBytesPerSec)
        lastRefill = Date()
    }

    public var currentLimit: Int64 {
        lock.lock(); defer { lock.unlock() }
        return limitBytesPerSec
    }

    /// Sleep until `bytes` worth of tokens are available. No-op when unlimited.
    ///
    /// Each draw is capped at the bucket capacity (one second's worth of
    /// `limitBytesPerSec`). This way a single request larger than the per-second
    /// budget — e.g. an HLS/DASH segment of 5 MB under a 2 MB/s cap — is split
    /// into multiple waits instead of dead-locking forever (the old code let
    /// `tokens` top out at `limit` while `need` stayed at the full `bytes`, so
    /// `tokens >= need` could never become true).
    public func consume(_ bytes: Int) async {
        guard currentLimit > 0, bytes > 0 else { return }
        let capacity = max(1, Int(currentLimit))
        var remaining = bytes
        while remaining > 0 {
            let draw = min(remaining, capacity)
            remaining -= draw
            // `computeWait` returns `nil` when the bucket already holds enough
            // tokens for this draw — consume immediately and continue with the
            // rest. (An unlimited limiter is handled by the `guard` above and
            // never reaches the loop, so `nil` here never means "stop".)
            if let wait = computeWait(bytes: draw) {
                try? await Task.sleep(nanoseconds: UInt64(max(0.001, wait) * 1_000_000_000))
            }
        }
    }

    private func computeWait(bytes: Int) -> TimeInterval? {
        lock.lock(); defer { lock.unlock() }
        guard limitBytesPerSec > 0 else { return nil }
        let now = Date()
        let dt = now.timeIntervalSince(lastRefill)
        tokens = min(Double(limitBytesPerSec), tokens + dt * Double(limitBytesPerSec))
        lastRefill = now
        let need = Double(bytes)
        if tokens >= need {
            tokens -= need
            return nil
        }
        let wait = max(0, (need - tokens) / Double(limitBytesPerSec))
        tokens = 0
        // 预支未来：把补充基准推到「等待结束」的时刻。
        //
        // 不这样做的话，等待期间攒下的令牌会在下一次调用被**重复发放**：
        // 等 1 s 换来 2 s 的额度，稳态速率是限速值的 2 倍以上（实测 2.01–2.67x，
        // 见 ThrottlerTests 第 7 项回归）。只清零 tokens 不够，必须同时推进
        // lastRefill —— 等待期就是这些字节的「付款」，不能二次入账。
        lastRefill = now.addingTimeInterval(wait)
        return wait
    }
}

/// Per-task token buckets for the segment engines (HLS / DASH). Before this,
/// the per-task and queue speed limits were silently ignored by those engines:
/// they only consulted the global bucket. Each task gets its own instance of
/// the same tested bucket logic; the store folds queue/global caps before it
/// calls `setLimit`.
public final class PerTaskSpeedLimitController: @unchecked Sendable {
    public static let shared = PerTaskSpeedLimitController()

    private let lock = NSLock()
    private var buckets: [UUID: SpeedLimitController] = [:]

    public func setLimit(_ id: UUID, _ bytesPerSec: Int64?) {
        lock.lock()
        if let bytesPerSec, bytesPerSec > 0 {
            if let bucket = buckets[id] {
                bucket.setLimit(bytesPerSec)
            } else {
                let bucket = SpeedLimitController()
                bucket.setLimit(bytesPerSec)
                buckets[id] = bucket
            }
        } else {
            buckets.removeValue(forKey: id)
        }
        lock.unlock()
    }

    private func bucket(for id: UUID) -> SpeedLimitController? {
        lock.lock(); defer { lock.unlock() }
        return buckets[id]
    }

    public func consume(_ id: UUID, _ bytes: Int) async {
        await bucket(for: id)?.consume(bytes)
    }

    public func remove(_ id: UUID) {
        lock.lock(); buckets.removeValue(forKey: id); lock.unlock()
    }
}
