import SwiftUI
import AppKit

struct MDMSitesLoginsPage: View {
    @Environment(DownloadStore.self) private var store
    let onOpenExtension: () -> Void

    @State private var siteRules: [SiteRule] = []
    @State private var newSiteHost = ""
    @State private var cookieHostCount = 0
    @State private var apiToken = ""
    /// `@AppStorage` rather than a `Binding` over `UserDefaults`: only the former
    /// is observable, and a switch whose binding cannot notify never moves.
    @AppStorage(PreferenceKey.clipboardMode) private var clipboardMode = "notify"
    @AppStorage(PreferenceKey.ytdlp) private var ytdlpEnabled = false
    @AppStorage(YtDlpResolver.SubtitleChoice.defaultKey)
    private var subtitleChoice: YtDlpResolver.SubtitleChoice = .none

    var body: some View {
        Form {
            Section(MDMI18n.t("剪贴板监听")) {
                Toggle(MDMI18n.t("自动捕获复制的下载链接"), isOn: Binding(
                    get: { store.clipboardEnabled },
                    set: { store.setClipboardEnabled($0) }))
                Toggle(MDMI18n.t("智能识别（仅下载类链接）"), isOn: Binding(
                    get: { store.clipboardSmartDetection },
                    set: { store.setClipboardSmartDetection($0) }))
                Picker("捕获后行为", selection: $clipboardMode) {
                    Text(MDMI18n.t("弹出通知，点击后下载")).tag("notify")
                    Text(MDMI18n.t("自动添加为暂停任务")).tag("auto")
                }
                Text(MDMI18n.t("智能识别会过滤网页等无关链接，仅匹配含下载扩展名或媒体流特征的 URL。"))
                    .font(.caption).foregroundStyle(.secondary)
            }
            Section(MDMI18n.t("视频站解析（yt-dlp）")) {
                Toggle(MDMI18n.t("解析视频站链接为直链"), isOn: $ytdlpEnabled)
                Picker(MDMI18n.t("新任务默认字幕"), selection: $subtitleChoice) {
                    ForEach(YtDlpResolver.SubtitleChoice.allCases) { choice in
                        Text(choice.label).tag(choice)
                    }
                }
                HStack(spacing: 8) {
                    Circle().fill(YtDlpResolver.available() ? Color.green : Color.orange)
                        .frame(width: 8, height: 8)
                    Text(YtDlpResolver.available()
                         ? MDMI18n.t("已检测到 yt-dlp")
                         : MDMI18n.t("未安装 yt-dlp，请在「系统集成 › 外部工具」中安装"))
                        .font(.caption).foregroundStyle(.secondary)
                }
                Text(MDMI18n.t("开启后 YouTube / B 站 / Twitter 等链接经 yt-dlp 解析为最高画质直链（音视频合一），交由原生 HTTP 引擎下载。未安装或解析失败时按普通链接处理。"))
                    .font(.caption).foregroundStyle(.secondary)
            }
            Section("本地控制接口") {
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
            Section("浏览器扩展") {
                HStack {
                    Text(MDMI18n.t("安装、连接状态与接管规则已移到独立的「浏览器扩展」页。"))
                        .font(.caption).foregroundStyle(.secondary)
                    Spacer()
                    Button(MDMI18n.t("打开浏览器扩展设置")) { onOpenExtension() }
                }
            }
            Section(MDMI18n.t("站点规则（Referer / 文件名 / 请求头）")) {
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
                        HStack(spacing: 10) {
                            Button(MDMI18n.t("保存并应用")) { SiteRuleStore.shared.replaceAll(siteRules) }
                            Button(MDMI18n.t("删除"), role: .destructive) {
                                let id = $rule.wrappedValue.id
                                siteRules.removeAll { $0.id == id }
                                SiteRuleStore.shared.replaceAll(siteRules)
                            }
                            Spacer(minLength: 0)
                        }
                    }
                }
                TextField("新增站点规则（主机）", text: $newSiteHost)
                    .textFieldStyle(.roundedBorder)
                HStack(spacing: 10) {
                    Button(MDMI18n.t("添加")) {
                        let host = newSiteHost.trimmingCharacters(in: .whitespaces)
                        guard !host.isEmpty else { return }
                        siteRules.append(SiteRule(host: host))
                        SiteRuleStore.shared.replaceAll(siteRules)
                        newSiteHost = ""
                    }
                    .disabled(newSiteHost.trimmingCharacters(in: .whitespaces).isEmpty)
                    Spacer(minLength: 0)
                }
                HStack {
                    Text("已缓存 Cookie 主机：\(cookieHostCount)").font(.caption).foregroundStyle(.secondary)
                    Spacer()
                    Button(MDMI18n.t("清空 Cookie 缓存"), role: .destructive) {
                        CookieJar.shared.clear(); cookieHostCount = 0
                    }
                }
                Text(MDMI18n.t("规则只填补调用方未显式提供的请求头；Cookie 由扩展随链接透传并按主机缓存复用。"))
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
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
