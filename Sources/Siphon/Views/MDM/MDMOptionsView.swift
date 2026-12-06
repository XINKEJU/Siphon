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

/// MDM's File types page: the file types that start a download automatically,
/// the sites/addresses that must not, and the minimum size worth taking.
/// Every control writes to `BrowserCaptureRules`, the same answer the browser
/// extension reads, so edits apply without restarting the browser.
private struct MDMFileTypesPage: View {
    @State private var types = BrowserCaptureRules.types
    @State private var excludedSites = BrowserCaptureRules.excludedSites
    @State private var addresses = BrowserCaptureRules.excludedAddresses
    @State private var minKb = BrowserCaptureRules.minKb
    @State private var editingAddresses = false

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            MDMPageIntro("这里决定哪些文件会自动交给 Siphon 下载。改完重新打开浏览器即可生效。")

            MDMSection("自动开始下载以下文件类型") {
                TextEditor(text: $types)
                    .font(.caption.monospaced())
                    .frame(height: 82)
                    .overlay(RoundedRectangle(cornerRadius: 5).strokeBorder(.quaternary))
                    .onChange(of: types) { _, new in BrowserCaptureRules.types = new }
                HStack {
                    Button("恢复默认") {
                        types = BrowserCaptureRules.defaultTypes
                        BrowserCaptureRules.types = types
                    }
                    Spacer()
                    Text("用空格分开，例如 ZIP MP4 DMG").font(.caption).foregroundStyle(.tertiary)
                }
            }

            MDMSection("这些网站不自动接管") {
                TextField("example.com *.example.com", text: $excludedSites)
                    .textFieldStyle(.roundedBorder)
                    .onChange(of: excludedSites) { _, new in
                        BrowserCaptureRules.excludedSites = new
                    }
                HStack {
                    Button("清空") {
                        excludedSites = ""
                        BrowserCaptureRules.excludedSites = ""
                    }
                    Spacer()
                    Text("用空格分开，子网站同样生效").font(.caption).foregroundStyle(.tertiary)
                }
            }

            MDMSection("这些具体链接不自动接管") {
                HStack {
                    Text(addresses.isEmpty ? "尚未添加地址" : "已添加 \(addresses.count) 条地址")
                        .font(.caption).foregroundStyle(.secondary)
                    Spacer()
                    Button("编辑列表…") { editingAddresses = true }
                }
            }

            MDMSection("最小文件大小") {
                HStack {
                    Text("小于")
                    TextField("0", value: $minKb, format: .number)
                        .textFieldStyle(.roundedBorder).frame(width: 86)
                        .onChange(of: minKb) { _, new in BrowserCaptureRules.minKb = max(0, new) }
                    Text("KB 的文件留给浏览器（0 = 全部接管）")
                    Spacer()
                }
                Text("收据、图标这类小文件不弹下载面板。")
                    .font(.caption).foregroundStyle(.tertiary)
            }
        }
        .sheet(isPresented: $editingAddresses) {
            MDMAddressListSheet(addresses: $addresses)
        }
    }
}

/// One address per line, like MDM's "Edit list ..." dialog.
private struct MDMAddressListSheet: View {
    @Environment(\.dismiss) private var dismiss
    @Binding var addresses: [String]
    @State private var text: String

    init(addresses: Binding<[String]>) {
        _addresses = addresses
        _text = State(initialValue: addresses.wrappedValue.joined(separator: "\n"))
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("不自动接管的链接").font(.headline)
            Text("每行填一个完整链接，大小写不影响。").font(.caption).foregroundStyle(.secondary)
            TextEditor(text: $text)
                .font(.caption.monospaced())
                .frame(height: 180)
                .overlay(RoundedRectangle(cornerRadius: 5).strokeBorder(.quaternary))
            HStack {
                Button("清空") {
                    text = ""
                    addresses = []
                    BrowserCaptureRules.excludedAddresses = []
                }
                Spacer()
                Button("取消") { dismiss() }
                Button("保存") {
                    addresses = text.split(whereSeparator: \.isNewline)
                        .map { $0.trimmingCharacters(in: .whitespaces) }
                        .filter { !$0.isEmpty }
                    BrowserCaptureRules.excludedAddresses = addresses
                    dismiss()
                }
                .keyboardShortcut(.defaultAction)
            }
        }
        .padding(18)
        .frame(width: 520)
    }
}

/// Dedicated entry for the bundled browser extension.
///
/// The default presentation is a status card plus one guided action. Everything
/// a developer would recognise (extension ID, native-host manifests, filesystem
/// paths, CRX / manifest.json notes) lives in `AdvancedDetails`, so the page is
/// readable without knowing how browser extensions are wired up.
private struct MDMBrowserExtensionPage: View {
    @Environment(DownloadStore.self) private var store
    let onOpenFileTypes: () -> Void

    @State private var manifests = NativeMessagingHostInstaller.installedManifestSummary()
    @State private var seen = BrowserCaptureRules.seenSummary()

    private var gatewayInstalled: Bool { NativeMessagingHostInstaller.isInstalled }
    private var connectedBrowsers: Int { BrowserCaptureRules.seen().count }
    private var typeCount: Int {
        BrowserCaptureRules.types.split(whereSeparator: \.isWhitespace).count
    }
    private var excludedSiteCount: Int {
        BrowserCaptureRules.excludedSites.split(whereSeparator: \.isWhitespace).count
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            MDMPageIntro("让浏览器里的下载自动交给 Siphon：分多段加速、暂停后续传，并在一个窗口里查看进度。")

            statusCard

            MDMSection("开启浏览器扩展") {
                BrowserExtensionInstallPanel()
            }

            MDMSection("哪些下载交给 Siphon") {
                HStack(alignment: .top, spacing: 8) {
                    Text("自动接管 \(typeCount) 类文件 · 排除 \(excludedSiteCount) 个网站 · 小于 \(BrowserCaptureRules.minKb) KB 的小文件仍由浏览器自己下载")
                        .font(.caption)
                        .fixedSize(horizontal: false, vertical: true)
                    Spacer(minLength: 8)
                    Button("修改…") { onOpenFileTypes() }
                }
                MDMHint(text: "不确定就保持默认：压缩包、视频、安装包等常见文件会自动交给 Siphon。")
            }

            AdvancedDetails("高级：连接状态与技术参数") {
                technicalDetails
            }
        }
        .onAppear { refresh() }
    }

    /// One sentence, one state, one action — inside the same MDMSection card
    /// used by every other tab, so switching pages keeps one visual language.
    private var statusCard: some View {
        MDMSection("连接状态") {
            HStack(alignment: .top, spacing: 8) {
                Image(systemName: connectedBrowsers > 0
                      ? "checkmark.circle.fill" : "exclamationmark.triangle.fill")
                    .font(.body)
                    .foregroundStyle(connectedBrowsers > 0 ? .green : .orange)
                VStack(alignment: .leading, spacing: 3) {
                    Text(connectedBrowsers > 0
                         ? "已连接 \(connectedBrowsers) 个浏览器"
                         : "还没有浏览器连上")
                        .font(.subheadline.weight(.semibold))
                    Text("连上之后，浏览器里的下载会自动交给 Siphon：可以分多段加速、暂停后续传，还能在一个窗口里统一查看进度。")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
                Spacer(minLength: 8)
                Button {
                    refresh()
                } label: {
                    Image(systemName: "arrow.clockwise")
                }
                .controlSize(.small)
                .help("重新检查连接状态")
            }
        }
    }

    /// The original diagnostic view, preserved verbatim behind the disclosure.
    private var technicalDetails: some View {
        VStack(alignment: .leading, spacing: 8) {
            Toggle("启用本地控制接口", isOn: Binding(
                get: { store.browserCaptureEnabled },
                set: { store.setBrowserCaptureEnabled($0) }))
            statusLine(ok: gatewayInstalled,
                       title: gatewayInstalled ? "原生网关已安装" : "原生网关未安装",
                       detail: NativeMessagingHostInstaller.gatewayPath()?.path ?? "未找到 SiphonNM")
            Text("扩展 ID：\(NativeMessagingHostInstaller.chromiumExtensionID)")
                .font(.caption.monospaced())
                .foregroundStyle(.secondary)
                .textSelection(.enabled)
            Text("上次写入清单的扩展 ID：\(NativeMessagingHostInstaller.lastInstalledExtensionID ?? "尚未写入")")
                .font(.caption.monospaced())
                .foregroundStyle(.secondary)
                .textSelection(.enabled)
            Text(seen)
                .font(.caption.monospaced())
                .foregroundStyle(.secondary)
                .textSelection(.enabled)
                .fixedSize(horizontal: false, vertical: true)
            Text("已安装清单：\n" + manifests)
                .font(.caption.monospaced())
                .foregroundStyle(.secondary)
                .textSelection(.enabled)
                .fixedSize(horizontal: false, vertical: true)
            Text("Safari 扩展需要 Apple 开发者账号与 Xcode 包装，当前未内置；其余浏览器使用同一个扩展目录。")
                .font(.caption2)
                .foregroundStyle(.tertiary)
                .fixedSize(horizontal: false, vertical: true)
        }
    }

    private func statusDot(ok: Bool) -> some View {
        Circle()
            .fill(ok ? Color.green : Color.orange)
            .frame(width: 8, height: 8)
            .padding(.top, 5)
    }

    private func statusLine(ok: Bool, title: String, detail: String) -> some View {
        HStack(alignment: .top, spacing: 8) {
            statusDot(ok: ok)
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(.subheadline)
                Text(detail)
                    .font(.caption.monospaced())
                    .foregroundStyle(.secondary)
                    .textSelection(.enabled)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
    }

    private func refresh() {
        manifests = NativeMessagingHostInstaller.installedManifestSummary()
        seen = BrowserCaptureRules.seenSummary()
    }
}

/// Every Options page opens with the same one-sentence explanation, so
/// switching tabs never changes the visual rhythm.
private struct MDMPageIntro: View {
    let text: String

    init(_ text: String) { self.text = text }

    var body: some View {
        Text(text)
            .font(.caption)
            .foregroundStyle(.secondary)
            .fixedSize(horizontal: false, vertical: true)
    }
}

/// MDM's fixed-width group box with a caption, reused by every Options page.
private struct MDMSection<Content: View>: View {
    let title: String
    let content: Content

    init(_ title: String, @ViewBuilder content: () -> Content) {
        self.title = title
        self.content = content()
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text(title).font(.subheadline.weight(.semibold))
            content
        }
        .padding(10)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(.quaternary.opacity(0.35), in: RoundedRectangle(cornerRadius: 8))
    }
}

