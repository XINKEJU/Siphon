import SwiftUI

// MARK: - Archives page (auto-extract + post-process, independent slice)


struct MDMArchivesPage: View {
    @State private var autoExtract = false
    @State private var postProcessEnabled = false
    @State private var postProcessCommand = ""
    @State private var postProcessStatus = ""
    @State private var archiveStatus = ""

    var body: some View {
        Form {
            // `ArchiveManager.lastError` is shared by extraction and the
            // post-process command, so it belongs to the page rather than to
            // either section — an extraction failure used to appear under
            // 「完成后处理命令」, where it read as a problem with the command.
            if !archiveStatus.isEmpty {
                Text(archiveStatus)
                    .font(.caption).foregroundStyle(.orange).textSelection(.enabled)
            }

            Section(MDMI18n.t("归档自动解压")) {
                Toggle(MDMI18n.t("下载完成后自动解压归档文件"), isOn: Binding(
                    get: { autoExtract },
                    set: { autoExtract = $0
                          UserDefaults.standard.set($0, forKey: ArchiveManager.autoExtractKey) }))
                Text(MDMI18n.t("支持 zip / tar(.gz/.bz2/.xz/.tgz) / .gz / 7z / rar。解压到同名文件夹，原文件保留；7z 与 rar 需要 p7zip（brew install p7zip），未安装时会提示而不是静默失败。"))
                    .font(.caption).foregroundStyle(.secondary)
            }
            Section(MDMI18n.t("完成后处理命令")) {
                Toggle(MDMI18n.t("启用后处理命令"), isOn: Binding(
                    get: { postProcessEnabled },
                    set: { postProcessEnabled = $0
                          UserDefaults.standard.set($0, forKey: ArchiveManager.postProcessKey) }))
                TextField(MDMI18n.t("Shell 命令（/bin/sh -c 执行）"), text: $postProcessCommand,
                          prompt: Text(MDMI18n.t("例如：mv \"$SIPHON_DIR\"/* ~/Movies/")))
                    .textFieldStyle(.roundedBorder)
                    .disabled(!postProcessEnabled)
                    .onChange(of: postProcessCommand) { _, v in
                        UserDefaults.standard.set(v, forKey: ArchiveManager.postProcessCommandKey)
                        postProcessStatus = "命令已修改，需重新确认后才会执行"
                    }
                Button(MDMI18n.t("确认并启用命令")) {
                    UserDefaults.standard.set(postProcessCommand,
                                              forKey: ArchiveManager.postProcessCommandKey)
                    ArchiveManager.shared.confirmPostProcessCommand(postProcessCommand)
                    postProcessStatus = "已确认：命令将在下载完成后执行"
                }
                .disabled(!postProcessEnabled
                          || postProcessCommand.trimmingCharacters(in: .whitespaces).isEmpty)
                Text(postProcessStatus).font(.caption).foregroundStyle(.secondary)
                Text(MDMI18n.t("可用环境变量：$SIPHON_FILE / $SIPHON_NAME / $SIPHON_DIR。解压前校验条目路径（拒绝 ../ 与绝对路径）、符号链接及 2 GiB 展开上限，防止 Zip Slip 与解压炸弹。"))
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .onAppear {
            autoExtract = UserDefaults.standard.bool(forKey: ArchiveManager.autoExtractKey)
            postProcessEnabled = UserDefaults.standard.bool(forKey: ArchiveManager.postProcessKey)
            postProcessCommand = UserDefaults.standard.string(forKey: ArchiveManager.postProcessCommandKey) ?? ""
            postProcessStatus = ArchiveManager.shared.isPostProcessConfirmed
                ? "已确认：命令将在下载完成后执行" : "尚未确认命令"
            archiveStatus = ArchiveManager.shared.lastError ?? ""
        }
    }
}
