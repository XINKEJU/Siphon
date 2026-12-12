import Foundation

/// yt-dlp 下载引擎（借鉴 HyperDM `ytdlp_downloader.py`）：
///  * 直接调用 yt-dlp 下载页面地址，`-f` 选择画质，音视频分离时由 ffmpeg 合并；
///  * `--concurrent-fragments 8` 加速 HLS/DASH 分片；
///  * `--newline --progress-template` 输出结构化进度，解析后喂给 UI；
///  * 暂停/续传使用 `--continue`，已下载分片不重来。
///
/// 该引擎不参与协议路由：仅在任务带 `ytdlp` 标记时由 `DownloadStore` 直接投递。
public final class YtDlpEngine: DownloadEngine {
    public let name = "yt-dlp"
    /// 不注册到协议表：由 store 依据 `task.ytdlp` 显式投递。
    public let supportedProtocols: Set<DownloadProtocol> = []
    public weak var delegate: (any EngineDelegate)?

    private var runners: [UUID: ExternalRunner] = [:]
    private var tasks: [UUID: DownloadTask] = [:]
    private var lastEmit: [UUID: Date] = [:]
    /// yt-dlp's `--limit-rate` is a launch-time option, so a changed cap needs
    /// a restart of that task's process (resume keeps already fetched parts).
    private var taskLimits: [UUID: Int64] = [:]
    /// Tasks that already got one impersonated retry (see `finish`).
    private var impersonated: Set<UUID> = []

    private static let progressPrefix = "SIPHONPROG:"

    public init() {}

    public func canHandle(_ p: DownloadProtocol) -> Bool { false }
    public func segmentSnapshot(for id: UUID) -> [SegmentSnapshot] { [] }
    /// yt-dlp's own cap is per-process; the global cap is already folded into
    /// the per-task value by DownloadStore before it calls setTaskSpeedLimit.
    public func setGlobalSpeedLimit(_ bytesPerSec: Int64?) async {}
    public func setTaskSpeedLimit(_ id: UUID, bytesPerSec: Int64?) async {
        guard taskLimits[id] != bytesPerSec else { return }
        taskLimits[id] = bytesPerSec
        if runners[id] != nil { await resume(id) }
    }

    public func submit(_ task: DownloadTask) async throws {
        guard YtDlpResolver.binaryPath() != nil else {
            throw YtDlpResolver.ResolverError.unavailable
        }
        tasks[task.id] = task
        launch(task, resume: false)
    }

    public func pause(_ id: UUID) async {
        runners[id]?.cancel()
    }

    public func resume(_ id: UUID) async {
        guard let task = tasks[id] else { return }
        // 旧进程完全退出后再启动，避免两个 yt-dlp 同时写同一个目标。
        if let old = runners[id] {
            old.cancel()
            _ = await old.wait()
        }
        launch(task, resume: true)
    }

    public func remove(_ id: UUID) async {
        runners.removeValue(forKey: id)?.cancel()
        if let task = tasks.removeValue(forKey: id) {
            let fm = FileManager.default
            // 未完成的中间文件；已完成文件保持“移除任务不删文件”的语义。
            try? fm.removeItem(at: task.destination)
            try? fm.removeItem(atPath: task.destination.path + ".part")
        }
        lastEmit.removeValue(forKey: id)
        taskLimits.removeValue(forKey: id)
        impersonated.remove(id)
    }

    // MARK: - process

