import Foundation
#if canImport(AppKit)
import AppKit
#endif

import Foundation
#if canImport(AppKit)
import AppKit
#endif

/// Installs the Siphon Native Messaging host manifest and prepares a stable
/// folder the user can load as an unpacked extension.
///
/// Why not a silent install? Chrome 44 removed the ability to install a local
/// CRX through `External Extensions` on macOS (the store signature is required),
/// and Firefox refuses unsigned add-ons on release builds. Every "one-click"
/// path that writes `external_crx` therefore ends in an extension that never
/// appears. What still works on every free browser is the developer route:
/// load the unpacked folder once. This type makes that route as short as
/// possible — native host written, folder copied somewhere stable, path on the
/// clipboard, extension page opened.
public enum NativeMessagingHostInstaller {
    public static let hostName = "com.xinkeju.siphon"
    public static let extensionIDKey = "Siphon.extensionID"
    public static let firefoxExtensionID = "siphon-connector@inkeju.com"

    /// Chromium ID pinned by the `key` in `manifest.json`. A fixed ID lets the
    /// gateway whitelist it up front.
    public static let chromiumExtensionID = "miekohmodiedgbojhghdcjpoejfgjonl"

    /// Version to advertise when the bundled manifest cannot be read.
    public static let extensionVersionFallback = "0.5.1"

    public enum Family: String, Sendable {
        case chromium
        case firefox
    }

    /// One browser Siphon can hand downloads to.
    public struct Browser: Identifiable, Sendable {
        public let id: String
        /// Also the key used by `BrowserCaptureRules.seen()`.
        public let name: String
        public let family: Family
        public let appNames: [String]
        public let bundleID: String?
        public let hostFolder: String
        /// Page the user has to open to load the extension.
        public let extensionsPage: String
        public let installed: Bool

        /// The app records a connection under the name derived from the UA,
        /// which folds Chrome variants together and all Firefox forks into
        /// "Firefox". Status rows must look up that key, not the vendor name.
        public var seenKey: String {
            switch id {
            case "chrome", "chrome-beta", "chrome-canary", "chromium":
                return "Google Chrome"
            case "firefox", "zen", "librewolf", "waterfox":
                return "Firefox"
            default:
                return name
            }
        }

        /// Absolute path of the .app when it exists, so the launcher never has
        /// to guess which copy of Chrome is running.
        public var appPath: String? {
            let fm = FileManager.default
            for name in appNames {
                for root in ["/Applications", NSHomeDirectory() + "/Applications"] {
                    let path = "\(root)/\(name).app"
                    if fm.fileExists(atPath: path) { return path }
                }
            }
            #if canImport(AppKit)
            if let bundleID,
               let url = NSWorkspace.shared.urlForApplication(withBundleIdentifier: bundleID) {
                return url.path
            }
            #endif
            return nil
        }
    }

    public struct InstallError: LocalizedError {
        let message: String
        public var errorDescription: String? { message }
    }

    struct Vendor {
        let id: String
        let name: String
        let appNames: [String]
        let bundleID: String?
        let hostFolder: String
        let extensionsPage: String
        let family: Family
    }

    /// The bundled CRX and the gateway whitelist must agree, so the pinned ID is
    /// authoritative. Older builds stored a hand-copied ID here; it is ignored.
    public static var extensionID: String { chromiumExtensionID }

    /// The ID last written into a native-messaging manifest. Diagnostic only:
    /// the pinned ID above always wins for the whitelist, but this is the
    /// read-side consumer of `Siphon.extensionID` (which used to be write-only).
    /// The `/ping` security test also relies on this key never being rebound by
    /// a forged Origin header.
    public static var lastInstalledExtensionID: String? {
        UserDefaults.standard.string(forKey: extensionIDKey)
    }

    // MARK: - browsers

    /// Every supported free browser, installed or not.
    public static func browsers() -> [Browser] {
        let fm = FileManager.default
        let home = fm.homeDirectoryForCurrentUser
        return vendors().map { vendor in
            let appInstalled = vendor.appNames.contains { name in
                ["/Applications/\(name).app",
                 home.appendingPathComponent("Applications/\(name).app").path]
                    .contains { fm.fileExists(atPath: $0) }
            }
            #if canImport(AppKit)
            let registered = vendor.bundleID.flatMap {
                NSWorkspace.shared.urlForApplication(withBundleIdentifier: $0)
            } != nil
            #else
            let registered = false
            #endif
            return Browser(
                id: vendor.id,
                name: vendor.name,
                family: vendor.family,
                appNames: vendor.appNames,
                bundleID: vendor.bundleID,
                hostFolder: vendor.hostFolder,
                extensionsPage: vendor.extensionsPage,
                installed: appInstalled || registered)
        }
    }

    public static func installedBrowsers() -> [Browser] {
        browsers().filter(\.installed)
    }

}