/// MDM's General page: startup/tray behaviour, the global hotkey, clipboard
/// capture, the browsers Siphon takes downloads from, and the keys / panel
/// settings the extension honours.
private struct MDMGeneralPage: View {
    @Environment(DownloadStore.self) private var store
    @State private var launchAtLogin = LaunchAtLogin.isEnabled
    @State private var launchError: String?
    @State private var captureBrowsers = BrowserCaptureRules.enabledBrowsers
    @State private var integrationStatus = ""
    @State private var showKeys = false
    @State private var panelSize = BrowserCaptureRules.panelSize

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            MDMPageIntro("开机启动、菜单栏、快捷键，以及浏览器下载接管。")

            MDMSection("启动与菜单栏") {
                Toggle("开机自动启动", isOn: Binding(
                    get: { launchAtLogin },
                    set: { on in
                        do {
                            try LaunchAtLogin.setEnabled(on)
                            launchAtLogin = LaunchAtLogin.isEnabled
                            launchError = nil
                        } catch {
                            launchAtLogin = LaunchAtLogin.isEnabled
                            launchError = error.localizedDescription
                        }
                    }))
                Text(LaunchAtLogin.statusText).font(.caption).foregroundStyle(.tertiary)
                if let launchError {
                    Text(launchError).font(.caption).foregroundStyle(.red)
                }
                Toggle("关闭窗口后继续运行", isOn: Binding(
                    get: { UserDefaults.standard.bool(forKey: "Siphon.backgroundRun") },
                    set: { UserDefaults.standard.set($0, forKey: "Siphon.backgroundRun") }))
                Toggle("仅显示菜单栏（隐藏 Dock 图标）", isOn: Binding(
                    get: { UserDefaults.standard.bool(forKey: "Siphon.menuBarOnly") },
                    set: { on in
                        UserDefaults.standard.set(on, forKey: "Siphon.menuBarOnly")
                        if on { UserDefaults.standard.set(true, forKey: "Siphon.backgroundRun") }
                        NSApp.setActivationPolicy(on ? .accessory : .regular)
                    }))
                Toggle("点击菜单栏图标显示下载面板", isOn: Binding(
                    get: { DownloadDefaults.trayShowsDownloadsPanel },
                    set: { UserDefaults.standard.set($0, forKey: DownloadDefaults.trayPanelKey) }))
                Text("关闭后，点击图标改为显示 / 隐藏主窗口（与 MDM 的托盘设置一致）。")
                    .font(.caption).foregroundStyle(.tertiary)
                Toggle("按 \(GlobalHotKeyManager.displayText) 快速显示 / 隐藏窗口", isOn: Binding(
                    get: { GlobalHotKeyManager.isEnabled },
                    set: { GlobalHotKeyManager.shared.setEnabled($0) }))
            }

            MDMSection("浏览器接管") {
                Toggle("自动捕获复制的下载链接", isOn: Binding(
                    get: { store.clipboardEnabled },
                    set: { store.setClipboardEnabled($0) }))
                Toggle("智能识别（仅下载类链接）", isOn: Binding(
                    get: {
                        let k = "Siphon.clipboardSmartDetection"
                        return UserDefaults.standard.object(forKey: k) == nil
                            || UserDefaults.standard.bool(forKey: k)
                    },
                    set: { store.setClipboardSmartDetection($0) }))
                Picker("捕获后行为", selection: Binding(
                    get: { UserDefaults.standard.string(forKey: "Siphon.clipboardMode") ?? "notify" },
                    set: { UserDefaults.standard.set($0, forKey: "Siphon.clipboardMode") }
                )) {
                    Text("弹出通知，点击后下载").tag("notify")
                    Text("自动添加为暂停任务").tag("auto")
                }
                .pickerStyle(.menu)
                Toggle("在列表中保留隐私窗口的下载", isOn: Binding(
                    get: {
                        let d = UserDefaults.standard
                        return d.object(forKey: "Siphon.keepPrivateDownloads") == nil
                            ? true : d.bool(forKey: "Siphon.keepPrivateDownloads")
                    },
                    set: { store.setKeepPrivateDownloads($0) }))

                Text("从以下浏览器接管下载").font(.subheadline.weight(.semibold))
                ForEach(BrowserCaptureRules.browserNames, id: \.self) { name in
                    Toggle(name, isOn: Binding(
                        get: { captureBrowsers.contains(name) },
                        set: { on in
                            BrowserCaptureRules.setBrowser(name, enabled: on)
                            captureBrowsers = BrowserCaptureRules.enabledBrowsers
                        }))
                }
                HStack(spacing: 10) {
                    Button("检查连接状态…") { testIntegration() }
                    Button("按键…") { showKeys = true }
                    Spacer()
                }
                if !integrationStatus.isEmpty {
                    AdvancedDetails("高级：检查结果") {
                        Text(integrationStatus)
                            .font(.caption.monospaced())
                            .foregroundStyle(.secondary)
                            .textSelection(.enabled)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                }
            }

            MDMSection("浏览器中的下载浮钮") {
                HStack {
                    Text("浮钮大小")
                    Slider(value: $panelSize, in: 0.7...1.6, step: 0.1)
                        .frame(width: 160)
                        .onChange(of: panelSize) { _, new in BrowserCaptureRules.panelSize = new }
                    Text("\(Int(panelSize * 100))%")
                        .font(.caption.monospacedDigit())
                        .foregroundStyle(.secondary)
                }
                Text("调整网页视频上「发送到 Siphon」按钮的大小；改完重新打开浏览器生效。")
                    .font(.caption).foregroundStyle(.tertiary)
            }

            MDMSection("删除") {
                Toggle("删除下载前确认", isOn: Binding(
                    get: { DownloadDefaults.confirmBeforeDeleting },
                    set: { UserDefaults.standard.set($0, forKey: DownloadDefaults.confirmDeleteKey) }))
                Text("关闭后「删除任务及文件」直接移到废纸篓，不再弹出确认框。")
                    .font(.caption).foregroundStyle(.tertiary)
            }
        }
        .sheet(isPresented: $showKeys) { MDMCaptureKeysSheet() }
        .onAppear { captureBrowsers = BrowserCaptureRules.enabledBrowsers }
    }

    private func testIntegration() {
        integrationStatus = NativeMessagingHostInstaller.installedManifestSummary()
            + "\n" + BrowserCaptureRules.seenSummary()
    }
}

