import Foundation
import OSLog

/// Bridges SSH-family and macOS network-filesystem protocols using tools Apple
/// already ships: `/usr/bin/scp`, `/usr/bin/rsync`, `/sbin/mount_nfs`,
/// `/sbin/umount`.
///
/// SFTP itself is handled by aria2 (built with libssh2); SCP and rsync are not
/// part of aria2's URI grammar, and NFS has no userspace client in libcurl.
///
/// AFP is NOT handled here: Apple removed `mount_afp` and the NetFS afp.bundle
/// from modern macOS (NetFSMountURLSync(afp://) returns ENOTSUP). `afp://`
/// links are rewritten to `smb://` by URINormalizer and served by CurlEngine.
/// The `.afp` case below is a defensive guard for tasks restored from old saves.
public final class SystemTransferEngine: DownloadEngine {
    public let name = "system"
    public let supportedProtocols: Set<DownloadProtocol> = [.scp, .rsync, .nfs]
    public weak var delegate: (any EngineDelegate)?

    private var runners: [UUID: ExternalRunner] = [:]
    private var tasks: [UUID: DownloadTask] = [:]
    private var limit: Int64?
    /// Per-task caps (bytes/s). `nil`/0 = unlimited; the effective value folds
    /// under the global cap as `min(global, perTask)`.
    private var perTaskLimit: [UUID: Int64] = [:]
    /// Cap the running process was started with (0 = unlimited). scp/rsync take
    /// their limit on the command line only, so this is what decides whether a
    /// relaunch is actually needed.
    private var appliedLimit: [UUID: Int64] = [:]

    private static let logger = Logger(subsystem: "com.xinkeju.siphon.macos",
                                       category: "system-transfer")

    public init() {}
    public func canHandle(_ p: DownloadProtocol) -> Bool { supportedProtocols.contains(p) }

    /// Global cap changes used to be stored and then ignored by everything
    /// already running. Push the new fold to every live task instead.
    public func setGlobalSpeedLimit(_ bytesPerSec: Int64?) async {
        guard limit != bytesPerSec else { return }
        limit = bytesPerSec
        for id in Array(tasks.keys) { await applyLimitChange(id) }
    }

    public func setTaskSpeedLimit(_ id: UUID, bytesPerSec: Int64?) async {
        perTaskLimit[id] = bytesPerSec
        await applyLimitChange(id)
    }

    private func effectiveLimit(for id: UUID) -> Int64? {
        switch (limit, perTaskLimit[id]) {
        case (.some(let g), .some(let t)): return min(g, t)
        case (.some(let g), .none): return g
        case (.none, .some(let t)): return t
        case (.none, .none): return nil
        }
    }

    private func applyLimitChange(_ id: UUID) async {
        let cap = effectiveLimit(for: id) ?? 0
        guard let task = tasks[id] else { return }
        switch task.protocol {
        case .nfs, .afp:
            // The chunked copy reads this bucket before every write, so the new
            // cap applies immediately and nothing already copied is thrown away.
            PerTaskSpeedLimitController.shared.setLimit(id, cap > 0 ? cap : nil)
        default:
            guard appliedLimit[id] != cap else { return }
            appliedLimit[id] = cap
            // rsync resumes from the partial file it already wrote, so a restart
            // is cheap; scp cannot resume — restarting it would restart the
            // whole transfer, so its new cap waits for the next start/resume.
            guard task.protocol == .rsync, let old = runners[id] else { return }
            old.cancel()
            _ = await old.wait()
            do { try launchSSH(task) } catch { await fail(id, error) }
        }
    }

    public func submit(_ task: DownloadTask) async throws {
        tasks[task.id] = task
        switch task.protocol {
        // `.afp` stays in the switch only so restored old tasks get the explicit
        // "use smb://" error above instead of being handed to the SSH launcher.
        case .nfs, .afp: try await mountAndCopy(task)
        default: try launchSSH(task)
        }
    }

    public func pause(_ id: UUID) async { runners[id]?.cancel() }

    public func resume(_ id: UUID) async {
        guard let task = tasks[id] else { return }
        switch task.protocol {
        case .nfs, .afp:
            do { try await mountAndCopy(task) } catch {
                await fail(task.id, error)
            }
        default:
            do { try launchSSH(task) } catch { await fail(task.id, error) }
        }
    }

    public func remove(_ id: UUID) async {
        runners.removeValue(forKey: id)?.cancel()
        tasks.removeValue(forKey: id)
        perTaskLimit.removeValue(forKey: id)
        appliedLimit.removeValue(forKey: id)
        PerTaskSpeedLimitController.shared.remove(id)
    }

