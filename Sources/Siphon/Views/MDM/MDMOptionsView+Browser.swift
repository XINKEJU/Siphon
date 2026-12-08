import SwiftUI
import AppKit
import UniformTypeIdentifiers

/// Dedicated entry for the bundled browser extension.
///
/// The default presentation is a status card plus one guided action. Everything
/// a developer would recognise (extension ID, native-host manifests, filesystem
/// paths, CRX / manifest.json notes) lives in `AdvancedDetails`, so the page is
/// readable without knowing how browser extensions are wired up.
struct MDMBrowserExtensionPage: View {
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
