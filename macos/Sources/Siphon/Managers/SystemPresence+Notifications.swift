import AppKit
import SwiftUI
import UserNotifications

extension SystemPresence {

    // MARK: - notifications

    func registerCategories() {
        let clipboardDownload = UNNotificationAction(
            identifier: ActionID.clipboardDownload, title: "立即下载", options: [.foreground])
        let clipboardCategory = UNNotificationCategory(
            identifier: Category.clipboard, actions: [clipboardDownload],
            intentIdentifiers: [], options: [])

        // 完成通知的两个动作都直接作用在文件上：下载完还要先切回 App、
        // 再去列表里找那一条，是桌面下载器最没必要的两步。
        let reveal = UNNotificationAction(
            identifier: ActionID.reveal, title: "在访达中显示", options: [])
        let open = UNNotificationAction(
            identifier: ActionID.open, title: "打开文件", options: [.foreground])
        let completedCategory = UNNotificationCategory(
            identifier: Category.completed, actions: [reveal, open],
            intentIdentifiers: [], options: [])

        // 一组任务同时完成时只弹一条横幅；动作一次性在访达里定位全部文件。
        let revealGroup = UNNotificationAction(
            identifier: ActionID.revealGroup, title: "在访达中显示全部", options: [])
        let groupCategory = UNNotificationCategory(
            identifier: Category.groupCompleted, actions: [revealGroup],
            intentIdentifiers: [], options: [])

        let retry = UNNotificationAction(
            identifier: ActionID.retry, title: "重试", options: [.foreground])
        let failedCategory = UNNotificationCategory(
            identifier: Category.failed, actions: [reveal, retry],
            intentIdentifiers: [], options: [])

        let noticeCategory = UNNotificationCategory(
            identifier: Category.notice, actions: [],
            intentIdentifiers: [], options: [])

        UNUserNotificationCenter.current().setNotificationCategories(
            [clipboardCategory, completedCategory, groupCategory, failedCategory, noticeCategory])
    }

    func requestNotificationPermission() {
        // `swift run` has no bundle identifier; UNUserNotificationCenter silently
        // ignores requests without one, so only ask in a real .app bundle.
        guard Bundle.main.bundleIdentifier != nil else { return }
        let center = UNUserNotificationCenter.current()
        center.delegate = self
        center.requestAuthorization(options: [.alert, .sound]) { [weak self] granted, _ in
            Task { @MainActor in
                self?.notificationsAuthorized = granted
                if granted { self?.registerCategories() }
            }
        }
    }

    /// Completion banners are grouped: files that finish within a short window
    /// produce one "下载完成" notification (MDM `finish.rs`). Failures stay
    /// per-task, throttled to one per second so a burst cannot spam the user.
    public func taskStateChanged(_ task: DownloadTask) {
        guard notificationsAuthorized, notificationsEnabled else { return }
        switch task.state {
        case .completed:
            pendingCompletions.append(task)
            completionFlushTask?.cancel()
            completionFlushTask = Task { [weak self] in
                try? await Task.sleep(nanoseconds: 1_200_000_000)
                guard !Task.isCancelled else { return }
                self?.flushPendingCompletions()
            }
        case .error:
            let now = Date()
            guard now.timeIntervalSince(lastNotification) >= 1 else { return }
            lastNotification = now
            deliverFailure(task)
        default:
            return
        }
    }

