import SwiftUI

/// The sidebar groups in the settings window. Kept as an enum so the order and
/// titles live in one place instead of being repeated in the view.
enum SettingsGroup: String, CaseIterable, Identifiable {
    case basics, browser, network, performance, advanced

    var id: String { rawValue }

    var title: String {
        switch self {
        case .basics: return "基础"
        case .browser: return "浏览器"
        case .network: return "网络"
        case .performance: return "性能与调度"
        case .advanced: return "高级"
        }
    }
}

/// One row in the settings sidebar.
///
/// Siphon used to expose two unrelated preference windows: the macOS Settings
/// scene (7 tabs) and an MDM-style 「选项」 sheet (13 pages). They split the
/// same `UserDefaults` and neither could configure the app on its own. This
/// enum is the single list both halves collapsed into, so ⌘, and the sidebar
/// always land on the same window and every preference has exactly one home.
enum SettingsSection: String, CaseIterable, Identifiable {
    case general, saveTo, fileTypes, downloads, sounds, regional
    case browserExtension, sitesLogins
    case connection, proxySocks, remote
    case speed, queues
    case accounts, archives, integration, gateway, about

    var id: String { rawValue }

    var title: String {
        switch self {
        case .general: return "通用"
        case .saveTo: return "保存与分类"
        case .fileTypes: return "文件类型"
        case .downloads: return "下载"
        case .sounds: return "声音"
        case .regional: return "语言与外观"
        case .browserExtension: return "浏览器扩展"
        case .sitesLogins: return "站点与登录"
        case .connection: return "连接"
        case .proxySocks: return "代理"
        case .remote: return "远程访问"
        case .speed: return "速度"
        case .queues: return "队列"
        case .accounts: return "账户"
        case .archives: return "压缩与归档"
        case .integration: return "系统集成"
        case .gateway: return "协议网关"
        case .about: return "关于"
        }
    }

    var symbol: String {
        switch self {
        case .general: return "gearshape"
        case .saveTo: return "folder"
        case .fileTypes: return "doc.on.doc"
        case .downloads: return "arrow.down.circle"
        case .sounds: return "speaker.wave.2"
        case .regional: return "globe"
        case .browserExtension: return "puzzlepiece.extension"
        case .sitesLogins: return "person.badge.key"
        case .connection: return "bolt.horizontal"
        case .proxySocks: return "network.badge.shield.half.filled"
        case .remote: return "antenna.radiowaves.left.and.right"
        case .speed: return "speedometer"
        case .queues: return "list.bullet.rectangle"
        case .accounts: return "person.crop.circle"
        case .archives: return "archivebox"
        case .integration: return "link"
        case .gateway: return "point.3.connected.trianglepath.dotted"
        case .about: return "info.circle"
        }
    }

    var group: SettingsGroup {
        switch self {
        case .general, .saveTo, .fileTypes, .downloads, .sounds, .regional:
            return .basics
        case .browserExtension, .sitesLogins:
            return .browser
        case .connection, .proxySocks, .remote:
            return .network
        case .speed, .queues:
            return .performance
        case .accounts, .archives, .integration, .gateway, .about:
            return .advanced
        }
    }

    /// 简洁模式只露出日常要改的页；其余页面仍在高级模式里，功能不变。
    var isEveryday: Bool {
        switch self {
        case .general, .saveTo, .downloads, .sounds, .regional, .browserExtension:
            return true
        default:
            return false
        }
    }

    /// MDM pages draw their own cards and need an outer ScrollView. The
    /// macOS-native pages are `Form`s, which scroll themselves.
    var usesCardLayout: Bool {
        !Self.nativePages.contains(self)
    }

    private static let nativePages: Set<SettingsSection> = [
        .general, .browserExtension, .speed, .queues, .integration, .gateway, .about,
    ]

    static func sections(in group: SettingsGroup, everydayOnly: Bool) -> [SettingsSection] {
        allCases.filter { $0.group == group && (!everydayOnly || $0.isEveryday) }
    }
}
