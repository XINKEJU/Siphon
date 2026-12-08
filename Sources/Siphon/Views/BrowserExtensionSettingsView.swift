import SwiftUI
import AppKit


/// App Settings → 浏览器扩展. A dedicated tab so the extension has an obvious
/// entry instead of living only inside the Integration tab. Values are the same
/// `BrowserCaptureRules` and native-messaging manifests the extension reads.
struct BrowserExtensionSettingsView: View {
    @Environment(DownloadStore.self) private var store

    @State private var seenSummary = BrowserCaptureRules.seenSummary()
    @State private var captureTypes = BrowserCaptureRules.types
    @State private var captureExcludedSites = BrowserCaptureRules.excludedSites
    @State private var captureExcludedAddresses =
        BrowserCaptureRules.excludedAddresses.joined(separator: "\n")
    @State private var captureMinKb = BrowserCaptureRules.minKb
    @State private var captureOpened = BrowserCaptureRules.takesOpenedFiles
    @State private var captureTorrents = BrowserCaptureRules.takesTorrents
    @State private var captureBrowsers = BrowserCaptureRules.enabledBrowsers
    @State private var videoLookup = BrowserCaptureRules.videoLookup
    @State private var panelSize = BrowserCaptureRules.panelSize
    @State private var keepPrivateDownloads = {
        let d = UserDefaults.standard
        return d.object(forKey: "Siphon.keepPrivateDownloads") == nil
            ? true : d.bool(forKey: "Siphon.keepPrivateDownloads")
    }()

    private var gatewayInstalled: Bool { NativeMessagingHostInstaller.isInstalled }
    private var connectedBrowsers: Int { BrowserCaptureRules.seen().count }

