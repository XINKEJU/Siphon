import Foundation

/// Runs gallery-dl for image posts/albums. Like YtDlpEngine it is not registered
/// by protocol: `DownloadStore` routes tasks carrying the `gallerydl` flag here.
/// gallery-dl creates one folder per post; the task destination is that folder.
public final class GalleryDlEngine: DownloadEngine {
    public let name = "gallery-dl"
    public let supportedProtocols: Set<DownloadProtocol> = []
    public weak var delegate: (any EngineDelegate)?

    private var runners: [UUID: ExternalRunner] = [:]
    private var tasks: [UUID: DownloadTask] = [:]
    private var lastEmit: [UUID: Date] = [:]

    public init() {}

    public func canHandle(_ p: DownloadProtocol) -> Bool { false }
    public func setGlobalSpeedLimit(_ bytesPerSec: Int64?) async {}

    public func submit(_ task: DownloadTask) async throws {
        guard GalleryDlResolver.binaryPath() != nil else {
            throw GalleryDlResolver.ResolverError.unavailable
        }
        tasks[task.id] = task
        launch(task)
    }

    public func pause(_ id: UUID) async {
        runners[id]?.cancel()
    }

    public func resume(_ id: UUID) async {
        guard let task = tasks[id] else { return }
        if let old = runners[id] {
            old.cancel()
            _ = await old.wait()
        }
        launch(task)
    }

    public func remove(_ id: UUID) async {
        runners.removeValue(forKey: id)?.cancel()
        tasks.removeValue(forKey: id)
        lastEmit.removeValue(forKey: id)
        // Deliberately leave downloaded images in place: MDM's "remove task"
        // never deletes finished gallery content.
    }

    private func launch(_ task: DownloadTask) {
        runners[task.id]?.cancel()
        guard let bin = GalleryDlResolver.binaryPath() else {
            Task { @MainActor in
                self.delegate?.engineDidChangeState(
                    taskID: task.id, state: .error,
                    error: GalleryDlResolver.ResolverError.unavailable)
            }
            return
        }
        let fm = FileManager.default
        let folder = task.destination
        try? fm.createDirectory(at: folder.deletingLastPathComponent(),
                                withIntermediateDirectories: true)

        var args: [String] = [
            "--no-mtime", "--retries", "3", "--timeout", "30",
            "-d", folder.deletingLastPathComponent().path,
            "-D", folder.lastPathComponent,
        ]
        if let ua = task.options.first(where: { $0.key.lowercased() == "user-agent" })?.value,
           !ua.isEmpty {
            args += ["--user-agent", ua]
        }
        args.append(task.source.absoluteString)

        let runner = ExternalRunner(
            executable: URL(fileURLWithPath: bin),
            arguments: args,
            destination: nil,
            onBytes: nil,
            onOutput: { [weak self] text in
                guard let self, let p = Self.parseCounts(text) else { return }
                Task { @MainActor in
                    self.emit(task: task, downloaded: p.done, total: p.total)
                }
            })
        do {
            try runner.start()
            runners[task.id] = runner
        } catch {
            Task { @MainActor in
                self.delegate?.engineDidChangeState(taskID: task.id, state: .error, error: error)
            }
            return
        }

        Task { [weak self] in
            guard let self else { return }
            let outcome = await runner.wait()
            await self.finish(task: task, runner: runner, outcome: outcome)
        }
    }

    @MainActor
    private func emit(task: DownloadTask, downloaded: Int64, total: Int64) {
        if let last = lastEmit[task.id], Date().timeIntervalSince(last) < 0.4 { return }
        lastEmit[task.id] = Date()
        var p = DownloadProgress()
        p.downloadedBytes = max(0, downloaded)
        p.totalBytes = max(0, total)
        delegate?.engineDidUpdate(taskID: task.id, progress: p)
    }

    @MainActor
    private func finish(task: DownloadTask, runner: ExternalRunner,
                        outcome: ExternalRunner.Outcome) {
        guard runners[task.id] === runner else { return }
        runners.removeValue(forKey: task.id)
        lastEmit.removeValue(forKey: task.id)
        if outcome.wasCancelled {
            delegate?.engineDidChangeState(taskID: task.id, state: .paused, error: nil)
            return
        }
        guard outcome.exitCode == 0 else {
            let message = outcome.stderr.isEmpty
                ? "gallery-dl 退出码 \(outcome.exitCode)"
                : String(outcome.stderr.suffix(400))
            delegate?.engineDidChangeState(taskID: task.id, state: .error,
                                           error: GalleryDlResolver.ResolverError.failed(message))
            return
        }
        let size = Self.directorySize(task.destination)
        guard size > 0 else {
            let message = outcome.stderr.isEmpty
                ? "gallery-dl 已退出，但没有下载任何文件"
                : String(outcome.stderr.suffix(400))
            delegate?.engineDidChangeState(taskID: task.id, state: .error,
                                           error: GalleryDlResolver.ResolverError.failed(message))
            return
        }
        var p = DownloadProgress()
        p.downloadedBytes = size
        p.totalBytes = size
        delegate?.engineDidUpdate(taskID: task.id, progress: p)
        delegate?.engineDidChangeState(taskID: task.id, state: .completed, error: nil)
        tasks.removeValue(forKey: task.id)
    }

    /// gallery-dl prints lines such as `# 3/12` and `[download] ... 3/12`.
    static func parseCounts(_ text: String) -> (done: Int64, total: Int64)? {
        guard let line = text.split(whereSeparator: \.isNewline).last(where: { $0.contains("/") })
        else { return nil }
        let parts = line.split(separator: "/")
        guard parts.count >= 2 else { return nil }
        func trailingNumber(_ s: Substring) -> Int64? {
            let digits = s.reversed().prefix { $0.isNumber }.reversed()
            return Int64(String(digits))
        }
        guard let done = trailingNumber(parts[0]), let total = trailingNumber(parts[1]),
              total > 0 else { return nil }
        return (done, total)
    }

    private static func directorySize(_ url: URL) -> Int64 {
        guard let enumerator = FileManager.default.enumerator(
            at: url, includingPropertiesForKeys: [.fileSizeKey],
            options: [.skipsHiddenFiles]) else { return 0 }
        var total: Int64 = 0
        for case let file as URL in enumerator {
            let size = (try? file.resourceValues(forKeys: [.fileSizeKey]).fileSize) ?? 0
            total += Int64(size)
        }
        return total
    }
}