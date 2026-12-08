import Foundation
import AVFoundation

/// Native MPEG-DASH downloader.
///
/// Responsibilities kept here: MPD parsing and choosing the best representation.
/// Segment fetching / ordered assembly / resume is delegated to `SegmentAssembler`.
///
/// Output is the initialization segment followed by media segments in order, which is a
/// valid fragmented-MP4 byte stream. To turn that into a single, self-contained MP4 we
/// formerly shelled out to `ffmpeg -c copy`; now we do a dependency-free AVFoundation
/// passthrough remux (`flatten`), so no external binary is required for DASH either.
@MainActor
public final class DASHEngine: @preconcurrency DownloadEngine {
    public let name = "dash"
    public let supportedProtocols: Set<DownloadProtocol> = [.dash]
    public weak var delegate: (any EngineDelegate)? {
        didSet { assembler.delegate = self }
    }

    private let assembler = SegmentAssembler(concurrency: 6)
    private var outputs: [UUID: URL] = [:]

    /// 独立音轨（AdaptationSet kind == .audio）。视频轨仍由主 assembler 下载，
    /// 音轨完成后在后台合并；合并期间不向 DownloadStore 上报 completed。
    private struct AudioTrack {
        let fileURL: URL
        let requests: [SegmentRequest]
        let headers: [String: String]
        let origin: URL
        /// 音轨用独立的 assembler：暂停/恢复由它自己串行化，避免两个 writer。
        let assembler: SegmentAssembler
        var started = false
        /// 视频失败/用户暂停时会把音轨 assembler 一起暂停；重试时据此恢复。
        var paused = false
        var merging = false
    }
    private var audioTracks: [UUID: AudioTrack] = [:]

    public init() {}
    public func canHandle(_ p: DownloadProtocol) -> Bool { p == .dash }
    public func setGlobalSpeedLimit(_ bytesPerSec: Int64?) async {}
    public func setTaskSpeedLimit(_ id: UUID, bytesPerSec: Int64?) async {
        PerTaskSpeedLimitController.shared.setLimit(id, bytesPerSec)
    }

    public func submit(_ task: DownloadTask) async throws {
        if outputs[task.id] != nil {
            // Propagate the failure: the scheduler unconditionally marks a task
            // that returns from submit() as .active, which would pin a failed
            // parse/resume at zero progress forever.
            startAudio(task.id)
            try await assembler.resume(task.id)
            return
        }

        let data = try await Self.fetchData(task.source, options: task.options)
        guard let xml = String(data: data, encoding: .utf8) else {
            throw URLError(.cannotParseResponse)
        }
        let streams = DASHMPDParser.parse(xml, baseURL: task.source)
        // 音轨带宽通常远低于视频；不先把 audio 排除，就会选中音轨或只下视频。
        let primary = streams.filter { $0.kind != .audio }
        let fallback = streams.max(by: { $0.bandwidth < $1.bandwidth })
        guard let best = primary.max(by: { $0.bandwidth < $1.bandwidth }) ?? fallback else {
            throw URLError(.cannotParseResponse)
        }
        let audioStream = streams.filter { $0.kind == .audio }
            .max(by: { $0.bandwidth < $1.bandwidth })

        var out = task.destination
        if out.pathExtension.isEmpty {
            out = out.deletingPathExtension().appendingPathExtension("mp4")
        }
        outputs[task.id] = out

        var requests: [SegmentRequest] = []
        if let i = best.initURL { requests.append(SegmentRequest(url: i)) }
        requests.append(contentsOf: best.segments.map { SegmentRequest(url: $0.url) })

        try assembler.start(taskID: task.id, destination: out, requests: requests,
                            headers: task.options, credentialOrigin: task.source,
                            resumeContext: SegmentResumeContext(
                                kind: "dash", source: task.source.absoluteString))

        // 分离音轨：单独下载到临时文件，视频完成后合并。
        // 放在视频 start 之后：视频启动失败时不会留下无人回收的音频任务。
        if let audioStream, best.kind != .audio, !audioStream.segments.isEmpty {
            var audioRequests: [SegmentRequest] = []
            if let i = audioStream.initURL { audioRequests.append(SegmentRequest(url: i)) }
            audioRequests.append(contentsOf: audioStream.segments.map {
                SegmentRequest(url: $0.url)
            })
            let file = Self.tempFile(beside: out, suffix: "audio-\(task.id.uuidString).mp4")
            audioTracks[task.id] = AudioTrack(
                fileURL: file, requests: audioRequests,
                headers: task.options, origin: task.source,
                assembler: SegmentAssembler(concurrency: 4))
            startAudio(task.id)
        }

        delegate?.engineDidChangeState(taskID: task.id, state: .active, error: nil)
    }

