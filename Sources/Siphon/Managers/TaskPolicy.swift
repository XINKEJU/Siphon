import Foundation
import AppKit
import Darwin

/// Policy helpers around task lifecycle that are not engine-specific:
/// auto-categorization, schedule windows, completion actions, keep-awake.
/// Borrowed from HyperDM (categorizer + within_window), ABD (OnDownloadCompletion
/// actions + KeepAwakeManager) and persepolis (shutdown latch).

// MARK: - auto categorization (HyperDM categorizer model)

public enum AutoCategorizer {
    public static let categories: [(name: String, extensions: [String])] = [
        ("视频", ["mp4", "mkv", "mov", "avi", "webm", "flv", "wmv", "m4v", "ts", "m2ts"]),
        ("音乐", ["mp3", "flac", "aac", "ogg", "wav", "m4a", "opus", "wma"]),
        ("图片", ["jpg", "jpeg", "png", "gif", "webp", "heic", "bmp", "tiff", "svg"]),
        ("文档", ["pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "md", "epub"]),
        ("压缩包", ["zip", "rar", "7z", "tar", "gz", "bz2", "xz", "zst", "tar.gz"]),
        ("软件", ["dmg", "pkg", "app", "ipa", "exe", "msi", "deb", "rpm", "apk"]),
        ("种子", ["torrent", "metalink", "meta4"]),
    ]

    /// Subfolder for a filename, or `nil` when it matches no known category.
    public static func subdirectory(for fileName: String) -> String? {
        // Handle compound extensions like tar.gz by comparing the tail.
        let lower = fileName.lowercased()
        for (name, exts) in categories {
            for ext in exts where lower.hasSuffix("." + ext) {
                return name
            }
        }
        return nil
    }
}

// MARK: - schedule window (cross-midnight, HyperDM within_window)

public struct ScheduleWindow: Codable, Equatable {
    /// "HH:mm" 24-hour strings. Empty strings mean "no bound".
    public var enabled: Bool
    public var start: String   // e.g. "22:00"
    public var end: String     // e.g. "07:00"
    /// 生效的星期（`Calendar` 的 weekday：1=周日 … 7=周六）。空集 = 每天。
    public var daysOfWeek: Set<Int>

    public init(enabled: Bool = false, start: String = "", end: String = "",
                daysOfWeek: Set<Int> = []) {
        self.enabled = enabled
        self.start = start
        self.end = end
        self.daysOfWeek = daysOfWeek.filter { (1...7).contains($0) }
    }

    private enum CodingKeys: String, CodingKey { case enabled, start, end, daysOfWeek }

    /// 旧版本只存 enabled/start/end；缺失的 daysOfWeek 视为“每天”。
    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        enabled = try c.decode(Bool.self, forKey: .enabled)
        start = try c.decode(String.self, forKey: .start)
        end = try c.decode(String.self, forKey: .end)
        daysOfWeek = Set((try c.decodeIfPresent([Int].self, forKey: .daysOfWeek) ?? [])
            .filter { (1...7).contains($0) })
    }

    /// 空集解释为每天；UI 用同一语义显示“不勾选 = 全部”。
    public var effectiveDays: Set<Int> {
        daysOfWeek.isEmpty ? Set(1...7) : daysOfWeek
    }

    private func minutes(_ s: String) -> Int? {
        let parts = s.split(separator: ":")
        guard parts.count == 2, let h = Int(parts[0]), let m = Int(parts[1]),
              (0...23).contains(h), (0...59).contains(m) else { return nil }
        return h * 60 + m
    }

    public var isValid: Bool {
        guard enabled, let s = minutes(start), let e = minutes(end) else { return false }
        return s != e
    }

    /// True when `date` is inside the window. Supports windows that cross midnight
    /// (22:00–07:00). 星期按「窗口开始的那一天」计算：周一 22:00–07:00 的
    /// 周二 02:00 仍算周一这一档。
    public func contains(_ date: Date = Date()) -> Bool {
        guard isValid, let s = minutes(start), let e = minutes(end) else { return false }
        let cal = Calendar.current
        let comp = cal.dateComponents([.hour, .minute, .weekday], from: date)
        let now = (comp.hour ?? 0) * 60 + (comp.minute ?? 0)
        let weekday = comp.weekday ?? 1
        let days = effectiveDays
        if s < e {
            return days.contains(weekday) && now >= s && now < e
        }
        // 跨零点：now >= s 属于当天；now < e 属于前一天（周日的前一天是周六）。
        if now >= s { return days.contains(weekday) }
        if now < e {
            let previous = weekday == 1 ? 7 : weekday - 1
            return days.contains(previous)
        }
        return false
    }
}

// MARK: - completion actions (persepolis latch + ABD PowerActionMac)

public enum CompletionAction: String, Codable, CaseIterable, Identifiable {
    case none = "无"
    case sleep = "睡眠"
    case shutdown = "关机"
    case quitApp = "退出 Siphon"
    public var id: String { rawValue }

