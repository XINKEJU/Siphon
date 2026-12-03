import AppKit

/// Opens the right extension page / folder for a browser and puts the loadable
/// extension path on the clipboard, so loading an unpacked extension is three
/// clicks instead of a copy-paste hunt.
public enum BrowserExtensionLauncher {

    /// Bring `browser` to the front on its extension page, and copy the folder
    /// the user should select into the file picker.
    @discardableResult
    public static func openExtensionsPage(for browser: NativeMessagingHostInstaller.Browser) -> String {
        let folder = browser.family == .chromium
            ? NativeMessagingHostInstaller.chromiumExtensionFolder
            : NativeMessagingHostInstaller.firefoxExtensionFolder
        copyToPasteboard(folder.path)

        guard let appPath = browser.appPath else {
            reveal(folder)
            return "未找到 \(browser.name).app，已打开扩展目录。"
        }

        let task = Process()
        task.executableURL = URL(fileURLWithPath: "/usr/bin/open")
        if browser.family == .firefox {
            task.arguments = ["-a", appPath, browser.extensionsPage]
        } else {
            task.arguments = ["-a", appPath, browser.extensionsPage]
        }
        do {
            try task.run()
            task.waitUntilExit()
        } catch {
            let configuration = NSWorkspace.OpenConfiguration()
            configuration.arguments = [browser.extensionsPage]
            NSWorkspace.shared.openApplication(
                at: URL(fileURLWithPath: appPath), configuration: configuration)
        }
        return "已打开 \(browser.name) 的扩展页，扩展目录路径已复制。"
    }

    public static func reveal(_ url: URL) {
        if FileManager.default.fileExists(atPath: url.path) {
            NSWorkspace.shared.activateFileViewerSelecting([url])
        } else {
            NSWorkspace.shared.open(url.deletingLastPathComponent())
        }
    }

    public static func open(_ url: URL) {
        NSWorkspace.shared.open(url)
    }

    public static func copyToPasteboard(_ value: String) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(value, forType: .string)
    }
}
