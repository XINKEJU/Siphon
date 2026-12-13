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
    /// `UpdateChecker` stores these two as plain `UserDefaults`-backed computed
    /// properties, so a switch bound straight to them cannot repaint. Mirror
    /// them here and write through on change.
    @State private var autoCheckEnabled = UpdateChecker.shared.autoCheckEnabled
    @State private var sourceChoice = UpdateChecker.shared.sourceChoice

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
                        Text(MDMI18n.t("原生 macOS 多协议下载管理器"))
                            .font(.caption).foregroundStyle(.secondary)
                        Text(MDMI18n.t("为 macOS 打造，支持网页下载、在线视频、种子和常见网盘。"))
                            .font(.caption).foregroundStyle(.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                    Spacer(minLength: 0)
                }
                AdvancedDetails("高级：下载内核与协议清单") {
                    Text(MDMI18n.t("下载内核：Swift 原生 HTTP/HTTPS/FTP（URLSession 分段）"))
                    Text(MDMI18n.t("P2P：aria2 独立进程，随应用打包（BT / Magnet / Metalink / SFTP）"))
                    Text(MDMI18n.t("原生协议：HTTP/HTTPS/FTP · HLS · DASH · eD2K 传输 · 专用链 · 网关 · libcurl"))
                    Text(MDMI18n.t("界面：SwiftUI · Liquid Glass（macOS 26+）"))
                }
            }

            Section(MDMI18n.t("作者")) {
                HStack(spacing: 8) {
                    Image(systemName: "person.crop.circle")
                        .foregroundStyle(.secondary)
                    Text("XINKEJU")
                    Spacer(minLength: 0)
                    Link("github.com/XINKEJU",
                         destination: URL(string: "https://github.com/XINKEJU/Siphon")!)
                        .help("在浏览器中打开项目主页")
                }
                Text(MDMI18n.t("问题反馈与新版本发布都在 GitHub 上。"))
                    .font(.caption).foregroundStyle(.secondary)
                Text(MDMI18n.t("许可证：MIT。aria2 以独立进程调用，不随本应用分发。"))
                    .font(.caption2).foregroundStyle(.secondary)
            }

            Section(MDMI18n.t("软件更新")) {
                HStack(spacing: 8) {
                    Button(updater.checking ? "检查中…" : "检查更新") {
                        Task { await updater.check() }
                    }
                    .disabled(updater.checking)
                    Text("当前版本 \(UpdateChecker.currentVersion)")
                        .font(.caption).foregroundStyle(.secondary)
                    Spacer(minLength: 0)
                    if let info = updater.available {
                        Text("新版本 \(info.version)")
                            .font(.callout.weight(.medium))
                            .foregroundStyle(.green)
                        Button(updater.installing ? "安装中…" : "下载并安装") {
                            Task { await updater.downloadAndInstall() }
                        }
                        .disabled(updater.installing)
                    }
                }
                if !updater.status.isEmpty {
                    Text(updater.status).font(.caption).foregroundStyle(.secondary)
                }
                if let info = updater.available {
                    let notes = (info.notes ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
                    if !notes.isEmpty {
                        Text(notes)
                            .font(.caption2)
                            .foregroundStyle(.tertiary)
                            .lineLimit(8)
                            .textSelection(.enabled)
                    }
                    if let page = info.pageURL, let url = URL(string: page) {
                        Link("在 GitHub 查看这次发布", destination: url)
                            .font(.caption)
                    }
                }
                Toggle(MDMI18n.t("启动时自动检查更新"), isOn: Binding(
                    get: { autoCheckEnabled },
                    set: { on in
                        autoCheckEnabled = on
                        updater.autoCheckEnabled = on
                    }
                ))
                AdvancedDetails("高级：更新来源与校验规则") {
                    Picker("更新来源", selection: Binding(
                        get: { sourceChoice },
                        set: { choice in
                            sourceChoice = choice
                            updater.sourceChoice = choice
                        })) {
                        ForEach(UpdateChecker.SourceChoice.allCases, id: \.self) { choice in
                            Text(choice.title).tag(choice)
                        }
                    }
                    Text("默认从 \(UpdateChecker.githubRepo) 的 Releases 取最新版本。")
                        .font(.caption2).foregroundStyle(.secondary)
                    if sourceChoice == .feed {
                        TextField("HTTPS 更新源 JSON", text: $updateFeedText)
                            .textFieldStyle(.roundedBorder)
                        HStack(spacing: 10) {
                            Button(MDMI18n.t("保存")) { updater.feedURL = updateFeedText }
                            Spacer(minLength: 0)
                        }
                        Text(MDMI18n.t("自定义更新源必须提供完整 SHA-256 与 Ed25519 签名，否则拒绝安装。"))
                            .font(.caption2).foregroundStyle(.secondary)
                    }
                    Text(MDMI18n.t("安装前会校验资产摘要、bundle ID 与代码签名身份，并经你确认；校验失败即取消，替换失败自动还原。GitHub 未提供摘要的版本只打开发布页面，不做自动替换。"))
                        .font(.caption2).foregroundStyle(.secondary)
                }
            }

            Section {
                Text(MDMI18n.t("无需额外配置即可使用；需要排障信息时，切换到窗口底部的「高级」。"))
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .onAppear { updateFeedText = updater.feedURL }
    }
}
