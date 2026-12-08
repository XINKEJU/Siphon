import Foundation
import AppKit


extension DownloadStore {
    // MARK: - 边下边播
    /// Container formats a browser / AVPlayer can start playing before EOF.
    static let previewableExtensions: Set<String> = [
        "mp4", "m4v", "mov", "ts", "mkv", "webm",
        "mp3", "m4a", "aac", "flac", "ogg", "wav"
    ]

    public func isPreviewable(_ task: DownloadTask) -> Bool {
        let ext = task.destination.pathExtension.lowercased()
        return Self.previewableExtensions.contains(ext)
    }

    /// Local loopback URL for `AVPlayer`. Starts the preview server lazily and
    /// registers the task's current bytes with the registry.
    public func previewURL(for task: DownloadTask) async -> URL? {
        guard isPreviewable(task) else {
            lastError = "该文件类型不支持边下边播"
            return nil
        }
        guard let server = await ensurePreviewServer() else { return nil }
        let fileURL = previewFileURL(for: task)
        let diskSize = Self.fileSize(fileURL)
        PreviewRegistry.shared.register(
            taskID: task.id,
            fileURL: fileURL,
            totalBytes: max(task.progress.totalBytes, diskSize),
            downloadedBytes: task.state == .completed ? diskSize : task.progress.downloadedBytes)
        return server.url(for: task.id)
    }

    /// Finished files are handed to the system default app (QuickTime / IINA…),
    /// which is both simpler and faster than proxying them through the server.
    public func openWithDefaultApp(_ task: DownloadTask) {
        NSWorkspace.shared.open(task.destination)
    }

    func ensurePreviewServer() async -> PreviewServer? {
        if let previewServer { return previewServer }
        let server = PreviewServer()
        // Must be the async overload: `DownloadStore` is `@MainActor`, and the
        // synchronous `start()` blocks its caller for up to 1.5 s.
        guard await server.start() else {
            lastError = server.lastError ?? "边下边播服务启动失败"
            return nil
        }
        previewServer = server
        return server
    }

    /// Unfinished native-HTTP transfers live at `<dest>.part`; aria2 writes straight
    /// to the destination. Prefer the partial file when it exists.
    func previewFileURL(for task: DownloadTask) -> URL {
        let dir = task.destination.deletingLastPathComponent()
        let part = dir.appendingPathComponent(task.destination.lastPathComponent + ".part")
        if FileManager.default.fileExists(atPath: part.path) { return part }
        return task.destination
    }

    static func fileSize(_ url: URL) -> Int64 {
        ((try? FileManager.default.attributesOfItem(atPath: url.path))?[.size]
            as? NSNumber)?.int64Value ?? 0
    }
}
