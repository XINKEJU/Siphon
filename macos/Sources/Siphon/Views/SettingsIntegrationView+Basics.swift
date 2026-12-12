import SwiftUI
import AppKit

extension IntegrationSettingsView {

    @ViewBuilder
    var clipboardSection: some View {
        Section(MDMI18n.t("剪贴板监听")) {
            Toggle(MDMI18n.t("自动捕获复制的下载链接"), isOn: Binding(
                get: { store.clipboardEnabled },
                set: { store.setClipboardEnabled($0) }))
            Toggle(MDMI18n.t("智能识别（仅下载类链接）"), isOn: Binding(
                get: {
                    let key = "Siphon.clipboardSmartDetection"
                    return UserDefaults.standard.object(forKey: key) == nil
                        || UserDefaults.standard.bool(forKey: key)
                },
                set: { store.setClipboardSmartDetection($0) }))
            Picker("捕获后行为", selection: Binding(
                get: { UserDefaults.standard.string(forKey: "Siphon.clipboardMode") ?? "notify" },
                set: { UserDefaults.standard.set($0, forKey: "Siphon.clipboardMode") }
            )) {
                Text(MDMI18n.t("弹出通知，点击后下载")).tag("notify")
                Text(MDMI18n.t("自动添加为暂停任务")).tag("auto")
            }
            .pickerStyle(.menu)
            Text(MDMI18n.t("智能识别会过滤网页等无关链接，仅匹配含下载扩展名或媒体流特征的 URL。"))
                .font(.caption).foregroundStyle(.secondary)
        }
    }