    public func pause(_ id: UUID) async {
        if var track = audioTracks[id], !track.merging {
            track.assembler.pause(id)
            track.paused = true
            audioTracks[id] = track
        }
        assembler.pause(id)
    }

    public func resume(_ id: UUID) async {
        do {
            // 合并阶段是收尾动作，不重启 assembler，避免重复合并/重复上报。
            if let track = audioTracks[id], track.merging { return }
            startAudio(id)
            try await assembler.resume(id)
        } catch {
            delegate?.engineDidChangeState(taskID: id, state: .error, error: error)
        }
    }

    public func remove(_ id: UUID) async {
        if let track = audioTracks.removeValue(forKey: id) {
            track.assembler.remove(id)
            try? FileManager.default.removeItem(at: track.fileURL)
            if let out = outputs[id] {
                try? FileManager.default.removeItem(
                    at: Self.tempFile(beside: out, suffix: "merged-\(id.uuidString).mp4"))
            }
        }
        assembler.remove(id)
        outputs.removeValue(forKey: id)
        PerTaskSpeedLimitController.shared.remove(id)
    }

    private func startAudio(_ id: UUID) {
        guard var track = audioTracks[id] else { return }
        if track.started {
            guard track.paused else { return }   // 正在下载或已完成，不要重复启动
            // 暂停后恢复：assembler 会先等旧 run 退出再以追加模式重新打开。
            track.paused = false
            audioTracks[id] = track
            Task { try? await track.assembler.resume(id) }
            return
        }
        do {
            try track.assembler.start(taskID: id, destination: track.fileURL,
                                      requests: track.requests, headers: track.headers,
                                      credentialOrigin: track.origin)
            track.started = true
        } catch {
            // 音轨启动失败不阻塞视频。
        }
        audioTracks[id] = track
    }

    /// 视频轨完成后，等待音轨、合并，再把 completed 上报给 DownloadStore。
    /// 合并失败时保留视频轨（保持可播放），不让整包下载失败。
    private func mergeAudio(taskID: UUID, track: AudioTrack) async {
        let audioOK = (try? await track.assembler.waitForCompletion(taskID).get()) != nil
        guard let out = outputs[taskID] else {
            audioTracks.removeValue(forKey: taskID)
            delegate?.engineDidChangeState(taskID: taskID, state: .completed, error: nil)
            return
        }
        var mergedIn = false
        if audioOK {
            let merged = Self.tempFile(beside: out, suffix: "merged-\(taskID.uuidString).mp4")
            if await MediaMuxer.mux(video: out, audio: track.fileURL, output: merged) {
                do {
                    _ = try FileManager.default.replaceItemAt(out, withItemAt: merged)
                    mergedIn = true
                } catch {
                    mergedIn = false
                }
            }
            if !mergedIn { try? FileManager.default.removeItem(at: merged) }
        }
        try? FileManager.default.removeItem(at: track.fileURL)
        audioTracks.removeValue(forKey: taskID)
        if !mergedIn {
            // 合并不可用时保持原行为：把分片 MP4 压平成可播放的单文件。
            Task.detached(priority: .utility) { await Self.flatten(out) }
        }
        delegate?.engineDidChangeState(taskID: taskID, state: .completed, error: nil)
    }