/// MDM's Keys dialog: which links/keys the browser hands over, and which files
/// it keeps. Backed by the same `BrowserCaptureRules` the extension downloads.
private struct MDMCaptureKeysSheet: View {
    @Environment(\.dismiss) private var dismiss
    @State private var types = BrowserCaptureRules.types
    @State private var excludedSites = BrowserCaptureRules.excludedSites
    @State private var takesOpened = BrowserCaptureRules.takesOpenedFiles
    @State private var takesTorrents = BrowserCaptureRules.takesTorrents

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("哪些链接交给 Siphon").font(.headline)
            Text("按住 Option（Alt）再点击的链接始终由浏览器自己下载；其余链接按下面的规则交给 Siphon。")
                .font(.caption).foregroundStyle(.secondary)

            Text("自动接管的文件类型").font(.subheadline.weight(.semibold))
            TextEditor(text: $types)
                .font(.caption.monospaced())
                .frame(height: 84)
                .overlay(RoundedRectangle(cornerRadius: 5).strokeBorder(.quaternary))
                .onChange(of: types) { _, new in BrowserCaptureRules.types = new }
            Button("恢复默认类型") {
                types = BrowserCaptureRules.defaultTypes
                BrowserCaptureRules.types = types
            }

            TextField("不自动接管的站点（空格分隔）", text: $excludedSites)
                .textFieldStyle(.roundedBorder)
                .onChange(of: excludedSites) { _, new in BrowserCaptureRules.excludedSites = new }

            Toggle("也接管浏览器会直接打开的文件（PDF、音视频等）", isOn: $takesOpened)
                .onChange(of: takesOpened) { _, new in BrowserCaptureRules.takesOpenedFiles = new }
            Toggle("接管种子文件（关闭后由浏览器自己的工具处理）", isOn: $takesTorrents)
                .onChange(of: takesTorrents) { _, new in BrowserCaptureRules.takesTorrents = new }

            HStack {
                Spacer()
                Button("完成") { dismiss() }
                    .keyboardShortcut(.defaultAction)
            }
        }
        .padding(18)
        .frame(width: 540)
    }
}

/// MDM's Save to page: pick a category, edit its file types / folder, choose
/// whether every download shares one folder, and set file attributes.
private struct MDMSaveToPage: View {
    @Environment(DownloadStore.self) private var store
    @State private var selectedKey = MDMCategory.general.rawValue
    @State private var editor: CategoryDraft?
    @State private var oneFolder = UserDefaults.standard.bool(forKey: "Siphon.oneDownloadFolder")
    @State private var restoreAsk = false

    private var categories: [UserCategory] { CategoryStore.shared.categories }
    private var selected: UserCategory? { CategoryStore.shared.category(forKey: selectedKey) }
    private var isGeneral: Bool { selectedKey == MDMCategory.general.rawValue }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            MDMPageIntro("按文件类型把下载自动放进不同文件夹。改动只影响新下载，已下载的文件不会移动。")

            MDMSection("保存位置") {
                HStack(spacing: 8) {
                    Picker("分类", selection: $selectedKey) {
                        ForEach(categories) { cat in
                            Text(cat.name).tag(cat.key)
                        }
                    }
                    .frame(maxWidth: 240)
                    Button("新建…") {
                        editor = CategoryDraft(
                            category: UserCategory(key: UUID().uuidString, name: "",
                                                   symbolName: "folder", folderName: "",
                                                   extensions: [], autoStart: true,
                                                   isBuiltin: false),
                            isNew: true)
                    }
                    Button("编辑…") {
                        if let selected { editor = CategoryDraft(category: selected, isNew: false) }
                    }
                    .disabled(selected == nil)
                    Spacer()
                }

                if let cat = selected {
                    VStack(alignment: .leading, spacing: 4) {
                        Text("自动放入「\(cat.name)」分类的文件类型")
                            .font(.caption).foregroundStyle(.secondary)
                        Text(cat.extensions.isEmpty ? "（无，按扩展名不归类）"
                                                   : cat.extensions.joined(separator: "  "))
                            .font(.caption.monospaced())
                            .textSelection(.enabled)
                    }
                    Divider()
                    Text(isGeneral ? "「通用」分类的下载目录（根目录）"
                                   : "「\(cat.name)」分类的默认目录（相对根目录）")
                        .font(.caption).foregroundStyle(.secondary)
                    if isGeneral {
                        HStack {
                            Text(store.downloadDirectory.path)
                                .lineLimit(1).truncationMode(.middle)
                                .foregroundStyle(.secondary)
                            Spacer()
                            Button("浏览…") { chooseRoot() }
                        }
                    } else {
                        TextField("子目录（留空则存到根目录）", text: folderBinding(cat))
                            .textFieldStyle(.roundedBorder)
                    }
                }

                Divider()
                Toggle("把每个下载都保存到「通用」分类的文件夹", isOn: $oneFolder)
                    .onChange(of: oneFolder) { _, new in
                        UserDefaults.standard.set(new, forKey: "Siphon.oneDownloadFolder")
                    }
                Text("开启后所有分类的下载都落在根目录；分类仍用于列表归类，已有任务保持原位。")
                    .font(.caption).foregroundStyle(.tertiary)
            }

            MDMSection("下载文件的安全标记") {
                Toggle("按服务器提供的日期设置文件创建时间", isOn: Binding(
                    get: { DownloadDefaults.setServerCreationDate },
                    set: { UserDefaults.standard.set($0, forKey: DownloadDefaults.setServerDateKey) }))
                Toggle("打开下载的文件时提示安全警告", isOn: Binding(
                    get: {
                        UserDefaults.standard.object(forKey: "Siphon.quarantineDownloads") as? Bool ?? true
                    },
                    set: { UserDefaults.standard.set($0, forKey: "Siphon.quarantineDownloads") }))
                Text("开启后首次打开被下载的文件时，系统会像对待 Safari / Chrome 下载一样提示安全警告。")
                    .font(.caption).foregroundStyle(.tertiary)
            }

            MDMSection("下载过程") {
                Text("下载中的文件直接写入目标文件夹，完成后自动改名，不需要额外整理。")
                    .font(.caption).foregroundStyle(.secondary)
                AdvancedDetails("高级：临时文件与磁盘空间检查") {
                    Text("不单独使用临时目录：每个连接直接写入与成品同目录的 .part 文件，完成后原子重命名为最终文件，因此无需拼接步骤。开始前引擎会检查剩余空间，空间不足时以明确错误停止，不会把磁盘写满。")
                        .font(.caption).foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }

            HStack {
                Button("恢复内置分类") { restoreAsk = true }
                Spacer()
            }
            .font(.caption)
        }
        .sheet(item: $editor) { draft in
            CategoryEditorSheet(draft: draft) { key in
                selectedKey = key
            }
        }
        .confirmationDialog("恢复内置分类？", isPresented: $restoreAsk) {
            Button("恢复", role: .destructive) {
                CategoryStore.shared.restoreBuiltins()
                selectedKey = MDMCategory.general.rawValue
            }
            Button("取消", role: .cancel) {}
        } message: {
            Text("内置分类的名称、文件类型与目录回到出厂状态；自定义分类保持不变，已下载的文件不会被移动。")
        }
    }

    private func folderBinding(_ category: UserCategory) -> Binding<String> {
        Binding(
            get: { CategoryStore.shared.category(forKey: category.key)?.folderName ?? "" },
            set: { new in
                guard var current = CategoryStore.shared.category(forKey: category.key),
                      current.folderName != new else { return }
                current.folderName = new
                CategoryStore.shared.update(current)
            })
    }

    private func chooseRoot() {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.allowsMultipleSelection = false
        if panel.runModal() == .OK, let url = panel.url {
            store.downloadDirectory = url
        }
    }
}

private struct CategoryDraft: Identifiable {
    var category: UserCategory
    let isNew: Bool
    var id: String { category.key }
}

/// New / Edit category dialog (MDM's CategoryDialog): name, symbol, subfolder,
/// extensions and whether new downloads in it start immediately.
private struct CategoryEditorSheet: View {
    @Environment(DownloadStore.self) private var store
    @Environment(\.dismiss) private var dismiss
    let draft: CategoryDraft
    let onSave: (String) -> Void

    @State private var name: String
    @State private var symbol: String
    @State private var folder: String
    @State private var extensions: String
    @State private var autoStart: Bool

    private let symbols = ["folder", "doc", "archivebox", "music.note", "film",
                           "app.dashed", "arrow.down.circle", "star", "book",
                           "photo", "paintpalette", "tag"]