    // MARK: - scp / rsync
    private func launchSSH(_ task: DownloadTask) throws {
        runners[task.id]?.cancel()
        try? FileManager.default.createDirectory(
            at: task.destination.deletingLastPathComponent(), withIntermediateDirectories: true)

        let url = task.source
        let isRsync = task.protocol == .rsync
        let remote = remoteSpecifier(url)
        let executable = URL(fileURLWithPath: isRsync ? "/usr/bin/rsync" : "/usr/bin/scp")
        let cap = effectiveLimit(for: task.id)
        appliedLimit[task.id] = cap ?? 0
        var args: [String]
        if isRsync {
            args = ["-q", "--partial", "--protect-args"]
            // rsync's --bwlimit is KiB/s.
            if let cap, cap > 0 { args += ["--bwlimit", String(max(1, cap / 1024))] }
            args += [remote, task.destination.path]
        } else {
            args = ["-q", "-o", "BatchMode=yes",
                    "-o", "StrictHostKeyChecking=accept-new",
                    "-o", "ConnectTimeout=15"]
            if let port = url.port { args += ["-P", String(port)] }
            // scp's -l is Kbit/s (bytes × 8 ÷ 1024).
            if let cap, cap > 0 { args += ["-l", String(max(1, cap / 128))] }
            args += [remote, task.destination.path]
        }

        let runner = ExternalRunner(executable: executable, arguments: args,
                                    destination: task.destination) { [weak self] bytes in
            guard let self else { return }
            Task { @MainActor in
                var p = DownloadProgress()
                p.downloadedBytes = bytes
                self.delegate?.engineDidUpdate(taskID: task.id, progress: p)
            }
        }
        try runner.start()
        runners[task.id] = runner
        Task { [weak self] in
            guard let self else { return }
            let outcome = await runner.wait()
            await self.finish(task: task, outcome: outcome)
        }
    }

    /// `scp://user@host:2222/path` → `user@host:/path`; `rsync://host/path` → `host:/path`.
    private func remoteSpecifier(_ url: URL) -> String {
        var host = url.host ?? ""
        if let user = url.user { host = "\(user)@\(host)" }
        let path = url.path.isEmpty ? "/" : url.path
        return "\(host):\(path)"
    }

    // MARK: - NFS mount bridge
    private func mountAndCopy(_ task: DownloadTask) async throws {
        // Tasks restored from older saves may still carry `.afp`; never call the
        // removed /sbin/mount_afp. Tell the user what actually works instead.
        guard task.protocol == .nfs else {
            throw ExternalRunnerError.transferFailed(
                "AFP 已被 macOS 移除，请使用 smb:// 链接（会自动转换）")
        }
        let fm = FileManager.default
        let mountPoint = fm.temporaryDirectory
            .appendingPathComponent("Siphon-Mount-\(task.id.uuidString)", isDirectory: true)
        try? fm.createDirectory(at: mountPoint, withIntermediateDirectories: true)

        let url = task.source
        let executable = URL(fileURLWithPath: "/sbin/mount_nfs")
        let spec = "\(url.host ?? ""):\(url.path.isEmpty ? "/" : url.path)"
        let args = ["-o", "ro", spec] + [mountPoint.path]

        let mountRunner = ExternalRunner(executable: executable, arguments: args,
                                         destination: nil)
        try mountRunner.start()
        runners[task.id] = mountRunner
        let outcome = await mountRunner.wait()
        runners.removeValue(forKey: task.id)
        guard outcome.exitCode == 0 else {
            try? fm.removeItem(at: mountPoint)
            throw ExternalRunnerError.transferFailed(
                "mount 失败（需要本机挂载权限）：\(outcome.stderr)")
        }

        do {
            let wanted = url.lastPathComponent
            let candidate = mountPoint.appendingPathComponent(wanted)
            let source: URL
            if fm.fileExists(atPath: candidate.path) {
                source = candidate
            } else {
                let entries = (try? fm.contentsOfDirectory(at: mountPoint,
                        includingPropertiesForKeys: nil)) ?? []
                guard let first = entries.first else {
                    throw ExternalRunnerError.transferFailed("挂载点为空")
                }
                source = first
            }
            try? fm.createDirectory(at: task.destination.deletingLastPathComponent(),
                                    withIntermediateDirectories: true)
            let expected = ((try? fm.attributesOfItem(atPath: source.path))?[.size]
                as? NSNumber)?.int64Value
            let cap = effectiveLimit(for: task.id)
            PerTaskSpeedLimitController.shared.setLimit(task.id, (cap ?? 0) > 0 ? cap : nil)
            defer { PerTaskSpeedLimitController.shared.remove(task.id) }
            try await copyThrottled(from: source, to: task.destination,
                                    taskID: task.id, expected: expected)
            try? await unmount(mountPoint)
            let evidence = CompletionSizePolicy.evidence(
                at: task.destination, expected: expected, allowsEmpty: expected == 0)
            if let reason = CompletionSizePolicy.failure(evidence) {
                Self.logger.error("NFS copy completion check failed: \(reason, privacy: .public)")
                throw ExternalRunnerError.transferFailed(reason)
            }
            var p = DownloadProgress()
            p.totalBytes = evidence.actualBytes
            p.downloadedBytes = evidence.actualBytes
            await delegate?.engineDidUpdate(taskID: task.id, progress: p)
            await delegate?.engineDidChangeState(taskID: task.id, state: .completed, error: nil)
        } catch {
            try? await unmount(mountPoint)
            await fail(task.id, error)
        }
    }