    private static func tempFile(beside out: URL, suffix: String) -> URL {
        out.deletingLastPathComponent().appendingPathComponent(".siphon-\(suffix)")
    }

    private static func fetchData(_ url: URL, options: [String: String]) async throws -> Data {
        var req = URLRequest(url: url)
        req.httpMethod = "GET"
        for (k, v) in options where !["dir", "out"].contains(k.lowercased()) {
            req.setValue(v, forHTTPHeaderField: k)
        }
        let (data, _) = try await CredentialScope.proxySession(for: url).data(for: req)
        return data
    }
}

extension DASHEngine: EngineDelegate {
    public func engineDidUpdate(taskID: UUID, progress: DownloadProgress) {
        delegate?.engineDidUpdate(taskID: taskID, progress: progress)
    }

    public func engineDidChangeState(taskID: UUID, state: DownloadState, error: Error?) {
        if state == .error, var track = audioTracks[taskID] {
            // 视频失败后继续后台下载音轨只会浪费带宽；保留计划供重试。
            track.assembler.pause(taskID)
            track.paused = true
            audioTracks[taskID] = track
        }
        if state == .completed, var track = audioTracks[taskID], !track.merging {
            // 视频轨已完成但音轨还没合并：先不向 DownloadStore 上报 completed，
            // 等音频下载 + 合并结束后再上报。
            track.merging = true
            audioTracks[taskID] = track
            Task { [weak self] in await self?.mergeAudio(taskID: taskID, track: track) }
            return
        }
        if state == .completed, let fragmented = outputs[taskID] {
            // Flatten the fragmented-MP4 output into a single self-contained MP4 in the
            // background. If export is unavailable or fails we keep the fragmented file,
            // which is still playable, so playback is never lost.
            Task.detached(priority: .utility) { await Self.flatten(fragmented) }
        }
        delegate?.engineDidChangeState(taskID: taskID, state: state, error: error)
    }

    /// Replace the fragmented-MP4 byte stream with one flattened, seekable MP4 using
    /// AVFoundation's passthrough export (no re-encode, no ffmpeg dependency).
    /// Uses the async `export(to:as:)` API — the configure-then-`export()` form
    /// (mutable outputURL/outputFileType) is deprecated on macOS 15+.
    private static func flatten(_ fragmented: URL) async {
        let asset = AVURLAsset(url: fragmented)
        let flat = fragmented.deletingLastPathComponent()
            .appendingPathComponent(fragmented.deletingPathExtension().lastPathComponent + "_flat.mp4")
        guard let session = AVAssetExportSession(asset: asset,
                                                 presetName: AVAssetExportPresetPassthrough),
              session.supportedFileTypes.contains(.mp4) else { return }
        // Exporting writes the flat file while the fragmented source still
        // exists: peak ≈ 2x. If the volume cannot take it, skip the flatten and
        // keep the (still playable) fragmented file instead of failing late.
        if let attrs = try? FileManager.default.attributesOfItem(atPath: fragmented.path),
           let sourceBytes = (attrs[.size] as? NSNumber)?.int64Value, sourceBytes > 0 {
            do {
                try DiskSpaceGuard.ensureCapacity(
                    total: sourceBytes, alreadyWritten: 0,
                    directory: flat.deletingLastPathComponent(),
                    peakMultiplier: DiskSpaceGuard.intermediatePeak)
            } catch {
                return
            }
        }
        do {
            try await session.export(to: flat, as: .mp4)
        } catch {
            try? FileManager.default.removeItem(at: flat)
            return
        }
        if let size = try? FileManager.default.attributesOfItem(atPath: flat.path)[.size],
           (size as? NSNumber)?.int64Value ?? 0 > 0 {
            try? FileManager.default.removeItem(at: fragmented)
            try? FileManager.default.moveItem(at: flat, to: fragmented)
        } else {
            try? FileManager.default.removeItem(at: flat)
        }
    }
}
