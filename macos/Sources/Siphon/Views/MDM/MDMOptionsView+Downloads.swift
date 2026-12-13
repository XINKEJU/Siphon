import SwiftUI
import AppKit

/// Downloads page: what the progress panel does, what happens when all
/// downloads finish, the User-Agent for manual downloads and the queue-only
/// behaviour. Duplicate-link policy lives on 通用 › 文件处理 so the same
/// picker is not exposed twice with different neighbours.
struct MDMDownloadsPage: View {
    @Environment(DownloadStore.self) private var store
    @AppStorage(DownloadPopupController.PrefKey.onDownload) private var popupOnDownload = true
    @AppStorage(DownloadPopupController.PrefKey.activate) private var popupActivate = false
    @AppStorage(DownloadPopupController.PrefKey.autoHide) private var popupAutoHide = true
    @AppStorage(DownloadDefaults.addPausedKey) private var addToQueueOnly = false
    /// `GalleryDlResolver.enabled` is a plain static over `UserDefaults`; mirror
    /// it in `@State` so flipping the switch repaints.
    @State private var galleryEnabled = GalleryDlResolver.enabled
    @State private var userAgentAuto = DownloadDefaults.userAgentAutomatic
    @State private var userAgentText = DownloadDefaults.userAgent

    var body: some View {
        Form {
            Section(MDMI18n.t("图库批量下载")) {
                Toggle(MDMI18n.t("自动批量下载图库网站的图片"), isOn: Binding(
                    get: { galleryEnabled },
                    set: { on in
                        GalleryDlResolver.enabled = on
                        galleryEnabled = GalleryDlResolver.enabled
                    }))
                if let path = GalleryDlResolver.binaryPath() {
                    AdvancedDetails("高级：组件路径") {
                        Text(path)
                            .font(.caption.monospaced())
                            .foregroundStyle(.secondary)
                    }
                } else {
                    Text(MDMI18n.t("还没有安装图库下载组件，安装后就能自动识别 Pixiv、DeviantArt、Instagram 等图库。"))
                        .font(.caption).foregroundStyle(.secondary)
                }
                Text(MDMI18n.t("任务会为每个帖子建立独立文件夹；移除任务不会删除已下载的图片。"))
                    .font(.caption).foregroundStyle(.secondary)
            }

            Section(MDMI18n.t("「下载进度」窗口")) {
                Toggle(MDMI18n.t("新任务出现时弹出进度面板"), isOn: $popupOnDownload)
                Toggle(MDMI18n.t("弹出时切到 Siphon 前台"), isOn: $popupActivate)
                Toggle(MDMI18n.t("全部完成后自动收起"), isOn: $popupAutoHide)
                Button(MDMI18n.t("预览进度面板")) { DownloadPopupController.shared.show(store: store) }
            }

            Section(MDMI18n.t("全部完成后")) {
                Picker(MDMI18n.t("全部完成后"), selection: Binding(
                    get: { store.completionAction },
                    set: { store.completionAction = $0 })) {
                    ForEach(CompletionAction.allCases) { Text($0.rawValue).tag($0) }
                }
                Text(MDMI18n.t("所有下载结束后执行一次；选「无」则不执行任何操作。"))
                    .font(.caption).foregroundStyle(.secondary)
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
                    .font(.caption).foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }

            Section(MDMI18n.t("新任务入队")) {
                Toggle(MDMI18n.t("只加入队列，不自动开始下载"), isOn: $addToQueueOnly)
                Text(MDMI18n.t("开启后新任务以暂停状态加入，手动「继续」或启动队列才开始。"))
                    .font(.caption).foregroundStyle(.secondary)
            }

            Section(MDMI18n.t("病毒检查")) {
                Text(MDMI18n.t("Siphon 不自带杀毒软件。高级模式的「压缩与归档」页可以设置完成后自动调用本机杀毒软件。"))
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .onAppear {
            userAgentAuto = DownloadDefaults.userAgentAutomatic
            userAgentText = DownloadDefaults.userAgent
        }
    }
}


/// Connection page: the default number of connections, per-server exceptions
/// (including the caps the engine learned), the connection timeout and the
/// sites' own rules. The hourly quota lives on 速度 › 下载限额 — one owner.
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
        Form {
            Section(MDMI18n.t("最大连接数")) {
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
                    .font(.caption).foregroundStyle(.secondary)
            }

            Section(MDMI18n.t("服务器例外")) {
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
                        .font(.caption).foregroundStyle(.secondary)
                }
            }

            Section(MDMI18n.t("连接与站点")) {
                LabeledContent(MDMI18n.t("连接超时")) {
                    HStack(spacing: 6) {
                        TextField("", value: $timeout, format: .number)
                            .labelsHidden()
                            .textFieldStyle(.roundedBorder)
                            .frame(width: 72)
                            .onChange(of: timeout) { _, new in
                                DownloadDefaults.setConnectionTimeout(new)
                                timeout = Int(DownloadDefaults.connectionTimeout)
                            }
                        Text(MDMI18n.t("秒（5–600）")).foregroundStyle(.secondary)
                    }
                }
                LabeledContent(MDMI18n.t("最多重试")) {
                    HStack(spacing: 6) {
                        TextField("", value: $maxTries, format: .number)
                            .labelsHidden()
                            .textFieldStyle(.roundedBorder)
                            .frame(width: 72)
                            .onChange(of: maxTries) { _, new in
                                DownloadDefaults.setMaxTries(new)
                                maxTries = DownloadDefaults.maxTries
                            }
                        Text(MDMI18n.t("次（1–100）")).foregroundStyle(.secondary)
                    }
                }
                LabeledContent(MDMI18n.t("重试间隔")) {
                    HStack(spacing: 6) {
                        TextField("", value: $retryWait, format: .number)
                            .labelsHidden()
                            .textFieldStyle(.roundedBorder)
                            .frame(width: 72)
                            .onChange(of: retryWait) { _, new in
                                DownloadDefaults.setRetryWait(new)
                                retryWait = DownloadDefaults.retryWait
                            }
                        Text(MDMI18n.t("秒（0–600）")).foregroundStyle(.secondary)
                    }
                }
                Text(MDMI18n.t("重试间隔是最短等待：服务器要求更长时（429 / 503）按服务器为准。对进行中的任务下次启动生效。"))
                    .font(.caption).foregroundStyle(.secondary)
                HStack(spacing: 8) {
                    Button(MDMI18n.t("站点规则…")) { onOpenSiteRules() }
                    Text(MDMI18n.t("按站点设置 User-Agent、请求头与文件名"))
                        .font(.caption).foregroundStyle(.secondary)
                    Spacer()
                }
                HStack(spacing: 8) {
                    // Deliberately not a switch: there is no curl-impersonate
                    // helper behind it, so a disabled toggle would promise a
                    // capability the app does not have.
                    Text(MDMI18n.t("需要 curl-impersonate 类辅助程序，Siphon 暂不内置。"))
                        .font(.caption).foregroundStyle(.secondary)
                    Spacer()
                }
            }

            Section(MDMI18n.t("DNS 解析")) {
                Picker(MDMI18n.t("解析方式"), selection: $dns.mode) {
                    ForEach(DNSMode.allCases) { Text($0.label).tag($0) }
                }
                switch dns.mode {
                case .system:
                    Text(MDMI18n.t("使用 macOS 系统 DNS；所有引擎一致。"))
                        .font(.caption).foregroundStyle(.secondary)
                case .custom:
                    TextField(MDMI18n.t("DNS 服务器（逗号分隔，如 1.1.1.1, 8.8.8.8）"), text: $dns.servers)
                        .textFieldStyle(.roundedBorder)
                    Text(MDMI18n.t("启动 aria2 时传入 --async-dns-server；curl 通过 --resolve 绑定解析结果；修改后需重启下载引擎。"))
                        .font(.caption).foregroundStyle(.secondary)
                    Text(EngineCapabilities.summary(.customDNS))
                        .font(.caption).foregroundStyle(.tertiary)
                case .doh:
                    TextField(MDMI18n.t("DoH 地址"), text: $dns.dohURL)
                        .textFieldStyle(.roundedBorder)
                    Text(MDMI18n.t("curl 引擎使用 --doh-url；aria2 与系统引擎不支持 DoH，仍走系统 DNS。"))
                        .font(.caption).foregroundStyle(.secondary)
                    Text(EngineCapabilities.summary(.doh))
                        .font(.caption).foregroundStyle(.tertiary)
                case .dot:
                    TextField(MDMI18n.t("DoT 主机"), text: $dns.dotHost)
                        .textFieldStyle(.roundedBorder)
                    Text(MDMI18n.t("DoT 用于应用内解析与测试；curl 通过 --resolve 使用解析结果。"))
                        .font(.caption).foregroundStyle(.secondary)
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
        .formStyle(.grouped)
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
                .font(.caption).foregroundStyle(.secondary)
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
