import SwiftUI

/// The one settings window (⌘,).
///
/// macOS convention: a sidebar of groups, panes apply immediately, no "Save"
/// button. Every preference Siphon has lives here — the MDM-style 「选项」
/// sheet that used to run in parallel with this window has been retired, so a
/// setting can no longer exist in one place while being missing from the other.
///
/// Panes all use the same container: a native `Form` with grouped style. The
/// MDM-era card panes (`MDMSection` gray boxes) were retired — two visual
/// systems in one window was the single loudest complaint about this screen.
struct SettingsView: View {
    @State private var selection: SettingsSection? = .general
    @ObservedObject private var theme = MDMThemeStore.shared
    @ObservedObject private var experience = SettingsExperience.shared

    private var active: SettingsSection { selection ?? .general }

    var body: some View {
        HStack(spacing: 0) {
            sidebar
            Divider()
            VStack(spacing: 0) {
                pageHeader
                content
                Divider()
                footer
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        }
        .frame(width: 860, height: 720)
        // One switch style for the whole window. macOS renders a bare `Toggle`
        // as a checkbox, so panes that added an explicit `.switch` used to sit
        // next to panes that did not and the same window mixed both.
        .toggleStyle(.switch)
        // One form style for the whole window too: panes that were MDM cards
        // used gray boxes, panes that were `Form` used the grouped list, and
        // switching tabs changed the entire visual system.
        .formStyle(.grouped)
        .dynamicTypeSize(theme.dynamicTypeSize)
        .environment(\.settingsAdvanced, experience.advanced)
        .onChange(of: experience.advanced) { _, advanced in
            if !advanced && !active.isEveryday { selection = .general }
        }
    }

    private var sidebar: some View {
        List(selection: $selection) {
            ForEach(SettingsGroup.allCases) { group in
                let items = SettingsSection.sections(in: group,
                                                    everydayOnly: !experience.advanced)
                if !items.isEmpty {
                    Section(group.title) {
                        ForEach(items) { item in
                            Label(item.title, systemImage: item.symbol)
                                .tag(item)
                        }
                    }
                }
            }
        }
        .listStyle(.sidebar)
        .frame(width: 200)
    }

    /// Every pane opens with the same header: symbol, title and one sentence.
    ///
    /// The sentence used to live inside the page body, once as a `MDMPageIntro`
    /// card and once as nothing at all, so panes began at different heights and
    /// with different type sizes. It now comes from `SettingsSection` and is
    /// drawn here rather than by each page.
    private var pageHeader: some View {
        VStack(alignment: .leading, spacing: 3) {
            HStack(spacing: 8) {
                Image(systemName: active.symbol)
                    .font(.system(size: 15, weight: .medium))
                    .foregroundStyle(.tint)
                    .frame(width: 20, alignment: .center)
                Text(active.title).font(.title3.weight(.semibold))
            }
            Text(active.subtitle)
                .font(.caption)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
                .padding(.leading, 28)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.horizontal, 20)
        .padding(.top, 16)
        .padding(.bottom, 4)
    }

    @ViewBuilder
    private var content: some View {
        switch active {
        case .general: GeneralSettingsPage()
        case .browserExtension:
            BrowserExtensionSettingsView(onOpenFileTypes: { selection = .fileTypes })
        case .speed: SpeedSettingsView()
        case .queues: SettingsQueuesView()
        case .integration: IntegrationSettingsView()
        case .gateway: GatewaySettingsView()
        case .about: AboutSettingsView()
        case .saveTo: MDMSaveToPage()
        case .fileTypes: MDMFileTypesPage()
        case .downloads: MDMDownloadsPage()
        case .sounds: MDMSoundsPage()
        case .regional: MDMRegionalPage()
        case .sitesLogins: MDMSitesLoginsPage(onOpenExtension: { selection = .browserExtension })
        case .connection: MDMConnectionPage(onOpenSiteRules: { selection = .sitesLogins })
        case .proxySocks: MDMProxySocksPage()
        case .remote: MDMRemotePage()
        case .accounts: MDMAccountsPage()
        case .archives: MDMArchivesPage()
        }
    }

    private var footer: some View {
        HStack(spacing: 8) {
            Text(experience.advanced ? "已显示完整技术参数" : "简洁模式：隐藏技术参数")
                .font(.caption2).foregroundStyle(.secondary)
            Spacer()
            Picker("设置详略", selection: $experience.advanced) {
                Text("简洁").tag(false)
                Text("高级").tag(true)
            }
            .pickerStyle(.segmented)
            .labelsHidden()
            .frame(width: 132)
            .help("简洁：只显示常用说明；高级：显示完整技术参数与排障信息")
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 8)
    }
}
