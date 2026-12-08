import Foundation

struct TaskRecord: Codable {
    var id: UUID, name: String, source: URL, destination: URL
    var proto: String, state: String, queueName: String
    var downloaded: Int64, total: Int64, error: String?
    var lastAttemptAt: Date?
    var completedAt: Date?
    var uploaded: Int64?
    var origin: String?
    var options: [String: String]?
    var checksum: String?
    var mirrors: [URL]?
    var pieceHashes: [String]?
    var pieceLength: Int64?
    var speedLimit: Int64?
    var priority: Int?
    var boost: Bool?
    var connections: Int?
    var ytdlp: Bool?
    var ytdlpFormat: String?
    var gallerydl: Bool?
    var hlsBandwidth: Int?
    var category: String?
    var note: String?
    var startAt: Date?
    /// True when the task was active/pending at save time, i.e. it was interrupted
    /// by an app quit rather than paused by the user.
    var wasActive: Bool?

    init(_ t: DownloadTask, limit: Int64? = nil) {
        id = t.id; name = t.name; source = t.source; destination = t.destination
        proto = t.protocol.rawValue; state = t.state.rawValue; queueName = t.queueName
        downloaded = t.progress.downloadedBytes; total = t.progress.totalBytes
        lastAttemptAt = t.lastAttemptAt
        completedAt = t.completedAt
        uploaded = t.progress.uploadedBytes
        error = t.errorDescription; origin = t.origin
        // Private-window cookies never reach disk, even when the row is kept.
        let persistedOptions = t.isPrivate
            ? t.options.filter { !["cookie", "authorization"].contains($0.key.lowercased()) }
            : t.options
        options = persistedOptions.isEmpty ? nil : persistedOptions
        checksum = t.checksum
        mirrors = t.mirrors.isEmpty ? nil : t.mirrors
        pieceHashes = t.pieceHashes.isEmpty ? nil : t.pieceHashes
        pieceLength = t.pieceLength > 0 ? t.pieceLength : nil
        speedLimit = (limit ?? 0) > 0 ? limit : nil
        priority = t.priority != 0 ? t.priority : nil
        boost = t.boost ? true : nil
        connections = t.connections != 8 ? t.connections : nil
        ytdlp = t.ytdlp ? true : nil
        ytdlpFormat = t.ytdlpFormat
        gallerydl = t.gallerydl ? true : nil
        hlsBandwidth = t.hlsBandwidth
        category = t.category
        note = t.note
        startAt = t.startAt
        // Only an in-flight task counts as interrupted; an explicit pause or a
        // terminal task must not be auto-restarted on the next launch.
        let inFlight = t.state == .active || t.state == .pending
        wasActive = inFlight ? true : nil
    }

    /// A task that was mid-flight when the app quit. Terminal and user-paused
    /// tasks are excluded even if an old file still carries the marker.
    var wasInterrupted: Bool {
        guard wasActive == true else { return false }
        let savedState = DownloadState(rawValue: state) ?? .paused
        return (savedState == .active || savedState == .pending)
    }

    var task: DownloadTask {
        var t = DownloadTask(id: id, name: name, source: source,
                             destination: destination, queueName: queueName,
                             options: options ?? [:], checksum: checksum,
                             mirrors: mirrors ?? [],
                             pieceHashes: pieceHashes ?? [],
                             pieceLength: pieceLength ?? 0,
                             priority: priority ?? 0,
                             boost: boost ?? false,
                             connections: connections ?? 8,
                             ytdlp: ytdlp ?? false,
                             ytdlpFormat: ytdlpFormat,
                             gallerydl: gallerydl ?? false,
                             hlsBandwidth: hlsBandwidth,
                             category: category,
                             note: note,
                             startAt: startAt)
        t.protocol = DownloadProtocol(rawValue: proto) ?? .https
        // Engine-side GIDs / segment state do not survive an app restart, so
        // restore non-terminal tasks as paused and let the user resume explicitly.
        // 例外：尚未到点的定时任务保持 pending，到点后由调度器自动开始。
        let restored = DownloadState(rawValue: state) ?? .paused
        if startAt != nil, restored == .pending {
            t.state = .pending
        } else {
            t.state = restored.isTerminal ? restored : .paused
        }
        t.progress.downloadedBytes = downloaded
        t.progress.totalBytes = total
        t.progress.uploadedBytes = uploaded
        t.lastAttemptAt = lastAttemptAt
        t.completedAt = completedAt
        t.errorDescription = error
        t.origin = origin
        return t
    }
}
