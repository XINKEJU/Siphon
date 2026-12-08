import Foundation

/// How many connections a single download should be allowed to open.
///
/// The old rule was two size tiers ("<10 MiB → 2, <50 MiB → 4"). It ignored two
/// things that matter: a segment smaller than a megabyte spends most of its life
/// in the handshake, and a machine cannot usefully schedule more concurrent
/// streams than it has cores. FluxDown's `segment_advisor` makes the same point;
/// this is the swifter, testable version of it.
///
/// The result is a *cap*, not a starting point: `SegmentCoordinator` still ramps
/// up from two connections and steals work from slow ones, so a cap of 8 does
/// not mean eight connections at t=0.
enum SegmentAdvisor {
    /// Each segment should carry at least this much to amortise HTTP/TLS setup.
    /// 1 MiB keeps ~1% overhead on a typical 4G/office link.
    static let minBytesPerSegment: Int64 = 1 << 20

    /// Files at or below this size are single-stream: splitting saves nothing and
    /// costs a round trip per extra connection.
    static let singleSegmentThreshold: Int64 = 2 << 20

    /// Hard ceiling shared with the rest of the engine (`min(32, connections)`).
    static let maxSegments = 32

    struct Advice: Equatable {
        var connections: Int
        /// Why the number differs from the requested value — surfaced in logs and
        /// in the segment inspector instead of being a silent mystery.
        var reason: String
    }

    /// - Parameters:
    ///   - totalBytes: `Content-Length` / resolved total; `0` means unknown.
    ///   - serverSupportsRange: `Accept-Ranges` / a successful 206 probe.
    ///   - requested: the user's per-task setting, already clamped by the caller.
    ///   - cores: injected so the rule is testable without the real machine.
    static func recommend(totalBytes: Int64,
                          serverSupportsRange: Bool,
                          requested: Int,
                          cores: Int = ProcessInfo.processInfo.activeProcessorCount) -> Advice {
        let requested = max(1, min(maxSegments, requested))
        guard serverSupportsRange else {
            return Advice(connections: 1, reason: "server has no byte-range support")
        }
        guard totalBytes > 0 else {
            return Advice(connections: 1, reason: "total size unknown")
        }
        guard totalBytes > singleSegmentThreshold else {
            return Advice(connections: 1, reason: "file smaller than 2 MiB")
        }
        let sizeCap = max(1, Int(totalBytes / minBytesPerSegment))
        // Two extra slots over the core count cover the fact that some streams
        // are idle while waiting on the network, but past that the scheduler
        // only adds context switches.
        let coreCap = max(2, cores + 2)
        let decided = min(requested, sizeCap, coreCap, maxSegments)
        if decided == requested {
            return Advice(connections: decided, reason: "user preference")
        }
        if decided == sizeCap {
            return Advice(connections: decided, reason: "1 MiB per segment")
        }
        if decided == coreCap {
            return Advice(connections: decided, reason: "CPU core limit")
        }
        return Advice(connections: decided, reason: "cap \(maxSegments)")
    }
}