    /// Execute the action. Shutdown/sleep go through `osascript` like ABD's
    /// PowerActionMac; quitApp exits after a short grace period for engine teardown.
    @MainActor
    public func run() {
        switch self {
        case .none: break
        case .sleep:
            let p = Process()
            p.executableURL = URL(fileURLWithPath: "/usr/bin/osascript")
            p.arguments = ["-e", "tell application \"System Events\" to sleep"]
            try? p.run()
        case .shutdown:
            let p = Process()
            p.executableURL = URL(fileURLWithPath: "/usr/bin/osascript")
            p.arguments = ["-e", "tell application \"System Events\" to shut down"]
            try? p.run()
        case .quitApp:
            NSApp.terminate(nil)
        }
    }
}

// MARK: - event sounds (MDM's four sound events)

/// MDM plays a chosen sound for four events: download complete, download failed,
/// queue started, queue stopped/finished. Each row has its own switch and file;
/// the built-in system sounds cover the common case, and "选择文件…" accepts an
/// arbitrary audio file like MDM's picker.
public enum SoundEvent: String, CaseIterable, Identifiable {
    case completed, failed, queueStarted, queueStopped

    public var id: String { rawValue }

    public var title: String {
        switch self {
        case .completed: return "下载完成"
        case .failed: return "下载失败"
        case .queueStarted: return "队列开始"
        case .queueStopped: return "队列停止 / 完成"
        }
    }

    public var defaultSound: String {
        switch self {
        case .completed: return "Glass"
        case .failed: return "Basso"
        case .queueStarted: return "Pop"
        case .queueStopped: return "Tink"
        }
    }

    /// Built-in macOS sounds, also what MDM's file dialog starts from.
    public static let systemSounds = [
        "Basso", "Blow", "Bottle", "Frog", "Funk", "Glass", "Hero", "Morse",
        "Ping", "Pop", "Purr", "Sosumi", "Submarine", "Tink",
    ]

    private var enabledKey: String { "Siphon.sound.\(rawValue).enabled" }
    private var nameKey: String { "Siphon.sound.\(rawValue).name" }
    private var fileKey: String { "Siphon.sound.\(rawValue).file" }

    public var isEnabled: Bool {
        get {
            if let v = UserDefaults.standard.object(forKey: enabledKey) as? Bool { return v }
            // Migration-only read, intentionally kept: builds before the
            // per-event toggles stored a single `Siphon.soundsEnabled`.
            // New writes go to `Siphon.sound.<event>.enabled` above, and
            // `play()` is the real consumer. Do not "clean up" this key.
            return self == .completed
                && UserDefaults.standard.bool(forKey: "Siphon.soundsEnabled")
        }
        nonmutating set { UserDefaults.standard.set(newValue, forKey: enabledKey) }
    }

    public var soundName: String {
        get { UserDefaults.standard.string(forKey: nameKey) ?? defaultSound }
        nonmutating set { UserDefaults.standard.set(newValue, forKey: nameKey) }
    }

    public var customFile: String? {
        get {
            let v = UserDefaults.standard.string(forKey: fileKey) ?? ""
            return v.isEmpty ? nil : v
        }
        nonmutating set {
            UserDefaults.standard.set(newValue ?? "", forKey: fileKey)
        }
    }

