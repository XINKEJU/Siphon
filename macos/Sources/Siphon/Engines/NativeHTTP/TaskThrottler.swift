import Foundation
import CryptoKit
import os
import OSLog

// MARK: - per-task token bucket (hot-updatable)

/// Token-bucket throttler for a single task; the limit can be changed while a
/// download is running (persepolis' limitSpeed). Uses OSAllocatedUnfairLock so it
/// is callable from async contexts without warnings.
final class TaskThrottler: @unchecked Sendable {
    private struct State {
        var limit: Int64?
        var tokens: Double = 0
        var lastRefill = Date()
    }

    private let state = OSAllocatedUnfairLock<State>(initialState: State())

    func setLimit(_ bytesPerSec: Int64?) {
        state.withLock { $0.limit = bytesPerSec }
    }

    func consume(_ bytes: Int) async {
        let waitNs = state.withLock { s -> UInt64 in
            guard let limit = s.limit, limit > 0 else { return 0 }
            let now = Date()
            s.tokens = min(Double(limit),
                           s.tokens + now.timeIntervalSince(s.lastRefill) * Double(limit))
            s.lastRefill = now
            if s.tokens >= Double(bytes) {
                s.tokens -= Double(bytes)
                return 0
            }
            let missing = Double(bytes) - s.tokens
            s.tokens = 0
            let wait = max(0, missing / Double(limit))
            // 预支未来：把补充基准推到「等待结束」的时刻。
            //
            // 不这样做的话，等待期间攒下的令牌会在下一次调用被**重复发放**：
            // 等 1 s 换来 2 s 的额度，稳态速率是限速值的 2 倍（实测 1.78–1.99x，
            // 见 ThrottlerTests 第 6 项回归）。只清零 tokens 不够，必须同时推进
            // lastRefill —— 等待期就是这些字节的「付款」，不能二次入账。
            s.lastRefill = now.addingTimeInterval(wait)
            return UInt64(wait * 1_000_000_000)
        }
        if waitNs > 0 { try? await Task.sleep(nanoseconds: waitNs) }
    }
}
