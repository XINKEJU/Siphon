import Foundation
import Network

/// Watermark-aware body pump for `PreviewServer`.
///
/// A preallocated `.part` file is full size from the first byte, so the file
/// length says nothing about what is actually on disk. The registry's
/// `downloadedBytes` is the only trustworthy watermark: reads that land past it
/// wait (bounded) instead of streaming zeros to the player.
extension PreviewServer {

    /// Poll the download watermark until the requested offset is present. Allows
    /// the player to open the URL immediately, even before the first frame arrives.
    ///
    /// Sleeps with `Task.sleep` rather than `Thread.sleep`: the latter held a
    /// concurrent-queue worker for the whole 30 s window, so a few stalled
    /// players could exhaust the GCD thread pool.
    func waitUntilAvailable(taskID: UUID, fileURL: URL, offset: Int64,
                            timeout: TimeInterval) async -> Bool {
        let deadline = Date().addingTimeInterval(timeout)
        while Date() < deadline {
            let size = PreviewServer.fileSize(fileURL)
            let entry = registry.entry(for: taskID)
            let downloaded = entry?.downloadedBytes ?? 0
            let watermark = downloaded > 0 ? min(size, downloaded) : size
            if watermark > offset || (offset == 0 && size > 0) { return true }
            try? await Task.sleep(nanoseconds: 50_000_000)
        }
        return false
    }

    /// Read and send 1 MiB chunks, pausing at holes until the engine catches up.
    /// Backpressure comes from awaiting each `send` completion.
    func stream(_ conn: NWConnection, taskID: UUID, fileURL: URL,
                start: Int64, end: Int64, total: Int64) async {
        guard let handle = try? FileHandle(forReadingFrom: fileURL) else {
            conn.cancel()
            return
        }
        defer { try? handle.close() }
        var sent = start
        let deadline = Date().addingTimeInterval(30)

        while sent <= end, !Task.isCancelled {
            let size = PreviewServer.fileSize(fileURL)
            let entry = registry.entry(for: taskID)
            let downloaded = entry?.downloadedBytes ?? 0
            let watermark = downloaded > 0 ? min(size, downloaded) : size
            let availableEnd = watermark - 1
            if availableEnd < sent {
                if Date() >= deadline {
                    break
                }
                try? await Task.sleep(nanoseconds: 50_000_000)
                continue
            }
            let upper = min(end, availableEnd)
            let count = Int(min(Int64(1_048_576), upper - sent + 1))
            handle.seek(toFileOffset: UInt64(sent))
            let chunk = handle.readData(ofLength: count)
            guard !chunk.isEmpty else {
                if Date() >= deadline { break }
                try? await Task.sleep(nanoseconds: 50_000_000)
                continue
            }
            // `NWConnection.send` has no async overload, so bridge the callback
            // form with a continuation. This still parks no thread: unlike the
            // old `DispatchSemaphore`, an unsent chunk just suspends the Task.
            do {
                try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
                    conn.send(content: chunk, completion: .contentProcessed { error in
                        if let error { continuation.resume(throwing: error) }
                        else { continuation.resume() }
                    })
                }
            } catch {
                // Peer went away mid-stream: stop rather than retry forever.
                break
            }
            sent += Int64(chunk.count)
        }
        conn.cancel()
    }

    static func fileSize(_ url: URL) -> Int64 {
        ((try? FileManager.default.attributesOfItem(atPath: url.path))?[.size]
            as? NSNumber)?.int64Value ?? 0
    }

    static func contentType(for url: URL) -> String {
        switch url.pathExtension.lowercased() {
        case "mp4", "m4v", "mov": return "video/mp4"
        case "mkv": return "video/x-matroska"
        case "webm": return "video/webm"
        case "ts": return "video/mp2t"
        case "mp3": return "audio/mpeg"
        case "m4a", "aac": return "audio/aac"
        case "flac": return "audio/flac"
        case "ogg": return "audio/ogg"
        case "wav": return "audio/wav"
        default: return "application/octet-stream"
        }
    }
}
