import Foundation
import CommonCrypto

/// Native HLS downloader.
///
/// Responsibilities kept here: playlist resolution (master → best variant), AES-128 key
/// handling, and IV derivation. Segment fetching / ordered assembly / resume is delegated
/// to `SegmentAssembler`. Output is a concatenated MPEG-TS stream, or an fMP4
/// byte stream for CMAF playlists carrying `EXT-X-MAP` (init segment written first).
///
/// Both are produced with zero external dependencies. VOD streams that put audio
/// in a separate `EXT-X-MEDIA` rendition are downloaded as two tracks and merged
/// with AVFoundation; live recordings stay single-track by design.
@MainActor
public final class HLSEngine: @preconcurrency DownloadEngine {
    public let name = "hls"
    public let supportedProtocols: Set<DownloadProtocol> = [.hls]
    public weak var delegate: (any EngineDelegate)? {
        // 自己先接住 assembler 的事件：分离音轨需要在 completed 前先做合并。
        didSet { assembler.delegate = self }
    }

    private let assembler = SegmentAssembler(concurrency: 6)
    private var outputs: [UUID: URL] = [:]

    /// 独立音频 rendition（`EXT-X-MEDIA:TYPE=AUDIO`）。只在 VOD 上启用；
    /// 直播录制继续走单轨轮询，避免边录边合并的复杂度。
    private struct AudioTrack {
        let fileURL: URL
        let requests: [SegmentRequest]
        let headers: [String: String]
        let origin: URL
        let transform: (@Sendable (Data, SegmentRequest) -> Data)?
        /// 每条音轨用独立的 assembler：暂停/恢复走它自己的「等旧 writer 退出再
        /// 重新打开文件」路径，避免和视频轨共用状态，也不会出现两个 writer。
        let assembler: SegmentAssembler
        var started = false
        /// 视频失败/用户暂停时会把音轨 assembler 一起暂停；重试时据此恢复。
        var paused = false
        var merging = false
    }
    private var audioTracks: [UUID: AudioTrack] = [:]
    private var livePolls: [UUID: Task<Void, Never>] = [:]
    private var liveContext: [UUID: (url: URL, options: [String: String], origin: URL)] = [:]
    /// Segments already appended, kept across pause/resume so a resumed live
    /// recording does not duplicate the current playlist window.
    private var liveKnown: [UUID: Set<URL>] = [:]
    /// The poll task runs off the main actor while pause/remove come from the UI.
    /// Locks are used only inside synchronous helpers: NSLock's lock/unlock are
    /// unavailable directly in async contexts under Swift 6 concurrency rules.
    private let liveLock = NSLock()

    private func liveSnapshot(_ id: UUID) -> (context: (url: URL, options: [String: String], origin: URL)?, known: [URL]) {
        liveLock.lock(); defer { liveLock.unlock() }
        return (liveContext[id], Array(liveKnown[id] ?? []))
    }

    /// Cancel only the polling task; keep context/known so resume can restart
    /// the live recording without duplicating segments.
    private func liveCancelPoll(_ id: UUID) -> Task<Void, Never>? {
        liveLock.lock(); defer { liveLock.unlock() }
        return livePolls.removeValue(forKey: id)
    }

    private func liveDetach(_ id: UUID) -> Task<Void, Never>? {
        liveLock.lock(); defer { liveLock.unlock() }
        let poll = livePolls.removeValue(forKey: id)
        liveContext.removeValue(forKey: id)
        liveKnown.removeValue(forKey: id)
        return poll
    }

    private func liveStore(_ id: UUID, context: (url: URL, options: [String: String], origin: URL),
                           known: Set<URL>) {
        liveLock.lock(); defer { liveLock.unlock() }
        liveContext[id] = context
        liveKnown[id] = known
    }

    private func liveSetKnown(_ id: UUID, _ known: Set<URL>) {
        liveLock.lock(); liveKnown[id] = known; liveLock.unlock()
    }

    private func liveStorePoll(_ id: UUID, _ poll: Task<Void, Never>) {
        liveLock.lock(); livePolls[id] = poll; liveLock.unlock()
    }

    public init() {}
    public func canHandle(_ p: DownloadProtocol) -> Bool { p == .hls }

    /// 供检查器读取画质列表：主播放列表返回所有变体，媒体播放列表返回空数组。
    public static func variants(for url: URL, options: [String: String] = [:])
        async throws -> [(url: URL, bandwidth: Int)] {
        let data = try await fetchData(url, options: options, origin: url)
        guard let text = String(data: data, encoding: .utf8) else {
            throw URLError(.cannotDecodeContentData)
        }
        let pl = HLSParser.parse(text, baseURL: url)
        return pl.isMaster ? pl.variants : []
    }
    public func setGlobalSpeedLimit(_ bytesPerSec: Int64?) async {}
    public func setTaskSpeedLimit(_ id: UUID, bytesPerSec: Int64?) async {
        PerTaskSpeedLimitController.shared.setLimit(id, bytesPerSec)
    }

