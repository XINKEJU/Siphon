import SwiftUI
import AppKit
import UniformTypeIdentifiers


/// MDM's Options window: thirteen pages in two rows of tabs, with fixed
/// geometry rather than a macOS TabView. The content views are Siphon's real
/// settings panes, so every control here changes live behaviour.
enum MDMOptionsPage: Int, CaseIterable, Identifiable {
    case general, browserExtension, fileTypes, saveTo, downloads, connection, remote
    case proxySocks, sitesLogins, accounts, sounds, regional, archives

    var id: Int { rawValue }

    var title: String {
        switch self {
        case .general: return MDMI18n.t("options.general")
        case .browserExtension: return MDMI18n.t("options.browserExtension")
        case .fileTypes: return MDMI18n.t("options.fileTypes")
        case .saveTo: return MDMI18n.t("options.saveTo")
        case .downloads: return MDMI18n.t("options.downloads")
        case .connection: return MDMI18n.t("options.connection")
        case .remote: return MDMI18n.t("options.remote")
        case .proxySocks: return MDMI18n.t("options.proxy")
        case .sitesLogins: return MDMI18n.t("options.sitesLogins")
        case .accounts: return MDMI18n.t("options.accounts")
        case .sounds: return MDMI18n.t("options.sounds")
        case .regional: return MDMI18n.t("options.regional")
        case .archives: return MDMI18n.t("options.archives")
        }
    }
}


struct MDMOptionsView: View {
    @Environment(DownloadStore.self) private var store
    @Binding var isPresented: Bool
    @State private var page: MDMOptionsPage = .general
    @ObservedObject private var theme = MDMThemeStore.shared
    @ObservedObject private var experience = SettingsExperience.shared

    /// 简洁模式只露出六个常用页面；其余页面仍能通过「高级」进入，功能不变。
    private var visiblePages: [MDMOptionsPage] {
        experience.advanced
            ? MDMOptionsPage.allCases
            : [.general, .browserExtension, .saveTo, .downloads, .sounds, .regional]
    }

    /// A page reached through an in-page shortcut (e.g. 浏览器扩展 > 修改…)
    /// may be hidden in simple mode. Keep it in the tab strip so the strip
    /// always has a selected item and the user can navigate back.
    private var tabPages: [MDMOptionsPage] {
        var pages = visiblePages
        if !pages.contains(page) { pages.append(page) }
        return pages
    }

    /// 每行固定 7 个标签：高级模式 13 页由 LazyVGrid 自动分成 7 + 6 两行，
    /// 简洁模式 6 个（页内跳转时最多 7 个）保持单行。
    /// 列数不能随 tabPages.count 增长，否则高级模式会生成 13 列，
    /// 13 个标签全挤在一行、宽度超出 620pt 窗口而被裁掉且不再换行。
    private var columns: [GridItem] {
        Array(repeating: GridItem(.flexible(minimum: 60), spacing: 2), count: 7)
    }

    var body: some View {
        VStack(spacing: 0) {
            tabGrid
            Divider()
            ScrollView {
                pageContent
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .padding(16)
            }
            Divider()
            HStack(spacing: 10) {
                Text("Siphon \(MDMProduct.version) · \(MDMI18n.t("app.name"))")
                    .font(.caption2).foregroundStyle(.tertiary)
                Text(experience.advanced ? "已显示全部设置" : "只显示常用设置")
                    .font(.caption2).foregroundStyle(.tertiary)
                Spacer()
                Picker("设置详略", selection: $experience.advanced) {
                    Text("简洁").tag(false)
                    Text("高级").tag(true)
                }
                .pickerStyle(.segmented)
                .labelsHidden()
                .frame(width: 132)
                .help("简洁：只显示常用设置，隐藏技术参数；高级：显示全部设置与排障信息")
                Button(MDMI18n.t("action.close")) { isPresented = false }
                    .keyboardShortcut(.escape)
            }
            .padding(10)
        }
        .frame(width: 620, height: 560)
        .background(theme.color(.surface))
        .environment(\.settingsAdvanced, experience.advanced)
        .onChange(of: experience.advanced) { _, _ in
            if !visiblePages.contains(page) { page = .general }
        }
    }

    private var tabGrid: some View {
        LazyVGrid(columns: columns, spacing: 2) {
            ForEach(tabPages) { item in
                Button {
                    page = item
                } label: {
                    Text(item.title)
                        .font(theme.font(size: 11))
                        .frame(maxWidth: .infinity, minHeight: 26)
                        .foregroundStyle(page == item ? .primary : .secondary)
                        .background(page == item ? theme.color(.selection) : theme.color(.surfaceRaised),
                                    in: RoundedRectangle(cornerRadius: 3))
                }
                .buttonStyle(.plain)
            }
        }
        .padding(8)
        .background(theme.color(.tabPage))
    }

    @ViewBuilder
    private var pageContent: some View {
        switch page {
        case .general: MDMGeneralPage()
        case .browserExtension: MDMBrowserExtensionPage(onOpenFileTypes: { page = .fileTypes })
        case .downloads: MDMDownloadsPage()
        case .connection: MDMConnectionPage(onOpenSiteRules: { page = .sitesLogins })
        case .sitesLogins: MDMSitesLoginsPage(onOpenExtension: { page = .browserExtension })
        case .archives: MDMArchivesPage()
        case .fileTypes: MDMFileTypesPage()
        case .saveTo: MDMSaveToPage()
        case .remote: MDMRemotePage()
        case .proxySocks: MDMProxySocksPage()
        case .accounts: MDMAccountsPage()
        case .sounds: MDMSoundsPage()
        case .regional: MDMRegionalPage()
        }
    }
}
