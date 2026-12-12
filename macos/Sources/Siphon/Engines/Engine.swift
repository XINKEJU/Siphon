import Foundation

/// Receives progress/state events from any engine. Always delivered on the main actor
/// so SwiftUI bindings can be updated directly.
@MainActor
public protocol EngineDelegate: AnyObject {
    func engineDidUpdate(taskID: UUID, progress: DownloadProgress)
    func engineDidChangeState(taskID: UUID, state: DownloadState, error: Error?)
}

/// Uniform interface every download engine exposes. Implementations:
/// Aria2Engine (HTTP/FTP/SFTP/BT/Metalink/magnet), HLSEngine, DASHEngine, ED2KEngine.
/// 一个下载分段的实时进度快照（用于检查器里的分段可视化）。
public struct SegmentSnapshot: Sendable, Identifiable, Equatable {
    public let start: Int64
    /// 含结束字节；`-1` 表示总大小未知。
    public let end: Int64
    public let cursor: Int64
    /// EWMA bytes/s for this connection. `0` means the engine does not expose
    /// per-segment throughput (progress windows show an em dash instead).
    public let speed: Int64

    public var id: Int64 { start }
    public var knownEnd: Bool { end >= start }
    public var span: Int64 { knownEnd ? end - start + 1 : 0 }
    /// 该分段已完成的比例（0...1）。
    public var fraction: Double {
        guard knownEnd, span > 0 else { return 0 }
        return min(1, max(0, Double(cursor - start) / Double(span)))
    }

    public init(start: Int64, end: Int64, cursor: Int64, speed: Int64 = 0) {
        self.start = start; self.end = end; self.cursor = cursor; self.speed = speed
    }
}

/// Declarative capability matrix shared by the engines and the settings UI.
/// Settings text used to promise behaviour that only one engine implemented;
/// every network-related capability now has one authoritative definition.
public struct EngineCapability: Hashable, Sendable {
    public let id: String
    public init(_ id: String) { self.id = id }

    public static let manualProxy = EngineCapability("manualProxy")
    public static let pacProxy = EngineCapability("pacProxy")
    public static let customDNS = EngineCapability("customDNS")
    public static let doh = EngineCapability("doh")
    public static let dot = EngineCapability("dot")
    public static let perTaskLimit = EngineCapability("perTaskLimit")
    public static let globalLimit = EngineCapability("globalLimit")
    public static let btInboundPort = EngineCapability("btInboundPort")
    public static let lowSpeedCutoff = EngineCapability("lowSpeedCutoff")
}

public enum EngineCapabilities {
    /// Engine names are the `DownloadEngine.name` values (plus the external
    /// tool names) so the declaration stays adjacent to the implementations.
    public static let support: [EngineCapability: Set<String>] = [
        .manualProxy: ["http", "hls", "dash", "aria2", "curl", "yt-dlp", "gallery-dl"],
        .pacProxy: ["http", "hls", "dash"], // CFNetwork dictionary: URLSession engines only
        .customDNS: ["aria2", "curl"],
        .doh: ["curl"],
        .dot: ["curl"], // resolved by our DoT client, then pinned via curl --resolve
        .perTaskLimit: ["http", "hls", "dash", "aria2", "curl", "yt-dlp", "gallery-dl", "system"],
        .globalLimit: ["http", "hls", "dash", "aria2", "curl", "yt-dlp", "gallery-dl", "system"],
        .btInboundPort: ["aria2"],
        // Only the native segmented HTTP engine consults LowSpeedPolicy.
        .lowSpeedCutoff: ["http"]
    ]

    public static func supports(_ capability: EngineCapability, engine: String) -> Bool {
        support[capability]?.contains(engine) ?? false
    }

    /// One-sentence UI copy derived from the matrix instead of hand-maintained
    /// prose that drifts away from what the engines actually do.
    public static func summary(_ capability: EngineCapability) -> String {
        let names = (support[capability] ?? []).sorted().joined(separator: "、")
        switch capability {
        case .manualProxy:
            return "手动代理适用于 \(names)。"
        case .pacProxy:
            return "系统 PAC 自动脚本仅适用于 \(names)（URLSession 引擎）；其他引擎只接受固定代理地址。"
        case .customDNS:
            return "自定义 DNS 服务器作用于 \(names)；原生 HTTP/HLS/DASH 使用系统解析。"
        case .doh:
            return "DoH 作用于 \(names)。"
        case .dot:
            return "DoT 解析结果作用于 \(names)（curl --resolve）；其他传输引擎仍走各自的 DNS 方式。"
        case .perTaskLimit:
            return "单任务 / 队列限速适用于 \(names)；eD2K 不受限（多源并发尚未接入令牌桶）。scp 的限速在下次开始/续传时生效，它不支持断点续传，所以不会为改速度而中断已传完的部分。"
        case .globalLimit:
            return "全局限速适用于 \(names)；eD2K 暂不受限。"
        case .btInboundPort:
            return "BT 监听端口由 \(names) 使用（TCP 与 UDP/DHT 分别映射到同一端口），修改后需重启引擎。"
        case .lowSpeedCutoff:
            return "低速熔断仅作用于 \(names)（原生 HTTP 分段下载）；aria2、HLS/DASH 与外部工具不受此阈值影响。"
        default:
            return ""
        }
    }
}

public protocol DownloadEngine: AnyObject {
    var name: String { get }
    var supportedProtocols: Set<DownloadProtocol> { get }
    var delegate: (any EngineDelegate)? { get set }

    func canHandle(_ p: DownloadProtocol) -> Bool
    func submit(_ task: DownloadTask) async throws
    func pause(_ id: UUID) async
    func resume(_ id: UUID) async
    func remove(_ id: UUID) async
    /// 活跃分段快照；不支持分段可视化的引擎返回空数组。
    func segmentSnapshot(for id: UUID) -> [SegmentSnapshot]
    /// `nil` clears the limit. Native engines honour the token bucket; aria2 forwards to `--max-overall-download-limit`.
    func setGlobalSpeedLimit(_ bytesPerSec: Int64?) async
    /// Hot-updatable per-task speed limit (bytes/s). Folds under the global cap:
    /// the effective limit is `min(global, perTask)`. Engines that cannot throttle
    /// a single task (e.g. subprocess tools) may implement this as a no-op.
    func setTaskSpeedLimit(_ id: UUID, bytesPerSec: Int64?) async
}

public extension DownloadEngine {
    /// Default no-op so engines that don't support per-task throttling don't have
    /// to implement it. Native engines override this.
    func setTaskSpeedLimit(_ id: UUID, bytesPerSec: Int64?) async {}
    /// 默认不支持分段可视化。
    func segmentSnapshot(for id: UUID) -> [SegmentSnapshot] { [] }
}
