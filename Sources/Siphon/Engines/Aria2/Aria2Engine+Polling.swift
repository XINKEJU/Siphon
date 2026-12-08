import Foundation
import OSLog

/// The poll loop: one `tellActive`/`tellWaiting`/`tellStopped` sweep per tick,
/// fanned out to the main-actor delegate. Adaptive cadence (1 s active / 3 s
/// idle) is owned by `startPolling()`; this file only performs a single sweep
/// and decides whether the engine is busy.
extension Aria2Engine {

    /// Poll aria2 once and forward updates to the delegate. Returns whether any
    /// tracked download is currently active (drives the adaptive poll cadence).
    @discardableResult
    func poll() async -> Bool {
        let statuses: [[String: Any]]
        do {
            statuses = try await rpc.tellActive()
                + rpc.tellWaiting()
                + rpc.tellStopped()
        } catch {
            // A daemon that died on its own must not leave its GID-bound tasks
            // at "downloading" forever: fail them and drop the stale bindings
            // so a restarted aria2 gets fresh submissions instead of dead GIDs.
            if Aria2Bootstrap.shared.exitedUnexpectedly {
                await handleDaemonLoss()
            } else {
                // Routine while the optional aria2 daemon is stopped; debug, not error.
                aria2Log.debug("aria2 poll failed: \(error.localizedDescription, privacy: .public)")
            }
            return false
        }

        // `submit`/`remove` mutate `gidToTask` on the main actor; this loop runs on a
        // background Task. Snapshot the value-type map so this tick reads a consistent
        // view instead of racing the writer (and never tears mid-iteration).
        let gidToTask = gidMap.snapshot()
        var hasActive = false
        for s in statuses {
            guard let gid = s["gid"] as? String, let taskID = gidToTask[gid] else { continue }
            if s["status"] as? String == "active" { hasActive = true }
            let progress = Self.progress(from: s)
            let state = Self.state(from: s)
            let err = (s["errorMessage"] as? String).flatMap { $0.isEmpty ? nil : Aria2Error.rpcFailure($0) }
            await delegate?.engineDidUpdate(taskID: taskID, progress: progress)
            await delegate?.engineDidChangeState(taskID: taskID, state: state, error: err)
        }
        return hasActive
    }

    /// Report an unexpected aria2 exit for every task whose GID lived in that
    /// process. Called from the poll loop once the termination handler has
    /// marked the exit as unexpected.
    private func handleDaemonLoss() async {
        let affected = gidMap.allTasks()
        guard !affected.isEmpty else { return }
        gidMap.clear()
        aria2Log.error("aria2 exited unexpectedly; failing \(affected.count) task(s)")
        for id in affected {
            await delegate?.engineDidChangeState(taskID: id, state: .error,
                                                  error: Aria2Error.notRunning)
        }
    }

    private static func progress(from s: [String: Any]) -> DownloadProgress {
        var p = DownloadProgress()
        p.totalBytes = Int64(s["totalLength"] as? String ?? "0") ?? 0
        p.downloadedBytes = Int64(s["completedLength"] as? String ?? "0") ?? 0
        p.speedBytesPerSec = Int64(s["downloadSpeed"] as? String ?? "0") ?? 0
        p.connectedPeers = (s["connections"] as? String).flatMap(Int.init)
            ?? (s["numSeeders"] as? String).flatMap(Int.init) ?? 0
        p.uploadedBytes = (s["uploadLength"] as? String).flatMap(Int64.init)
        p.uploadSpeedBytesPerSec = (s["uploadSpeed"] as? String).flatMap(Int64.init)
        return p
    }

    private static func state(from s: [String: Any]) -> DownloadState {
        switch s["status"] as? String {
        case "active":   return .active
        case "waiting":  return .pending
        case "paused":   return .paused
        case "complete": return .completed
        case "error":    return .error
        case "removed":  return .removed
        default:         return .active
        }
    }
}
