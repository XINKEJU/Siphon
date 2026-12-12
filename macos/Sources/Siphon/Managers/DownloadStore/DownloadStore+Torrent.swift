import Foundation

// MARK: - BT 文件选择与快照

extension DownloadStore {
    /// Files of a multi-file torrent (empty when the task is not on aria2 or the
    /// magnet's metadata has not been resolved yet).
    public func btFiles(for id: UUID) async -> [Aria2Engine.BTFile] {
        await aria2?.listFiles(taskID: id) ?? []
    }

    /// Unified torrent backend for the five-tab progress window.
    public var torrentBackend: (any TorrentBackend)? { aria2?.torrentBackend }

    /// Fetch a point-in-time BitTorrent snapshot. Non-BT tasks return an empty
    /// snapshot; the progress window only shows torrent tabs for BT/magnet tasks.
    public func torrentSnapshot(for id: UUID) async -> TorrentSnapshot {
        guard let backend = torrentBackend else { return TorrentSnapshot() }
        return await backend.snapshot(taskID: id)
    }

    public func setTorrentSequential(_ id: UUID, enabled: Bool) async throws {
        try await torrentBackend?.setSequential(taskID: id, enabled: enabled)
    }

    public func recheckTorrent(_ id: UUID) async throws {
        try await torrentBackend?.recheck(taskID: id)
    }

    public func setTorrentUploadLimit(_ id: UUID, bytesPerSec: Int64?) async throws {
        try await torrentBackend?.setUploadLimit(taskID: id, bytesPerSec: bytesPerSec)
    }

    /// Persisted global seeding cap, in bytes/s. `0` means unlimited.
    public static var storedGlobalUploadLimit: Int64 {
        Int64(UserDefaults.standard.integer(forKey: PreferenceKey.globalUploadLimit))
    }

    /// Validate → persist → push to aria2. Mirrors `applySpeedLimit`: an invalid
    /// string is rejected with an error instead of silently becoming unlimited.
    public func applyGlobalUploadLimit(_ text: String) {
        switch SpeedPolicy.parseLimitText(text) {
        case .invalid:
            globalUploadLimitError = "请输入 0 或正整数（字节/秒）；留空表示不限速。"
            return
        case .unlimited:
            globalUploadLimitText = ""
            UserDefaults.standard.set(0, forKey: PreferenceKey.globalUploadLimit)
        case .bytesPerSecond(let value):
            globalUploadLimitText = String(value)
            UserDefaults.standard.set(Int(value), forKey: PreferenceKey.globalUploadLimit)
        }
        globalUploadLimitError = nil
        let limit = Self.storedGlobalUploadLimit
        Task { try? await torrentBackend?.setGlobalUploadLimit(limit == 0 ? nil : limit) }
    }

    /// Per-task seeding goals. `ratio`/`minutes` of 0 mean "seed forever".
    /// aria2 refuses `changeOption` once a download has finished, so the caller
    /// must surface the thrown error instead of assuming success.
    public func setTorrentSeedRatio(_ id: UUID, ratio: Double?) async throws {
        try await torrentBackend?.setSeedRatio(taskID: id, ratio: ratio)
    }

    public func setTorrentSeedTime(_ id: UUID, minutes: Int?) async throws {
        try await torrentBackend?.setSeedTime(taskID: id, minutes: minutes)
    }

    /// Apply the checked file set via aria2's `select-file`. Returns false when
    /// the selection is empty or aria2 rejected it (metadata not loaded yet).
    public func applyBTFileSelection(_ id: UUID, indexes: [Int]) async -> Bool {
        guard let aria2 else { return false }
        return await aria2.selectFiles(taskID: id, indexes: indexes)
    }
}
