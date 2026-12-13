import SwiftUI
import AppKit
import UniformTypeIdentifiers

struct MDMRemotePage: View {
    @Environment(DownloadStore.self) private var store

    var body: some View {
        Form {
            Section(MDMI18n.t("连接方式")) {
                Toggle(MDMI18n.t("浏览器接管（原生消息）"), isOn: Binding(
                    get: { store.browserCaptureEnabled },
                    set: { store.setBrowserCaptureEnabled($0) }
                ))
                Toggle(MDMI18n.t("自动化 API / MCP"), isOn: Binding(
                    get: { store.mcpEnabled },
                    set: { store.setMCPEnabled($0) }
                ))
                Toggle(MDMI18n.t("远程设备配对（MDXP）"), isOn: Binding(
                    get: { store.mdxpEnabled },
                    set: { store.setMDXPEnabled($0) }
                ))
                AdvancedDetails("高级：接口与令牌") {
                    Text(MDMI18n.t("本机接口 127.0.0.1:17801 使用 0600 令牌文件；远程配对使用设备码。"))
                        .font(.caption.monospaced())
                        .foregroundStyle(.secondary)
                }
            }
        }
        .formStyle(.grouped)
    }
}


struct MDMAccountsPage: View {
    @ObservedObject private var theme = MDMThemeStore.shared
    @State private var debrid = DebridService.shared
    @State private var cnl = CnLService.shared
    @State private var tokens: [String: String] = [:]
    @State private var messages: [String: String] = [:]
    @State private var testing: String?

