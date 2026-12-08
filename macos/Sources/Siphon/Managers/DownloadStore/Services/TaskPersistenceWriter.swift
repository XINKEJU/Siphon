import Foundation
import OSLog

private let persistLog = Logger(subsystem: "com.xinkeju.siphon.macos", category: "persistence")

/// Serial, coalescing writer for `tasks.json`.
///
/// Why this exists: `DownloadStore.save()` used to encode the whole task list and
/// write it on the main actor. With a few thousand tasks that is tens of
/// milliseconds of JSON encoding plus a synchronous atomic write, executed
/// whenever a task changed state — the list visibly stuttered on completion and
/// on error bursts.
///
/// The writer keeps that work off the main thread and collapses bursts: while one
/// snapshot is being written, later submissions overwrite a single pending slot,
/// so N saves in a burst become at most two writes. Ordering is preserved because
/// the queue is serial and there is only ever one pending slot.
///
/// Correctness notes:
/// - `rotateHistory == false` means "the current file on disk may be the corrupt
///   one we just recovered from; do not rotate it into the backup slot". When a
///   false request is merged with a later true one, the merged request stays
///   false — losing a rotation is harmless, rotating the bad file away is not.
/// - `TaskRepository` is only touched from this queue after `load()` has run on
///   the main actor at startup; `enqueue` happens-after that load.
/// - The last state must reach disk before the process dies, so `flush()` blocks
///   until the queue is empty. `AppDelegate.applicationWillTerminate` calls it.
final class TaskPersistenceWriter: @unchecked Sendable {
    struct Snapshot {
        var records: [TaskRecord]
        var rotateHistory: Bool
        /// Called on the main actor with the user-facing error, or nil.
        var onResult: (@MainActor @Sendable (String?) -> Void)?
    }

    private let queue = DispatchQueue(label: "siphon.tasks.persistence", qos: .utility)
    private let repository: TaskRepository
    /// Derived per-row index. JSON remains authoritative; this only makes
    /// state queries and repeated writes cheaper. A failure here is logged and
    /// never prevents the JSON snapshot from being written.
    private let index: TaskIndexDatabase?
    private let lock = NSLock()
    private var pending: Snapshot?
    private var draining = false

    init(repository: TaskRepository, index: TaskIndexDatabase? = nil) {
        self.repository = repository
        self.index = index
    }

    /// Number of writes actually performed — surfaced for tests/diagnostics.
    private var writeCount = 0
    var performedWrites: Int {
        lock.lock(); defer { lock.unlock() }
        return writeCount
    }

    func enqueue(_ snapshot: Snapshot) {
        lock.lock()
        if var merged = pending {
            merged.records = snapshot.records
            merged.rotateHistory = merged.rotateHistory && snapshot.rotateHistory
            merged.onResult = snapshot.onResult
            pending = merged
        } else {
            pending = snapshot
        }
        let needsStart = !draining
        if needsStart { draining = true }
        lock.unlock()
        if needsStart {
            queue.async { [weak self] in self?.drain() }
        }
    }

    /// Block until every queued snapshot has been written. Call only from a
    /// thread that is not the writer queue (termination, tests).
    func flush() {
        queue.sync {}
    }

    private func drain() {
        while true {
            lock.lock()
            guard let item = pending else {
                draining = false
                lock.unlock()
                return
            }
            pending = nil
            writeCount += 1
            lock.unlock()

            let data: Data
            do {
                data = try JSONEncoder().encode(item.records)
            } catch {
                // Encoding failure is a state problem, not an IO one; the old
                // file stays untouched and the user is told.
                persistLog.error("task list encoding failed: \(error.localizedDescription, privacy: .public)")
                notify(item.onResult, "任务列表编码失败：\(error.localizedDescription)")
                continue
            }
            // Index first or last does not matter for correctness: it is derived
            // from the JSON snapshot and can always be rebuilt on next launch.
            index?.apply(item.records)
            let issue = repository.save(data,
                                        recordCount: item.records.count,
                                        rotateHistory: item.rotateHistory)
            if let issue {
                persistLog.error("task list save failed: \(issue, privacy: .public)")
            }
            notify(item.onResult, issue)
        }
    }

    private func notify(_ callback: (@MainActor @Sendable (String?) -> Void)?, _ value: String?) {
        guard let callback else { return }
        Task { @MainActor in callback(value) }
    }
}
