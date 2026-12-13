import SwiftUI

/// 系统集成 tab（外部工具 / GitHub 镜像 / MCP / MDXP / Webhook / RSS /
/// BT 增强 / UPnP / eD2K 服务器 / 插件 / 远程配对 / aria2 引擎）。
///
/// 剪贴板、视频解析、本地接口、代理、站点规则、归档与通知都在各自的专页里，
/// 这里不再重复：同一个开关出现在两页、旁边挨着不同的控件，是这个窗口最难
/// 读懂的地方。每项设置只留一个归属页。
struct IntegrationSettingsView: View {
    @Environment(DownloadStore.self) var store

    // RSS subscriptions
    @State var feedURLText = ""

    // Webhooks
    @State var webhooks: [WebhookManager.Endpoint] = []
    @State var webhookURLText = ""

    // BitTorrent enhancement
    @State var trackerBlacklistText = ""
    @State var seedRatio: Double = 0
    @State var seedTime: Int = 0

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

    @State var webhookAllowPrivate = UserDefaults.standard.bool(
        forKey: WebhookPolicy.allowPrivateKey)
    @State var webhookStatus = ""
    @State var webhookDeliveryStatus = ""

    @AppStorage(DownloadDefaults.btSequentialDefaultKey) var btSequentialByDefault = false
    @AppStorage(DownloadDefaults.btCheckIntegrityDefaultKey) var btCheckIntegrityByDefault = false

    var body: some View {
        Form {
            ExternalToolsSection()
            githubMirrorsSection
            mcpSection
            mdxpBridgeSection
            webhookSection
            rssSection
            bittorrentSection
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
            webhookAllowPrivate = UserDefaults.standard.bool(forKey: WebhookPolicy.allowPrivateKey)
            webhookDeliveryStatus = WebhookManager.shared.lastError ?? ""
            ed2kServersText = ED2KServerList.shared.servers
                .map { "\($0.host):\($0.port)" }.joined(separator: "\n")
            ed2kKadText = ED2KServerList.shared.kadBootstrap.joined(separator: "\n")
            pluginItems = PluginHost.shared.pluginInfos
            pairedDevices = RemotePairing.shared.devices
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