    public func submit(_ task: DownloadTask) async throws {
        if outputs[task.id] != nil {
            startAudio(task.id)
            try await assembler.resume(task.id)
            return
        }

        let text = try await playlistText(task.source, options: task.options, origin: task.source)
        var pl = HLSParser.parse(text, baseURL: task.source)
        var mediaURL = task.source
        var mediaText = text
        var audioRendition: HLSAudioRendition?
        if pl.isMaster, let variant = HLSParser.variant(pl, bandwidth: task.hlsBandwidth) {
            // 主播放列表若给选中的变体指定了 AUDIO group，就挑该组里的默认音轨。
            if let group = pl.variantAudioGroup[variant] {
                audioRendition = pl.audioRenditions.first { $0.groupId == group && $0.isDefault }
                    ?? pl.audioRenditions.first { $0.groupId == group }
            }
            mediaText = try await playlistText(variant, options: task.options, origin: task.source)
            mediaURL = variant
            pl = HLSParser.parse(mediaText, baseURL: variant)
        }
        // A playlist without #EXT-X-ENDLIST is a live stream (FluxDown/Motrix
        // record-by-polling model): we seed the initial window, then poll for new
        // segments instead of treating the snapshot as the whole file.
        let isLive = !mediaText.contains("#EXT-X-ENDLIST")

        var out = task.destination
        if out.pathExtension.isEmpty {
            // 有独立音轨时需要与音频合并；AVFoundation 无法导出 MPEG-TS 容器，
            // 所以最终产物提前定为 mp4（TS 分片在合并时被重新封装）。
            let needsMux = audioRendition != nil && !isLive
            out = out.deletingPathExtension()
                .appendingPathExtension(pl.isFMP4 || needsMux ? "mp4" : "ts")
        }
        outputs[task.id] = out

        let (requests, transform) = await buildRequests(for: pl, options: task.options,
                                                       origin: task.source)

        try assembler.start(taskID: task.id, destination: out, requests: requests,
                            headers: task.options, credentialOrigin: task.source,
                            transform: transform,
                            resumeContext: isLive ? nil
                                : SegmentResumeContext(kind: "hls",
                                                       source: task.source.absoluteString))

        // 分离音轨：与视频并行下载到临时文件，视频完成后合并成单文件。
        // 放在视频 start 之后：视频启动失败时不会留下无人回收的音频任务。
        if let audioRendition, !isLive,
           let audioText = try? await playlistText(audioRendition.url, options: task.options,
                                                   origin: task.source) {
            let audioPlaylist = HLSParser.parse(audioText, baseURL: audioRendition.url)
            if !audioPlaylist.isMaster, !audioPlaylist.segments.isEmpty {
                let (audioRequests, audioTransform) = await buildRequests(
                    for: audioPlaylist, options: task.options, origin: task.source)
                let ext: String
                if audioPlaylist.isFMP4 {
                    ext = "mp4"
                } else if audioPlaylist.segments.first?.url.pathExtension.lowercased() == "aac" {
                    ext = "aac"
                } else {
                    ext = "ts"
                }
                let file = Self.tempFile(beside: out,
                                         suffix: "audio-\(task.id.uuidString).\(ext)")
                audioTracks[task.id] = AudioTrack(
                    fileURL: file, requests: audioRequests,
                    headers: task.options, origin: task.source,
                    transform: audioTransform,
                    assembler: SegmentAssembler(concurrency: 4))
                startAudio(task.id)
            }
        }

        delegate?.engineDidChangeState(taskID: task.id, state: .active, error: nil)

        // A live stream (no #EXT-X-ENDLIST) is recorded by polling the playlist for new
        // segments. We seed the current window above, then keep appending as the edge
        // advances. When the stream ends (ENDLIST appears) the poll stops and the
        // assembler finishes normally.
        if isLive {
            assembler.setLive(true)
            startLivePoll(task.id, mediaURL: mediaURL, options: task.options,
                          origin: task.source,
                          known: requests.compactMap { $0.mediaSequence != nil ? $0.url : nil })
        }
    }

    public func pause(_ id: UUID) async {
        // Pausing must stop the 4-second playlist poll as well: without this a
        // paused live recording kept appending segments forever.
        liveCancelPoll(id)?.cancel()
        if var track = audioTracks[id], !track.merging {
            track.assembler.pause(id)
            track.paused = true
            audioTracks[id] = track
        }
        assembler.pause(id)
    }