    private func launch(_ task: DownloadTask, resume: Bool) {
        runners[task.id]?.cancel()
        guard let bin = YtDlpResolver.binaryPath() else {
            Task { @MainActor in
                self.delegate?.engineDidChangeState(
                    taskID: task.id, state: .error,
                    error: YtDlpResolver.ResolverError.unavailable)
            }
            return
        }
        let fm = FileManager.default
        try? fm.createDirectory(at: task.destination.deletingLastPathComponent(),
                                withIntermediateDirectories: true)

        let ext = task.destination.pathExtension.lowercased()
        let mergeFormat = ["mp4", "mkv", "webm", "mov"].contains(ext) ? ext : "mkv"

        var args: [String] = [
            "--no-warnings", "--newline", "--no-playlist",
            "--concurrent-fragments", "8",
            "--progress",
            "--progress-template",
            "\(Self.progressPrefix)%(progress.downloaded_bytes)s|"
                + "%(progress.total_bytes)s|%(progress.total_bytes_estimate)s|"
                + "%(progress.speed)s",
            "-f", task.ytdlpFormat ?? YtDlpResolver.Quality.auto.selector,
            "--merge-output-format", mergeFormat,
            "-o", task.destination.path
        ]
        if resume || fm.fileExists(atPath: task.destination.path) {
            args.append("--continue")
        }
        if let limit = taskLimits[task.id], limit > 0 {
            args += ["--limit-rate", String(limit)]
        }
        // 反爬站点：第一次被拒后由 finish 标记，重跑时借 yt-dlp 的 curl_cffi
        // 桥接换成真实浏览器指纹（不内置 curl-impersonate）。
        if impersonated.contains(task.id), let target = YtDlpResolver.impersonationTarget() {
            args += ["--impersonate", target]
        }
        // The browser's proxy hand-off must reach yt-dlp as a CLI option, not
        // as a request header. `nil` keeps yt-dlp's own default; "" means an
        // explicit direct connection (yt-dlp ignores system proxy settings).
        if let proxy = Self.proxyValue(for: task) {
            args += ["--proxy", proxy]
        }
        let hasFFmpeg = Self.ffmpegPath() != nil
        if let ffmpeg = Self.ffmpegPath() {
            args += ["--ffmpeg-location", ffmpeg]
        }
        // `Siphon.Subtitles` is a hand-off key, not an HTTP header. Separate
        // subtitle files are always written; embedding needs ffmpeg, so it is
        // only requested when the binary is actually present.
        if let subs = task.options["Siphon.Subtitles"], !subs.isEmpty {
            args += ["--write-subs", "--write-auto-subs", "--sub-langs", subs]
            if hasFFmpeg { args += ["--embed-subs"] }
        }
        // Only real HTTP headers may be forwarded. Every `Siphon.*` key is an
        // app-level hand-off (proxy, private mode, subtitles, …); sending one
        // as a header leaks configuration to the video site and is useless.
        for (k, v) in task.options where !Self.isHTTPHeaderOption(k) {
            args += ["--add-header", "\(k): \(v)"]
        }
        args.append(task.source.absoluteString)

        let runner = ExternalRunner(
            executable: URL(fileURLWithPath: bin),
            arguments: args,
            destination: task.destination,
            onBytes: { [weak self] bytes in
                guard let self else { return }
                Task { @MainActor in
                    guard let p = self.currentProgress(taskID: task.id, bytes: bytes) else { return }
                    self.delegate?.engineDidUpdate(taskID: task.id, progress: p)
                }
            },
            onOutput: { [weak self] text in
                guard let self else { return }
                Task { @MainActor in
                    guard let p = Self.parseProgress(text) else { return }
                    self.delegate?.engineDidUpdate(taskID: task.id, progress: p)
                }
            })
        do {
            try runner.start()
            runners[task.id] = runner
        } catch {
            Task { @MainActor in
                self.delegate?.engineDidChangeState(taskID: task.id, state: .error,
                                                    error: error)
            }
        }

        Task { [weak self] in
            guard let self else { return }
            let outcome = await runner.wait()
            await self.finish(task: task, runner: runner, outcome: outcome)
        }
    }

    @MainActor
    private func finish(task: DownloadTask, runner: ExternalRunner,
                        outcome: ExternalRunner.Outcome) {
        // 续传/限速会替换 runner；旧的退出回调不能再改新进程的状态。
        guard runners[task.id] === runner else { return }
        runners.removeValue(forKey: task.id)
        lastEmit.removeValue(forKey: task.id)
        if outcome.wasCancelled {
            delegate?.engineDidChangeState(taskID: task.id, state: .paused, error: nil)
            return
        }
        guard outcome.exitCode == 0 else {
            // 403/429/挑战页 = 站点要的是浏览器指纹，不是重试间隔。给一次伪装重跑；
            // 伪装也失败才把原始 stderr 报上去，不掩盖真正原因。
            if !impersonated.contains(task.id), Self.looksBlocked(outcome.stderr),
               YtDlpResolver.impersonationTarget() != nil {
                impersonated.insert(task.id)
                launch(task, resume: true)
                return
            }
            let msg = outcome.stderr.isEmpty
                ? "yt-dlp 退出码 \(outcome.exitCode)" : String(outcome.stderr.suffix(400))
            delegate?.engineDidChangeState(taskID: task.id, state: .error,
                                           error: YtDlpResolver.ResolverError.resolveFailed(msg))
            return
        }
        let size = fileSize(task.destination)
        guard size > 0 else {
            let msg = outcome.stderr.isEmpty
                ? "yt-dlp 已退出，但目标文件不存在"
                : String(outcome.stderr.suffix(400))
            delegate?.engineDidChangeState(taskID: task.id, state: .error,
                                           error: YtDlpResolver.ResolverError.resolveFailed(msg))
            return
        }
        var p = DownloadProgress()
        p.downloadedBytes = size
        p.totalBytes = size
        delegate?.engineDidUpdate(taskID: task.id, progress: p)
        delegate?.engineDidChangeState(taskID: task.id, state: .completed, error: nil)
        // 完成后不再持有任务：之后“移除任务”不会误删已完成文件。
        tasks.removeValue(forKey: task.id)
    }

    // MARK: - option mapping

    /// Whether an option key is a real HTTP header for the video site.
    /// `dir`/`out` are legacy engine hints; every `Siphon.*` key is an
    /// app-level hand-off and must never be forwarded as a header.
    static func isHTTPHeaderOption(_ key: String) -> Bool {
        let lower = key.lowercased()
        if lower == "dir" || lower == "out" { return false }
        return !lower.hasPrefix("siphon.")
    }

