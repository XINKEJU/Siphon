import SwiftUI
import AppKit
import UniformTypeIdentifiers

/// MDM's Downloads page: what the progress panel does, what happens when all
/// downloads finish, duplicate links, the User-Agent for manual downloads and
/// the queue-only behaviour.
struct MDMDownloadsPage: View {
    @Environment(DownloadStore.self) private var store
    @State private var notifications = true
    @State private var userAgentAuto = DownloadDefaults.userAgentAutomatic
    @State private var userAgentText = DownloadDefaults.userAgent

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            MDMPageIntro(MDMI18n.t("进度窗口、完成动作与新建下载的默认行为。"))

            MDMSection(MDMI18n.t("图库批量下载")) {
                Toggle(MDMI18n.t("自动批量下载图库网站的图片"), isOn: Binding(
                    get: { GalleryDlResolver.enabled },
                    set: { GalleryDlResolver.enabled = $0 }))
                if let path = GalleryDlResolver.binaryPath() {
                    AdvancedDetails("高级：组件路径") {
                        Text(path)
                            .font(.caption.monospaced())
                            .foregroundStyle(.secondary)
                    }
                } else {
                    Text(MDMI18n.t("还没有安装图库下载组件，安装后就能自动识别 Pixiv、DeviantArt、Instagram 等图库。"))
                        .font(.caption).foregroundStyle(.tertiary)
                }
                Text(MDMI18n.t("任务会为每个帖子建立独立文件夹；移除任务不会删除已下载的图片。"))
                    .font(.caption).foregroundStyle(.tertiary)
            }

            MDMSection(MDMI18n.t("「下载进度」窗口")) {
                Toggle(MDMI18n.t("新任务出现时弹出进度面板"), isOn: Binding(
                    get: { DownloadPopupController.showsOnNewDownload },
                    set: { UserDefaults.standard.set($0, forKey: DownloadPopupController.PrefKey.onDownload) }))
                Toggle(MDMI18n.t("弹出时切到 Siphon 前台"), isOn: Binding(
                    get: { DownloadPopupController.activatesOnShow },
                    set: { UserDefaults.standard.set($0, forKey: DownloadPopupController.PrefKey.activate) }))
                Toggle(MDMI18n.t("全部完成后自动收起"), isOn: Binding(
                    get: { DownloadPopupController.autoHidesWhenIdle },
                    set: { UserDefaults.standard.set($0, forKey: DownloadPopupController.PrefKey.autoHide) }))
                Button(MDMI18n.t("预览进度面板")) { DownloadPopupController.shared.show(store: store) }
            }

            MDMSection(MDMI18n.t("完成与通知")) {
                Toggle(MDMI18n.t("下载完成 / 失败时推送系统通知"), isOn: $notifications)
                    .onChange(of: notifications) { _, new in
                        UserDefaults.standard.set(new, forKey: "Siphon.notificationsEnabled")
                    }
                HStack {
                    Text(MDMI18n.t("全部完成后"))
                    Picker("", selection: Binding(
                        get: { store.completionAction },
                        set: { store.completionAction = $0 })) {
                        ForEach(CompletionAction.allCases) { Text($0.rawValue).tag($0) }
                    }
                    .labelsHidden()
                    Spacer()
                }
                Text(MDMI18n.t("所有下载结束后执行一次；选「无」则不执行任何操作。"))
                    .font(.caption).foregroundStyle(.tertiary)
            }

            MDMSection(MDMI18n.t("重复链接")) {
                Picker(MDMI18n.t("若加入的下载链接已存在"), selection: Binding(
                    get: { DuplicatePolicy.current },
                    set: { UserDefaults.standard.set($0.rawValue, forKey: DuplicatePolicy.defaultsKey) })) {
                    ForEach(DuplicatePolicy.allCases) { Text($0.label).tag($0) }
                }
                Text(MDMI18n.t("选「询问」时，只有 Siphon 在前台才会弹窗询问。"))
                    .font(.caption).foregroundStyle(.tertiary)
            }

