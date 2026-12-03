import AppKit
import Darwin

/// Lightweight crash and freeze reporting, matching MDM's O1–O3 intent without
/// shipping a separate crash helper. Uncaught exceptions and fatal signals are
/// written to `~/Library/Logs/Siphon/`, and a watchdog samples the main thread
/// when it stops responding so a freeze leaves a readable stack.
private func siphonUncaughtException(_ exception: NSException) {
    CrashGuard.recordException(exception)
}

private func siphonFatalSignal(_ sig: Int32) {
    CrashGuard.signalHandler(sig)
}

public enum CrashGuard {
    private static let queue = DispatchQueue(label: "siphon.crashguard")
    private static var installed = false
    private static var watchdog: DispatchSourceTimer?
    private static var missedPings = 0
    private static var lastSample = Date.distantPast

    private static let logDirectory: URL = {
        let base = FileManager.default.urls(for: .libraryDirectory, in: .userDomainMask).first
            ?? URL(fileURLWithPath: NSHomeDirectory())
        return base.appendingPathComponent("Logs/Siphon", isDirectory: true)
    }()

    private static let crashLogPath: String =
        logDirectory.appendingPathComponent("crash.log").path

    public static var directory: URL {
        try? FileManager.default.createDirectory(at: logDirectory, withIntermediateDirectories: true)
        return logDirectory
    }

    /// Call once, before any background work starts.
    public static func install() {
        guard !installed else { return }
        installed = true
        _ = directory

        NSSetUncaughtExceptionHandler(siphonUncaughtException)

        for sig in [SIGABRT, SIGSEGV, SIGILL, SIGFPE, SIGBUS, SIGTRAP] {
            signal(sig, siphonFatalSignal)
        }

        startWatchdog()
    }

    fileprivate static func recordException(_ exception: NSException) {
        let report = """
        === Siphon exception \(ISO8601DateFormatter().string(from: Date())) ===
        name: \(exception.name.rawValue)
        reason: \(exception.reason ?? "-")
        \(exception.callStackSymbols.joined(separator: "\n"))
        """
        append(report, to: "exception.log")
    }

    fileprivate static func signalHandler(_ sig: Int32) {
        // Signal context: only async-signal-safe calls (open/write/backtrace_symbols_fd).
        let fd = open(crashLogPath, O_WRONLY | O_CREAT | O_APPEND, 0o644)
        if fd >= 0 {
            let header = "=== Siphon signal \(sig) pid=\(getpid()) ===\n"
            header.withCString { _ = write(fd, $0, strlen($0)) }
            var frames = [UnsafeMutableRawPointer?](repeating: nil, count: 64)
            let count = backtrace(&frames, Int32(frames.count))
            backtrace_symbols_fd(&frames, count, fd)
            _ = write(fd, "\n", 1)
            close(fd)
        }
        signal(sig, SIG_DFL)
        raise(sig)
    }

    private static func startWatchdog() {
        let timer = DispatchSource.makeTimerSource(queue: queue)
        timer.schedule(deadline: .now() + 5, repeating: 5)
        timer.setEventHandler {
            let semaphore = DispatchSemaphore(value: 0)
            DispatchQueue.main.async { semaphore.signal() }
            if semaphore.wait(timeout: .now() + 5) == .timedOut {
                missedPings += 1
                if missedPings >= 2 {
                    missedPings = 0
                    sampleMainThread()
                }
            } else {
                missedPings = 0
            }
        }
        timer.resume()
        watchdog = timer
    }

    private static func sampleMainThread() {
        guard Date().timeIntervalSince(lastSample) > 60 else { return }
        lastSample = Date()
        let stamp = ISO8601DateFormatter().string(from: Date())
            .replacingOccurrences(of: ":", with: "-")
        let path = logDirectory.appendingPathComponent("freeze-\(stamp).txt").path

        let sample = Process()
        sample.executableURL = URL(fileURLWithPath: "/usr/bin/sample")
        sample.arguments = [String(getpid()), "1", "1", "-file", path]
        do {
            try sample.run()
            sample.waitUntilExit()
        } catch {
            append("=== Siphon freeze \(stamp) ===\nmain thread unresponsive for ~10 s\n",
                   to: "freeze.log")
            return
        }
        append("=== Siphon freeze \(stamp) ===\nstack: \(path)\n", to: "freeze.log")
    }

    fileprivate static func append(_ text: String, to filename: String) {
        let url = logDirectory.appendingPathComponent(filename)
        guard let data = text.data(using: .utf8) else { return }
        if FileManager.default.fileExists(atPath: url.path),
           let handle = try? FileHandle(forWritingTo: url) {
            _ = try? handle.seekToEnd()
            try? handle.write(contentsOf: data)
            try? handle.close()
        } else {
            try? data.write(to: url, options: .atomic)
        }
    }
}