    init(draft: CategoryDraft, onSave: @escaping (String) -> Void) {
        self.draft = draft
        self.onSave = onSave
        _name = State(initialValue: draft.category.name)
        _symbol = State(initialValue: draft.category.symbolName)
        _folder = State(initialValue: draft.category.folderName)
        _extensions = State(initialValue: draft.category.extensions.joined(separator: ", "))
        _autoStart = State(initialValue: draft.category.autoStart)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text(draft.isNew ? "新建分类" : "编辑分类").font(.headline)
            HStack {
                TextField("分类名", text: $name).textFieldStyle(.roundedBorder)
                Picker("", selection: $symbol) {
                    ForEach(symbols, id: \.self) { Image(systemName: $0).tag($0) }
                }
                .pickerStyle(.menu)
                .frame(width: 44)
            }
            TextField("子目录名（留空则存到根目录）", text: $folder)
                .textFieldStyle(.roundedBorder)
                .disabled(draft.category.key == MDMCategory.general.rawValue)
            if draft.category.key == MDMCategory.general.rawValue {
                Text("「通用」分类始终使用下载根目录，子目录固定为空。")
                    .font(.caption).foregroundStyle(.tertiary)
            }
            TextField("扩展名，逗号分隔（如 zip, rar）", text: $extensions)
                .textFieldStyle(.roundedBorder)
                .font(.caption.monospaced())
            Toggle("此类新下载自动开始", isOn: $autoStart)
            Text("文件类型在保存后立即用于归类新任务；已下载的文件不会被移动。")
                .font(.caption).foregroundStyle(.tertiary)
            HStack {
                if !draft.isNew, !draft.category.isBuiltin {
                    Button("删除", role: .destructive) {
                        CategoryStore.shared.remove(key: draft.category.key, store: store)
                        onSave(MDMCategory.general.rawValue)
                        dismiss()
                    }
                }
                Spacer()
                Button("取消") { dismiss() }
                Button("保存") { save() }
                    .keyboardShortcut(.defaultAction)
                    .disabled(name.trimmingCharacters(in: .whitespaces).isEmpty)
            }
        }
        .padding(18)
        .frame(width: 520)
    }

    private func save() {
        let parsed = extensions
            .split(whereSeparator: { $0 == "," || $0 == " " || $0.isNewline })
            .map(String.init)
        let trimmedName = name.trimmingCharacters(in: .whitespaces)
        if draft.isNew {
            let cat = CategoryStore.shared.add(name: trimmedName, symbolName: symbol,
                                               folderName: folder, extensions: parsed,
                                               autoStart: autoStart)
            onSave(cat.key)
        } else {
            var updated = draft.category
            updated.name = trimmedName
            updated.symbolName = symbol
            updated.folderName = draft.category.key == MDMCategory.general.rawValue ? "" : folder
            updated.extensions = parsed
            updated.autoStart = autoStart
            CategoryStore.shared.update(updated)
            onSave(updated.key)
        }
        dismiss()
    }
}

/// MDM's Downloads page: what the progress panel does, what happens when all
/// downloads finish, duplicate links, the User-Agent for manual downloads and
/// the queue-only behaviour.
private struct MDMDownloadsPage: View {
    @Environment(DownloadStore.self) private var store
    @State private var notifications = true
    @State private var userAgentAuto = DownloadDefaults.userAgentAutomatic
    @State private var userAgentText = DownloadDefaults.userAgent

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            MDMPageIntro("进度窗口、完成动作与新建下载的默认行为。")

            MDMSection("图库批量下载") {
                Toggle("自动批量下载图库网站的图片", isOn: Binding(
                    get: { GalleryDlResolver.enabled },
                    set: { GalleryDlResolver.enabled = $0 }))
                if let path = GalleryDlResolver.binaryPath() {
                    AdvancedDetails("高级：组件路径") {
                        Text(path)
                            .font(.caption.monospaced())
                            .foregroundStyle(.secondary)
                    }
                } else {
                    Text("还没有安装图库下载组件，安装后就能自动识别 Pixiv、DeviantArt、Instagram 等图库。")
                        .font(.caption).foregroundStyle(.tertiary)
                }
                Text("任务会为每个帖子建立独立文件夹；移除任务不会删除已下载的图片。")
                    .font(.caption).foregroundStyle(.tertiary)
            }

            MDMSection("「下载进度」窗口") {
                Toggle("新任务出现时弹出进度面板", isOn: Binding(
                    get: { DownloadPopupController.showsOnNewDownload },
                    set: { UserDefaults.standard.set($0, forKey: DownloadPopupController.PrefKey.onDownload) }))
                Toggle("弹出时切到 Siphon 前台", isOn: Binding(
                    get: { DownloadPopupController.activatesOnShow },
                    set: { UserDefaults.standard.set($0, forKey: DownloadPopupController.PrefKey.activate) }))
                Toggle("全部完成后自动收起", isOn: Binding(
                    get: { DownloadPopupController.autoHidesWhenIdle },
                    set: { UserDefaults.standard.set($0, forKey: DownloadPopupController.PrefKey.autoHide) }))
                Button("预览进度面板") { DownloadPopupController.shared.show(store: store) }
            }

            MDMSection("完成与通知") {
                Toggle("下载完成 / 失败时推送系统通知", isOn: $notifications)
                    .onChange(of: notifications) { _, new in
                        UserDefaults.standard.set(new, forKey: "Siphon.notificationsEnabled")
                    }
                HStack {
                    Text("全部完成后")
                    Picker("", selection: Binding(
                        get: { store.completionAction },
                        set: { store.completionAction = $0 })) {
                        ForEach(CompletionAction.allCases) { Text($0.rawValue).tag($0) }
                    }
                    .labelsHidden()
                    Spacer()
                }
                Text("所有下载结束后执行一次；选「无」则不执行任何操作。")
                    .font(.caption).foregroundStyle(.tertiary)
            }

            MDMSection("重复链接") {
                Picker("若加入的下载链接已存在", selection: Binding(
                    get: { DuplicatePolicy.current },
                    set: { UserDefaults.standard.set($0.rawValue, forKey: DuplicatePolicy.defaultsKey) })) {
                    ForEach(DuplicatePolicy.allCases) { Text($0.label).tag($0) }
                }
                Text("选「询问」时，只有 Siphon 在前台才会弹窗询问。")
                    .font(.caption).foregroundStyle(.tertiary)
            }

            AdvancedDetails("高级：伪装成浏览器（User-Agent）") {
                Toggle("自动使用默认浏览器的 User-Agent", isOn: $userAgentAuto)
                    .onChange(of: userAgentAuto) { _, on in
                        UserDefaults.standard.set(on, forKey: DownloadDefaults.userAgentAutoKey)
                        userAgentText = DownloadDefaults.userAgent
                    }
                TextField("User-Agent", text: $userAgentText)
                    .textFieldStyle(.roundedBorder)
                    .font(.caption.monospaced())
                    .disabled(userAgentAuto)
                    .onChange(of: userAgentText) { _, new in
                        guard !userAgentAuto else { return }
                        DownloadDefaults.customUserAgent = new
                    }
                Text(userAgentAuto
                     ? "当前：\(BrowserUserAgent.current)"
                     : "留空则回落到默认浏览器的 User-Agent。")
                    .font(.caption).foregroundStyle(.tertiary)
                    .fixedSize(horizontal: false, vertical: true)
            }

            MDMSection("队列") {
                Toggle("只加入队列，不自动开始下载", isOn: Binding(
                    get: { DownloadDefaults.addToQueueOnly },
                    set: { UserDefaults.standard.set($0, forKey: DownloadDefaults.addPausedKey) }))
                Text("开启后新任务以暂停状态加入，手动「继续」或启动队列才开始。")
                    .font(.caption).foregroundStyle(.tertiary)
            }

            MDMSection("病毒检查") {
                HStack {
                    Text("下载完成后运行病毒扫描").foregroundStyle(.secondary)
                    Spacer()
                    Button("编辑…") {}
                        .disabled(true)
                }
                Text("Siphon 不自带杀毒软件。高级模式的「归档」页可以设置完成后自动调用本机杀毒软件。")
                    .font(.caption).foregroundStyle(.tertiary)
            }
        }
        .onAppear {
            let d = UserDefaults.standard
            notifications = d.object(forKey: "Siphon.notificationsEnabled") == nil
                || d.bool(forKey: "Siphon.notificationsEnabled")
            userAgentAuto = DownloadDefaults.userAgentAutomatic
            userAgentText = DownloadDefaults.userAgent
        }
    }
}

/// MDM's Connection page: the default number of connections, per-server
/// exceptions (including the caps the engine learned), download limits, the
/// connection timeout and the sites' own rules.
private struct MDMConnectionPage: View {
    @Environment(DownloadStore.self) private var store
    let onOpenSiteRules: () -> Void