    func flushPendingCompletions() {
        completionFlushTask = nil
        let tasks = pendingCompletions
        pendingCompletions.removeAll()
        guard notificationsAuthorized, notificationsEnabled, !tasks.isEmpty else { return }

        if tasks.count == 1, let task = tasks.first {
            let content = UNMutableNotificationContent()
            content.sound = .default
            content.categoryIdentifier = Category.completed
            content.userInfo = [
                InfoKey.taskID: task.id.uuidString,
                InfoKey.path: task.destination.path,
                InfoKey.url: task.source.absoluteString
            ]
            content.title = "下载完成"
            let size = task.progress.totalBytes > 0
                ? " · \(Formatting.bytes(task.progress.totalBytes))" : ""
            content.body = task.name + size
            UNUserNotificationCenter.current().add(UNNotificationRequest(
                identifier: task.id.uuidString, content: content, trigger: nil))
            return
        }

        let total = tasks.reduce(Int64(0)) { $0 + $1.progress.totalBytes }
        let content = UNMutableNotificationContent()
        content.sound = .default
        content.categoryIdentifier = Category.groupCompleted
        content.title = "下载完成"
        content.body = "\(tasks.count) 个文件已完成"
            + (total > 0 ? " · \(Formatting.bytes(total))" : "")
        content.userInfo = [
            InfoKey.paths: tasks.map { $0.destination.path },
            InfoKey.taskIDs: tasks.map { $0.id.uuidString }
        ]
        UNUserNotificationCenter.current().add(UNNotificationRequest(
            identifier: "group-\(UUID().uuidString)", content: content, trigger: nil))
    }

    func deliverFailure(_ task: DownloadTask) {
        let content = UNMutableNotificationContent()
        content.sound = .default
        content.categoryIdentifier = Category.failed
        content.userInfo = [
            InfoKey.taskID: task.id.uuidString,
            InfoKey.path: task.destination.path,
            InfoKey.url: task.source.absoluteString
        ]
        content.title = "下载失败"
        content.body = "\(task.name)\n\(task.errorDescription ?? "未知错误")"
        UNUserNotificationCenter.current().add(UNNotificationRequest(
            identifier: task.id.uuidString, content: content, trigger: nil))
    }

    nonisolated public func userNotificationCenter(
        _ center: UNUserNotificationCenter,
        willPresent notification: UNNotification,
        withCompletionHandler completionHandler: @escaping (UNNotificationPresentationOptions) -> Void
    ) {
        completionHandler([.banner, .sound])
    }

    nonisolated public func userNotificationCenter(
        _ center: UNUserNotificationCenter,
        didReceive response: UNNotificationResponse,
        withCompletionHandler completionHandler: @escaping () -> Void
    ) {
        let actionId = response.actionIdentifier
        let info = response.notification.request.content.userInfo
        let path = info[InfoKey.path] as? String
        let fileURL = path.map { URL(fileURLWithPath: $0) }
        let taskID = (info[InfoKey.taskID] as? String).flatMap(UUID.init(uuidString:))

        switch actionId {
        case ActionID.reveal:
            if let fileURL, FileManager.default.fileExists(atPath: fileURL.path) {
                NSWorkspace.shared.activateFileViewerSelecting([fileURL])
            }
        case ActionID.open:
            if let fileURL, FileManager.default.fileExists(atPath: fileURL.path) {
                NSWorkspace.shared.open(fileURL)
            }
        case ActionID.retry:
            Task { @MainActor in
                if let taskID { store?.resume(taskID) }
                showMainWindow()
            }
        case ActionID.revealGroup:
            if let paths = info[InfoKey.paths] as? [String] {
                let urls = paths.map { URL(fileURLWithPath: $0) }
                    .filter { FileManager.default.fileExists(atPath: $0.path) }
                if !urls.isEmpty { NSWorkspace.shared.activateFileViewerSelecting(urls) }
            }
        case ActionID.clipboardDownload:
            if let urlString = info[InfoKey.url] as? String,
               let url = URL(string: urlString) {
                Task { @MainActor in
                    store?.add(urlString: url.absoluteString)
                    showMainWindow()
                }
            }
        default:
            // 点击横幅：完成的任务直接在访达里定位文件（Motrix/gopeed 的做法），
            // 文件已被移走再退回主窗口，避免点开一片空白。分组横幅没有单一
            // 文件，选中组内第一项后聚焦主窗口。
            Task { @MainActor in
                if let fileURL, FileManager.default.fileExists(atPath: fileURL.path) {
                    NSWorkspace.shared.activateFileViewerSelecting([fileURL])
                } else {
                    if let taskID { store?.selectedTaskIDs = [taskID] }
                    if let ids = info[InfoKey.taskIDs] as? [String],
                       let first = ids.first, let uuid = UUID(uuidString: first) {
                        store?.selectedTaskIDs = [uuid]
                    }
                    showMainWindow()
                }
            }
        }
        completionHandler()
    }
}
