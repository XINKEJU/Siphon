import AppKit
import SwiftUI
import UserNotifications

extension SystemPresence {

    // MARK: - menu bar

    func installStatusItem() {
        guard statusItem == nil else { return }
        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        if let button = item.button {
            button.image = NSImage(systemSymbolName: "arrow.down.circle",
                                   accessibilityDescription: "Siphon")
            button.imagePosition = .imageLeading
            button.toolTip = "Siphon 下载"
            // 等宽数字：速度从 999 KB/s 跳到 1.0 MB/s 时标题宽度不抖动。
            button.font = NSFont.monospacedDigitSystemFont(ofSize: NSFont.systemFontSize,
                                                           weight: .regular)
            // Left-click opens the download panel (the useful default), right-
            // click keeps the menu. Assigning `item.menu` would swallow both
            // clicks into the menu, so the menu is retained and popped up by hand.
            button.target = self
            button.action = #selector(statusButtonClicked(_:))
            button.sendAction(on: [.leftMouseUp, .rightMouseUp])
        }
        let menu = makeMenu()
        menu.delegate = self
        statusMenu = menu
        statusItem = item
    }

    @objc func statusButtonClicked(_ sender: NSStatusBarButton) {
        let isRightClick = NSApp.currentEvent?.type == .rightMouseUp
            || NSApp.currentEvent?.modifierFlags.contains(.control) == true
        if isRightClick {
            panelPopover?.performClose(nil)
            guard let menu = statusMenu else { return }
            refreshMenu()
            menu.popUp(positioning: nil,
                       at: NSPoint(x: 0, y: sender.bounds.height + 4),
                       in: sender)
        } else {
            // Options → General: the click shows the downloads panel (default)
            // or shows/hides the main window, exactly like MDM's tray setting.
            if DownloadDefaults.trayShowsDownloadsPanel {
                togglePanel(sender)
            } else {
                toggleMainWindow()
            }
        }
    }

    func toggleMainWindow() {
        let main = NSApp.windows.first { $0.identifier?.rawValue.contains("main-window") == true }
            ?? NSApp.windows.first { $0.canBecomeMain }
        if let main, main.isVisible, main.isKeyWindow {
            main.orderOut(nil)
        } else {
            showMainWindow()
        }
    }

    func togglePanel(_ sender: NSStatusBarButton) {
        if let popover = panelPopover, popover.isShown {
            popover.performClose(nil)
            return
        }
        guard let store else { return }
        let content = MDMMenuBarPanelView(
            onOpenMain: { [weak self] in
                self?.panelPopover?.performClose(nil)
                self?.showMainWindow()
            },
            onOpenSettings: { [weak self] in
                self?.panelPopover?.performClose(nil)
                self?.openSettings()
            },
            onQuit: { NSApp.terminate(nil) })
            .environment(store)
            .environmentObject(MDMThemeStore.shared)
        let controller = NSHostingController(rootView: content)
        let popover = NSPopover()
        popover.contentViewController = controller
        popover.behavior = .transient
        popover.animates = true
        panelPopover = popover
        popover.show(relativeTo: sender.bounds, of: sender, preferredEdge: .minY)
    }