    @State private var connections = DownloadDefaults.connections
    @State private var many = DownloadDefaults.manyConnections
    @State private var timeout = Int(DownloadDefaults.connectionTimeout)
    @State private var exceptions: [PerHostRule] = PerHostSettings.shared.rules
    @State private var learned: [LearnedCap] = []
    @State private var editingRule: PerHostRule?
    @State private var editingIsNew = false
    @State private var dns = DNSConfig.current
    @State private var dnsResult = ""
    @State private var dnsTesting = false

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            MDMPageIntro("调整连接数、服务器例外、下载限额与站点规则。")

            MDMSection("最大连接数") {
                HStack {
                    Text("每个下载的默认最大连接数")
                    Spacer()
                    Stepper("\(connections)", value: $connections,
                            in: 1...DownloadDefaults.maxAllowedConnections)
                        .onChange(of: connections) { _, new in
                            DownloadDefaults.setConnections(new)
                        }
                }
                Toggle("允许超过 \(DownloadDefaults.maxConnections) 条连接", isOn: $many)
                    .onChange(of: many) { _, on in
                        DownloadDefaults.setManyConnections(on)
                        many = DownloadDefaults.manyConnections
                        connections = DownloadDefaults.connections
                        exceptions = PerHostSettings.shared.rules
                    }
                Text("默认上限 \(DownloadDefaults.maxConnections) 条；解锁后每个下载最多 \(DownloadDefaults.unlockedConnections) 条。")
                    .font(.caption).foregroundStyle(.tertiary)
            }

            MDMSection("服务器例外") {
                ForEach(exceptions) { rule in
                    HStack(spacing: 8) {
                        Text(rule.host).font(.caption.monospaced())
                        Spacer()
                        Text("\(rule.maxConnections) 条连接")
                            .font(.caption.monospacedDigit())
                            .foregroundStyle(.secondary)
                        Button("编辑") {
                            editingIsNew = false
                            editingRule = rule
                        }
                        .controlSize(.small)
                        Button(role: .destructive) {
                            PerHostSettings.shared.remove(rule.id)
                            exceptions = PerHostSettings.shared.rules
                        } label: {
                            Image(systemName: "trash")
                        }
                        .buttonStyle(.borderless)
                    }
                }
                ForEach(Array(learned.enumerated()), id: \.offset) { _, item in
                    HStack {
                        Text(item.host).font(.caption.monospaced())
                        Spacer()
                        Text("\(item.cap) （自动）")
                            .font(.caption.monospacedDigit())
                            .foregroundStyle(.tertiary)
                    }
                }
                HStack {
                    Button("新建…") {
                        editingIsNew = true
                        editingRule = PerHostRule(host: "")
                    }
                    Spacer()
                    Text("按主机覆盖连接数，优先于全局默认；自动行由引擎学习，一天后淡出。")
                        .font(.caption).foregroundStyle(.tertiary)
                }
            }

            MDMSection("下载限额") {
                HStack {
                    Text("每小时最多下载")
                    TextField("0 = 不限", value: Binding(
                        get: { store.hourlyQuotaMB },
                        set: { store.hourlyQuotaMB = max(0, $0) }), format: .number)
                        .textFieldStyle(.roundedBorder)
                        .frame(width: 100)
                    Text("MB")
                    Spacer()
                }
                Text(store.hourlyQuotaMB > 0
                     ? "本小时已用 \(Formatting.bytes(store.hourlyQuotaUsedBytes))；达到上限后暂停活动任务，下一小时自动恢复。"
                     : "0 表示不限额。达到上限时暂停而非删除任务。")
                    .font(.caption).foregroundStyle(.tertiary)
            }

            MDMSection("连接与站点") {
                HStack {
                    Text("连接超时")
                    TextField("秒", value: $timeout, format: .number)
                        .textFieldStyle(.roundedBorder)
                        .frame(width: 80)
                        .onChange(of: timeout) { _, new in
                            DownloadDefaults.setConnectionTimeout(new)
                            timeout = Int(DownloadDefaults.connectionTimeout)
                        }
                    Text("秒（5–600，探测与分段共用）")
                    Spacer()
                }
                HStack(spacing: 8) {
                    Button("站点规则…") { onOpenSiteRules() }
                    Text("按站点设置 User-Agent、请求头与文件名")
                        .font(.caption).foregroundStyle(.secondary)
                    Spacer()
                }
                HStack(spacing: 8) {
                    Toggle("浏览器式 TLS 指纹", isOn: .constant(false))
                        .disabled(true)
                    Text("需要 curl-impersonate 类辅助程序，Siphon 暂不内置。")
                        .font(.caption).foregroundStyle(.tertiary)
                    Spacer()
                }
            }

            MDMSection("DNS 解析") {
                Picker("解析方式", selection: $dns.mode) {
                    ForEach(DNSMode.allCases) { Text($0.label).tag($0) }
                }
                switch dns.mode {
                case .system:
                    Text("使用 macOS 系统 DNS；所有引擎一致。")
                        .font(.caption).foregroundStyle(.tertiary)
                case .custom:
                    TextField("DNS 服务器（逗号分隔，如 1.1.1.1, 8.8.8.8）", text: $dns.servers)
                        .textFieldStyle(.roundedBorder)
                    Text("启动 aria2 时传入 --async-dns-server；curl 通过 --resolve 绑定解析结果；修改后需重启下载引擎。")
                        .font(.caption).foregroundStyle(.tertiary)
                    Text(EngineCapabilities.summary(.customDNS))
                        .font(.caption).foregroundStyle(.tertiary)
                case .doh:
                    TextField("DoH 地址", text: $dns.dohURL)
                        .textFieldStyle(.roundedBorder)
                    Text("curl 引擎使用 --doh-url；aria2 与系统引擎不支持 DoH，仍走系统 DNS。")
                        .font(.caption).foregroundStyle(.tertiary)
                    Text(EngineCapabilities.summary(.doh))
                        .font(.caption).foregroundStyle(.tertiary)
                case .dot:
                    TextField("DoT 主机", text: $dns.dotHost)
                        .textFieldStyle(.roundedBorder)
                    Text("DoT 用于应用内解析与测试；curl 通过 --resolve 使用解析结果。")
                        .font(.caption).foregroundStyle(.tertiary)
                    Text(EngineCapabilities.summary(.dot))
                        .font(.caption).foregroundStyle(.tertiary)
                }
                HStack(spacing: 8) {
                    Button(dnsTesting ? "解析中…" : "测试解析 example.com") {
                        dnsTesting = true
                        dnsResult = ""
                        let config = dns
                        Task {
                            do {
                                let ips = try await DNSResolver.resolve("example.com", config: config)
                                dnsResult = ips.joined(separator: ", ")
                            } catch {
                                dnsResult = error.localizedDescription
                            }
                            dnsTesting = false
                        }
                    }
                    .disabled(dnsTesting)
                    Text(dnsResult)
                        .font(.caption.monospaced())
                        .foregroundStyle(dnsResult.isEmpty ? .tertiary : .secondary)
                        .lineLimit(1)
                    Spacer()
                }
            }
        }
        .onChange(of: dns) { _, new in new.save() }
        .sheet(item: $editingRule) { rule in
            ExceptionEditorSheet(rule: rule, isNew: editingIsNew) { saved in
                PerHostSettings.shared.upsert(saved)
                exceptions = PerHostSettings.shared.rules
            }
        }
        .onAppear {
            connections = DownloadDefaults.connections
            many = DownloadDefaults.manyConnections
            timeout = Int(DownloadDefaults.connectionTimeout)
            exceptions = PerHostSettings.shared.rules
            learned = DomainConnPolicy.shared.learnedCaps()
                .filter { item in
                    !exceptions.contains { $0.host.caseInsensitiveCompare(item.host) == .orderedSame }
                }
                .map { LearnedCap(host: $0.host, cap: $0.cap) }
        }
    }
}

private struct LearnedCap: Identifiable {
    let host: String
    let cap: Int
    var id: String { host }
}

private struct ExceptionEditorSheet: View {
    @Environment(\.dismiss) private var dismiss
    let rule: PerHostRule
    let isNew: Bool
    let onSave: (PerHostRule) -> Void

    @State private var host: String
    @State private var count: Int

