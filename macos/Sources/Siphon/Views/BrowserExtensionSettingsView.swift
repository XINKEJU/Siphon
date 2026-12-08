import SwiftUI
import AppKit


/// App Settings → 浏览器扩展.
///
/// Three questions, in the order a user asks them: is it connected, how do I
/// connect, and what gets handed over. The rule editors (file types, excluded
/// sites, excluded addresses, minimum size) live on the 文件类型 page — they are
/// the same `BrowserCaptureRules` values, and two editors for one setting is how
/// this page ended up as a wall of text.
struct BrowserExtensionSettingsView: View {
    var onOpenFileTypes: (() -> Void)?

    @Environment(DownloadStore.self) private var store

    @State private var diagnosticsNonce = 0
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

    /// Count only browsers that are installed *and* have reported an extension
    /// handshake. `seen()` also remembers browsers that have since been removed
    /// (or a stale 0.5.x extension), which made this line disagree with the
    /// per-browser rows right below it.
    private var connectedBrowsers: Int {
        let seen = BrowserCaptureRules.seen()
        return NativeMessagingHostInstaller.browsers()
            .filter { $0.installed && seen[$0.seenKey] != nil }
            .count
    }

    var body: some View {
        Form {
            Section("连接状态") {
                HStack(spacing: 8) {
                    Image(systemName: connectedBrowsers > 0
                          ? "checkmark.circle.fill" : "exclamationmark.triangle.fill")
                        .foregroundStyle(connectedBrowsers > 0 ? .green : .orange)
                    Text(connectedBrowsers > 0
                         ? "已连接 \(connectedBrowsers) 个浏览器"
                         : "还没有浏览器连上")
                        .font(.subheadline)
                    Spacer()
                    Button("重新检测") {
                        diagnosticsNonce &+= 1
                    }
                    .controlSize(.small)
                }
                AdvancedDetails("高级：连接状态与技术参数") {
                    BrowserExtensionDiagnosticsView()
                        .id(diagnosticsNonce)
                }
            }

            Section("连接浏览器") {
                BrowserExtensionInstallPanel()
            }

            Section("接管范围") {
                Toggle("也接管浏览器会直接打开的文件", isOn: $captureOpened)
                    .onChange(of: captureOpened) { _, new in
                        BrowserCaptureRules.takesOpenedFiles = new
                    }
                Toggle("接管 .torrent 种子", isOn: $captureTorrents)
                    .onChange(of: captureTorrents) { _, new in
                        BrowserCaptureRules.takesTorrents = new
                    }
                Toggle("保留隐私窗口的下载", isOn: $keepPrivateDownloads)
                    .onChange(of: keepPrivateDownloads) { _, new in
                        store.setKeepPrivateDownloads(new)
                    }
                Toggle("在网页视频上显示「发送到 Siphon」浮钮", isOn: $videoLookup)
                    .onChange(of: videoLookup) { _, new in
                        BrowserCaptureRules.videoLookup = new
                    }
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
                // The size slider only does something while the button exists.
                .disabled(!videoLookup)

                HStack(spacing: 6) {
                    Text("文件类型、排除站点与最小体积").font(.caption)
                        .foregroundStyle(.secondary)
                    Button("去设置") {
                        if let onOpenFileTypes { onOpenFileTypes() }
                    }
                    .controlSize(.small)
                    .disabled(onOpenFileTypes == nil)
                    Spacer()
                }
            }

            Section("接管的浏览器") {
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
            // The diagnostics view reads live state, so only the browser list
            // needs refreshing here.
            diagnosticsNonce &+= 1
            captureBrowsers = BrowserCaptureRules.enabledBrowsers
        }
    }
}
