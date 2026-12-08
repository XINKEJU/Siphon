import AppKit

/// Opening the Settings scene from code.
///
/// `showSettingsWindow:` is only answered while the app's responder chain has a
/// Settings scene handler. On macOS 14 an app that also owns a plain `Window`
/// scene (Siphon's main window) returns `false` for both `showSettingsWindow:`
/// and the legacy `showPreferencesWindow:`, so `siphon://settings` and the
/// menu-bar panel both used to do nothing. The Settings menu item SwiftUI
/// installs *is* wired to the scene, so activating that item is the reliable
/// path — and it keeps ⌘, and this call on the same code path.
enum SettingsWindow {
    static func open() {
        NSApp.activate(ignoringOtherApps: true)
        if NSApp.sendAction(Selector(("showSettingsWindow:")), to: nil, from: nil) { return }
        if NSApp.sendAction(Selector(("showPreferencesWindow:")), to: nil, from: nil) { return }
        guard let appMenu = NSApp.mainMenu?.items.first?.submenu else { return }
        let titles = ["设置…", "设置...", "Settings…", "Settings...",
                      "偏好设置…", "偏好设置...", "Preferences…", "Preferences..."]
        guard let index = appMenu.items.firstIndex(where: { titles.contains($0.title) })
        else { return }
        appMenu.performActionForItem(at: index)
    }
}