    func makeMenu() -> NSMenu {
        let menu = NSMenu()
        menu.autoenablesItems = false

        // 顶部一行实时状态：菜单栏图标只有几个字符，完整信息放这里。
        let header = NSMenuItem(title: "空闲", action: nil, keyEquivalent: "")
        header.isEnabled = false
        menu.addItem(header)
        statusHeaderItem = header
        menu.addItem(.separator())

        menu.addItem(withTitle: "显示 Siphon", action: #selector(showMainWindow), keyEquivalent: "")
            .target = self
        menu.addItem(withTitle: "显示下载弹窗", action: #selector(showPopup), keyEquivalent: "")
            .target = self
        menu.addItem(withTitle: "新建下载…", action: #selector(newDownload), keyEquivalent: "n")
            .target = self
        menu.addItem(.separator())
        let pause = menu.addItem(withTitle: "全部暂停", action: #selector(pauseAll), keyEquivalent: "")
        pause.target = self
        pauseItem = pause
        let resume = menu.addItem(withTitle: "恢复全部", action: #selector(resumeAll), keyEquivalent: "")
        resume.target = self
        resumeItem = resume
        menu.addItem(withTitle: "在访达中打开下载目录", action: #selector(openDownloadFolder), keyEquivalent: "")
            .target = self
        menu.addItem(.separator())
        menu.addItem(withTitle: "偏好设置…", action: #selector(openSettings), keyEquivalent: ",")
            .target = self
        menu.addItem(withTitle: "退出 Siphon", action: #selector(quit), keyEquivalent: "q")
            .target = self
        return menu
    }

    /// 菜单每次打开都重新计算可用态与实际速度 —— 静态 enabled 的托盘菜单
    /// 会让人点了「全部暂停」却什么都没发生（当时根本没有进行中的任务）。
    nonisolated public func menuNeedsUpdate(_ menu: NSMenu) {
        MainActor.assumeIsolated { refreshMenu() }
    }

    /// Shared by the right-click menu and its delegate hook.
    func refreshMenu() {
        guard let store else { return }
        let active = store.tasks.filter { $0.state == .active }
        let speed = active.reduce(Int64(0)) { $0 + $1.progress.speedBytesPerSec }
        if active.isEmpty {
            let paused = store.tasks.filter { $0.state == .paused }.count
            statusHeaderItem?.title = paused > 0 ? "已暂停 \(paused) 个任务" : "空闲"
        } else {
            statusHeaderItem?.title =
                "\(active.count) 个进行中 · \(MenuBarTitle.compactSpeed(speed))"
        }
        pauseItem?.isEnabled = !active.isEmpty
        resumeItem?.isEnabled = store.tasks.contains {
            $0.state == .paused || $0.state == .error
        }
    }

    /// Recompute the aggregate percentage shown in the menu bar and Dock.
    public func refresh(tasks: [DownloadTask]) {
        let items = tasks.map {
            DockProgressItem(isActive: $0.state == .active,
                             isPaused: $0.state == .paused,
                             totalBytes: $0.progress.totalBytes,
                             downloadedBytes: $0.progress.downloadedBytes)
        }
        let summary = DockProgressModel.summarize(items)
        let style = MenuBarStyle(rawValue: UserDefaults.standard.string(
            forKey: PresenceDefaults.menuBarStyleKey) ?? "") ?? .speed
        let speed = tasks.filter { $0.state == .active }
            .reduce(Int64(0)) { $0 + $1.progress.speedBytesPerSec }

        if let button = statusItem?.button {
            let title = MenuBarTitle.text(style: style, summary: summary, speedBytesPerSec: speed)
            button.title = title.isEmpty ? "" : " " + title
            button.image = NSImage(
                systemSymbolName: summary == nil ? "arrow.down.circle" : "arrow.down.circle.fill",
                accessibilityDescription: "Siphon")
        }

        // Dock：优先画真实进度条；用户关掉时退回旧版的百分比 badge。
        // 两者不同时出现，否则图标上会同时有“进度条 + 数字”两层噪音。
        if PresenceDefaults.bool(PresenceDefaults.dockProgressKey, default: true) {
            NSApp.dockTile.badgeLabel = nil
            DockPresence.shared.update(summary, enabled: true)
        } else {
            DockPresence.shared.clear()
            NSApp.dockTile.badgeLabel = summary?.percentLabel
            NSApp.dockTile.display()
        }
    }

    @objc func showPopup() {
        guard let store else { return }
        DownloadPopupController.shared.show(store: store)
    }

    @objc func newDownload() {
        NotificationCenter.default.post(name: .siphonOpenAddSheet, object: nil)
        showMainWindow()
    }

    @objc func showMainWindow() {
        NSApp.activate(ignoringOtherApps: true)
        let main = NSApp.windows.first { $0.identifier?.rawValue.contains("main-window") == true }
            ?? NSApp.windows.first { $0.canBecomeMain }
        main?.makeKeyAndOrderFront(nil)
    }

    @objc func openSettings() {
        NSApp.activate(ignoringOtherApps: true)
        if NSApp.sendAction(Selector(("showSettingsWindow:")), to: nil, from: nil) { return }
        NSApp.sendAction(Selector(("showPreferencesWindow:")), to: nil, from: nil)
    }

    @objc func pauseAll() {
        guard let store else { return }
        for t in store.tasks where t.state == .active || t.state == .pending {
            store.pause(t.id)
        }
    }

    @objc func resumeAll() {
        guard let store else { return }
        for t in store.tasks where t.state == .paused || t.state == .error {
            store.resume(t.id)
        }
    }

    @objc func openDownloadFolder() {
        guard let store else { return }
        NSWorkspace.shared.open(store.downloadDirectory)
    }

    @objc func quit() {
        NSApp.terminate(nil)
    }

}