    public func play() {
        guard isEnabled else { return }
        if let path = customFile, FileManager.default.fileExists(atPath: path) {
            NSSound(contentsOfFile: path, byReference: false)?.play()
            return
        }
        NSSound(named: NSSound.Name(soundName))?.play()
    }
}

// MARK: - keep awake (ABD KeepAwakeManager)

/// Prevents system sleep while any download is active. `ProcessInfo.beginActivity`
/// with `idleSystemSleepDisabled` is the sanctioned macOS way; assertions are
/// reference-counted so nested calls are safe.
public final class KeepAwakeToken: @unchecked Sendable {
    private let lock = NSLock()
    private var assertion: NSObjectProtocol?

    public func begin() {
        lock.lock(); defer { lock.unlock() }
        guard assertion == nil else { return }
        assertion = ProcessInfo.processInfo.beginActivity(
            options: [.idleSystemSleepDisabled, .userInitiated],
            reason: "Siphon 正在下载")
    }

    public func end() {
        lock.lock(); defer { lock.unlock() }
        if let a = assertion {
            ProcessInfo.processInfo.endActivity(a)
            assertion = nil
        }
    }
}

// MARK: - turtle mode (Motrix speed-limit-controller three-tier)

/// Three-tier speed-limit mode borrowed from Motrix's speed-limit-controller:
/// `off` (unlimited), `on` (fixed cap), `auto` (fixed cap applied only inside a
/// "quiet hours" window so daytime traffic is untouched).
public enum TurtleMode: String, CaseIterable, Identifiable, Codable {
    case off = "关闭"
    case on = "开启"
    case auto = "自动"

    public var id: String { rawValue }
}

/// Turtle configuration: the mode plus the cap and (for `.auto`) the quiet-hours
/// window during which the cap applies. Persisted to UserDefaults by `DownloadStore`.
public struct TurtleConfig: Codable, Equatable {
    public var mode: TurtleMode
    /// Bytes/sec while throttled.
    public var limitBytesPerSec: Int64
    /// Quiet-hours window (minutes since midnight) for `.auto`. Cross-midnight.
    public var autoStartMinutes: Int
    public var autoEndMinutes: Int

    public init(mode: TurtleMode = .off, limitBytesPerSec: Int64 = 1024 * 1024,
                autoStartMinutes: Int = 22 * 60, autoEndMinutes: Int = 7 * 60) {
        self.mode = mode
        self.limitBytesPerSec = limitBytesPerSec
        self.autoStartMinutes = autoStartMinutes
        self.autoEndMinutes = autoEndMinutes
    }

    /// The effective global cap for `date`, or `nil` (unlimited) when turtle is off
    /// or — in `.auto` — the current time is outside the quiet window.
    public func effectiveLimit(at date: Date = Date()) -> Int64? {
        switch mode {
        case .off: return nil
        case .on: return limitBytesPerSec
        case .auto:
            let cal = Calendar.current
            let comp = cal.dateComponents([.hour, .minute], from: date)
            let now = (comp.hour ?? 0) * 60 + (comp.minute ?? 0)
            let inside = autoStartMinutes < autoEndMinutes
                ? (now >= autoStartMinutes && now < autoEndMinutes)
                : (now >= autoStartMinutes || now < autoEndMinutes)
            return inside ? limitBytesPerSec : nil
        }
    }
}

// MARK: - quarantine (FluxDown mark_of_the_web)

public let quarantineEnabledKey = "Siphon.quarantineDownloads"

/// Stamps a downloaded file with the `com.apple.quarantine` extended attribute so
/// the system treats it as internet-downloaded (FluxDown's `mark_of_the_web`). This
/// triggers Gatekeeper's first-launch warning for apps/dmgs — matching Safari and
/// Chrome — and is the macOS-correct way to flag untrusted downloads.
/// Best-effort: any failure (missing file, sandbox denial) is silently ignored.
public func markDownloadQuarantine(_ url: URL) {
    guard UserDefaults.standard.object(forKey: quarantineEnabledKey) as? Bool ?? true else { return }
    guard FileManager.default.fileExists(atPath: url.path) else { return }
    // <flags>;<epoch-seconds>;<agent>;<pid>  (pid optional). 0x0081 = web download.
    let ts = UInt64(Date().timeIntervalSince1970)
    let value = String(format: "0081;%llu;Siphon;", ts)
    value.withCString { cstr in
        url.path.withCString { path in
            _ = setxattr(path, "com.apple.quarantine",
                         cstr, Int(strlen(cstr) + 1), 0, 0)
        }
    }
}