    /// `FileManager.copyItem` is one uninterrupted kernel-side copy with nowhere
    /// to slow down, so mounted-NFS tasks ignored every speed limit. Copy in
    /// 1 MiB chunks and spend tokens from the task's own bucket between them: the
    /// cap then applies live, and changing it never restarts the copy.
    private func copyThrottled(from source: URL, to destination: URL,
                               taskID: UUID, expected: Int64?) async throws {
        let fm = FileManager.default
        try? fm.removeItem(at: destination)
        guard fm.createFile(atPath: destination.path, contents: nil) else {
            throw ExternalRunnerError.transferFailed("无法在目标位置创建文件")
        }
        guard let input = try? FileHandle(forReadingFrom: source),
              let output = try? FileHandle(forWritingTo: destination) else {
            throw ExternalRunnerError.transferFailed("无法打开源文件或目标文件")
        }
        defer {
            try? input.close()
            try? output.close()
        }
        let chunk = 1 << 20
        var written: Int64 = 0
        var lastEmit = Date.distantPast
        while true {
            let data: Data
            do { data = try input.read(upToCount: chunk) ?? Data() } catch {
                throw ExternalRunnerError.transferFailed(
                    "读取源文件失败：\(error.localizedDescription)")
            }
            if data.isEmpty { break }
            do { try output.write(contentsOf: data) } catch {
                throw ExternalRunnerError.transferFailed(
                    "写入目标文件失败：\(error.localizedDescription)")
            }
            written += Int64(data.count)
            await PerTaskSpeedLimitController.shared.consume(taskID, data.count)
            if Date().timeIntervalSince(lastEmit) > 0.4 {
                lastEmit = Date()
                var p = DownloadProgress()
                p.downloadedBytes = written
                p.totalBytes = expected ?? 0
                await delegate?.engineDidUpdate(taskID: taskID, progress: p)
            }
        }
    }

    private func unmount(_ point: URL) async throws {
        let runner = ExternalRunner(
            executable: URL(fileURLWithPath: "/sbin/umount"),
            arguments: [point.path], destination: nil)
        try? runner.start()
        _ = await runner.wait()
        try? FileManager.default.removeItem(at: point)
    }

    // MARK: - state
    @MainActor
    private func finish(task: DownloadTask, outcome: ExternalRunner.Outcome) {
        runners.removeValue(forKey: task.id)
        if outcome.wasCancelled {
            delegate?.engineDidChangeState(taskID: task.id, state: .paused, error: nil)
            return
        }
        guard outcome.exitCode == 0 else {
            delegate?.engineDidChangeState(taskID: task.id, state: .error,
                error: ExternalRunnerError.transferFailed(
                    outcome.stderr.isEmpty ? "exit=\(outcome.exitCode)" : outcome.stderr))
            return
        }
        // scp/rsync run quiet (`-q`), so there is no independent byte count.
        // At minimum require a real, non-empty regular file: an exit code of 0
        // with nothing written used to be reported as a successful download.
        let evidence = CompletionSizePolicy.evidence(at: task.destination)
        if let reason = CompletionSizePolicy.failure(evidence) {
            Self.logger.error("scp/rsync completion check failed: \(reason, privacy: .public)")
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

    private func fail(_ id: UUID, _ error: Error) async {
        await delegate?.engineDidChangeState(taskID: id, state: .error, error: error)
    }
}
