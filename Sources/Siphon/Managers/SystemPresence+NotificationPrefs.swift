import AppKit
import SwiftUI
import UserNotifications

extension SystemPresence {

    // MARK: - 通知偏好

    var notificationsEnabled: Bool {
        PresenceDefaults.bool("Siphon.notificationsEnabled", default: true)
    }

    /// Show a plain banner (network paused, clipboard, …) outside the per-task flow.
    public func showNotice(title: String, body: String) {
        guard notificationsAuthorized, notificationsEnabled else { return }
        let content = UNMutableNotificationContent()
        content.title = title
        content.body = body
        content.sound = .default
        content.categoryIdentifier = Category.notice
        UNUserNotificationCenter.current().add(UNNotificationRequest(
            identifier: "notice-\(UUID().uuidString)", content: content, trigger: nil))
    }

    // MARK: - clipboard detection notification

    /// Show a notification offering to download the clipboard URL.
    public func showClipboardNotification(url: URL, filename: String?) {
        guard notificationsAuthorized, notificationsEnabled else { return }

        pendingClipboardURL = url
        let content = UNMutableNotificationContent()
        content.title = "检测到下载链接"
        content.body = filename ?? url.absoluteString
        content.categoryIdentifier = Category.clipboard
        content.sound = .default
        content.userInfo = [InfoKey.url: url.absoluteString]

        let request = UNNotificationRequest(
            identifier: "clipboard-\(UUID().uuidString)",
            content: content,
            trigger: nil
        )
        UNUserNotificationCenter.current().add(request)
    }

}