    var body: some View {
        Form {
            Section("连接状态") {
                HStack(spacing: 8) {
                    Image(systemName: connectedBrowsers > 0
                          ? "checkmark.circle.fill" : "exclamationmark.triangle.fill")
                        .foregroundStyle(connectedBrowsers > 0 ? .green : .orange)
                    VStack(alignment: .leading, spacing: 2) {
                        Text(connectedBrowsers > 0
                             ? "已连接 \(connectedBrowsers) 个浏览器"
                             : "还没有浏览器连上")
                            .font(.subheadline)
                        Text("连上后，浏览器里的下载会自动交给 Siphon。")
                            .font(.caption).foregroundStyle(.secondary)
                    }
                    Spacer()
                    Button("重新检测") {
                        seenSummary = BrowserCaptureRules.seenSummary()
                    }
                    .controlSize(.small)
                }
                AdvancedDetails("高级：连接状态与技术参数") {
                    VStack(alignment: .leading, spacing: 6) {
                        HStack(spacing: 8) {
                            Circle()
                                .fill(gatewayInstalled ? Color.green : Color.orange)
                                .frame(width: 8, height: 8)
                            Text(gatewayInstalled ? "原生网关已安装" : "原生网关未安装")
                        }
                        Text("网关：\(NativeMessagingHostInstaller.gatewayPath()?.path ?? "未找到 SiphonNM")")
                            .font(.caption.monospaced())
                            .foregroundStyle(.secondary)
                            .textSelection(.enabled)
                        Text("扩展 ID：\(NativeMessagingHostInstaller.chromiumExtensionID)")
                            .font(.caption.monospaced())
                            .foregroundStyle(.secondary)
                            .textSelection(.enabled)
                        Text("上次写入清单的扩展 ID：\(NativeMessagingHostInstaller.lastInstalledExtensionID ?? "尚未写入")")
                            .font(.caption.monospaced())
                            .foregroundStyle(.secondary)
                            .textSelection(.enabled)
                        Text("已连接的浏览器：\n" + seenSummary)
                            .font(.caption).foregroundStyle(.secondary)
                            .textSelection(.enabled)
                            .fixedSize(horizontal: false, vertical: true)
                        Text("当前已安装清单：\n" + NativeMessagingHostInstaller.installedManifestSummary())
                            .font(.caption).foregroundStyle(.secondary)
                            .textSelection(.enabled)
                            .fixedSize(horizontal: false, vertical: true)
                        Text("Safari 扩展需要 Apple 开发者账号与 Xcode 包装，当前未内置。")
                            .font(.caption).foregroundStyle(.tertiary)
                    }
                }
            }
            Section("连接浏览器") {
                BrowserExtensionInstallPanel()
            }
            Section("哪些下载交给 Siphon") {
                Text("改动会立即生效，不需要重启浏览器。不确定就保持默认设置。")
                    .font(.caption).foregroundStyle(.secondary)
                TextField("自动接管的文件类型（空格分隔）", text: $captureTypes)
                    .textFieldStyle(.roundedBorder)
                    .font(.caption.monospaced())
                    .onChange(of: captureTypes) { _, new in
                        BrowserCaptureRules.types = new
                    }
                Button("恢复默认类型") {
                    captureTypes = BrowserCaptureRules.defaultTypes
                    BrowserCaptureRules.types = captureTypes
                }
                .font(.caption)
                TextField("不自动接管的站点（空格分隔，子域一并生效）",
                          text: $captureExcludedSites)
                    .textFieldStyle(.roundedBorder)
                    .onChange(of: captureExcludedSites) { _, new in
                        BrowserCaptureRules.excludedSites = new
                    }
                VStack(alignment: .leading, spacing: 4) {
                    Text("不自动接管的完整地址（每行一个）")
                        .font(.caption).foregroundStyle(.secondary)
                    TextEditor(text: $captureExcludedAddresses)
                        .font(.caption.monospaced())
                        .frame(height: 54)
                        .onChange(of: captureExcludedAddresses) { _, new in
                            BrowserCaptureRules.excludedAddresses = new
                                .split(whereSeparator: { $0.isNewline })
                                .map { $0.trimmingCharacters(in: .whitespaces) }
                                .filter { !$0.isEmpty }
                        }
                }
                HStack {
                    Text("小于 \(captureMinKb) KB 的文件留给浏览器")
                        .font(.caption)
                    Spacer()
                    Stepper("", value: $captureMinKb, in: 0...1_048_576, step: 16)
                        .labelsHidden()
                        .onChange(of: captureMinKb) { _, new in
                            BrowserCaptureRules.minKb = new
                        }
                }
                Toggle("也接管浏览器会直接打开的文件（PDF、音视频等）",
                       isOn: $captureOpened)
                    .onChange(of: captureOpened) { _, new in
                        BrowserCaptureRules.takesOpenedFiles = new
                    }
                Toggle("接管 .torrent（关闭后交给浏览器的种子程序）",
                       isOn: $captureTorrents)
                    .onChange(of: captureTorrents) { _, new in
                        BrowserCaptureRules.takesTorrents = new
                    }
                Toggle("在网页视频上显示「发送到 Siphon」浮钮", isOn: $videoLookup)
                    .onChange(of: videoLookup) { _, new in
                        BrowserCaptureRules.videoLookup = new
                    }
                Text("关闭后，网页视频上不再显示这个按钮。")
                    .font(.caption).foregroundStyle(.tertiary)
                HStack {
                    Text("浮钮大小")
                    Slider(value: $panelSize, in: 0.7...1.6, step: 0.1)
                        .frame(width: 160)
                        .onChange(of: panelSize) { _, new in
                            BrowserCaptureRules.panelSize = new
                        }
                    Text("\(Int(panelSize * 100))%")
                        .font(.caption.monospacedDigit())
                        .foregroundStyle(.secondary)
                }
                Text("调整网页视频上「发送到 Siphon」按钮的大小；改完重新打开浏览器生效。")
                    .font(.caption).foregroundStyle(.tertiary)
                Toggle("在列表中保留隐私窗口的下载（关闭则退出时清除）",
                       isOn: $keepPrivateDownloads)
                    .onChange(of: keepPrivateDownloads) { _, new in
                        store.setKeepPrivateDownloads(new)
                    }
                Text("接管的浏览器").font(.subheadline.weight(.semibold))
                ForEach(BrowserCaptureRules.browserNames, id: \.self) { name in
                    Toggle(name, isOn: Binding(
                        get: { captureBrowsers.contains(name) },
                        set: { on in
                            BrowserCaptureRules.setBrowser(name, enabled: on)
                            captureBrowsers = BrowserCaptureRules.enabledBrowsers
                        }))
                }
            }
        }
        .formStyle(.grouped)
        .onAppear {
            seenSummary = BrowserCaptureRules.seenSummary()
            captureBrowsers = BrowserCaptureRules.enabledBrowsers
        }
    }
}