    init(rule: PerHostRule, isNew: Bool, onSave: @escaping (PerHostRule) -> Void) {
        self.rule = rule
        self.isNew = isNew
        self.onSave = onSave
        _host = State(initialValue: rule.host)
        _count = State(initialValue: rule.maxConnections)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text(isNew ? "新建服务器例外" : "编辑服务器例外").font(.headline)
            TextField("服务器（example.com 或 *.example.com）", text: $host)
                .textFieldStyle(.roundedBorder)
            Stepper("连接数：\(count)", value: $count,
                    in: 1...DownloadDefaults.maxAllowedConnections)
            Text("只影响连接数；User-Agent 与请求头在「站点规则」中设置。")
                .font(.caption).foregroundStyle(.tertiary)
            HStack {
                Spacer()
                Button("取消") { dismiss() }
                Button("保存") {
                    var saved = rule
                    saved.host = host.trimmingCharacters(in: .whitespaces)
                    saved.maxConnections = count
                    onSave(saved)
                    dismiss()
                }
                .keyboardShortcut(.defaultAction)
                .disabled(host.trimmingCharacters(in: .whitespaces).isEmpty)
            }
        }
        .padding(18)
        .frame(width: 500)
    }
}

private struct MDMRemotePage: View {
    @Environment(DownloadStore.self) private var store

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            MDMPageIntro("让 Siphon 接收来自浏览器或自动化工具的任务。")

            MDMSection("连接方式") {
                Toggle("浏览器接管（原生消息）", isOn: Binding(
                    get: { store.browserCaptureEnabled },
                    set: { store.setBrowserCaptureEnabled($0) }
                ))
                Toggle("自动化 API / MCP", isOn: Binding(
                    get: { store.mcpEnabled },
                    set: { store.setMCPEnabled($0) }
                ))
                Toggle("远程设备配对（MDXP）", isOn: Binding(
                    get: { store.mdxpEnabled },
                    set: { store.setMDXPEnabled($0) }
                ))
                AdvancedDetails("高级：接口与令牌") {
                    Text("本机接口 127.0.0.1:17801 使用 0600 令牌文件；远程配对使用设备码。")
                        .font(.caption.monospaced())
                        .foregroundStyle(.secondary)
                }
            }
        }
    }
}

private struct MDMAccountsPage: View {
    @ObservedObject private var theme = MDMThemeStore.shared
    @State private var debrid = DebridService.shared
    @State private var cnl = CnLService.shared
    @State private var tokens: [String: String] = [:]
    @State private var messages: [String: String] = [:]
    @State private var testing: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            MDMPageIntro("账号与令牌只保存在系统钥匙串，不会出现在列表或日志里。")

            MDMSection("网盘加速解析") {
                Toggle("启用网盘加速解析", isOn: Binding(
                    get: { debrid.enabled },
                    set: { debrid.enabled = $0 }
                ))

                ForEach(debrid.providers, id: \.id) { provider in
                    providerRow(provider)
                }

            }

            MDMSection("Click'n'Load 2") {
                Toggle("启用本地接收（127.0.0.1:\(String(cnl.port)))", isOn: Binding(
                    get: { cnl.enabled },
                    set: { cnl.enabled = $0 }
                ))
                Toggle("收到链接后自动加入队列", isOn: Binding(
                    get: { cnl.autoAdd },
                    set: { cnl.autoAdd = $0 }
                ))
                .disabled(!cnl.enabled)
                if let error = cnl.lastError {
                    Text(error).font(.caption).foregroundStyle(theme.color(.error))
                }
                if !cnl.pending.isEmpty {
                    VStack(alignment: .leading, spacing: 6) {
                        HStack {
                            Text("待确认的链接（\(cnl.pending.count)）").font(.subheadline)
                            Spacer()
                            Button("全部加入") { cnl.confirmAll() }.controlSize(.small)
                            Button("全部忽略") { cnl.rejectAll() }.controlSize(.small)
                        }
                        ForEach(cnl.pending) { request in
                            VStack(alignment: .leading, spacing: 2) {
                                if let comment = request.comment {
                                    Text(comment).font(.caption).foregroundStyle(.secondary)
                                }
                                Text(request.sources.map(\.absoluteString).joined(separator: "\n"))
                                    .font(theme.monoFont(size: 11))
                                    .lineLimit(4)
                                    .textSelection(.enabled)
                                HStack {
                                    Button("加入") { cnl.confirm(request.id) }.controlSize(.mini)
                                    Button("忽略") { cnl.reject(request.id) }.controlSize(.mini)
                                }
                            }
                            .padding(6)
                            .background(.quaternary.opacity(0.4), in: RoundedRectangle(cornerRadius: 5))
                        }
                    }
                }

            }
        }
        .onAppear(perform: loadTokens)
    }

    private func providerRow(_ provider: any DebridProvider) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack {
                Text(provider.displayName).font(.subheadline.weight(.semibold))
                Link("注册", destination: provider.signupURL)
                    .font(.caption)
                Spacer()
                if testing == provider.id {
                    ProgressView().controlSize(.small)
                }
                Button("测试") { test(provider) }
                    .controlSize(.small)
                    .disabled(tokens[provider.id, default: ""].isEmpty)
            }
            HStack {
                SecureField("API 令牌", text: Binding(
                    get: { tokens[provider.id] ?? "" },
                    set: { tokens[provider.id] = $0 }
                ))
                .textFieldStyle(.roundedBorder)
                Button("保存") {
                    let ok = debrid.setToken(tokens[provider.id] ?? "", for: provider.id)
                    messages[provider.id] = ok ? "已保存到钥匙串" : "保存失败"
                }
                .controlSize(.small)
            }
            if let message = messages[provider.id] {
                Text(message).font(.caption)
                    .foregroundStyle(message.contains("失败") ? .red : .secondary)
            }
        }
    }

    private func loadTokens() {
        for provider in debrid.providers {
            tokens[provider.id] = debrid.token(for: provider.id)
        }
    }

    private func test(_ provider: any DebridProvider) {
        testing = provider.id
        messages[provider.id] = nil
        Task {
            defer { testing = nil }
            do {
                let account = try await debrid.testAccount(providerID: provider.id)
                messages[provider.id] = "\(account.username) · \(account.isPremium ? "高级" : "免费")"
            } catch {
                messages[provider.id] = "失败：\(error.localizedDescription)"
            }
        }
    }
}

private struct MDMSoundsPage: View {
    @State private var notifyEnabled = true
    @State private var enabled: [SoundEvent: Bool] = [:]
    @State private var names: [SoundEvent: String] = [:]
    @State private var files: [SoundEvent: String] = [:]

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            MDMPageIntro("下载完成或失败时，可以用系统通知或提示音提醒你。")

            MDMSection("通知") {
                Toggle("下载完成 / 失败时推送系统通知", isOn: $notifyEnabled)
                    .onChange(of: notifyEnabled) { _, new in
                        UserDefaults.standard.set(new, forKey: "Siphon.notificationsEnabled")
                    }
                Text("第一次使用需要允许通知；关闭后不再弹出横幅。提示音与通知互不影响。")
                    .font(.caption).foregroundStyle(.secondary)
            }

            MDMSection("事件提示音") {
                ForEach(SoundEvent.allCases) { event in
                    HStack(spacing: 8) {
                        Toggle(event.title, isOn: enabledBinding(event))
                            .frame(width: 132, alignment: .leading)
                        Picker("", selection: nameBinding(event)) {
                            ForEach(SoundEvent.systemSounds, id: \.self) { Text($0).tag($0) }
                        }
                        .labelsHidden()
                        .frame(width: 110)
                        .disabled(!(enabled[event] ?? false) || !(files[event] ?? "").isEmpty)
                        Button("试听") { event.play() }
                            .disabled(!(enabled[event] ?? false))
                        Button(files[event].map { ($0 as NSString).lastPathComponent } ?? "选择文件…") {
                            chooseFile(for: event)
                        }
                        .font(.caption)
                        if !(files[event] ?? "").isEmpty {
                            Button("用系统声音") {
                                event.customFile = nil
                                files[event] = ""
                            }
                            .font(.caption)
                        }
                        Spacer(minLength: 0)
                    }
                }
                Text("可为下载完成、失败、队列开始 / 结束分别设置提示音，不需要通知权限。")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
        .onAppear {
            notifyEnabled = UserDefaults.standard.object(forKey: "Siphon.notificationsEnabled") == nil
                || UserDefaults.standard.bool(forKey: "Siphon.notificationsEnabled")
            for event in SoundEvent.allCases {
                enabled[event] = event.isEnabled
                names[event] = event.soundName
                files[event] = event.customFile ?? ""
            }
        }
    }

    private func enabledBinding(_ event: SoundEvent) -> Binding<Bool> {
        Binding(get: { enabled[event] ?? false },
                set: { enabled[event] = $0; event.isEnabled = $0 })
    }

    private func nameBinding(_ event: SoundEvent) -> Binding<String> {
        Binding(get: { names[event] ?? event.defaultSound },
                set: { names[event] = $0; event.soundName = $0 })
    }

