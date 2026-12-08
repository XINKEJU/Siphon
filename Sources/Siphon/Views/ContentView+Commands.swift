import SwiftUI
import AppKit

extension ContentView {
    /// Dispatch a palette action to existing stores/sheets. Keeping the switch
    /// here prevents the palette from growing a second copy of app logic.
    func runCommand(_ id: String) {
        switch id {
        case "add": showingAdd = true
        case "grabber": showingLinkGrabber = true
        case "startAll": store.resumeAll()
        case "pauseAll": store.pauseAll()
        case "removeCompleted": store.removeCompleted()
        case "find": showingFind = true
        case "settings": SettingsWindow.open()
        case "shortcuts": showingShortcuts = true
        case "recent": showingRecent = true
        case "toggleSidebar": showSidebar.toggle()
        default: break
        }
    }
}