    @ViewBuilder
    var ytdlpSection: some View {
        Section(MDMI18n.t("视频站解析（yt-dlp）")) {
            Toggle(MDMI18n.t("解析视频站链接为直链"), isOn: Binding(
                get: { UserDefaults.standard.bool(forKey: "Siphon.ytdlp") },
                set: { UserDefaults.standard.set($0, forKey: "Siphon.ytdlp") }))
            HStack(spacing: 8) {
                Circle()
                    .fill(YtDlpResolver.available() ? Color.green : Color.orange)
                    .frame(width: 8, height: 8)
                Text(YtDlpResolver.available()
                     ? MDMI18n.t("已检测到 yt-dlp")
                     : MDMI18n.t("未安装 yt-dlp，请在下方「外部工具」中安装"))
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
            Picker(MDMI18n.t("新任务默认字幕"), selection: Binding(
                get: { YtDlpResolver.SubtitleChoice.savedDefault },
                set: { YtDlpResolver.SubtitleChoice.saveDefault($0) })) {
                ForEach(YtDlpResolver.SubtitleChoice.allCases) { choice in
                    Text(choice.label).tag(choice)
                }
            }
            Text(MDMI18n.t("浏览器视频按钮、命令行与本地接口提交的视频任务会继承此默认档位；新建下载对话框中的选择仅作用于当前任务。"))
                .font(.caption).foregroundStyle(.tertiary)
            Text(MDMI18n.t("开启后 YouTube / B 站 / Twitter 等链接经 yt-dlp 解析为最高画质直链（音视频合一），交由原生 HTTP 引擎下载。未安装或解析失败时按普通链接处理。"))
                .font(.caption).foregroundStyle(.tertiary)
        }
    }

    @ViewBuilder
    var browserSection: some View {
        Section(MDMI18n.t("浏览器与脚本")) {
            Toggle(MDMI18n.t("启用本地控制接口"), isOn: Binding(
                get: { store.browserCaptureEnabled },
                set: { store.setBrowserCaptureEnabled($0) }))
            HStack {
                Text("http://127.0.0.1:\(NativeMessagingServer.port)/add")
                    .font(.caption.monospaced())
                    .textSelection(.enabled)
                Spacer()
            }
            HStack(spacing: 8) {
                Text(apiToken)
                    .font(.caption.monospaced())
                    .lineLimit(1)
                    .truncationMode(.middle)
                    .textSelection(.enabled)
                    .help(apiToken)
                Button {
                    NSPasteboard.general.clearContents()
                    NSPasteboard.general.setString(apiToken, forType: .string)
                } label: {
                    Image(systemName: "doc.on.doc")
                }.help(MDMI18n.t("复制令牌"))
                Button {
                    apiToken = LocalAuthToken.rotate()
                    LocalAuthToken.publishBootstrapFile()
                } label: {
                    Image(systemName: "arrow.clockwise")
                }.help(MDMI18n.t("重新生成令牌（本机网关自动同步；HTTP 回退的扩展与 curl 调用需更新）"))
            }
            Text(MDMI18n.t("所有请求（除 /ping）需带 Authorization: Bearer <令牌>，防止任意网页跨站调用本机接口。"))
                .font(.caption).foregroundStyle(.secondary)
            Text("令牌不会通过 /ping 下发。原生网关从本机受保护文件读取：\(LocalAuthToken.bootstrapFileURL.path)（目录 0700 / 文件 0600）。仅当扩展使用 HTTP 回退时，才需手动粘贴上方令牌。")
                .font(.caption).foregroundStyle(.tertiary)
                .textSelection(.enabled)
        }
    }

    @ViewBuilder
    var proxySection: some View {
        Section(MDMI18n.t("网络代理")) {
            Toggle(MDMI18n.t("使用系统代理（PAC / 自动发现）"), isOn: $proxyPACEnabled)
                .onChange(of: proxyPACEnabled) { _, new in
                    ProxyRouter.shared.enabled = new
                }
            Text(EngineCapabilities.summary(.pacProxy))
                .font(.caption).foregroundStyle(.tertiary)
            Toggle(MDMI18n.t("手动代理"), isOn: $proxyManualEnabled)
                .onChange(of: proxyManualEnabled) { _, new in
                    ProxyRouter.shared.manualEnabled = new
                }
            if proxyManualEnabled {
                Picker("类型", selection: $proxyType) {
                    Text("HTTP").tag(ManualProxy.ProxyType.http)
                    Text("SOCKS5").tag(ManualProxy.ProxyType.socks5)
                }
                .pickerStyle(.segmented)
                HStack {
                    TextField("地址", text: $proxyHost)
                        .textFieldStyle(.roundedBorder)
                    TextField("端口", text: $proxyPort)
                        .textFieldStyle(.roundedBorder)
                        .frame(width: 70)
                }
                HStack {
                    TextField("用户名（可选）", text: $proxyUsername)
                        .textFieldStyle(.roundedBorder)
                    SecureField("密码（可选）", text: $proxyPassword)
                        .textFieldStyle(.roundedBorder)
                }
                Button(MDMI18n.t("保存")) {
                    saveManualProxy()
                }
                .disabled(proxyHost.trimmingCharacters(in: .whitespaces).isEmpty
                          || Int(proxyPort) == nil)
                Text(MDMI18n.t("手动代理优先于系统 PAC；留空用户名即无认证，密码保存在系统钥匙串。"))
                    .font(.caption).foregroundStyle(.secondary)
                Text(EngineCapabilities.summary(.manualProxy))
                    .font(.caption).foregroundStyle(.tertiary)
            }
            HStack(spacing: 8) {
                Circle()
                    .fill(ProxyRouter.shared.manualEnabled && ProxyRouter.shared.manualProxy.isValid
                          ? Color.green
                          : (ProxyRouter.shared.enabled ? Color.blue : Color.secondary))
                    .frame(width: 8, height: 8)
                Text(proxyStatusText)
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
        }
    }

    @ViewBuilder
    var notificationSection: some View {
        Section("通知") {
            Toggle(MDMI18n.t("下载完成 / 失败时推送通知"), isOn: $notificationsEnabled)
                .onChange(of: notificationsEnabled) { _, new in
                    UserDefaults.standard.set(new, forKey: "Siphon.notificationsEnabled")
                }
            Text(MDMI18n.t("首次使用需授权；关闭后不再弹出系统通知。"))
                .font(.caption).foregroundStyle(.secondary)
        }
    }

    @ViewBuilder
    var siteRulesSection: some View {
        Section(MDMI18n.t("站点规则（Referer / 文件名 / 请求头）")) {
            ForEach($siteRules) { $rule in
                DisclosureGroup($rule.wrappedValue.host.isEmpty
                                ? "未命名站点" : $rule.wrappedValue.host) {
                    TextField("主机（example.com 或 *.example.com）", text: $rule.host)
                        .textFieldStyle(.roundedBorder)
                    TextField("Referer（可选，防盗链）", text: $rule.referer)
                        .textFieldStyle(.roundedBorder)
                    TextField("User-Agent（可选）", text: $rule.userAgent)
                        .textFieldStyle(.roundedBorder)
                    HStack {
                        TextField("文件名前缀", text: $rule.filenamePrefix)
                            .textFieldStyle(.roundedBorder)
                        TextField("后缀（扩展名前）", text: $rule.filenameSuffix)
                            .textFieldStyle(.roundedBorder)
                    }
                    TextField("附加请求头（每行 Key: Value）", text: Binding(
                        get: { Self.headerText($rule.wrappedValue.extraHeaders) },
                        set: { $rule.wrappedValue.extraHeaders = Self.parseHeaders($0) }),
                              axis: .vertical)
                        .textFieldStyle(.roundedBorder)
                        .lineLimit(2...4)
                    HStack {
                        Button(MDMI18n.t("保存并应用")) {
                            SiteRuleStore.shared.replaceAll(siteRules)
                        }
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
                Text("已缓存 Cookie 主机：\(cookieHostCount)")
                    .font(.caption).foregroundStyle(.secondary)
                Spacer()
                Button(MDMI18n.t("清空 Cookie 缓存"), role: .destructive) {
                    CookieJar.shared.clear()
                    cookieHostCount = 0
                }
                .controlSize(.small)
            }
            Text(MDMI18n.t("规则只填补调用方未显式提供的请求头，不会覆盖扩展 / 表单传入的值；前缀与后缀作用于文件名（后缀插入扩展名前）。Cookie 由扩展随链接透传，并按主机缓存复用。"))
                .font(.caption).foregroundStyle(.tertiary)
        }
    }

}
