import Foundation
import CryptoKit
import os
import OSLog


/// Throttled sidecar writer: saves at most once per 2 s, plus explicit forceSave
/// on pause. Digest-dedup like aria2's control-file writer would be overkill here
/// because snapshot() changes as cursors move.
final class SidecarSaver: @unchecked Sendable {
    private let destination: URL
    private let coordinator: SegmentCoordinator
    private let etag: String?
    private let lastModified: String?
    private let total: Int64
    private let lock = NSLock()
    private var lastSave = Date.distantPast
    private var completed = false

    init(destination: URL, coordinator: SegmentCoordinator,
         etag: String?, lastModified: String?, total: Int64) {
        self.destination = destination
        self.coordinator = coordinator
        self.etag = etag
        self.lastModified = lastModified
        self.total = total
    }

    func maybeSave() {
        lock.lock()
        guard Date().timeIntervalSince(lastSave) >= 2.0 else { lock.unlock(); return }
        lastSave = Date()
        lock.unlock()
        persist()
    }

    func requestSave() { persist() }
    func forceSave() { persist() }

    /// 全部字节已落盘、即将发布时调用。这个标记是重启后唯一允许
    /// 对满尺寸 .part 走“已完成”短路的依据。
    func markCompleted() {
        lock.lock()
        completed = true
        lastSave = Date()
        lock.unlock()
        persist()
    }

    private func persist() {
        var sc = DownloadSidecar(total: total, etag: etag, lastModified: lastModified,
                                 parts: coordinator.snapshot())
        sc.resumeAttempts = 0
        lock.lock()
        sc.completed = completed ? true : nil
        lock.unlock()
        Sidecar.save(sc, for: destination)
    }
}
