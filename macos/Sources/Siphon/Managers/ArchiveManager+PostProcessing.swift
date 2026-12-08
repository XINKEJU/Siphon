import Foundation

// MARK: - post-processing

extension ArchiveManager {
    /// Run the user's post-processing command against a finished download. The
    /// command must have been explicitly confirmed in Settings; it has a hard
    /// timeout and its exit code / stderr are recorded rather than discarded.
    ///
    /// Split out of `ArchiveManager.swift` to keep the main file under the
    /// project's 500-line ceiling; the type declaration and state stay there.
    public func runPostProcess(archive: URL, extractDir: URL?) {
        guard postProcessEnabled,
              !postProcessCommand.trimmingCharacters(in: .whitespaces).isEmpty else { return }
        guard isPostProcessConfirmed else {
            setLastError("后处理命令尚未在设置页确认，已拒绝执行")
            return
        }
        let command = postProcessCommand
        queue.async { [weak self] in
            guard let self else { return }
            let fm = FileManager.default
            // Redirect both streams to a file: piping a chatty script into an
            // unread Pipe deadlocks the child once the buffer fills.
            let logURL = fm.temporaryDirectory
                .appendingPathComponent("siphon-postprocess-\(UUID().uuidString).log")
            fm.createFile(atPath: logURL.path, contents: nil)
            defer { try? fm.removeItem(at: logURL) }
            let proc = Process()
            proc.executableURL = URL(fileURLWithPath: "/bin/sh")
            proc.arguments = ["-c", command]
            var env = ProcessInfo.processInfo.environment
            env["SIPHON_FILE"] = archive.path
            env["SIPHON_NAME"] = archive.lastPathComponent
            env["SIPHON_DIR"] = extractDir?.path
                ?? archive.deletingLastPathComponent().path
            proc.environment = env
            proc.currentDirectoryURL = extractDir ?? archive.deletingLastPathComponent()
            proc.standardOutput = try? FileHandle(forWritingTo: logURL)
            proc.standardError = try? FileHandle(forWritingTo: logURL)
            do {
                try proc.run()
                let done = DispatchSemaphore(value: 0)
                DispatchQueue.global(qos: .utility).async {
                    proc.waitUntilExit()
                    done.signal()
                }
                if done.wait(timeout: .now() + 60) == .timedOut {
                    proc.terminate()
                    self.setLastError("后处理命令超时（60 秒），已终止")
                    return
                }
                if proc.terminationStatus != 0 {
                    let log = (try? String(contentsOf: logURL, encoding: .utf8)) ?? ""
                    self.setLastError("后处理命令退出码 \(proc.terminationStatus)：\(log.suffix(500))")
                } else {
                    self.clearLastError()
                }
            } catch {
                self.setLastError("后处理命令启动失败：\(error.localizedDescription)")
            }
        }
    }
}
