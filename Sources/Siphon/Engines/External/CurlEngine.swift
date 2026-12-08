import Foundation
import OSLog

/// Bridges protocols the bundled aria2 cannot speak but the macOS system libcurl
/// can: FTPS, SMB/SMBS, TFTP, Gopher, RTSP, DICT, IMAP/POP3/SMTP/LDAP (URL fetch),
/// and IPFS/IPNS via `--ipfs-gateway`.
///
/// The system `/usr/bin/curl` is used as a subprocess — no bundled dependency, no
/// extra signature, and it inherits the user's system trust store / Kerberos / keychain.
public final class CurlEngine: DownloadEngine {
    public let name = "curl"
    public let supportedProtocols: Set<DownloadProtocol> =
        [.ftps, .smb, .smbs, .curl]
    public weak var delegate: (any EngineDelegate)?

    private var runners: [UUID: ExternalRunner] = [:]
    private var tasks: [UUID: DownloadTask] = [:]
    private var limit: Int64?
    private var perTaskLimit: [UUID: Int64] = [:]
    /// The cap the running process was started with (0 = unlimited). curl only
    /// reads `--limit-rate` at startup, so a relaunch is worthwhile solely when
    /// this value changes — `reapplyTaskCaps` calls in on every task transition,
    /// and restarting the transfer each time threw away real progress.
    private var appliedLimit: [UUID: Int64] = [:]

    private static let logger = Logger(subsystem: "com.xinkeju.siphon.macos",
                                       category: "curl-engine")

    public init() {}
    public func canHandle(_ p: DownloadProtocol) -> Bool { supportedProtocols.contains(p) }

    /// The global cap was only stored before, so lowering it left every running
    /// curl process at its old speed. Re-apply to the live tasks now.
    public func setGlobalSpeedLimit(_ bytesPerSec: Int64?) async {
        guard limit != bytesPerSec else { return }
        limit = bytesPerSec
        for id in Array(tasks.keys) { await applyLimitChange(id) }
    }

    /// Hot-updatable per-task cap. curl's `--limit-rate` only takes effect at
    /// process start, so changing it mid-flight relaunches the runner with the
    /// folded value (`min(global, perTask)`) — but only when the folded value
    /// really moved.
    public func setTaskSpeedLimit(_ id: UUID, bytesPerSec: Int64?) async {
        perTaskLimit[id] = bytesPerSec
        await applyLimitChange(id)
    }

    private func applyLimitChange(_ id: UUID) async {
        let want = effectiveLimit(for: id) ?? 0
        guard appliedLimit[id] != want else { return }
        appliedLimit[id] = want
        guard let task = tasks[id], let old = runners[id] else { return }
        old.cancel()
        _ = await old.wait()
        await launch(task, resume: true)
    }

    private func effectiveLimit(for id: UUID) -> Int64? {
        let g = limit
        let t = perTaskLimit[id]
        switch (g, t) {
        case (.some(let a), .some(let b)): return min(a, b)
        case (.some(let a), .none): return a
        case (.none, .some(let b)): return b
        case (.none, .none): return nil
        }
    }

    public func submit(_ task: DownloadTask) async throws {
        tasks[task.id] = task
        await launch(task, resume: false)
    }

    public func pause(_ id: UUID) async { runners[id]?.cancel() }

    public func resume(_ id: UUID) async {
        guard let task = tasks[id] else { return }
        // Reap the previous runner fully before relaunching — two curl
        // processes appending to the same destination corrupt the file.
        if let old = runners[id] {
            old.cancel()
            _ = await old.wait()
        }
        await launch(task, resume: true)
    }

    public func remove(_ id: UUID) async {
        runners.removeValue(forKey: id)?.cancel()
        tasks.removeValue(forKey: id)
        perTaskLimit.removeValue(forKey: id)
        appliedLimit.removeValue(forKey: id)
    }

