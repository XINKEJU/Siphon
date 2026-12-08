import AppKit
import SwiftUI

/// 无边框悬浮面板：允许成为 key（接收 Esc 与按钮点击），但永不成为 main —
/// 这样它不会顶替主窗口，也不会把整个应用窗口层级翻到最前。
final class DownloadPopupPanel: NSPanel {
    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { false }
}

/// 单击即响应：面板通常不是当前 key window，AppKit 默认会把第一次点击
/// 用于「激活窗口」而不交给控件，表现为按钮要点两下。托管视图直接接受首击。
final class FirstMouseHostingView<Content: View>: NSHostingView<Content> {
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
}

/// 承载 `DownloadPopupView` 的窗口生命周期管理。
///
/// 设计约束（与「新任务弹一次主窗口」的旧行为区分开）：
/// 1. 面板只创建一次，之后复用，避免反复 new NSHostingView 丢掉动画和用户拖放的位置；
/// 2. 默认不激活应用，用 `orderFrontRegardless()` 浮到最前 —— 用户在浏览器里点下载后
///    不会被整窗切换打断，也不会把主窗口翻上来；
/// 3. 只有用户主动从菜单/偏好设置打开时才激活。
@MainActor
public final class DownloadPopupController: NSObject, NSWindowDelegate {
    public static let shared = DownloadPopupController()

    public enum PrefKey {
        /// 新任务出现时自动弹出（默认开）。
        public static let onDownload = "Siphon.popupOnDownload"
        /// 弹出时把 Siphon 切到前台（默认关，避免主窗口一起翻上来）。
        public static let activate = "Siphon.popupActivate"
        /// 全部任务进入终态后自动收起（默认开）。
        public static let autoHide = "Siphon.popupAutoHide"
        /// 用户拖动后的位置，形如 "x,y"。
        static let origin = "Siphon.popupOrigin"
        /// 用户拉伸后的尺寸，形如 "w,h"。
        static let size = "Siphon.popupSize"
    }

    private var panel: DownloadPopupPanel?
    private let focus = DownloadPopupFocus()
    private weak var store: DownloadStore?
    private var autoHideTimer: Timer?
    private var idleTicks = 0
    private var autoHideArmed = false
    private var keyMonitor: Any?
    /// 新任务是在 sheet（「下载文件信息」、选项等）里提交的：sheet 的窗口层级
    /// 比浮窗高，这时建出来的面板会被压在 sheet 底下，sheet 收起时也可能一起
    /// 被排到后面。先记下请求，等 sheet 真正关闭再显示。
    private var pendingShow = false
    private var pendingActivate = false
    private var sheetObservers: [NSObjectProtocol] = []

    private override init() { super.init() }

    // MARK: - 偏好（缺省值集中在这里，避免三处各写一遍）

    public static var showsOnNewDownload: Bool {
        UserDefaults.standard.object(forKey: PrefKey.onDownload) as? Bool ?? true
    }

    public static var activatesOnShow: Bool {
        UserDefaults.standard.object(forKey: PrefKey.activate) as? Bool ?? false
    }

    public static var autoHidesWhenIdle: Bool {
        UserDefaults.standard.object(forKey: PrefKey.autoHide) as? Bool ?? true
    }

    public var isVisible: Bool { panel?.isVisible ?? false }

    // MARK: - 对外入口

    /// 新任务路径：只有「新下载」才弹，启动恢复不经过这里。
    public func present(taskID: UUID?, store: DownloadStore) {
        guard Self.showsOnNewDownload else { return }
        self.store = store
        focus.taskID = taskID
        // 从对话框里点「开始下载」时 sheet 还开着；等它收完再建面板，
        // 否则面板会被留在 sheet/主窗口后面，用户以为没弹。
        if let sheet = activeSheet() {
            pendingShow = true
            pendingActivate = Self.activatesOnShow
            observeSheetDismissal(sheet)
            return
        }
        presentNow(activating: Self.activatesOnShow)
    }

    /// 用户主动打开（菜单 / 偏好设置 / 菜单栏）：这一次允许激活并取消自动收起。
    public func show(store: DownloadStore, activate: Bool = true) {
        self.store = store
        if let sheet = activeSheet() {
            pendingShow = true
            pendingActivate = activate
            observeSheetDismissal(sheet)
            return
        }
        pendingShow = false
        autoHideArmed = false
        stopAutoHideTimer()
        showPanel(activating: activate)
    }

    public func toggle(store: DownloadStore) {
        if isVisible { hide() } else { show(store: store) }
    }

    // MARK: - Sheet 收起后再弹