    /// Translate the browser's proxy hand-off into yt-dlp's `--proxy` value.
    /// `nil` = no override, `""` = explicit direct connection. PAC falls back
    /// to direct when the script errors, matching the native HTTP engine.
    static func proxyValue(for task: DownloadTask) -> String? {
        proxyValue(from: task.options, source: task.source)
    }

    /// Pure form used by the regression suite (no network, no process).
    static func proxyValue(from options: [String: String], source: URL) -> String? {
        func value(_ name: String) -> String? {
            options.first { $0.key.lowercased() == name.lowercased() }?.value
                .trimmingCharacters(in: .whitespacesAndNewlines)
        }
        func clean(_ raw: String) -> String {
            String(String.UnicodeScalarView(raw.unicodeScalars.filter {
                $0.value >= 32 && $0.value != 127
            }))
        }
        if let pac = value("Siphon.ProxyPac"), !pac.isEmpty {
            for directive in PACResolver(script: pac).resolve(source) {
                switch directive {
                case let .proxy(host, port), let .http(host, port):
                    return "http://\(host):\(port)"
                case let .https(host, port):
                    return "https://\(host):\(port)"
                case let .socks(host, port, _):
                    return "socks5://\(host):\(port)"
                case .direct:
                    return ""
                }
            }
            return ""
        }
        guard let raw = value("Siphon.Proxy"), !raw.isEmpty else { return nil }
        if ["direct", "system", "auto_detect"].contains(raw.lowercased()) { return "" }
        if let parsed = URL(string: raw), let scheme = parsed.scheme?.lowercased(),
           ["http", "https", "socks", "socks4", "socks5"].contains(scheme),
           parsed.host != nil {
            return clean(raw)
        }
        // Bare `host:port` is the form the native engine accepts too.
        let parts = raw.split(separator: ":")
        if parts.count == 2, !parts[0].isEmpty, Int(parts[1]) != nil {
            return "http://\(clean(raw))"
        }
        return nil
    }

    // MARK: - progress

    /// 失败是否属于「站点要浏览器指纹」，而不是地址/参数不对。
    static func looksBlocked(_ stderr: String) -> Bool {
        let lower = stderr.lowercased()
        return ["403", "429", "cloudflare", "captcha", "just a moment",
                "access denied", "challenge", "bot verification"].contains {
            lower.contains($0)
        }
    }

    @MainActor
    private func currentProgress(taskID: UUID, bytes: Int64) -> DownloadProgress? {
        // 目标文件尺寸回调与结构化进度可能同时到达；节流到 ~2 Hz。
        if let last = lastEmit[taskID], Date().timeIntervalSince(last) < 0.5 { return nil }
        lastEmit[taskID] = Date()
        var p = DownloadProgress()
        p.downloadedBytes = bytes
        return p
    }

    /// 解析 `SIPHONPROG:downloaded|total|estimate|speed` 这一行。
    static func parseProgress(_ text: String) -> DownloadProgress? {
        // yt-dlp 可能给模板行加 `[download] ` 前缀，所以在整行里查找标记。
        guard let line = text.split(whereSeparator: \.isNewline)
            .last(where: { $0.contains(progressPrefix) }),
              let mark = line.range(of: progressPrefix) else { return nil }
        let fields = line[mark.upperBound...].split(separator: "|")
        guard fields.count >= 3 else { return nil }
        func number(_ i: Int) -> Int64 {
            guard i < fields.count else { return 0 }
            let raw = fields[i].trimmingCharacters(in: .whitespaces)
            if raw == "NA" || raw.isEmpty { return 0 }
            return Int64(Double(raw) ?? 0)
        }
        var p = DownloadProgress()
        p.downloadedBytes = max(0, number(0))
        p.totalBytes = max(0, max(number(1), number(2)))
        p.speedBytesPerSec = max(0, number(3))
        guard p.downloadedBytes > 0 || p.totalBytes > 0 else { return nil }
        return p
    }

    private func fileSize(_ url: URL) -> Int64 {
        ((try? FileManager.default.attributesOfItem(atPath: url.path))?[.size]
            as? NSNumber)?.int64Value ?? 0
    }

    static func ffmpegPath() -> String? {
        if let raw = UserDefaults.standard.string(forKey: "Siphon.toolPath.ffmpeg") {
            let custom = raw.trimmingCharacters(in: .whitespacesAndNewlines)
            if custom.isEmpty { return nil }
            if FileManager.default.isExecutableFile(atPath: custom) { return custom }
        }
        if let p = ProcessInfo.processInfo.environment["SIPHON_FFMPEG_PATH"],
           FileManager.default.isExecutableFile(atPath: p) { return p }
        for candidate in ["/opt/homebrew/bin/ffmpeg", "/usr/local/bin/ffmpeg",
                          "/usr/bin/ffmpeg", "/opt/local/bin/ffmpeg"] {
            if FileManager.default.isExecutableFile(atPath: candidate) { return candidate }
        }
        guard let which = try? Process.runAndCollect("/usr/bin/which", ["ffmpeg"]) else {
            return nil
        }
        let path = which.trimmingCharacters(in: .whitespacesAndNewlines)
        return path.isEmpty ? nil : path
    }
}