    private func launch(_ task: DownloadTask, resume: Bool) async {
        runners[task.id]?.cancel()
        let fm = FileManager.default
        try? fm.createDirectory(at: task.destination.deletingLastPathComponent(),
                                withIntermediateDirectories: true)
        let settings = ProtocolSettings.load()
        let curl = URL(fileURLWithPath: settings.curlPath)

        var args: [String] = [
            "--globoff", "--location", "--fail", "--silent", "--show-error",
            "--no-progress-meter", "--output", task.destination.path,
            "--write-out", "%{size_download}"
        ]
        let willResume = resume || fm.fileExists(atPath: task.destination.path)
        if willResume {
            args += ["--continue-at", "-"]
        }
        // curl's `%{size_download}` counts only bytes received in this run.
        // With --continue-at those are appended to the existing file, so the
        // authoritative expected size is (pre-run size + this run's bytes).
        let startBytes: Int64 = willResume
            ? (((try? fm.attributesOfItem(atPath: task.destination.path))?[.size]
                as? NSNumber)?.int64Value ?? 0)
            : 0
        let effective = effectiveLimit(for: task.id)
        appliedLimit[task.id] = effective ?? 0
        if let eff = effective, eff > 0 {
            args += ["--limit-rate", String(eff)]
        }
        // netrc credentials (curl --netrc): only when the URL itself carries no
        // user/password, and ~/.netrc exists so curl never trips on a missing file.
        if task.source.user == nil && task.source.password == nil,
           FileManager.default.fileExists(atPath: NetRC.filePath) {
            args.append("--netrc")
        }
        args += await DNSConfig.current.resolvedCurlArguments(for: task.source)
        for (k, v) in task.options where !["dir", "out"].contains(k.lowercased()) {
            args += ["--header", "\(k): \(v)"]
        }
        args.append(task.source.absoluteString)

        let runner = ExternalRunner(executable: curl, arguments: args,
                                    destination: task.destination) { [weak self] bytes in
            guard let self else { return }
            Task { @MainActor in
                var p = DownloadProgress()
                p.downloadedBytes = bytes
                p.totalBytes = 0
                self.delegate?.engineDidUpdate(taskID: task.id, progress: p)
            }
        }
        do {
            try runner.start()
            runners[task.id] = runner
        } catch {
            Task { @MainActor in
                self.delegate?.engineDidChangeState(taskID: task.id,
                                                    state: .error, error: error)
            }
            return
        }

        Task { [weak self] in
            guard let self else { return }
            let outcome = await runner.wait()
            await self.finish(task: task, runner: runner, outcome: outcome,
                              startBytes: startBytes)
        }
    }

    @MainActor
    private func finish(task: DownloadTask, runner: ExternalRunner,
                        outcome: ExternalRunner.Outcome, startBytes: Int64) {
        // A relaunch (speed-limit change / resume) replaces runners[id]; a
        // stale finish from the old runner must not remove the new one or
        // report a state the new runner contradicts.
        guard runners[task.id] === runner else { return }
        runners.removeValue(forKey: task.id)
        if outcome.wasCancelled {
            delegate?.engineDidChangeState(taskID: task.id, state: .paused, error: nil)
            return
        }
        guard outcome.exitCode == 0 else {
            let msg = outcome.stderr.isEmpty ? "exit=\(outcome.exitCode)" : outcome.stderr
            delegate?.engineDidChangeState(taskID: task.id, state: .error,
                                           error: ExternalRunnerError.transferFailed(msg))
            return
        }
        let reported = Int64(outcome.stdout.trimmingCharacters(in: .whitespacesAndNewlines))
        let expected = reported.map { startBytes + $0 }
        let evidence = CompletionSizePolicy.evidence(
            at: task.destination, reported: reported, expected: expected,
            // An HTTP 200 with Content-Length: 0 is a legitimate empty file
            // when curl reports zero bytes received.
            allowsEmpty: true)
        if let reason = CompletionSizePolicy.failure(evidence) {
            Self.logger.error("completion size check failed for \(task.name, privacy: .private): \(reason, privacy: .public)")
            delegate?.engineDidChangeState(taskID: task.id, state: .error,
                error: ExternalRunnerError.transferFailed(reason))
            return
        }
        var p = DownloadProgress()
        p.totalBytes = evidence.actualBytes
        p.downloadedBytes = evidence.actualBytes
        delegate?.engineDidUpdate(taskID: task.id, progress: p)
        delegate?.engineDidChangeState(taskID: task.id, state: .completed, error: nil)
    }
}
