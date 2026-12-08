import Foundation

/// Live progress for a single task. All fields are value types so they can be
/// safely handed from background engines to the main-actor UI.
public struct DownloadProgress: Sendable {
    public var downloadedBytes: Int64 = 0
    public var totalBytes: Int64 = 0
    public var speedBytesPerSec: Int64 = 0
    public var connectedPeers: Int = 0
    /// Real upload counters when the engine provides them (aria2 tellStatus).
    /// Optional so non-seeding engines do not invent zero-valued BT statistics.
    public var uploadedBytes: Int64?
    public var uploadSpeedBytesPerSec: Int64?

    public init() {}

    public var percent: Double {
        // An unknown total must never render as 100%: a partially streamed
        // file with no Content-Length would show a full progress bar in the
        // detail/popup views while the table correctly shows "—".
        guard totalBytes > 0 else { return 0 }
        return min(1.0, Double(downloadedBytes) / Double(totalBytes))
    }

    public var isIndeterminate: Bool { totalBytes <= 0 }
}