    /// 真正建面板的那一步。所有入口最终都汇到这里。
    private func presentNow(activating: Bool) {
        autoHideArmed = true
        idleTicks = 0
        showPanel(activating: activating)
        startAutoHideTimer()
    }

    /// 挂在本进程窗口上的 sheet。SwiftUI 的 `.sheet` 也是 attachedSheet，
    /// 所以「下载文件信息」这类对话框能被识别到。
    private func activeSheet() -> NSWindow? {
        if let sheet = NSApp.keyWindow?.attachedSheet, sheet.isVisible { return sheet }
        return NSApp.windows.first { $0.isSheet && $0.isVisible }
    }

    private func observeSheetDismissal(_ sheet: NSWindow) {
        guard sheetObservers.isEmpty else { return }
        let center = NotificationCenter.default
        // 两次注册都绑定在 sheet 上（NotificationCenter 按对象同一性过滤），
        // 回调又固定在主队列，所以闭包只捕获 @MainActor 的 self，不把非 Sendable
        // 的 NSWindow 带进跨线程闭包。
        let finish: @Sendable (Notification) -> Void = { [weak self] _ in
            MainActor.assumeIsolated { self?.sheetDidDismiss() }
        }
        sheetObservers.append(center.addObserver(forName: NSWindow.didEndSheetNotification,
                                                 object: sheet, queue: .main, using: finish))
        // sheet 所在的窗口被直接关掉时不会有 didEndSheet。
        sheetObservers.append(center.addObserver(forName: NSWindow.willCloseNotification,
                                                 object: sheet, queue: .main, using: finish))
        // SwiftUI 偶尔会用自己的方式拆 sheet，通知没到也不能把弹窗丢了：
        // 稍后确认没有 sheet 了就直接补一次。
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.8) { [weak self] in
            MainActor.assumeIsolated {
                guard let self, self.pendingShow, self.activeSheet() == nil else { return }
                self.clearSheetObservers()
                self.pendingShow = false
                self.presentNow(activating: self.pendingActivate)
            }
        }
    }

    private func clearSheetObservers() {
        for token in sheetObservers { NotificationCenter.default.removeObserver(token) }
        sheetObservers.removeAll()
    }

    /// 两个 sheet 通知共用的收尾：先拆观察器，再把攒下的弹窗请求补上。
    private func sheetDidDismiss() {
        clearSheetObservers()
        guard pendingShow else { return }
        pendingShow = false
        // 让 SwiftUI 先把 sheet 拆干净、主窗口重新成为 key，
        // 再把面板浮上来，避免又被窗口重排压回去。
        DispatchQueue.main.async { [weak self] in
            MainActor.assumeIsolated {
                guard let self, self.store != nil else { return }
                self.presentNow(activating: self.pendingActivate)
            }
        }
    }

    public func hide() {
        pendingShow = false
        clearSheetObservers()
        stopAutoHideTimer()
        removeKeyMonitor()
        guard let panel, panel.isVisible else { return }
        NSAnimationContext.runAnimationGroup({ ctx in
            ctx.duration = 0.15
            panel.animator().alphaValue = 0
        }, completionHandler: {
            MainActor.assumeIsolated {
                panel.orderOut(nil)
                panel.alphaValue = 1
            }
        })
    }

    // MARK: - 面板构建

    private func showPanel(activating: Bool) {
        guard let store else { return }
        let panel = self.panel ?? makePanel(store: store)
        self.panel = panel

        if panel.isVisible {
            panel.orderFrontRegardless()
        } else {
            var frame = panel.frame
            if let saved = Self.savedSize() { frame.size = saved }
            panel.setContentSize(frame.size)
            let target = targetOrigin(for: frame.size)
            frame.origin = NSPoint(x: target.x, y: target.y - 12)
            panel.setFrame(frame, display: false)
            panel.alphaValue = 0
            panel.orderFrontRegardless()
            NSAnimationContext.runAnimationGroup { ctx in
                ctx.duration = 0.2
                ctx.timingFunction = CAMediaTimingFunction(name: .easeOut)
                panel.animator().alphaValue = 1
                var end = frame
                end.origin = target
                panel.animator().setFrame(end, display: true)
            }
        }

        // 无论是否把应用切到前台，面板都要先成为 key window：
        // 否则第一次点击会被系统拿去做窗口激活，按钮看起来「点了没反应」。
        panel.makeKeyAndOrderFront(nil)
        if activating {
            NSApp.activate(ignoringOtherApps: true)
        }
        installKeyMonitor()
        // 刚收完 sheet / 刚切回本应用时，窗口服务器还会再排一次序；
        // 下一轮 runloop 再置顶一次，保证浮窗真的在最上面。
        DispatchQueue.main.async { [weak self] in
            guard let panel = self?.panel, panel.isVisible else { return }
            panel.orderFrontRegardless()
        }
    }

    private func makePanel(store: DownloadStore) -> DownloadPopupPanel {
        let rect = NSRect(x: 0, y: 0,
                          width: DownloadPopupView.width,
                          height: DownloadPopupView.height)
        let panel = DownloadPopupPanel(contentRect: rect,
                                       styleMask: [.borderless, .nonactivatingPanel, .resizable],
                                       backing: .buffered,
                                       defer: false)
        panel.minSize = NSSize(width: DownloadPopupView.minWidth,
                               height: DownloadPopupView.minHeight)
        panel.isFloatingPanel = true
        panel.level = .floating
        // 全屏浏览器里也要浮得出来：canJoinAllSpaces + fullScreenAuxiliary。
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .ignoresCycle]
        // 窗口本身保留透明通道，只为让 16pt 圆角外侧能干净地透出桌面（否则会
        // 出现方形黑角）。真正的内容底板由 `PopupSurface` 画成实心底色，
        // 因此视觉上完全不透明，不会有「毛玻璃透出背景」的效果。
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = true
        // 背景拖动会让内容区的点击和拖拽和窗口移动抢事件；
        // 只保留标题栏上的专用拖拽区（DownloadPopupView 的 header）。
        panel.isMovableByWindowBackground = false
        panel.hidesOnDeactivate = false
        panel.isReleasedWhenClosed = false
        panel.isExcludedFromWindowsMenu = true
        panel.animationBehavior = .none
        panel.delegate = self

        let root = DownloadPopupView(focus: focus,
                                     onClose: { [weak self] in self?.hide() },
                                     onOpenMain: { [weak self] in self?.openMainWindow() })
            .environment(store)
            .environmentObject(MDMThemeStore.shared)
        let host = FirstMouseHostingView(rootView: root)
        host.frame = rect
        host.autoresizingMask = [.width, .height]
        panel.contentView = host
        return panel
    }

    // MARK: - 位置

    private func targetOrigin(for size: CGSize) -> NSPoint {
        if let saved = UserDefaults.standard.string(forKey: PrefKey.origin) {
            let parts = saved.split(separator: ",").compactMap { Double($0) }
            if parts.count == 2 {
                let p = NSPoint(x: parts[0], y: parts[1])
                // 显示器布局变了就退回默认位置，别把窗口丢到不存在的屏幕上。
                if NSScreen.screens.contains(where: {
                    $0.visibleFrame.insetBy(dx: -60, dy: -60).contains(p)
                }) {
                    return p
                }
            }
        }
        // 优先跟随鼠标所在屏幕（用户刚在哪个屏幕点的下载）。
        let screen = NSScreen.screens.first { $0.frame.contains(NSEvent.mouseLocation) }
            ?? NSScreen.main
        let visible = screen?.visibleFrame
            ?? NSRect(x: 0, y: 0, width: 1440, height: 900)
        return NSPoint(x: visible.maxX - size.width - 20,
                       y: visible.minY + 20)
    }

    public func windowDidMove(_ notification: Notification) {
        guard let panel, panel.isVisible else { return }
        var origin = panel.frame.origin
        // 贴边吸附：离屏幕可视边缘 24pt 以内就对齐，避免半悬空。
        if let visible = (panel.screen ?? NSScreen.main)?.visibleFrame {
            let threshold: CGFloat = 24
            if abs(origin.x - visible.minX) < threshold { origin.x = visible.minX }
            if abs(origin.x + panel.frame.width - visible.maxX) < threshold {
                origin.x = visible.maxX - panel.frame.width
            }
            if abs(origin.y - visible.minY) < threshold { origin.y = visible.minY }
            if abs(origin.y + panel.frame.height - visible.maxY) < threshold {
                origin.y = visible.maxY - panel.frame.height
            }
        }
        if abs(origin.x - panel.frame.origin.x) > 0.5 || abs(origin.y - panel.frame.origin.y) > 0.5 {
            panel.setFrameOrigin(origin)
        }
        UserDefaults.standard.set("\(origin.x),\(origin.y)", forKey: PrefKey.origin)
    }

    public func windowDidResize(_ notification: Notification) {
        guard let panel, panel.isVisible else { return }
        let size = panel.frame.size
        UserDefaults.standard.set("\(size.width),\(size.height)", forKey: PrefKey.size)
    }

    static func savedSize() -> NSSize? {
        guard let raw = UserDefaults.standard.string(forKey: PrefKey.size) else { return nil }
        let parts = raw.split(separator: ",").compactMap { Double($0) }
        guard parts.count == 2 else { return nil }
        return NSSize(width: parts[0], height: parts[1])
    }

    /// 空格键：暂停 / 继续小窗当前展示的任务。
    private func toggleFocusedTask() {
        guard let store else { return }
        // Only the task this panel is showing (or an active one it owns) may be
        // toggled. Never fall back to "the last task in the list": typing a
        // space while the main window's search field has focus must not pause
        // an unrelated download.
        guard let task = focusedTask(in: store) else { return }
        switch task.state {
        case .active, .pending: store.pause(task.id)
        case .paused, .error:   store.resume(task.id)
        case .completed, .removed: break
        }
    }

    /// The task this panel is showing. When the panel was opened for a specific
    /// task that has since been deleted, report nil instead of silently acting
    /// on an unrelated download; only an unset focus falls back to the first
    /// active task.
    private func focusedTask(in store: DownloadStore) -> DownloadTask? {
        if let id = focus.taskID {
            return store.tasks.first { $0.id == id }
        }
        return store.tasks.first { $0.state == .active }
    }

    // MARK: - 主窗口

    private func openMainWindow() {
        // 只收起小窗还不够：主窗口被用户关掉后 SwiftUI 可能已经把它释放，
        // 这时小窗再一收，应用就成了「没有窗口」的状态并直接退出。
        // AppDelegate.showMainWindow 会按固定 id 查找窗口，找不到时用
        // 捕获的 openWindow 动作真正重建它，因此这里不再预先 beep 放弃。
        hide()
        guard let delegate = NSApp.delegate as? AppDelegate else {
            NSSound.beep()
            return
        }
        delegate.showMainWindow()
    }

    // MARK: - Esc 收起

    /// The popup's shortcuts are local to the popup itself. Being merely visible
    /// is not enough: with the panel floating over the main window, swallowing
    /// Space/Return/⌘W globally broke text fields, sheets and window controls.
    private func shouldHandleKey(_ event: NSEvent) -> Bool {
        guard let panel, panel.isVisible, panel.isKeyWindow,
              NSApp.keyWindow === panel, event.window === panel else { return false }
        guard NSApp.mainWindow?.attachedSheet == nil,
              !NSApp.windows.contains(where: { $0.isSheet && $0.isVisible }) else { return false }
        // Let text fields inside the popup keep Space and Return (and let the
        // input method consume Esc while composing).
        if let responder = panel.firstResponder,
           responder is NSTextInputClient || responder is NSTextField || responder is NSTextView {
            return false
        }
        return true
    }

    private func installKeyMonitor() {
        guard keyMonitor == nil else { return }
        keyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
            guard let self, self.shouldHandleKey(event) else { return event }
            let cmd = event.modifierFlags.contains(.command)
            switch event.keyCode {
            case 53:                                    // Esc
                MainActor.assumeIsolated { self.hide() }
                return nil
            case 49 where !cmd:                         // Space：暂停/继续当前任务
                MainActor.assumeIsolated { self.toggleFocusedTask() }
                return nil
            case 36 where !cmd:                         // Return：打开主窗口
                MainActor.assumeIsolated { self.openMainWindow() }
                return nil
            case 13 where cmd:                          // ⌘W：收起小窗
                MainActor.assumeIsolated { self.hide() }
                return nil
            default:
                return event
            }
        }
    }

    private func removeKeyMonitor() {
        if let keyMonitor { NSEvent.removeMonitor(keyMonitor) }
        keyMonitor = nil
    }

    // MARK: - 完成后自动收起

    private func startAutoHideTimer() {
        guard Self.autoHidesWhenIdle else { return }
        stopAutoHideTimer()
        idleTicks = 0
        autoHideTimer = Timer.scheduledTimer(withTimeInterval: 1, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.tick() }
        }
    }

    private func stopAutoHideTimer() {
        autoHideTimer?.invalidate()
        autoHideTimer = nil
    }

    private func tick() {
        guard autoHideArmed, let store, panel?.isVisible == true else { return }
        let busy = store.tasks.contains { $0.state == .active || $0.state == .pending }
        if busy {
            idleTicks = 0
            return
        }
        idleTicks += 1
        // 留 4 秒让用户看到「已完成 / 失败」，再收起，避免闪一下就消失。
        if idleTicks >= 4 { hide() }
    }
}
