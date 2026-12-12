import AppKit
import Darwin
import SwiftUI

/// Handles real application-level lifecycle events. View `onDisappear` is not a
/// reliable place to stop the download daemon — it also fires during navigation
/// changes and when auxiliary windows gain focus.
@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate {
    var store: DownloadStore?
    /// 进程级单实例锁：两个实例同时写 tasks.json 会互相覆盖。
    /// 用 flock(2) 而不是早期的分布式锁：后者把锁表示成一个目录，进程被
    /// SIGKILL 后目录会留下，下一次启动 `try()` 永远失败并被误判成「已在运行」；
    /// 反过来，为了绕开这种坏锁去删目录，又会把正在运行实例的锁删掉。
    /// flock 由内核在进程退出时释放，两个方向都不会留残渣。
    private var instanceLockFD: Int32 = -1

    /// IDM-style launch switches (`/d`, `/p`, `/f`, `/a`, `/n`, `/s`, `/exit`,
    /// `/startup`) parsed from the process arguments. `nil` means a plain
    /// Finder/dock launch with nothing to do.
    private var pendingCLICommand: LaunchCommand?
    private var launchArgs: [String] = []
    /// Second instances hand their command to the running app over this name.
    private static let cliHandoffName = Notification.Name("Siphon.cli.command")

    struct LaunchCommand {
        var urls: [String] = []
        var directory: String?
        var fileName: String?
        var addOnly = false      // /a — add to the list but do not start
        var silent = false       // /n — start without showing the window
        var startMainQueue = false // /s — start the main queue
        var exitAfter = false    // /exit — save and quit once done
        var startupHidden = false // /startup — stay out of the way
        var isEmpty: Bool {
            urls.isEmpty && !startMainQueue && !exitAfter && !startupHidden
        }

        mutating func merge(_ other: LaunchCommand) {
            urls += other.urls
            directory = other.directory ?? directory
            fileName = other.fileName ?? fileName
            addOnly = addOnly || other.addOnly
            silent = silent || other.silent
            startMainQueue = startMainQueue || other.startMainQueue
            exitAfter = exitAfter || other.exitAfter
            startupHidden = startupHidden || other.startupHidden
        }
    }

    /// Switches accept `/` or `-`, case-insensitive, matching MDM's contract.
    static func parseLaunchCommand(_ args: [String]) -> LaunchCommand {
        var cmd = LaunchCommand()
        var i = 0
        func value(after index: Int) -> String? {
            index + 1 < args.count ? args[index + 1] : nil
        }
        while i < args.count {
            let token = args[i]
            let lower = token.lowercased()
            switch lower {
            case "/d", "-d":
                if let v = value(after: i) { cmd.urls.append(v); i += 1 }
            case "/p", "-p":
                if let v = value(after: i) { cmd.directory = v; i += 1 }
            case "/f", "-f":
                if let v = value(after: i) { cmd.fileName = v; i += 1 }
            case "/a", "-a": cmd.addOnly = true
            case "/n", "-n": cmd.silent = true
            case "/s", "-s": cmd.startMainQueue = true
            case "/exit", "-exit": cmd.exitAfter = true
            case "/startup", "-startup": cmd.startupHidden = true
            default:
                if token.contains("://") || lower.hasPrefix("magnet:")
                    || lower.hasPrefix("ed2k:") {
                    cmd.urls.append(token)
                }
            }
            i += 1
        }
        return cmd
    }

    override init() {
        super.init()
        // A download manager is a single-window app. Without this, macOS can
        // merge extra WindowGroup windows into tabs and stack translucent
        // columns on top of each other.
        NSWindow.allowsAutomaticWindowTabbing = false
        // After a self-update relaunch, the superseded <App>.old bundle lingers.
        cleanupUpdateBackups()
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool {
        // Background residency (menu-bar download manager), off by default.
        return !UserDefaults.standard.bool(forKey: "Siphon.backgroundRun")
    }

    func applicationWillFinishLaunching(_ notification: Notification) {
        // Arguments are only available before the app finishes launching; parse
        // them here so a second instance can forward them while the first is
        // still starting up.
        launchArgs = Array(ProcessInfo.processInfo.arguments.dropFirst())
        let cmd = Self.parseLaunchCommand(launchArgs)
        pendingCLICommand = cmd.isEmpty ? nil : cmd
        DistributedNotificationCenter.default().addObserver(
            forName: Self.cliHandoffName, object: nil, queue: .main
        ) { [weak self] note in
            guard let self, let args = note.userInfo?["args"] as? [String] else { return }
            Task { @MainActor in
                let incoming = Self.parseLaunchCommand(args)
                guard !incoming.isEmpty else { return }
                if let existing = self.pendingCLICommand {
                    var merged = existing
                    merged.merge(incoming)
                    self.pendingCLICommand = merged
                } else {
                    self.pendingCLICommand = incoming
                }
                self.flushPendingCLICommand()
            }
        }
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        CrashGuard.install()
        UpdateChecker.cleanupStaleBackup()
        let hasCommand = !(pendingCLICommand?.isEmpty ?? true)
        guard acquireInstanceLock(showAlert: !hasCommand) else {
            // Another instance owns the task file. Hand the switches over and
            // exit quietly — the same contract IDM uses on Windows.
            if hasCommand {
                Self.postLaunchCommand(args: launchArgs)
            }
            NSApp.terminate(nil)
            return
        }
        // `/startup` is a hidden background launch: no Dock icon, no window.
        if pendingCLICommand?.startupHidden == true {
            NSApp.setActivationPolicy(.accessory)
        }
        if UserDefaults.standard.bool(forKey: "Siphon.menuBarOnly") {
            // Menu-bar-only mode keeps residency even without a Dock icon.
            UserDefaults.standard.set(true, forKey: "Siphon.backgroundRun")
            NSApp.setActivationPolicy(.accessory)
        }
        // 任意 App 里选中链接 → 服务菜单 →「用 Siphon 下载」。
        NSApp.servicesProvider = self
        NSUpdateDynamicServices()
        // 空格快速查看：由本地事件监视器接管，比在 SwiftUI 里抢 List 的
        // first responder 可靠（List 的键盘焦点会被搜索框和多选抢走）。
        installSpaceKeyMonitor()
        // 断网/计费网络时主动暂停，恢复后只继续「被网络暂停」的那批任务。
        NetworkMonitor.shared.onChange = { [weak self] status in
            self?.store?.handleNetworkChange(status)
        }
        NetworkMonitor.shared.start()
        // ⌥⌘D works while another app is frontmost, which is the point of a
        // global shortcut: start a download, switch to the browser, get back.
        GlobalHotKeyManager.shared.install { [weak self] in
            self?.toggleMainWindowVisibility()
        }
        // ⌘K reaches the palette even when the window is not frontmost; the
        // notification wakes whichever ContentView instance owns the dialogs.
        GlobalHotKeyManager.shared.installPalette {
            NotificationCenter.default.post(name: .mdmOpenCommandPalette, object: nil)
        }
        // Silent, rate-limited update probe. Awaited off the launch path so a
        // slow feed never delays the window; `checkOnLaunch` reports nothing on
        // failure and only publishes `available` when an update is real.
        Task { await UpdateChecker.shared.checkOnLaunch() }
        DiagnosticLog.shared.log("launch pid=\(getpid())")
    }

    /// Dock 图标右键菜单：macOS 用户不会为了暂停全部而先把窗口翻出来。
    func applicationDockMenu(_ sender: NSApplication) -> NSMenu? {
        let menu = NSMenu()
        menu.addItem(withTitle: "新建下载…", action: #selector(newDownloadFromDock),
                     keyEquivalent: "").target = self
        menu.addItem(withTitle: "显示下载弹窗", action: #selector(showPopupFromDock),
                     keyEquivalent: "").target = self
        menu.addItem(.separator())
        let pause = menu.addItem(withTitle: "全部暂停", action: #selector(pauseAllFromDock),
                                 keyEquivalent: "")
        pause.target = self
        pause.isEnabled = store?.tasks.contains { $0.state == .active } ?? false
        let resume = menu.addItem(withTitle: "恢复全部", action: #selector(resumeAllFromDock),
                                  keyEquivalent: "")
        resume.target = self
        resume.isEnabled = store?.tasks.contains {
            $0.state == .paused || $0.state == .error
        } ?? false
        menu.addItem(.separator())
        menu.addItem(withTitle: "在访达中打开下载目录", action: #selector(openFolderFromDock),
                     keyEquivalent: "").target = self
        return menu
    }

    @objc private func newDownloadFromDock() {
        NotificationCenter.default.post(name: .siphonOpenAddSheet, object: nil)
        showMainWindow()
    }

    @objc private func showPopupFromDock() {
        guard let store else { return }
        DownloadPopupController.shared.show(store: store)
    }

    @objc private func pauseAllFromDock() {
        for t in store?.tasks ?? [] where t.state == .active || t.state == .pending {
            store?.pause(t.id)
        }
    }

    @objc private func resumeAllFromDock() {
        for t in store?.tasks ?? [] where t.state == .paused || t.state == .error {
            store?.resume(t.id)
        }
    }

    @objc private func openFolderFromDock() {
        guard let store else { return }
        NSWorkspace.shared.open(store.downloadDirectory)
    }

    // MARK: - Services（服务菜单）

    /// 应用未就绪时被服务调用（冷启动）先缓存，等 store 接上再消费。
    var pendingServiceText: String?

    func flushPendingServiceText() {
        guard let text = pendingServiceText, let store else { return }
        pendingServiceText = nil
        store.addDroppedText(text)
        NSApp.activate(ignoringOtherApps: true)
    }

    // MARK: - IDM-style launch switches

    /// Cold-start buffer: the store is attached from the SwiftUI scene's
    /// `onAppear`, which runs after `applicationDidFinishLaunching`.
    func flushPendingCLICommand() {
        guard let cmd = pendingCLICommand, let store else { return }
        pendingCLICommand = nil
        execute(cmd, store: store)
    }

    private func execute(_ cmd: LaunchCommand, store: DownloadStore) {
        // `/a` keeps the job in the list without starting it; `/n` starts it
        // silently. Both are expressed through the same MDM command the REST
        // and CLI entry points use, so there is one add path.
        let later: Bool? = cmd.addOnly ? true : nil
        Task { @MainActor in
            for url in cmd.urls {
                _ = await store.addMDMCommand(MDMCommand(url: url,
                                                          dir: cmd.directory,
                                                          name: cmd.fileName,
                                                          later: later))
            }
            if cmd.startMainQueue { store.startQueue(nil) }
            if !cmd.silent && !cmd.startupHidden {
                NSApp.activate(ignoringOtherApps: true)
                showMainWindow()
            } else if cmd.startupHidden {
                for window in NSApp.windows { window.orderOut(nil) }
            }
            if cmd.exitAfter {
                // Give normalization a moment to persist the new tasks before
                // terminate() tears the process down.
                try? await Task.sleep(nanoseconds: 300_000_000)
                NSApp.terminate(nil)
            }
        }
    }

    /// Forward a second instance's switches to the running app.
    private static func postLaunchCommand(args: [String]) {
        DistributedNotificationCenter.default().postNotificationName(
            cliHandoffName, object: nil,
            userInfo: ["args": args], deliverImmediately: true)
    }

    /// NSServices 入口。签名由 AppKit 约定：pasteboard + userData + 错误输出。
    @objc func downloadFromService(_ pasteboard: NSPasteboard,
                                   userData: String,
                                   error: AutoreleasingUnsafeMutablePointer<NSString>) {
        let text = pasteboard.string(forType: .string) ?? ""
        guard let links = ServiceLinkExtractor.normalizedText(in: text) else {
            error.pointee = "没有找到可下载的链接" as NSString
            return
        }
        if store == nil {
            pendingServiceText = links
        } else {
            store?.addDroppedText(links)
            NSApp.activate(ignoringOtherApps: true)
        }
    }

    func applicationShouldHandleReopen(_ sender: NSApplication,
                                       hasVisibleWindows flag: Bool) -> Bool {
        // 下载弹窗也是一个可见窗口，不能因为它在就算「主窗口已打开」——
        // 否则主窗口关掉、弹窗还在时，点 Dock 图标不会有任何反应。
        let mainVisible = NSApp.windows.contains {
            $0.identifier?.rawValue.contains("main-window") == true && $0.isVisible
        }
        if !mainVisible { showMainWindow() }
        return true
    }

    /// 尝试获取单实例锁；已有实例运行时提示并返回 false。
    private func acquireInstanceLock(showAlert: Bool = true) -> Bool {
        let base = FileManager.default.urls(for: .applicationSupportDirectory,
                                            in: .userDomainMask)[0]
        let dir = base.appendingPathComponent("Siphon", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let lockPath = dir.appendingPathComponent("app.lock").path

        // 旧版本用分布式锁，锁就是个目录；升级后第一次启动会撞见它。
        // 那是死锁残留（旧代码从没能往里写过 PID），改名备份而不是删除，避免
        // 万一还有旧实例在跑时把别人的锁拆了。
        var lockIsDir: ObjCBool = false
        if FileManager.default.fileExists(atPath: lockPath, isDirectory: &lockIsDir),
           lockIsDir.boolValue {
            let stamp = Int(Date().timeIntervalSince1970)
            try? FileManager.default.moveItem(atPath: lockPath,
                                              toPath: "\(lockPath).legacy-\(stamp)")
        }

        let fd = open(lockPath, O_CREAT | O_RDWR, 0o600)
        guard fd >= 0 else {
            // 拿不到锁文件（权限/磁盘异常）时不该把用户挡在门外：任务列表的
            // 并发写入还有 save() 的原子替换兜底。
            NSLog("Siphon: cannot open instance lock at %@ (errno %d)", lockPath, errno)
            return true
        }
        if flock(fd, LOCK_EX | LOCK_NB) != 0 {
            close(fd)
            if showAlert {
                let alert = NSAlert()
                alert.messageText = "Siphon 已在运行"
                alert.informativeText = "同时运行两个实例会互相覆盖任务列表，请切换到已打开的窗口。"
                alert.addButton(withTitle: "好")
                alert.runModal()
            }
            return false
        }

        // 记下 PID 便于排查；锁的权威性来自 flock，不靠这个数字。
        let pid = "\(getpid())\n"
        _ = ftruncate(fd, 0)
        pid.withCString { _ = write(fd, $0, strlen($0)) }
        instanceLockFD = fd
        return true
    }

    /// Captured from the SwiftUI environment by the main window's root view.
    /// Once the user closes the main window, the `Window` scene is released and
    /// cannot be recovered from `NSApp.windows`; only this action can reopen it.
    private var openMainWindowAction: (() -> Void)?

    func registerMainWindowOpener(_ action: @escaping () -> Void) {
        openMainWindowAction = action
    }

    private func mainWindow() -> NSWindow? {
        NSApp.windows.first { $0.identifier?.rawValue.contains("main-window") == true }
    }

    /// 主窗口的唯一打开路径：菜单栏、Dock 重新激活、下载弹窗的「主窗口」按钮
    /// 都走这里，避免三份各自实现的窗口查找逻辑逐步漂移。
    func showMainWindow() {
        // 菜单栏模式（.accessory）或用户把窗口留在了别的 Space 时，只调用
        // makeKeyAndOrderFront 不一定能把窗口带到眼前；先取消隐藏，再显式地
        // 置前，避免「点了主窗口却没反应」。
        NSApp.unhide(nil)
        NSApp.activate(ignoringOtherApps: true)
        if let main = mainWindow() {
            main.makeKeyAndOrderFront(nil)
            main.orderFrontRegardless()
            return
        }
        // 窗口已被真正关闭（scene 释放）：用捕获的 openWindow 重建它。
        openMainWindowAction?()
        Task { @MainActor in
            // SwiftUI 建窗是异步的，等一拍再置前。
            try? await Task.sleep(nanoseconds: 150_000_000)
            if let main = self.mainWindow() {
                main.makeKeyAndOrderFront(nil)
                main.orderFrontRegardless()
            } else {
                NSSound.beep()
            }
        }
    }

    /// Global hotkey target: one chord both reveals and dismisses the window,
    /// so it does not need a second "hide" shortcut.
    func toggleMainWindowVisibility() {
        let main = NSApp.windows.first { $0.identifier?.rawValue.contains("main-window") == true }
        if let main, main.isVisible, NSApp.isActive {
            main.orderOut(nil)
        } else {
            showMainWindow()
        }
    }

    private var keyMonitor: Any?

    /// 空格 = Quick Look，与访达一致。只在主窗口是 key window、没有文本输入、
    /// 且选中的文件确实存在时才拦截，其余情况原样放行。
    private func installSpaceKeyMonitor() {
        keyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
            guard event.keyCode == 49,
                  event.modifierFlags.intersection(.deviceIndependentFlagsMask).isEmpty,
                  let self, let store = self.store else { return event }
            if NSApp.keyWindow?.firstResponder is NSTextView { return event }
            guard NSApp.keyWindow?.identifier?.rawValue.contains("main-window") == true else {
                return event
            }
            let urls = store.selectedTasks
                .map(\.destination)
                .filter { FileManager.default.fileExists(atPath: $0.path) }
            guard !urls.isEmpty else { return event }
            QuickLookController.shared.toggle(urls: urls)
            return nil
        }
    }

    func applicationWillTerminate(_ notification: Notification) {
        if let keyMonitor { NSEvent.removeMonitor(keyMonitor) }
        GlobalHotKeyManager.shared.uninstall()
        store?.stop()
        // 写盘已移到后台串行队列，退出前必须等它排空，否则最后一条状态变更
        // （例如「已暂停」）可能落在进程消失之后。
        store?.flushPersistence()
        TransferStats.shared.flush()
        // Event-log appends run on a utility queue now; drain it so the last
        // lines ("已暂停", "下载完成") are on disk before the process disappears.
        TaskEventLog.shared.flush()
        // Remove the UPnP / NAT-PMP rules we created. Without this the router
        // keeps forwarding a port to a dead process until it reboots.
        PortMapper.shared.unmapAll()
        if instanceLockFD >= 0 {
            // 显式解锁不是必需的（进程退出内核就会释放），但能让紧接着的
            // 自更新重启立刻拿到锁，不必等本进程完全消失。
            _ = flock(instanceLockFD, LOCK_UN)
            close(instanceLockFD)
            instanceLockFD = -1
        }
    }

    func application(_ application: NSApplication, open urls: [URL]) {
        // Handles magnet: / ed2k: / siphon: URL schemes and dropped .torrent / .metalink files.
        for url in urls {
            if url.scheme?.lowercased() == "siphon" {
                handleSiphonURL(url)
            } else {
                store?.add(urlString: url.absoluteString)
            }
        }
    }

    /// Parse siphon:// control URLs:
    ///   siphon://add?url=<encoded>  → add download
    ///   siphon://pause              → pause all
    ///   siphon://resume             → resume all
    ///   siphon://popup              → show the compact download popup
    ///   siphon://options            → show the main window with Settings
    ///   siphon://show               → show main window
    private func handleSiphonURL(_ url: URL) {
        let host = url.host?.lowercased() ?? ""
        let components = URLComponents(url: url, resolvingAgainstBaseURL: false)
        let queryItems = components?.queryItems ?? []

        switch host {
        case "add":
            if let urlString = queryItems.first(where: { $0.name == "url" })?.value,
               !urlString.isEmpty {
                // siphon:// URL scheme gets a priority boost.
                // 不再顺带把主窗口翻到最前：新任务的反馈统一交给紧凑浮窗，
                // 否则「点一个链接」会连带整窗跳到前台（NDM 也不会这样）。
                Task { @MainActor in store?.add(urlString: urlString, priority: 1) }
            }
        case "popup":
            let current = store
            Task { @MainActor in
                if let current { DownloadPopupController.shared.show(store: current) }
            }
        case "pause":
            Task { @MainActor in store?.pauseAll() }
        case "resume":
            Task { @MainActor in store?.resumeAll() }
        case "options", "settings":
            SettingsWindow.open()
        case "show":
            showMainWindow()
        default:
            showMainWindow()
        }
    }
}
