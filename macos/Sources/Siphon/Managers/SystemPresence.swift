import AppKit
import SwiftUI
import UserNotifications

import AppKit
import SwiftUI
import UserNotifications

/// macOS-level presence for downloads: a menu-bar item with live progress,
/// a Dock progress tile, and completion/error banners with real actions.
/// Motrix/Persepolis keep the app reachable from the tray; Siphon mirrors that
/// with native AppKit and adds the pieces those ports miss on macOS (Dock
/// progress, Finder-aware notifications, Services).
@MainActor
public final class SystemPresence: NSObject, UNUserNotificationCenterDelegate, NSMenuDelegate {
    public static let shared = SystemPresence()

    var statusItem: NSStatusItem?
    var statusMenu: NSMenu?
    var panelPopover: NSPopover?
    weak var store: DownloadStore?
    var notificationsAuthorized = false
    var lastNotification: Date = .distantPast
    var pendingClipboardURL: URL?
    /// Completions that arrived within the grouping window. MDM shows one
    /// "Downloads complete" banner for a group of downloads that finish
    /// together, instead of one banner per file.
    var pendingCompletions: [DownloadTask] = []
    var completionFlushTask: Task<Void, Never>?
    var statusHeaderItem: NSMenuItem?
    var pauseItem: NSMenuItem?
    var resumeItem: NSMenuItem?

    enum Category {
        static let clipboard = "CLIPBOARD_DOWNLOAD"
        static let completed = "TASK_COMPLETED"
        static let groupCompleted = "GROUP_COMPLETED"
        static let failed = "TASK_FAILED"
        /// 纯信息通知（网络暂停等）：没有可执行动作，避免行动按钮点了没反应。
        static let notice = "SIPHON_NOTICE"
    }

    enum ActionID {
        static let clipboardDownload = "CLIPBOARD_DOWNLOAD_ACTION"
        static let reveal = "TASK_REVEAL"
        static let open = "TASK_OPEN"
        static let retry = "TASK_RETRY"
        static let revealGroup = "GROUP_REVEAL"
    }

    enum InfoKey {
        static let taskID = "taskID"
        static let taskIDs = "taskIDs"
        static let path = "path"
        static let paths = "paths"
        static let url = "url"
    }

    private override init() { super.init() }

    public func configure(store: DownloadStore) {
        self.store = store
        installStatusItem()
        DockPresence.shared.clear()
        requestNotificationPermission()
    }

}

extension Notification.Name {
    /// 菜单栏 / Dock 菜单里「新建下载…」需要把 SwiftUI 的 sheet 翻出来。
    /// 直接持有 `@State` 绑定做不到，交给通知解耦。
    public static let siphonOpenAddSheet = Notification.Name("Siphon.openAddSheet")
}
