import SwiftUI

/// 集成 tab（剪贴板 / yt-dlp / 本地接口 / MCP / Webhook / RSS / BT 增强 /
/// 每主机规则 / 归档后处理 / UPnP / eD2K 服务器 / 插件 / 远程配对 / aria2 引擎）。
struct IntegrationSettingsView: View {
    @Environment(DownloadStore.self) var store

    // RSS subscriptions
    @State var feedURLText = ""

    // Webhooks
    @State var webhooks: [WebhookManager.Endpoint] = []
    @State var webhookURLText = ""

    // BitTorrent enhancement + per-host
    @State var trackerBlacklistText = ""
    @State var seedRatio: Double = 0
    @State var seedTime: Int = 0
    @State var perHostRules: [PerHostRule] = []
    @State var newHostText = ""

    // Archive auto-extract + post-process
    @State var autoExtract = false
    @State var postProcessEnabled = false
    @State var postProcessCommand = ""

    // eD2K servers / Kad bootstrap
    @State var ed2kServersText = ""
    @State var ed2kKadText = ""

    // UPnP / NAT-PMP
    @State var btPortText = "6881"
    @State var natResult = ""

    // Plugin sandbox
    @State var pluginItems: [PluginHost.PluginInfo] = []

    // Remote pairing (MDXP)
    @State var pairingCode = ""
    @State var pairingActive = false
    @State var pairingDeviceName = ""
    @State var pairedDevices: [RemotePairing.PairedDevice] = []

    // Local API token
    @State var apiToken = LocalAuthToken.current()
    @State var postProcessStatus = ""
    @State var archiveStatus = ""
    @State var webhookAllowPrivate = UserDefaults.standard.bool(
        forKey: WebhookPolicy.allowPrivateKey)
    @State var webhookStatus = ""
    @State var webhookDeliveryStatus = ""

    // Site rules + cookie cache
    @State var siteRules: [SiteRule] = []
    @State var newSiteHost = ""
    @State var cookieHostCount = 0

    // Proxy settings
    @State var proxyManualEnabled = false
    @State var proxyType: ManualProxy.ProxyType = .http
    @State var proxyHost = ""
    @State var proxyPort = ""
    @State var proxyUsername = ""
    @State var proxyPassword = ""
    @State var proxyPACEnabled = false

    // Notifications
    @AppStorage("Siphon.notificationsEnabled") var notificationsEnabled = true
    /// Observable defaults: a `Binding` that only writes `UserDefaults` never
    /// asks SwiftUI to redraw, so these two switches used to look dead.
    @AppStorage(PreferenceKey.clipboardMode) var clipboardMode = "notify"
    @AppStorage(PreferenceKey.ytdlp) var ytdlpEnabled = false
    @AppStorage(YtDlpResolver.SubtitleChoice.defaultKey)
    var subtitleChoice: YtDlpResolver.SubtitleChoice = .none
    @AppStorage(DownloadDefaults.btSequentialDefaultKey) var btSequentialByDefault = false
    @AppStorage(DownloadDefaults.btCheckIntegrityDefaultKey) var btCheckIntegrityByDefault = false

    var body: some View {
        Form {
            clipboardSection
            ytdlpSection
            ExternalToolsSection()
            browserSection
            proxySection
            githubMirrorsSection
            notificationSection
            siteRulesSection
            mcpSection
            mdxpBridgeSection
            webhookSection
            rssSection
            bittorrentSection
            perHostSection
            archiveSection
            upnpSection
            ed2kSection
            pluginSection
            pairingSection
            aria2Section
        }
        .formStyle(.grouped)
        .onAppear {
            reloadWebhooks()
            trackerBlacklistText = TrackerManager.shared.blacklist.joined(separator: "\n")
            seedRatio = UserDefaults.standard.double(forKey: "Siphon.seedRatio")
            seedTime = UserDefaults.standard.integer(forKey: "Siphon.seedTime")
            btPortText = String(Aria2Bootstrap.btListenPort)
            perHostRules = PerHostSettings.shared.rules
            autoExtract = UserDefaults.standard.bool(forKey: ArchiveManager.autoExtractKey)
            postProcessEnabled = UserDefaults.standard.bool(forKey: ArchiveManager.postProcessKey)
            postProcessCommand = UserDefaults.standard.string(forKey: ArchiveManager.postProcessCommandKey) ?? ""
            postProcessStatus = ArchiveManager.shared.isPostProcessConfirmed
                ? "已确认：命令将在下载完成后执行" : "尚未确认命令"
            archiveStatus = ArchiveManager.shared.lastError ?? ""
            webhookAllowPrivate = UserDefaults.standard.bool(forKey: WebhookPolicy.allowPrivateKey)
            webhookDeliveryStatus = WebhookManager.shared.lastError ?? ""
            ed2kServersText = ED2KServerList.shared.servers
                .map { "\($0.host):\($0.port)" }.joined(separator: "\n")
            ed2kKadText = ED2KServerList.shared.kadBootstrap.joined(separator: "\n")
            pluginItems = PluginHost.shared.pluginInfos
            pairedDevices = RemotePairing.shared.devices
            siteRules = SiteRuleStore.shared.rules
            cookieHostCount = CookieJar.shared.hostCount
            // Proxy
            proxyPACEnabled = ProxyRouter.shared.enabled
            proxyManualEnabled = ProxyRouter.shared.manualEnabled
            let mp = ProxyRouter.shared.manualProxy
            proxyType = mp.type
            proxyHost = mp.host
            proxyPort = mp.port > 0 ? String(mp.port) : ""
            proxyUsername = mp.username
            proxyPassword = mp.password
        }
        .onChange(of: btPortText) { _, newValue in
            guard let port = UInt16(newValue), port > 0,
                  // `onAppear` replays the saved port into the text field; that
                  // is not a user edit and must not overwrite a NAT result.
                  port != Aria2Bootstrap.btListenPort else { return }
            Aria2Bootstrap.btListenPort = port
            natResult = "BT 监听端口已设为 \(port)；重启 aria2 引擎后生效。"
        }
    }
}
