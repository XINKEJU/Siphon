import Foundation
import CryptoKit
import os
import OSLog


// MARK: - in-place size expansion (FluxDown MAX_SIZE_EXPANSIONS)

/// Shared, thread-safe view of the *planned* total size for a single transfer.
///
/// A multi-segment download normally trusts the up-front probe, but a server can
/// report a **larger** total in a mid-flight `206 Content-Range` denominator
/// (a file that finished uploading while we were pulling it, or a pathological
/// growing resource). Instead of failing with an incomplete body, we extend the
/// preallocated file and append a tail segment — already-downloaded bytes are
/// never discarded. The expansion count is capped (`maxExpansions`) so a server
/// that inflates its denominator forever terminates with an explicit error.
final class SizePlan: @unchecked Sendable {
    private struct State {
        var plannedTotal: Int64
        var expansions = 0
        var maxExpansions = 3
    }
    private let lock = NSLock()
    private var state: State

    init(total: Int64, maxExpansions: Int = 3) {
        state = State(plannedTotal: total, maxExpansions: maxExpansions)
    }

    var plannedTotal: Int64 {
        lock.lock(); defer { lock.unlock() }; return state.plannedTotal
    }

    var expansions: Int {
        lock.lock(); defer { lock.unlock() }; return state.expansions
    }

    /// Attempt to raise the planned total to `newTotal`. Returns the new total on
    /// success, or `nil` when the expansion budget is exhausted (caller should
    /// fail the transfer). A `newTotal` at or below the current plan is a no-op.
    func expand(to newTotal: Int64) -> Int64? {
        lock.lock(); defer { lock.unlock() }
        guard newTotal > state.plannedTotal else { return state.plannedTotal }
        guard state.expansions < state.maxExpansions else { return nil }
        state.plannedTotal = newTotal
        state.expansions += 1
        return newTotal
    }
}