    public func resume(_ id: UUID) async {
        do {
            // 合并阶段是收尾动作，不重启 assembler，避免重复合并。
            if let track = audioTracks[id], track.merging { return }
            startAudio(id)
            try await assembler.resume(id)
            let snapshot = liveSnapshot(id)
            if let ctx = snapshot.context {
                assembler.setLive(true)
                startLivePoll(id, mediaURL: ctx.url, options: ctx.options,
                              origin: ctx.origin, known: snapshot.known)
            }
        } catch {
            delegate?.engineDidChangeState(taskID: id, state: .error, error: error)
        }
    }

    public func remove(_ id: UUID) async {
        liveDetach(id)?.cancel()
        if let track = audioTracks.removeValue(forKey: id) {
            track.assembler.remove(id)
            try? FileManager.default.removeItem(at: track.fileURL)
            if let out = outputs[id] {
                let ext = out.pathExtension.isEmpty ? "mp4" : out.pathExtension
                try? FileManager.default.removeItem(
                    at: Self.tempFile(beside: out, suffix: "merged-\(id.uuidString).\(ext)"))
            }
        }
        assembler.remove(id)
        outputs.removeValue(forKey: id)
        PerTaskSpeedLimitController.shared.remove(id)
    }

    // MARK: - delegate forwarding / audio mux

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
            // 视频轨已完成但音轨还没合并：先压住 completed，合并后再上报。
            track.merging = true
            audioTracks[taskID] = track
            Task { [weak self] in await self?.mergeAudio(taskID: taskID, track: track) }
            return
        }
        delegate?.engineDidChangeState(taskID: taskID, state: state, error: error)
    }

    /// 解析 AES-128 key，并为播放列表生成请求序列 + 解密闭包。
    /// 视频与独立音轨共用这段逻辑（音轨可能有自己的 key / media sequence）。
    private func buildRequests(for pl: HLSPlaylist, options: [String: String], origin: URL)
        async -> ([SegmentRequest], (@Sendable (Data, SegmentRequest) -> Data)?) {
        var key: Data?
        if let keyURL = pl.keyURL {
            key = try? await Self.fetchData(keyURL, options: options, origin: origin)
        }
        let baseIV = pl.keyIV
        let firstSequence = pl.mediaSequence
        let mapURL = pl.mapURL
        let transform: (@Sendable (Data, SegmentRequest) -> Data)? = key.map { k in
            { @Sendable data, req in
                if let mapURL, req.url == mapURL { return data }
                let seq = req.mediaSequence ?? firstSequence
                let iv = baseIV ?? Self.defaultIV(mediaSequence: seq, order: 0)
                return Self.decryptAES128(data, key: k, iv: iv) ?? data
            }
        }
        var requests: [SegmentRequest] = []
        if let map = pl.mapURL {
            requests.append(SegmentRequest(url: map, byteRange: pl.mapByteRange))
        }
        requests.append(contentsOf: pl.segments.enumerated().map { idx, seg in
            SegmentRequest(url: seg.url, byteRange: seg.byteRange,
                           mediaSequence: firstSequence + Int64(idx))
        })
        return (requests, transform)
    }

    private func startAudio(_ id: UUID) {
        guard var track = audioTracks[id] else { return }
        if track.started {
            guard track.paused else { return }   // 正在下载或已完成，不要重复启动
            // 暂停后恢复：assembler.resume 会先等旧 run 退出并关闭句柄，再以
            // 追加模式重新打开，所以不会出现两个 writer 写同一文件。
            track.paused = false
            audioTracks[id] = track
            Task { try? await track.assembler.resume(id) }
            return
        }
        do {
            try track.assembler.start(taskID: id, destination: track.fileURL,
                                      requests: track.requests, headers: track.headers,
                                      credentialOrigin: track.origin,
                                      transform: track.transform)
            track.started = true
            audioTracks[id] = track
        } catch {
            // 音轨启动失败不阻塞视频：最终保留可播放的无音轨视频。
            audioTracks[id] = track
        }
    }

    /// 视频完成后等待音轨并合并；失败时保留视频轨，保持可播放。
    private func mergeAudio(taskID: UUID, track: AudioTrack) async {
        let audioOK = (try? await track.assembler.waitForCompletion(taskID).get()) != nil
        guard let out = outputs[taskID] else {
            audioTracks.removeValue(forKey: taskID)
            delegate?.engineDidChangeState(taskID: taskID, state: .completed, error: nil)
            return
        }
        if audioOK {
            let ext = out.pathExtension.isEmpty ? "mp4" : out.pathExtension
            let merged = Self.tempFile(beside: out, suffix: "merged-\(taskID.uuidString).\(ext)")
            var mergedIn = false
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
        delegate?.engineDidChangeState(taskID: taskID, state: .completed, error: nil)
    }

    private static func tempFile(beside out: URL, suffix: String) -> URL {
        out.deletingLastPathComponent().appendingPathComponent(".siphon-\(suffix)")
    }

    // MARK: - live (HLS live recording)

    /// Periodically re-read the media playlist of a live stream, append any segments
    /// that have not been seen yet to the running assembler, and stop once the stream
    /// ends (the playlist gains #EXT-X-ENDLIST). Mirrors the FluxDown / Motrix
    /// "record live by polling" model.
    private func startLivePoll(_ id: UUID, mediaURL: URL, options: [String: String],
                              origin: URL, known initial: [URL]) {
        var knownSeen = Set(initial)
        liveStore(id, context: (url: mediaURL, options: options, origin: origin),
                  known: knownSeen)
        let poll = Task { [weak self] in
            guard let self else { return }
            while !Task.isCancelled {
                do { try await Task.sleep(nanoseconds: 4_000_000_000) } catch { break }
                if Task.isCancelled { break }
                do {
                    let text = try await self.playlistText(mediaURL, options: options, origin: origin)
                    let pl = HLSParser.parse(text, baseURL: mediaURL)
                    let ended = text.contains("#EXT-X-ENDLIST")
                    let newReqs: [SegmentRequest] = zip(pl.segments.indices, pl.segments).compactMap { idx, seg in
                        guard !knownSeen.contains(seg.url) else { return nil }
                        knownSeen.insert(seg.url)
                        return SegmentRequest(url: seg.url, byteRange: seg.byteRange,
                                             mediaSequence: Int64(pl.mediaSequence) + Int64(idx))
                    }
                    if !newReqs.isEmpty {
                        self.liveSetKnown(id, knownSeen)
                        self.assembler.appendSegments(newReqs)
                        self.delegate?.engineDidChangeState(taskID: id, state: .active, error: nil)
                    }
                    if ended {
                        // No more segments will appear; let the assembler finish.
                        self.assembler.setLive(false)
                        break
                    }
                } catch {
                    // Transient playlist fetch error: keep polling until cancelled.
                }
            }
        }
        liveStorePoll(id, poll)
    }

    // MARK: - HLS specifics
    private func playlistText(_ url: URL, options: [String: String], origin: URL) async throws -> String {
        let data = try await Self.fetchData(url, options: options, origin: origin)
        guard let t = String(data: data, encoding: .utf8) else {
            throw URLError(.cannotDecodeContentData)
        }
        return t
    }

    static func fetchData(_ url: URL, options: [String: String], origin: URL) async throws -> Data {
        var req = URLRequest(url: url)
        req.httpMethod = "GET"
        let scoped = CredentialScope.headers(options, from: origin, to: url)
        for (k, v) in scoped where !["dir", "out"].contains(k.lowercased()) {
            req.setValue(v, forHTTPHeaderField: k)
        }
        let (data, _) = try await CredentialScope.proxySession(for: url).data(for: req)
        return data
    }

    /// Per RFC 8216 §5.2, when IV is absent it is the 128-bit big-endian media sequence number.
    private nonisolated static func defaultIV(mediaSequence: Int64, order: Int) -> Data {
        var iv = Data(repeating: 0, count: 16)
        let seq = UInt64(mediaSequence) + UInt64(order)
        var big = seq.bigEndian
        let bytes = withUnsafeBytes(of: &big) { Data($0) }
        iv.replaceSubrange(8..<16, with: bytes)
        return iv
    }

    private nonisolated static func decryptAES128(_ data: Data, key: Data, iv: Data) -> Data? {
        let capacity = data.count + kCCBlockSizeAES128
        var out = Data(count: capacity)
        var num: size_t = 0
        let status = out.withUnsafeMutableBytes { ob in
            data.withUnsafeBytes { ib in
                key.withUnsafeBytes { kb in
                    iv.withUnsafeBytes { vb in
                        CCCrypt(CCOperation(kCCDecrypt), CCAlgorithm(kCCAlgorithmAES),
                                CCOptions(kCCOptionPKCS7Padding),
                                kb.baseAddress, kCCKeySizeAES128, vb.baseAddress,
                                ib.baseAddress, data.count, ob.baseAddress, capacity, &num)
                    }
                }
            }
        }
        guard status == kCCSuccess else { return nil }
        out.count = num
        return out
    }
}

extension HLSEngine: EngineDelegate {}
