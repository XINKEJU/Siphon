import Foundation

/// A single download unit. `Sendable` so it can cross actor boundaries when
/// handed from the UI to an engine and back.
public struct DownloadTask: Identifiable, Sendable {
    public let id: UUID
    public var name: String
    public var source: URL
    public var destination: URL
    public var `protocol`: DownloadProtocol
    public var state: DownloadState
    public var progress: DownloadProgress
    public var queueName: String
    public var createdAt: Date
    /// When the task last reached `.completed`. Drives the in-app Recent view;
    /// nil for unfinished tasks. Persisted so Recent survives a restart.
    public var completedAt: Date?
    /// The most recent actual engine start/resume attempt; nil until first attempted.
    public var lastAttemptAt: Date?
    public var errorDescription: String?
    /// Engine-specific options: custom headers, user-agent, referer, etc.
    public var options: [String: String]
    /// The exact string the user supplied, before `URINormalizer` rewrote it.
    /// Kept so a vendor link / gateway URI can be re-opened or retried verbatim.
    public var origin: String?
    /// Expected integrity hash, `"algorithm:hex"` or bare hex (defaults to SHA-256).
    /// Supported algorithms: md5, sha1, sha256, sha384, sha512. Verified after download completes.
    public var checksum: String?
    /// Mirror / CDN sources for the same file (FluxDown multi_cdn model). The
    /// native HTTP engine probes the primary first and fails over to a mirror
    /// when the primary is unreachable, errors mid-transfer, or is slow.
    public var mirrors: [URL]
    /// Per-piece SHA-1 hashes (Metalink `<pieces>`), block-wise verification
    /// with surgical bad-range re-download. Empty = no piece checksums.
    public var pieceHashes: [String]
    /// Byte length of one piece (> 0 iff pieceHashes non-empty).
    public var pieceLength: Int64
    /// Scheduling priority: higher starts first within a queue. `0` is normal,
    /// `1` high, `-1` low. Persisted and editable from the inspector / context menu.
    public var priority: Int
    /// 独占带宽（Boost）：该任务活动期间，其他活动任务让位暂停，结束后按原状态恢复。
    /// 持久化，重启后仍然独占。
    public var boost: Bool
    /// 该任务的并发连接数（1...128；默认上限 32，Options 可解锁）。默认 8；修改在下一次开始/续传时生效。
    public var connections: Int
    /// 由 yt-dlp 负责下载（页面链接 + 格式选择），而不是先解析成直链再走 HTTP 引擎。
    public var ytdlp: Bool
    /// yt-dlp 的格式选择表达式，如 `bv*[height<=1080]+ba/b[height<=1080]`。
    public var ytdlpFormat: String?
    /// 由 gallery-dl 负责下载图库/画集，目标路径是图库文件夹。
    public var gallerydl: Bool
    /// HLS 任务选择的画质（按 BANDWIDTH 匹配）；`nil` 表示最高画质。
    public var hlsBandwidth: Int?
    /// 用户显式选择的分类（`MDMCategory` raw value）。`nil` 表示按文件名推导。
    public var category: String?
    /// 用户备注（MDM Description 列）。不作为 HTTP 头发送。
    public var note: String?
    /// 定时开始：早于该时刻调度器不会启动任务（`nil` = 立即）。
    /// 到点后由 15 秒调度 tick 自动开始；应用需保持运行。
    public var startAt: Date?

    public init(
        id: UUID = UUID(),
        name: String? = nil,
        source: URL,
        destination: URL,
        queueName: String = "Default",
        options: [String: String] = [:],
        completedAt: Date? = nil,
        origin: String? = nil,
        checksum: String? = nil,
        mirrors: [URL] = [],
        pieceHashes: [String] = [],
        pieceLength: Int64 = 0,
        priority: Int = 0,
        boost: Bool = false,
        connections: Int = 8,
        ytdlp: Bool = false,
        ytdlpFormat: String? = nil,
        gallerydl: Bool = false,
        hlsBandwidth: Int? = nil,
        category: String? = nil,
        note: String? = nil,
        startAt: Date? = nil,
        protoOverride: DownloadProtocol? = nil
    ) {
        let proto = DownloadProtocol.detect(from: source)
        self.id = id
        self.name = name ?? Self.inferredName(for: source)
        self.source = source
        self.destination = destination
        self.protocol = protoOverride ?? proto
        self.state = .pending
        self.progress = DownloadProgress()
        self.queueName = queueName
        self.createdAt = Date()
        self.completedAt = completedAt
        self.lastAttemptAt = nil
        self.errorDescription = nil
        self.options = options
        self.origin = origin
        self.checksum = checksum
        self.mirrors = mirrors
        self.pieceHashes = pieceHashes
        self.pieceLength = pieceLength
        self.priority = priority
        self.boost = boost
        self.connections = min(128, max(1, connections))
        self.ytdlp = ytdlp
        self.ytdlpFormat = ytdlpFormat
        self.gallerydl = gallerydl
        self.hlsBandwidth = hlsBandwidth
        self.category = category
        self.note = note
        self.startAt = startAt
    }

    /// The hand-off came from a private/incognito window. Its cookies are never
    /// persisted; the tasks list may keep the row unless the user opts out.
    public var isPrivate: Bool {
        options.contains { $0.key.lowercased() == "siphon.private" && $0.value == "1" }
    }

    /// Per-task proxy override: `nil` follows the global proxy, `"direct"`
    /// bypasses it, anything else is the proxy URL. Keyed case-insensitively
    /// because the browser hand-off and the inspector have both written
    /// `Siphon.Proxy` and `siphon.proxy` over the app's lifetime.
    public var proxySetting: String? {
        let raw = options.first { $0.key.lowercased() == "siphon.proxy" }?.value
        let trimmed = raw?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        return trimmed.isEmpty ? nil : trimmed
    }

    /// Human-readable fallback name. Custom schemes carry their filename in
    /// the URI payload, not in `lastPathComponent` (which is "/" for ed2k).
    private static func inferredName(for source: URL) -> String {
        let raw = source.absoluteString.replacingOccurrences(of: "%7C", with: "|")

        switch source.scheme?.lowercased() {
        case "ed2k":
            // ed2k://|file|<name>|<size>|<hash>|/
            let parts = raw.components(separatedBy: "|")
            if parts.count > 2, !parts[2].isEmpty {
                return (parts[2].removingPercentEncoding ?? parts[2])
            }
        case "magnet":
            if let items = URLComponents(url: source, resolvingAgainstBaseURL: false)?.queryItems,
               let dn = items.first(where: { $0.name == "dn" })?.value, !dn.isEmpty {
                return dn.replacingOccurrences(of: "+", with: " ")
            }
        default:
            break
        }

        let last = source.lastPathComponent
        if !last.isEmpty, last != "/" { return last }
        return source.host ?? source.absoluteString
    }
}