            AdvancedDetails("高级：伪装成浏览器（User-Agent）") {
                Toggle(MDMI18n.t("自动使用默认浏览器的 User-Agent"), isOn: $userAgentAuto)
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

            MDMSection(MDMI18n.t("队列")) {
                Toggle(MDMI18n.t("只加入队列，不自动开始下载"), isOn: Binding(
                    get: { DownloadDefaults.addToQueueOnly },
                    set: { UserDefaults.standard.set($0, forKey: DownloadDefaults.addPausedKey) }))
                Text(MDMI18n.t("开启后新任务以暂停状态加入，手动「继续」或启动队列才开始。"))
                    .font(.caption).foregroundStyle(.tertiary)
            }

            MDMSection(MDMI18n.t("病毒检查")) {
                Text(MDMI18n.t("Siphon 不自带杀毒软件。高级模式的「压缩与归档」页可以设置完成后自动调用本机杀毒软件。"))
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
struct MDMConnectionPage: View {
    @Environment(DownloadStore.self) private var store
    let onOpenSiteRules: () -> Void

    @State private var connections = DownloadDefaults.connections
    @State private var many = DownloadDefaults.manyConnections
    @State private var timeout = Int(DownloadDefaults.connectionTimeout)
    @State private var maxTries = DownloadDefaults.maxTries
    @State private var retryWait = DownloadDefaults.retryWait
    @State private var exceptions: [PerHostRule] = PerHostSettings.shared.rules
    @State private var learned: [LearnedCap] = []
    @State private var editingRule: PerHostRule?
    @State private var editingIsNew = false
    @State private var dns = DNSConfig.current
    @State private var dnsResult = ""
    @State private var dnsTesting = false

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            MDMPageIntro(MDMI18n.t("调整连接数、服务器例外、下载限额与站点规则。"))

            MDMSection(MDMI18n.t("最大连接数")) {
                HStack {
                    Text(MDMI18n.t("每个下载的默认最大连接数"))
                    Spacer()
                    Stepper("\(connections)", value: $connections,
                            in: 1...DownloadDefaults.maxAllowedConnections)
                        .onChange(of: connections) { _, new in
                            DownloadDefaults.setConnections(new)
                        }
                }
                Toggle(MDMI18n.t("允许超过 %@ 条连接", DownloadDefaults.maxConnections), isOn: $many)
                    .onChange(of: many) { _, on in
                        DownloadDefaults.setManyConnections(on)
                        many = DownloadDefaults.manyConnections
                        connections = DownloadDefaults.connections
                        exceptions = PerHostSettings.shared.rules
                    }
                Text(MDMI18n.t("默认上限 %@ 条；解锁后每个下载最多 %@ 条。", DownloadDefaults.maxConnections, DownloadDefaults.unlockedConnections))
                    .font(.caption).foregroundStyle(.tertiary)
            }

            MDMSection(MDMI18n.t("服务器例外")) {
                ForEach(exceptions) { rule in
                    HStack(spacing: 8) {
                        Text(rule.host).font(.caption.monospaced())
                        Spacer()
                        Text(MDMI18n.t("%@ 条连接", rule.maxConnections))
                            .font(.caption.monospacedDigit())
                            .foregroundStyle(.secondary)
                        Button(MDMI18n.t("编辑")) {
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
                        Text(MDMI18n.t("%@ （自动）", item.cap))
                            .font(.caption.monospacedDigit())
                            .foregroundStyle(.tertiary)
                    }
                }
                HStack {
                    Button(MDMI18n.t("新建…")) {
                        editingIsNew = true
                        editingRule = PerHostRule(host: "")
                    }
                    Spacer()
                    Text(MDMI18n.t("按主机覆盖连接数，优先于全局默认；自动行由引擎学习，一天后淡出。"))
                        .font(.caption).foregroundStyle(.tertiary)
                }
            }

            MDMSection(MDMI18n.t("下载限额")) {
                HStack {
                    Text(MDMI18n.t("每小时最多下载"))
                    TextField(MDMI18n.t("0 = 不限"), value: Binding(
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

            MDMSection(MDMI18n.t("连接与站点")) {
                HStack {
                    Text(MDMI18n.t("连接超时"))
                    TextField(MDMI18n.t("秒"), value: $timeout, format: .number)
                        .textFieldStyle(.roundedBorder)
                        .frame(width: 80)
                        .onChange(of: timeout) { _, new in
                            DownloadDefaults.setConnectionTimeout(new)
                            timeout = Int(DownloadDefaults.connectionTimeout)
                        }
                    Text(MDMI18n.t("秒（5–600，探测与分段共用）"))
                    Spacer()
                }
                HStack {
                    Text(MDMI18n.t("最多重试"))
                    TextField(MDMI18n.t("次"), value: $maxTries, format: .number)
                        .textFieldStyle(.roundedBorder)
                        .frame(width: 80)
                        .onChange(of: maxTries) { _, new in
                            DownloadDefaults.setMaxTries(new)
                            maxTries = DownloadDefaults.maxTries
                        }
                    Text(MDMI18n.t("次（1–100，无进展才计数）"))
                    Spacer()
                }
                HStack {
                    Text(MDMI18n.t("重试间隔"))
                    TextField(MDMI18n.t("秒"), value: $retryWait, format: .number)
                        .textFieldStyle(.roundedBorder)
                        .frame(width: 80)
                        .onChange(of: retryWait) { _, new in
                            DownloadDefaults.setRetryWait(new)
                            retryWait = DownloadDefaults.retryWait
                        }
                    Text(MDMI18n.t("秒（0–600）"))
                    Spacer()
                }
                Text(MDMI18n.t("重试间隔是最短等待：服务器要求更长时（429 / 503）按服务器为准。对进行中的任务下次启动生效。"))
                    .font(.caption).foregroundStyle(.tertiary)
                HStack(spacing: 8) {
                    Button(MDMI18n.t("站点规则…")) { onOpenSiteRules() }
                    Text(MDMI18n.t("按站点设置 User-Agent、请求头与文件名"))
                        .font(.caption).foregroundStyle(.secondary)
                    Spacer()
                }
                HStack(spacing: 8) {
                    Toggle(MDMI18n.t("浏览器式 TLS 指纹"), isOn: .constant(false))
                        .disabled(true)
                    Text(MDMI18n.t("需要 curl-impersonate 类辅助程序，Siphon 暂不内置。"))
                        .font(.caption).foregroundStyle(.tertiary)
                    Spacer()
                }
            }

            MDMSection(MDMI18n.t("DNS 解析")) {
                Picker(MDMI18n.t("解析方式"), selection: $dns.mode) {
                    ForEach(DNSMode.allCases) { Text($0.label).tag($0) }
                }
                switch dns.mode {
                case .system:
                    Text(MDMI18n.t("使用 macOS 系统 DNS；所有引擎一致。"))
                        .font(.caption).foregroundStyle(.tertiary)
                case .custom:
                    TextField(MDMI18n.t("DNS 服务器（逗号分隔，如 1.1.1.1, 8.8.8.8）"), text: $dns.servers)
                        .textFieldStyle(.roundedBorder)
                    Text(MDMI18n.t("启动 aria2 时传入 --async-dns-server；curl 通过 --resolve 绑定解析结果；修改后需重启下载引擎。"))
                        .font(.caption).foregroundStyle(.tertiary)
                    Text(EngineCapabilities.summary(.customDNS))
                        .font(.caption).foregroundStyle(.tertiary)
                case .doh:
                    TextField(MDMI18n.t("DoH 地址"), text: $dns.dohURL)
                        .textFieldStyle(.roundedBorder)
                    Text(MDMI18n.t("curl 引擎使用 --doh-url；aria2 与系统引擎不支持 DoH，仍走系统 DNS。"))
                        .font(.caption).foregroundStyle(.tertiary)
                    Text(EngineCapabilities.summary(.doh))
                        .font(.caption).foregroundStyle(.tertiary)
                case .dot:
                    TextField(MDMI18n.t("DoT 主机"), text: $dns.dotHost)
                        .textFieldStyle(.roundedBorder)
                    Text(MDMI18n.t("DoT 用于应用内解析与测试；curl 通过 --resolve 使用解析结果。"))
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


struct LearnedCap: Identifiable {
    let host: String
    let cap: Int
    var id: String { host }
}


struct ExceptionEditorSheet: View {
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
            TextField(MDMI18n.t("服务器（example.com 或 *.example.com）"), text: $host)
                .textFieldStyle(.roundedBorder)
            Stepper("连接数：\(count)", value: $count,
                    in: 1...DownloadDefaults.maxAllowedConnections)
            Text(MDMI18n.t("只影响连接数；User-Agent 与请求头在「站点规则」中设置。"))
                .font(.caption).foregroundStyle(.tertiary)
            HStack {
                Spacer()
                Button(MDMI18n.t("取消")) { dismiss() }
                Button(MDMI18n.t("保存")) {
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