    private func chooseFile(for event: SoundEvent) {
        let panel = NSOpenPanel()
        panel.canChooseFiles = true
        panel.canChooseDirectories = false
        panel.allowsMultipleSelection = false
        panel.allowedContentTypes = [.audio]
        guard panel.runModal() == .OK, let url = panel.url else { return }
        event.customFile = url.path
        files[event] = url.path
    }
}

private struct MDMRegionalPage: View {
    private struct Language: Identifiable {
        let code: String
        let name: String
        var id: String { code }
    }

    private var languages: [Language] {
        MDMI18n.availableLanguages.map { Language(code: $0.code, name: $0.name) }
    }

    @State private var selected = MDMI18n.shared.language
    @ObservedObject private var theme = MDMThemeStore.shared

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            MDMPageIntro("选择界面语言、配色主题和显示大小。")

            MDMSection("语言与外观") {
                Picker("界面语言", selection: $selected) {
                    ForEach(languages) { Text($0.name).tag($0.code) }
                }
                .onChange(of: selected) { _, newValue in MDMI18n.shared.language = newValue }

                if MDMI18n.rtlLanguages.contains(selected) {
                    Label("该语言使用从右到左布局（RTL），界面将自动镜像。", systemImage: "arrow.left.arrow.right")
                        .font(.caption).foregroundStyle(.secondary)
                }

                Picker("主题", selection: $theme.theme) {
                    ForEach(MDMTheme.allCases) { Text($0.displayName).tag($0) }
                }
                HStack(spacing: 8) {
                    Button("导入主题…") { importTheme() }
                    if let custom = theme.customTheme {
                        Text(custom.name).font(.caption).foregroundStyle(.secondary)
                        Button("移除") { theme.clearCustomTheme() }.font(.caption)
                    }
                }
                Text("可以从文件导入自己配好的配色方案。")
                    .font(.caption).foregroundStyle(.secondary)

                Picker("外观", selection: $theme.appearance) {
                    Text("跟随系统").tag(MDMAppearance.system)
                    Text("浅色").tag(MDMAppearance.light)
                    Text("深色").tag(MDMAppearance.dark)
                }

                VStack(alignment: .leading) {
                    Text("界面缩放：\(Int(theme.scale * 100))%")
                    Slider(value: $theme.scale, in: 1.0...2.0, step: 0.05)
                }

                Text("共 \(MDMI18n.availableLanguages.count) 种语言，常用的 12 种已人工校对。")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
    }

    private func importTheme() {
        let panel = NSOpenPanel()
        panel.canChooseFiles = true
        panel.canChooseDirectories = false
        panel.allowsMultipleSelection = false
        var types: [UTType] = [.json, .plainText]
        if let toml = UTType(filenameExtension: "toml") { types.append(toml) }
        panel.allowedContentTypes = types
        guard panel.runModal() == .OK, let url = panel.url else { return }
        do {
            try theme.importCustomTheme(from: url)
        } catch {
            let alert = NSAlert()
            alert.messageText = "无法导入主题"
            alert.informativeText = error.localizedDescription
            alert.alertStyle = .warning
            alert.runModal()
        }
    }
}

// MARK: - Proxy / SOCKS page (independent of the protocol-gateway page)

private struct MDMProxySocksPage: View {
    @State private var proxyType: ManualProxy.ProxyType = .http
    @State private var host = ""
    @State private var port = ""
    @State private var username = ""
    @State private var password = ""

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            MDMPageIntro("设置下载时使用的网络代理。")

            MDMSection("系统代理 / PAC") {
                Toggle("自动使用系统代理 / PAC 脚本", isOn: Binding(
                    get: { ProxyRouter.shared.enabled },
                    set: { ProxyRouter.shared.enabled = $0 }))
                Text("开启后下载按系统代理设置（含 PAC 自动配置）走代理；本地回环地址始终直连。")
                    .font(.caption).foregroundStyle(.secondary)
                Text(EngineCapabilities.summary(.pacProxy))
                    .font(.caption).foregroundStyle(.tertiary)
            }
            MDMSection("手动代理") {
                Toggle("启用手动代理", isOn: Binding(
                    get: { ProxyRouter.shared.manualEnabled },
                    set: { ProxyRouter.shared.manualEnabled = $0 }))
                if ProxyRouter.shared.manualEnabled {
                    Picker("类型", selection: $proxyType) {
                        Text("HTTP").tag(ManualProxy.ProxyType.http)
                        Text("SOCKS5").tag(ManualProxy.ProxyType.socks5)
                    }
                    .pickerStyle(.segmented)
                    HStack {
                        TextField("地址", text: $host).textFieldStyle(.roundedBorder)
                        TextField("端口", text: $port).textFieldStyle(.roundedBorder).frame(width: 80)
                    }
                    HStack {
                        TextField("用户名（可选）", text: $username).textFieldStyle(.roundedBorder)
                        SecureField("密码（可选）", text: $password).textFieldStyle(.roundedBorder)
                    }
                    Button("保存") { save() }
                        .disabled(host.trimmingCharacters(in: .whitespaces).isEmpty
                                  || Int(port) == nil)
                    Text("手动代理优先于系统 PAC；留空用户名即无认证，密码保存在系统钥匙串。")
                        .font(.caption).foregroundStyle(.secondary)
                    Text(EngineCapabilities.summary(.manualProxy))
                        .font(.caption).foregroundStyle(.tertiary)
                }
            }
            MDMSection("当前状态") {
                HStack(spacing: 8) {
                    Circle().fill(statusColor).frame(width: 8, height: 8)
                    Text(statusText).font(.caption).foregroundStyle(.secondary)
                }
            }
        }
        .onAppear { load() }
    }

    private var statusColor: Color {
        if ProxyRouter.shared.manualEnabled, ProxyRouter.shared.manualProxy.isValid { return .green }
        if ProxyRouter.shared.enabled { return .blue }
        return .secondary
    }
    private var statusText: String {
        if ProxyRouter.shared.manualEnabled, ProxyRouter.shared.manualProxy.isValid {
            let m = ProxyRouter.shared.manualProxy
            return "手动 \(m.type.rawValue.uppercased()) \(m.host):\(m.port)"
        }
        if ProxyRouter.shared.enabled {
            if let pac = ProxyRouter.shared.systemPACURL { return "系统 PAC：\(pac.host ?? pac.absoluteString)" }
            if let sp = ProxyRouter.shared.systemProxy { return "系统代理 \(sp.host):\(sp.port)" }
            return "系统代理（未配置）"
        }
        return "直连"
    }
    private func load() {
        let m = ProxyRouter.shared.manualProxy
        proxyType = m.type
        host = m.host
        port = m.port > 0 ? String(m.port) : ""
        username = m.username
        password = m.password
    }
    private func save() {
        var m = ManualProxy()
        m.type = proxyType
        m.host = host.trimmingCharacters(in: .whitespaces)
        m.port = Int(port) ?? 0
        m.username = username
        m.password = password
        ProxyRouter.shared.manualProxy = m
    }
}

// MARK: - Archives page (auto-extract + post-process, independent slice)

private struct MDMArchivesPage: View {
    @State private var autoExtract = false
    @State private var postProcessEnabled = false
    @State private var postProcessCommand = ""
    @State private var postProcessStatus = ""
    @State private var archiveStatus = ""

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            MDMPageIntro("下载完成后自动解压，或运行你确认过的命令。")

