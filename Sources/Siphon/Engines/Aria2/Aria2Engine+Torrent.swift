import Foundation
import OSLog

/// BitTorrent-specific surface: per-file selection inside a multi-file torrent
/// plus the global tracker / seeding knobs exposed by the five-tab progress
/// window. All of it is thin RPC plumbing over `aria2.getFiles`,
/// `changeOption`, `changeGlobalOption`.
extension Aria2Engine {

    /// Files of a BT task. Empty when the task is not on aria2 or its metadata
    /// has not been resolved yet (magnet still fetching the torrent).
    public func listFiles(taskID: UUID) async -> [BTFile] {
        guard let gid = gidMap.gid(forTask: taskID) else { return [] }
        guard let files = try? await rpc.getFiles(gid) else { return [] }
        return files.compactMap { f in
            guard let index = (f["index"] as? String).flatMap(Int.init) else { return nil }
            return BTFile(index: index,
                          path: f["path"] as? String ?? "",
                          length: Int64(f["length"] as? String ?? "0") ?? 0,
                          selected: f["selected"] as? String == "true")
        }
    }

    /// Apply a file selection via `aria2.changeOption select-file`. Fails (false)
    /// when metadata is not loaded yet or every file is deselected — aria2
    /// rejects an empty selection.
    @discardableResult
    public func selectFiles(taskID: UUID, indexes: [Int]) async -> Bool {
        guard let gid = gidMap.gid(forTask: taskID), !indexes.isEmpty else { return false }
        do {
            try await rpc.changeOption(gid,
                ["select-file": indexes.sorted().map(String.init).joined(separator: ",")])
            return true
        } catch {
            aria2Log.error("select-file RPC failed: \(error.localizedDescription, privacy: .public)")
            return false
        }
    }

    // MARK: - BitTorrent enhancements (Motrix / Gopeed model)

    /// Apply the auto-subscribed public tracker list to this aria2 session.
    public func applyBtTracker(_ trackers: [String]) async {
        try? await rpc.setBtTracker(trackers)
    }

    /// Set the global seeding ratio (0 = unlimited).
    public func applySeedRatio(_ ratio: Double) async {
        try? await rpc.setSeedRatio(ratio)
    }

    /// Set the global seeding duration in minutes (0 = unlimited).
    public func applySeedTime(_ minutes: Int) async {
        try? await rpc.setSeedTime(minutes)
    }
}