    var body: some View {
        Form {
            Section(MDMI18n.t("网盘加速解析")) {
                Toggle(MDMI18n.t("启用网盘加速解析"), isOn: Binding(
                    get: { debrid.enabled },
                    set: { debrid.enabled = $0 }
                ))

                ForEach(debrid.providers, id: \.id) { provider in
                    providerRow(provider)
                }

            }

            Section("Click'n'Load 2") {
                Toggle(MDMI18n.t("启用本地接收（127.0.0.1:%@）", String(cnl.port)), isOn: Binding(
                    get: { cnl.enabled },
                    set: { cnl.enabled = $0 }
                ))
                Toggle(MDMI18n.t("收到链接后自动加入队列"), isOn: Binding(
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
                            Text(MDMI18n.t("待确认的链接（%@）", cnl.pending.count)).font(.subheadline)
                            Spacer()
                            Button(MDMI18n.t("全部加入")) { cnl.confirmAll() }
                            Button(MDMI18n.t("全部忽略")) { cnl.rejectAll() }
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
                                    Button(MDMI18n.t("加入")) { cnl.confirm(request.id) }
                                    Button(MDMI18n.t("忽略")) { cnl.reject(request.id) }
                                }
                            }
                            .padding(6)
                            .background(.quaternary.opacity(0.4), in: RoundedRectangle(cornerRadius: 5))
                        }
                    }
                }

            }
        }
        .formStyle(.grouped)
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
                Button(MDMI18n.t("测试")) { test(provider) }
                    .disabled(tokens[provider.id, default: ""].isEmpty)
            }
            LabeledContent(MDMI18n.t("API 令牌")) {
                HStack(spacing: 8) {
                    SecureField("", text: Binding(
                        get: { tokens[provider.id] ?? "" },
                        set: { tokens[provider.id] = $0 }
                    ))
                    .labelsHidden()
                    .textFieldStyle(.roundedBorder)
                    Button(MDMI18n.t("保存")) {
                        let ok = debrid.setToken(tokens[provider.id] ?? "", for: provider.id)
                        messages[provider.id] = ok ? "已保存到钥匙串" : "保存失败"
                    }
                }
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


struct MDMSoundsPage: View {
    @AppStorage("Siphon.notificationsEnabled") private var notifyEnabled = true
    @State private var enabled: [SoundEvent: Bool] = [:]
    @State private var names: [SoundEvent: String] = [:]
    @State private var files: [SoundEvent: String] = [:]
    @State private var expanded: Set<SoundEvent> = []

    var body: some View {
        Form {
            Section(MDMI18n.t("通知")) {
                Toggle(MDMI18n.t("下载完成 / 失败时推送系统通知"), isOn: $notifyEnabled)
                Text(MDMI18n.t("第一次使用需要允许通知；关闭后不再弹出横幅。提示音与通知互不影响。"))
                    .font(.caption).foregroundStyle(.secondary)
            }

            Section(MDMI18n.t("事件提示音")) {
                // Four events used to take three rows each (switch, picker,
                // buttons) and fill the whole pane. Now each event is one row:
                // name, current sound, disclosure chevron, switch at the trailing
                // edge. The sound controls live in a single row revealed on demand.
                ForEach(SoundEvent.allCases) { event in
                    HStack(spacing: 8) {
                        Text(event.title)
                        Spacer(minLength: 8)
                        Text(soundLabel(for: event))
                            .font(.caption)
                            .foregroundStyle(.secondary)
                            .lineLimit(1)
                        Button { toggleExpansion(event) } label: {
                            Image(systemName: expanded.contains(event)
                                  ? "chevron.down" : "chevron.right")
                                .foregroundStyle(.secondary)
                        }
                        .buttonStyle(.borderless)
                        .frame(width: 20)
                        Toggle("", isOn: enabledBinding(event)).labelsHidden()
                    }
                    if expanded.contains(event) {
                        LabeledContent(MDMI18n.t("提示音")) {
                            HStack(spacing: 8) {
                                Picker("", selection: nameBinding(event)) {
                                    ForEach(SoundEvent.systemSounds, id: \.self) { Text($0).tag($0) }
                                }
                                .labelsHidden()
                                .frame(width: 140)
                                .disabled(!(files[event] ?? "").isEmpty)
                                Button(MDMI18n.t("试听")) { event.play() }
                                // `files[event]` is "" (not nil) when no custom
                                // sound is set; `fileButtonTitle` keeps the button
                                // from rendering as a blank gray pill.
                                Button(fileButtonTitle(for: event)) {
                                    chooseFile(for: event)
                                }
                                .frame(maxWidth: 150)
                                if !(files[event] ?? "").isEmpty {
                                    Button(MDMI18n.t("用系统声音")) {
                                        event.customFile = nil
                                        files[event] = ""
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
        .formStyle(.grouped)
        .onAppear {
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

    /// The compact row shows which sound is active so the controls can stay
    /// collapsed until the user actually wants to change one.
    private func soundLabel(for event: SoundEvent) -> String {
        let path = files[event] ?? ""
        if !path.isEmpty { return (path as NSString).lastPathComponent }
        return names[event] ?? event.defaultSound
    }

    private func toggleExpansion(_ event: SoundEvent) {
        if expanded.contains(event) { expanded.remove(event) }
        else { expanded.insert(event) }
    }

    private func fileButtonTitle(for event: SoundEvent) -> String {
        let path = files[event] ?? ""
        guard !path.isEmpty else { return MDMI18n.t("选择文件…") }
        return (path as NSString).lastPathComponent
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


struct MDMRegionalPage: View {
    private struct Language: Identifiable {
        let code: String
        let name: String
        var id: String { code }
    }

    private var languages: [Language] {
        MDMI18n.availableLanguages.map {
            Language(code: $0.code,
                     name: MDMI18n.shared.isReviewed($0.code)
                        ? $0.name : $0.name + MDMI18n.machineTranslatedSuffix)
        }
    }

    @State private var selected = MDMI18n.shared.language
    @ObservedObject private var theme = MDMThemeStore.shared

    var body: some View {
        Form {
            Section(MDMI18n.t("语言与外观")) {
                Picker(MDMI18n.t("界面语言"), selection: $selected) {
                    ForEach(languages) { Text($0.name).tag($0.code) }
                }
                .onChange(of: selected) { _, newValue in MDMI18n.shared.language = newValue }

                if MDMI18n.rtlLanguages.contains(selected) {
                    Label(MDMI18n.t("该语言使用从右到左布局（RTL），界面将自动镜像。"), systemImage: "arrow.left.arrow.right")
                        .font(.caption).foregroundStyle(.secondary)
                }

                Picker(MDMI18n.t("主题"), selection: $theme.theme) {
                    ForEach(MDMTheme.allCases) { Text($0.displayName).tag($0) }
                }
                HStack(spacing: 8) {
                    Button(MDMI18n.t("导入主题…")) { importTheme() }
                    if let custom = theme.customTheme {
                        Text(custom.name).font(.caption).foregroundStyle(.secondary)
                        Button(MDMI18n.t("移除")) { theme.clearCustomTheme() }.font(.caption)
                    }
                }
                Text(MDMI18n.t("可以从文件导入自己配好的配色方案。"))
                    .font(.caption).foregroundStyle(.secondary)

                Picker(MDMI18n.t("外观"), selection: $theme.appearance) {
                    Text(MDMI18n.t("跟随系统")).tag(MDMAppearance.system)
                    Text(MDMI18n.t("浅色")).tag(MDMAppearance.light)
                    Text(MDMI18n.t("深色")).tag(MDMAppearance.dark)
                }

                HStack(spacing: 10) {
                    Text(MDMI18n.t("界面缩放"))
                    Slider(value: $theme.scale, in: 1.0...2.0, step: 0.05)
                    Text("\(Int(theme.scale * 100))%")
                        .font(.caption.monospacedDigit())
                        .foregroundStyle(.secondary)
                        .frame(width: 40, alignment: .trailing)
                }

                Text(MDMI18n.t("共 %@ 种语言，其中 %@ 种已人工校对，带「机器翻译」标记的是自动翻译，专有名词可能不准。", MDMI18n.availableLanguages.count, MDMI18n.reviewedCount))
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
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


struct MDMProxySocksPage: View {
    @State private var proxyType: ManualProxy.ProxyType = .http
    @State private var host = ""
    @State private var port = ""
    @State private var username = ""
    @State private var password = ""
    /// `ProxyRouter` is a plain class over `UserDefaults`, so the switches need
    /// a local mirror to repaint; without it they froze right after a click.
    @State private var pacEnabled = ProxyRouter.shared.enabled
    @State private var manualProxyEnabled = ProxyRouter.shared.manualEnabled
    @State private var statusRevision = 0

    var body: some View {
        Form {
            Section(MDMI18n.t("系统代理 / PAC")) {
                Toggle(MDMI18n.t("自动使用系统代理 / PAC 脚本"), isOn: Binding(
                    get: { pacEnabled },
                    set: { on in
                        pacEnabled = on
                        ProxyRouter.shared.enabled = on
                        statusRevision += 1
                    }))
                Text(MDMI18n.t("开启后下载按系统代理设置（含 PAC 自动配置）走代理；本地回环地址始终直连。"))
                    .font(.caption).foregroundStyle(.secondary)
                Text(EngineCapabilities.summary(.pacProxy))
                    .font(.caption).foregroundStyle(.tertiary)
            }
            Section(MDMI18n.t("手动代理")) {
                Toggle(MDMI18n.t("启用手动代理"), isOn: Binding(
                    get: { manualProxyEnabled },
                    set: { on in
                        manualProxyEnabled = on
                        ProxyRouter.shared.manualEnabled = on
                        statusRevision += 1
                    }))
                if manualProxyEnabled {
                    Picker(MDMI18n.t("类型"), selection: $proxyType) {
                        Text("HTTP").tag(ManualProxy.ProxyType.http)
                        Text("SOCKS5").tag(ManualProxy.ProxyType.socks5)
                    }
                    LabeledContent(MDMI18n.t("地址")) {
                        TextField("", text: $host, prompt: Text("127.0.0.1"))
                            .labelsHidden()
                            .textFieldStyle(.roundedBorder)
                    }
                    LabeledContent(MDMI18n.t("端口")) {
                        TextField("", text: $port, prompt: Text("1080"))
                            .labelsHidden()
                            .textFieldStyle(.roundedBorder)
                            .frame(width: 100)
                    }
                    LabeledContent(MDMI18n.t("用户名（可选）")) {
                        TextField("", text: $username)
                            .labelsHidden()
                            .textFieldStyle(.roundedBorder)
                    }
                    LabeledContent(MDMI18n.t("密码（可选）")) {
                        SecureField("", text: $password)
                            .labelsHidden()
                            .textFieldStyle(.roundedBorder)
                    }
                    HStack(spacing: 10) {
                        Button(MDMI18n.t("保存")) { save() }
                            .disabled(host.trimmingCharacters(in: .whitespaces).isEmpty
                                      || Int(port) == nil)
                        Spacer(minLength: 0)
                    }
                    Text(MDMI18n.t("手动代理优先于系统 PAC；留空用户名即无认证，密码保存在系统钥匙串。"))
                        .font(.caption).foregroundStyle(.secondary)
                    Text(EngineCapabilities.summary(.manualProxy))
                        .font(.caption).foregroundStyle(.tertiary)
                }
            }
            Section(MDMI18n.t("当前状态")) {
                HStack(spacing: 8) {
                    Circle().fill(statusColor).frame(width: 8, height: 8)
                    Text(statusText).font(.caption).foregroundStyle(.secondary)
                }
                .id(statusRevision)
            }
        }
        .formStyle(.grouped)
        .onAppear { load() }
    }

    private var statusColor: Color {
        if manualProxyEnabled, ProxyRouter.shared.manualProxy.isValid { return .green }
        if pacEnabled { return .blue }
        return .secondary
    }
    private var statusText: String {
        if manualProxyEnabled, ProxyRouter.shared.manualProxy.isValid {
            let m = ProxyRouter.shared.manualProxy
            return "手动 \(m.type.rawValue.uppercased()) \(m.host):\(m.port)"
        }
        if pacEnabled {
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
        statusRevision += 1
    }
}
