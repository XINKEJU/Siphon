import SwiftUI
import AppKit

/// Optional helper binaries were previously mentioned as bare `brew install`
/// hints. This section makes them discoverable: what they do, whether they are
/// installed, which version, and a supported action when they are missing.
struct ExternalToolsSection: View {
    @State private var statuses: [String: ExternalTool.Status] = [:]
    @State private var pathDrafts: [String: String] = [:]
    @State private var message: String?

    var body: some View {
        Section {
            ForEach(ExternalTool.allCases) { tool in
                toolRow(tool)
                Divider()
            }
            if let message {
                Text(message).font(.caption).foregroundStyle(.orange)
                    .textSelection(.enabled)
            }
            HStack {
                Button(MDMI18n.t("重新检测")) { refresh() }
                    .controlSize(.small)
                Spacer()
                Text(MDMI18n.t("工具安装在应用包之外，更新 Siphon 不会删除。"))
                    .font(.caption2).foregroundStyle(.tertiary)
            }
        } header: {
            Label(MDMI18n.t("外部工具"), systemImage: "hammer.and.screwdriver")
        }
        .onAppear(perform: refresh)
    }

    @ViewBuilder
    private func toolRow(_ tool: ExternalTool) -> some View {
        let status = statuses[tool.id]
        VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 8) {
                Circle()
                    .fill(status?.available == true ? Color.green : Color.orange)
                    .frame(width: 8, height: 8)
                Text(tool.name).font(.body)
                if let version = status?.version {
                    Text(version).font(.caption2).foregroundStyle(.secondary)
                        .lineLimit(1).truncationMode(.middle)
                }
                Spacer()
                if status?.available == true {
                    Image(systemName: "checkmark.circle.fill")
                        .foregroundStyle(Color.green)
                        .accessibilityLabel(MDMI18n.t("已安装"))
                }
            }
            Text(tool.purpose)
                .font(.caption).foregroundStyle(.secondary)

            if let path = status?.path, status?.available == true {
                HStack(spacing: 6) {
                    Text(path).font(.caption2.monospaced())
                        .foregroundStyle(.tertiary)
                        .lineLimit(1).truncationMode(.middle)
                        .textSelection(.enabled)
                    Button {
                        NSPasteboard.general.clearContents()
                        NSPasteboard.general.setString(path, forType: .string)
                    } label: {
                        Image(systemName: "doc.on.doc")
                    }
                    .buttonStyle(.borderless)
                    .help(MDMI18n.t("复制路径"))
                    .accessibilityLabel(MDMI18n.t("复制路径"))
                }
            } else {
                HStack(spacing: 8) {
                    if tool.supportsDirectInstall {
                        Button(MDMI18n.t("一键安装")) { install(tool) }
                            .controlSize(.small)
                    }
                    if !tool.supportsDirectInstall,
                       ExternalTool.homebrewPath() != nil {
                        Button(MDMI18n.t("在终端安装")) {
                            if !ToolInstaller.openHomebrewInstall(for: tool) {
                                message = MDMI18n.t("未检测到 Homebrew，请复制安装命令手动执行。")
                            }
                        }
                        .controlSize(.small)
                    }
                    Button(MDMI18n.t("复制安装命令")) {
                        NSPasteboard.general.clearContents()
                        NSPasteboard.general.setString(tool.installCommand,
                                                      forType: .string)
                    }
                    .controlSize(.small)
                    Link(MDMI18n.t("打开官网"), destination: tool.homePage)
                        .controlSize(.small)
                }
            }

            HStack(spacing: 6) {
                TextField(MDMI18n.t("自定义路径（可选）"),
                          text: pathDraft(for: tool))
                    .textFieldStyle(.roundedBorder)
                    .font(.caption)
                Button(MDMI18n.t("保存")) {
                    var mutable = tool
                    mutable.customPath = pathDrafts[tool.id] ?? ""
                    refresh()
                }
                .controlSize(.small)
                .disabled((pathDrafts[tool.id] ?? "") == (tool.customPath ?? ""))
            }
        }
        .padding(.vertical, 4)
    }

    private func pathDraft(for tool: ExternalTool) -> Binding<String> {
        Binding(
            get: { pathDrafts[tool.id] ?? tool.customPath ?? "" },
            set: { pathDrafts[tool.id] = $0 }
        )
    }

    private func refresh() {
        for tool in ExternalTool.allCases {
            statuses[tool.id] = tool.status()
            pathDrafts[tool.id] = tool.customPath ?? ""
        }
    }

    private func install(_ tool: ExternalTool) {
        guard tool == .ytdlp else { return }
        message = MDMI18n.t("正在下载并校验 yt-dlp…")
        Task { @MainActor in
            do {
                let result = try await ToolInstaller.installYTDLP()
                message = MDMI18n.t("已安装 %@（%@）", result.asset, result.path)
            } catch {
                message = error.localizedDescription
            }
            refresh()
        }
    }
}
