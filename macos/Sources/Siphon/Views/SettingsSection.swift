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

    /// One line under the pane title explaining what the page is for.
    ///
    /// It lives here, not in the page body, so every page grows the same
    /// header block and no page can drift into a different layout rhythm.
    var subtitle: String {
        switch self {
        case .general: return MDMI18n.t("下载位置、后台运行、文件处理、系统集成与自动化。")
        case .saveTo: return MDMI18n.t("按文件类型把下载自动放进不同文件夹，只影响新下载。")
        case .fileTypes: return MDMI18n.t("这里决定哪些下载会自动交给 Siphon，改动立即生效。")
        case .downloads: return MDMI18n.t("进度窗口、完成动作与新建下载的默认行为。")
        case .sounds: return MDMI18n.t("下载完成或失败时，可以用系统通知或提示音提醒你。")
        case .regional: return MDMI18n.t("选择界面语言、配色主题和显示大小。")
        case .browserExtension: return MDMI18n.t("连接状态、接管范围与接管的浏览器。")
        case .sitesLogins: return MDMI18n.t("管理剪贴板链接、视频解析与站点规则。")
        case .connection: return MDMI18n.t("默认连接数、按主机的例外、超时与重试。")
        case .proxySocks: return MDMI18n.t("设置下载时使用的网络代理。")
        case .remote: return MDMI18n.t("让 Siphon 接收来自浏览器或自动化工具的任务。")
        case .speed: return MDMI18n.t("限速、临时减速与下载太慢时的处理。")
        case .queues: return MDMI18n.t("并发数量、队列优先级与生效时段。")
        case .accounts: return MDMI18n.t("账号与令牌只保存在系统钥匙串，不会出现在列表或日志里。")
        case .archives: return MDMI18n.t("下载完成后自动解压，或运行你确认过的命令。")
        case .integration: return MDMI18n.t("外部工具、Webhook、RSS、BT 增强与插件。")
        case .gateway: return MDMI18n.t("IPFS 网关、S3 兼容存储与 libcurl 路径。")
        case .about: return MDMI18n.t("版本信息、作者与软件更新。")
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

    static func sections(in group: SettingsGroup, everydayOnly: Bool) -> [SettingsSection] {
        allCases.filter { $0.group == group && (!everydayOnly || $0.isEveryday) }
    }
}