            MDMSection("归档自动解压") {
                Toggle("下载完成后自动解压归档文件", isOn: Binding(
                    get: { autoExtract },
                    set: { autoExtract = $0
                          UserDefaults.standard.set($0, forKey: ArchiveManager.autoExtractKey) }))
                Text("支持 zip / tar(.gz/.bz2/.xz/.tgz) / .gz / 7z（需安装 p7zip）。解压到同名文件夹，原文件保留；rar 暂不支持。")
                    .font(.caption).foregroundStyle(.tertiary)
            }
            MDMSection("完成后处理命令") {
                Toggle("启用后处理命令", isOn: Binding(
                    get: { postProcessEnabled },
                    set: { postProcessEnabled = $0
                          UserDefaults.standard.set($0, forKey: ArchiveManager.postProcessKey) }))
                TextField("Shell 命令（/bin/sh -c 执行）", text: $postProcessCommand,
                          prompt: Text("例如：mv \"$SIPHON_DIR\"/* ~/Movies/"))
                    .textFieldStyle(.roundedBorder)
                    .disabled(!postProcessEnabled)
                    .onChange(of: postProcessCommand) { _, v in
                        UserDefaults.standard.set(v, forKey: ArchiveManager.postProcessCommandKey)
                        postProcessStatus = "命令已修改，需重新确认后才会执行"
                    }
                Button("确认并启用命令") {
                    UserDefaults.standard.set(postProcessCommand,
                                              forKey: ArchiveManager.postProcessCommandKey)
                    ArchiveManager.shared.confirmPostProcessCommand(postProcessCommand)
                    postProcessStatus = "已确认：命令将在下载完成后执行"
                }
                .disabled(!postProcessEnabled
                          || postProcessCommand.trimmingCharacters(in: .whitespaces).isEmpty)
                Text(postProcessStatus).font(.caption).foregroundStyle(.secondary)
                Text("可用环境变量：$SIPHON_FILE / $SIPHON_NAME / $SIPHON_DIR。解压前校验条目路径（拒绝 ../ 与绝对路径）、符号链接及 2 GiB 展开上限，防止 Zip Slip 与解压炸弹。")
                    .font(.caption).foregroundStyle(.tertiary)
                if !archiveStatus.isEmpty {
                    Text(archiveStatus).font(.caption).foregroundStyle(.orange).textSelection(.enabled)
                }
            }
        }
        .onAppear {
            autoExtract = UserDefaults.standard.bool(forKey: ArchiveManager.autoExtractKey)
            postProcessEnabled = UserDefaults.standard.bool(forKey: ArchiveManager.postProcessKey)
            postProcessCommand = UserDefaults.standard.string(forKey: ArchiveManager.postProcessCommandKey) ?? ""
            postProcessStatus = ArchiveManager.shared.isPostProcessConfirmed
                ? "已确认：命令将在下载完成后执行" : "尚未确认命令"
            archiveStatus = ArchiveManager.shared.lastError ?? ""
        }
    }
}

// MARK: - Sites / Logins page (browser capture, tokens, site rules, cookies)

private struct MDMSitesLoginsPage: View {
    @Environment(DownloadStore.self) private var store
    let onOpenExtension: () -> Void

    @State private var siteRules: [SiteRule] = []
    @State private var newSiteHost = ""
    @State private var cookieHostCount = 0
    @State private var apiToken = ""

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            MDMPageIntro("管理剪贴板链接、视频解析与站点规则。")

            MDMSection("剪贴板监听") {
                Toggle("自动捕获复制的下载链接", isOn: Binding(
                    get: { store.clipboardEnabled },
                    set: { store.setClipboardEnabled($0) }))
                Toggle("智能识别（仅下载类链接）", isOn: Binding(
                    get: { let k = "Siphon.clipboardSmartDetection"
                           return UserDefaults.standard.object(forKey: k) == nil
                               || UserDefaults.standard.bool(forKey: k) },
                    set: { store.setClipboardSmartDetection($0) }))
                Picker("捕获后行为", selection: Binding(
                    get: { UserDefaults.standard.string(forKey: "Siphon.clipboardMode") ?? "notify" },
                    set: { UserDefaults.standard.set($0, forKey: "Siphon.clipboardMode") }
                )) {
                    Text("弹出通知，点击后下载").tag("notify")
                    Text("自动添加为暂停任务").tag("auto")
                }
                .pickerStyle(.menu)
            }
            MDMSection("视频站解析（yt-dlp）") {
                Toggle("解析视频站链接为直链", isOn: Binding(
                    get: { UserDefaults.standard.bool(forKey: "Siphon.ytdlp") },
                    set: { UserDefaults.standard.set($0, forKey: "Siphon.ytdlp") }))
                HStack(spacing: 8) {
                    Circle().fill(YtDlpResolver.available() ? Color.green : Color.orange)
                        .frame(width: 8, height: 8)
                    Text(YtDlpResolver.available() ? "已检测到 yt-dlp" : "未安装 yt-dlp（brew install yt-dlp）")
                        .font(.caption).foregroundStyle(.secondary)
                }
            }
            MDMSection("本地控制接口") {
                Toggle("启用本地控制接口", isOn: Binding(
                    get: { store.browserCaptureEnabled },
                    set: { store.setBrowserCaptureEnabled($0) }))
                HStack {
                    Text("http://127.0.0.1:\(NativeMessagingServer.port)/add")
                        .font(.caption.monospaced()).textSelection(.enabled)
                    Spacer()
                }
                HStack(spacing: 8) {
                    Text(apiToken).font(.caption.monospaced()).lineLimit(1)
                        .truncationMode(.middle).textSelection(.enabled).help(apiToken)
                    Button { NSPasteboard.general.clearContents(); NSPasteboard.general.setString(apiToken, forType: .string) }
                        label: { Image(systemName: "doc.on.doc") }.help("复制令牌")
                    Button { apiToken = LocalAuthToken.rotate(); LocalAuthToken.publishBootstrapFile() }
                        label: { Image(systemName: "arrow.clockwise") }.help("重新生成令牌")
                }
                Text("除 /ping 外所有请求需带 Authorization: Bearer <令牌>。")
                    .font(.caption).foregroundStyle(.secondary)
            }
            MDMSection("浏览器扩展") {
                HStack {
                    Text("安装、连接状态与接管规则已移到独立的「浏览器扩展」页。")
                        .font(.caption).foregroundStyle(.secondary)
                    Spacer()
                    Button("打开浏览器扩展设置") { onOpenExtension() }
                }
            }
            MDMSection("站点规则（Referer / 文件名 / 请求头）") {
                ForEach($siteRules) { $rule in
                    DisclosureGroup($rule.wrappedValue.host.isEmpty ? "未命名站点" : $rule.wrappedValue.host) {
                        TextField("主机（example.com 或 *.example.com）", text: $rule.host)
                            .textFieldStyle(.roundedBorder)
                        TextField("Referer（可选，防盗链）", text: $rule.referer)
                            .textFieldStyle(.roundedBorder)
                        TextField("User-Agent（可选）", text: $rule.userAgent)
                            .textFieldStyle(.roundedBorder)
                        TextField("附加请求头（每行 Key: Value）", text: Binding(
                            get: { Self.headerText($rule.wrappedValue.extraHeaders) },
                            set: { $rule.wrappedValue.extraHeaders = Self.parseHeaders($0) }),
                                  axis: .vertical)
                            .textFieldStyle(.roundedBorder).lineLimit(2...4)
                        HStack {
                            Button("保存并应用") { SiteRuleStore.shared.replaceAll(siteRules) }
                            Button("删除", role: .destructive) {
                                let id = $rule.wrappedValue.id
                                siteRules.removeAll { $0.id == id }
                                SiteRuleStore.shared.replaceAll(siteRules)
                            }
                        }
                    }
                }
                HStack {
                    TextField("新增站点规则（主机）", text: $newSiteHost)
                        .textFieldStyle(.roundedBorder)
                    Button("添加") {
                        let host = newSiteHost.trimmingCharacters(in: .whitespaces)
                        guard !host.isEmpty else { return }
                        siteRules.append(SiteRule(host: host))
                        SiteRuleStore.shared.replaceAll(siteRules)
                        newSiteHost = ""
                    }
                    .disabled(newSiteHost.trimmingCharacters(in: .whitespaces).isEmpty)
                }
                HStack {
                    Text("已缓存 Cookie 主机：\(cookieHostCount)").font(.caption).foregroundStyle(.secondary)
                    Spacer()
                    Button("清空 Cookie 缓存", role: .destructive) {
                        CookieJar.shared.clear(); cookieHostCount = 0
                    }.controlSize(.small)
                }
                Text("规则只填补调用方未显式提供的请求头；Cookie 由扩展随链接透传并按主机缓存复用。")
                    .font(.caption).foregroundStyle(.tertiary)
            }
        }
        .onAppear {
            siteRules = SiteRuleStore.shared.rules
            cookieHostCount = CookieJar.shared.hostCount
            apiToken = LocalAuthToken.current()
        }
    }

    private static func headerText(_ headers: [String: String]) -> String {
        headers.sorted { $0.key.localizedStandardCompare($1.key) == .orderedAscending }
            .map { "\($0.key): \($0.value)" }.joined(separator: "\n")
    }
    private static func parseHeaders(_ text: String) -> [String: String] {
        var out: [String: String] = [:]
        for line in text.split(whereSeparator: \.isNewline) {
            guard let idx = line.firstIndex(of: ":") else { continue }
            let key = String(line[..<idx]).trimmingCharacters(in: .whitespaces)
            let value = String(line[line.index(after: idx)...]).trimmingCharacters(in: .whitespaces)
            guard !key.isEmpty, !value.isEmpty else { continue }
            out[key] = value
        }
        return out
    }
}
