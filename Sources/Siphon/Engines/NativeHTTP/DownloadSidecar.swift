import Foundation
import CryptoKit
import os
import OSLog


// MARK: - resume sidecar (HyperDM chunk_manager model)

struct DownloadSidecar: Codable {
    var version = 1
    var total: Int64
    var etag: String?
    var lastModified: String?
    var resumeAttempts: Int = 0
    var parts: [[Int64]]   // [start, cursor, end]
    /// 只有全部字节落盘、准备发布时才置 true。预分配后的满尺寸 .part
    /// 不能再凭「size == total」判定完成（多网卡尾段、崩溃窗口都会误判）。
    var completed: Bool? = nil
}

enum Sidecar {
    static func path(for destination: URL) -> URL {
        URL(fileURLWithPath: destination.path + ".siphon-meta")
    }

    static func load(for destination: URL) -> DownloadSidecar? {
        guard let data = try? Data(contentsOf: path(for: destination)),
              var sc = try? JSONDecoder().decode(DownloadSidecar.self, from: data) else { return nil }
        // A sidecar is untrusted on-disk input: it can be truncated, hand-edited
        // or written by an older build. Every consumer indexes row[0..2], so
        // drop short rows here instead of crashing on resume. Numeric sanity
        // (cursor <= end, end within total) is still checked by the existing
        // resume-validation path and again when parts are rebuilt below.
        sc.parts = sc.parts.filter { $0.count >= 3 }
        return sc
    }

    static func save(_ sc: DownloadSidecar, for destination: URL) {
        // Atomic: .atomic writes a temp file then renames it over the target —
        // never a half-written sidecar, and never a window with no sidecar.
        guard let data = try? JSONEncoder().encode(sc) else { return }
        try? data.write(to: path(for: destination), options: .atomic)
    }

    static func clear(for destination: URL) {
        try? FileManager.default.removeItem(at: path(for: destination))
    }
}
