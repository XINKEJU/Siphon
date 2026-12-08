import AppKit

/// Opening the Settings scene from code.
///
/// `showSettingsWindow:` is answered by the responder chain and can return
/// `true` without actually bringing the Settings scene up — an app that also
/// owns a plain `Window` scene (Siphon's main window) exhibits this on
/// macOS 14+, and the legacy `showPreferencesWindow:` behaves the same way.
/// Trusting its return value therefore swallowed `siphon://settings` and the
/// menu-bar panel silently.
///
/// The Settings menu item SwiftUI installs *is* wired to the scene and always
/// works when performed, so that path comes first; the responder selectors are
/// kept only as a fallback for the case where the item is missing (localized
/// away, or the app menu was rebuilt by hand).
enum SettingsWindow {
    private static let titles = ["设置…", "设置...", "Settings…", "Settings...",
                                 "偏好设置…", "偏好设置...", "Preferences…", "Preferences..."]

    @discardableResult
    static func open() -> Bool {
        NSApp.activate(ignoringOtherApps: true)
        if performMenuItem() { return true }
        if NSApp.sendAction(Selector(("showSettingsWindow:")), to: nil, from: nil) { return true }
        return NSApp.sendAction(Selector(("showPreferencesWindow:")), to: nil, from: nil)
    }

    /// Activates the app menu's Settings item, the only entry point that is
    /// bound to the scene rather than to the responder chain.
    private static func performMenuItem() -> Bool {
        guard let appMenu = NSApp.mainMenu?.items.first?.submenu,
              let index = appMenu.items.firstIndex(where: { titles.contains($0.title) })
        else { return false }
        // A disabled item means the scene is already up; treat that as success.
        let item = appMenu.items[index]
        guard item.isEnabled else { return true }
        appMenu.performActionForItem(at: index)
        return true
    }
}
