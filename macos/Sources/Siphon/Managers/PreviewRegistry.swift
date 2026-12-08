import Foundation

/// Live state for streaming previews. Engines report downloaded bytes through
/// `DownloadStore.engineDidUpdate`; the preview server uses that watermark to
/// avoid serving not-yet-written ranges (a preallocated `.part` file is full
/// size from the first byte, but its tail is still zeros on disk).
public final class PreviewRegistry: @unchecked Sendable {
    public static let shared = PreviewRegistry()

    public struct Entry: Sendable {
        public var taskID: UUID
        public var fileURL: URL
        public var totalBytes: Int64
        public var downloadedBytes: Int64
        public var updatedAt: Date
    }

    private let lock = NSLock()
    private var entries: [UUID: Entry] = [:]

    public init() {}

    public func register(taskID: UUID, fileURL: URL, totalBytes: Int64,
                         downloadedBytes: Int64) {
        lock.lock()
        entries[taskID] = Entry(taskID: taskID, fileURL: fileURL,
                                totalBytes: totalBytes,
                                downloadedBytes: max(0, downloadedBytes),
                                updatedAt: Date())
        lock.unlock()
    }

    /// Keep the watermark monotonic: a resumed transfer may briefly report fewer
    /// bytes, but the file on disk has not shrunk.
    public func update(taskID: UUID, downloaded: Int64, total: Int64) {
        lock.lock()
        guard var entry = entries[taskID] else { lock.unlock(); return }
        entry.downloadedBytes = max(entry.downloadedBytes, downloaded)
        if total > 0 { entry.totalBytes = total }
        entry.updatedAt = Date()
        entries[taskID] = entry
        lock.unlock()
    }

    /// Follow `.part` → final name after a completed atomic rename. No-op when
    /// nobody is previewing this task.
    @discardableResult
    public func retarget(taskID: UUID, fileURL: URL, totalBytes: Int64,
                         downloadedBytes: Int64) -> Bool {
        lock.lock()
        guard entries[taskID] != nil else { lock.unlock(); return false }
        entries[taskID] = Entry(taskID: taskID, fileURL: fileURL,
                                totalBytes: max(totalBytes, 0),
                                downloadedBytes: max(downloadedBytes, 0),
                                updatedAt: Date())
        lock.unlock()
        return true
    }

    public func entry(for taskID: UUID) -> Entry? {
        lock.lock(); defer { lock.unlock() }
        return entries[taskID]
    }

    public func unregister(taskID: UUID) {
        lock.lock(); entries.removeValue(forKey: taskID); lock.unlock()
    }
}
