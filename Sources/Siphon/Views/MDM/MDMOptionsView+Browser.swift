import SwiftUI
import AppKit
import UniformTypeIdentifiers

/// MDM's Keys dialog: which links/keys the browser hands over, and which files
/// it keeps. Backed by the same `BrowserCaptureRules` the extension downloads.
struct MDMCaptureKeysSheet: View {
    @Environment(\.dismiss) private var dismiss
    @State private var types = BrowserCaptureRules.types
    @State private var excludedSites = BrowserCaptureRules.excludedSites
    @State private var takesOpened = BrowserCaptureRules.takesOpenedFiles
    @State private var takesTorrents = BrowserCaptureRules.takesTorrents

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(MDMI18n.t("哪些链接交给 Siphon")).font(.headline)
            Text(MDMI18n.t("按住 Option（Alt）再点击的链接始终由浏览器自己下载；其余链接按下面的规则交给 Siphon。"))
                .font(.caption).foregroundStyle(.secondary)

            Text(MDMI18n.t("自动接管的文件类型")).font(.subheadline.weight(.semibold))
            TextEditor(text: $types)
                .font(.caption.monospaced())
                .frame(height: 84)
                .overlay { RoundedRectangle(cornerRadius: 5).strokeBorder(.quaternary).allowsHitTesting(false) }
                .onChange(of: types) { _, new in BrowserCaptureRules.types = new }
            Button(MDMI18n.t("恢复默认类型")) {
                types = BrowserCaptureRules.defaultTypes
                BrowserCaptureRules.types = types
            }

            TextField("不自动接管的站点（空格分隔）", text: $excludedSites)
                .textFieldStyle(.roundedBorder)
                .onChange(of: excludedSites) { _, new in BrowserCaptureRules.excludedSites = new }

            Toggle(MDMI18n.t("也接管浏览器会直接打开的文件（PDF、音视频等）"), isOn: $takesOpened)
                .onChange(of: takesOpened) { _, new in BrowserCaptureRules.takesOpenedFiles = new }
            Toggle(MDMI18n.t("接管种子文件（关闭后由浏览器自己的工具处理）"), isOn: $takesTorrents)
                .onChange(of: takesTorrents) { _, new in BrowserCaptureRules.takesTorrents = new }

            HStack {
                Spacer()
                Button(MDMI18n.t("完成")) { dismiss() }
                    .keyboardShortcut(.defaultAction)
            }
        }
        .padding(18)
        .frame(width: 540)
    }
}


struct MDMSitesLoginsPage: View {
    @Environment(DownloadStore.self) private var store
    let onOpenExtension: () -> Void

    @State private var siteRules: [SiteRule] = []
    @State private var newSiteHost = ""
    @State private var cookieHostCount = 0
    @State private var apiToken = ""

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            MDMPageIntro("管理剪贴板链接、视频解析与站点规则。")

            MDMSection(MDMI18n.t("剪贴板监听")) {
                Toggle(MDMI18n.t("自动捕获复制的下载链接"), isOn: Binding(
                    get: { store.clipboardEnabled },
                    set: { store.setClipboardEnabled($0) }))
                Toggle(MDMI18n.t("智能识别（仅下载类链接）"), isOn: Binding(
                    get: { let k = "Siphon.clipboardSmartDetection"
                           return UserDefaults.standard.object(forKey: k) == nil
                               || UserDefaults.standard.bool(forKey: k) },
                    set: { store.setClipboardSmartDetection($0) }))
                Picker("捕获后行为", selection: Binding(
                    get: { UserDefaults.standard.string(forKey: "Siphon.clipboardMode") ?? "notify" },
                    set: { UserDefaults.standard.set($0, forKey: "Siphon.clipboardMode") }
                )) {
                    Text(MDMI18n.t("弹出通知，点击后下载")).tag("notify")
                    Text(MDMI18n.t("自动添加为暂停任务")).tag("auto")
                }
                .pickerStyle(.menu)
            }
            MDMSection(MDMI18n.t("视频站解析（yt-dlp）")) {
                Toggle(MDMI18n.t("解析视频站链接为直链"), isOn: Binding(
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
                Toggle(MDMI18n.t("启用本地控制接口"), isOn: Binding(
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
                Text(MDMI18n.t("除 /ping 外所有请求需带 Authorization: Bearer <令牌>。"))
                    .font(.caption).foregroundStyle(.secondary)
            }
            MDMSection("浏览器扩展") {
                HStack {
                    Text(MDMI18n.t("安装、连接状态与接管规则已移到独立的「浏览器扩展」页。"))
                        .font(.caption).foregroundStyle(.secondary)
                    Spacer()
                    Button(MDMI18n.t("打开浏览器扩展设置")) { onOpenExtension() }
                }
            }
            MDMSection(MDMI18n.t("站点规则（Referer / 文件名 / 请求头）")) {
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
                            Button(MDMI18n.t("保存并应用")) { SiteRuleStore.shared.replaceAll(siteRules) }
                            Button(MDMI18n.t("删除"), role: .destructive) {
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
                    Button(MDMI18n.t("添加")) {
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
                    Button(MDMI18n.t("清空 Cookie 缓存"), role: .destructive) {
                        CookieJar.shared.clear(); cookieHostCount = 0
                    }.controlSize(.small)
                }
                Text(MDMI18n.t("规则只填补调用方未显式提供的请求头；Cookie 由扩展随链接透传并按主机缓存复用。"))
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
