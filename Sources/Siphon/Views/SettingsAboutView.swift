import SwiftUI
import AppKit

/// 关于 tab（应用信息 / 软件更新）。
///
/// Uses the same Form + grouped style as every other settings tab so switching
/// tabs does not change the visual system. Implementation details stay behind
/// a disclosure instead of being the first thing a user reads.
struct AboutSettingsView: View {
    private let updater = UpdateChecker.shared
    @State private var updateFeedText = ""

    var body: some View {
        Form {
            Section {
                HStack(spacing: 12) {
                    // The real bundled app icon, not a placeholder SF Symbol.
                    Image(nsImage: NSApplication.shared.applicationIconImage)
                        .resizable()
                        .frame(width: 56, height: 56)
                    VStack(alignment: .leading, spacing: 3) {
                        Text("Siphon").font(.title3.weight(.semibold))
                        Text("原生 macOS 多协议下载管理器")
                            .font(.caption).foregroundStyle(.secondary)
                        Text("为 macOS 打造，支持网页下载、在线视频、种子和常见网盘。")
                            .font(.caption).foregroundStyle(.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                    Spacer(minLength: 0)
                }
                AdvancedDetails("高级：下载内核与协议清单") {
                    Text("下载内核：Swift 原生 HTTP/HTTPS/FTP（URLSession 分段）")
                    Text("P2P：aria2 独立进程，随应用打包（BT / Magnet / Metalink / SFTP）")
                    Text("原生协议：HTTP/HTTPS/FTP · HLS · DASH · eD2K 传输 · 专用链 · 网关 · libcurl")
                    Text("界面：SwiftUI · Liquid Glass（macOS 26+）")
                }
            }

            Section("软件更新") {
                HStack {
                    Button(updater.checking ? "检查中…" : "检查更新") {
                        Task { await updater.check() }
                    }
                    .disabled(updater.checking)
                    if let info = updater.available {
                        Text("新版本 \(info.version)").foregroundStyle(.green)
                        Button(updater.installing ? "安装中…" : "下载并安装") {
                            Task { await updater.downloadAndInstall() }
                        }
                        .disabled(updater.installing)
                        .controlSize(.small)
                    }
                    Spacer(minLength: 0)
                }
                if !updater.status.isEmpty {
                    Text(updater.status).font(.caption).foregroundStyle(.secondary)
                }
                Toggle("启动时自动检查更新", isOn: Binding(
                    get: { updater.autoCheckEnabled },
                    set: { updater.autoCheckEnabled = $0 }
                ))
                AdvancedDetails("高级：自定义更新源与校验规则") {
                    HStack {
                        TextField("HTTPS 更新源 JSON（如 GitHub Releases latest.json）", text: $updateFeedText)
                            .textFieldStyle(.roundedBorder)
                        Button("保存") { updater.feedURL = updateFeedText }
                    }
                    if !UpdateChecker.defaultFeedURL.isEmpty {
                        Text("当前使用内置默认更新源；清空并保存即可关闭。")
                            .font(.caption2).foregroundStyle(.tertiary)
                    }
                    Text("默认无更新源，保持静默。更新源与更新包地址均要求 HTTPS，feed 必须提供完整 SHA-256；安装前还会校验 bundle ID 与代码签名身份，并经用户确认。校验失败即取消，替换失败自动还原。adhoc 构建下更新源哈希是唯一信任根；正式分发请启用 Developer ID 签名与公证。")
                        .font(.caption2).foregroundStyle(.tertiary)
                }
            }

            Section {
                Text("无需额外配置即可使用；需要排障信息时，切换到窗口底部的「高级」。")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .onAppear { updateFeedText = updater.feedURL }
    }
}
