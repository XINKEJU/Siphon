import SwiftUI

/// Archive integrity check + one-tap re-download for a completed archive.
/// Kept in its own file so `TaskDetailView` stays under the 500-line rule.
struct ArchiveVerifySection: View {
    @Environment(DownloadStore.self) private var store
    let task: DownloadTask
    @Binding var result: ArchiveManager.VerifyResult?

    var body: some View {
        Section(MDMI18n.t("归档完整性")) {
            Button {
                result = ArchiveManager.shared.verify(task.destination)
            } label: {
                Label(MDMI18n.t("校验归档"), systemImage: "checkmark.seal")
            }
            .accessibilityLabel(MDMI18n.t("校验归档"))
            if let result {
                switch result {
                case .ok:
                    Label(MDMI18n.t("归档完整"), systemImage: "checkmark.circle.fill")
                        .foregroundStyle(.green).font(.caption)
                case .corrupted(let detail):
                    VStack(alignment: .leading, spacing: 6) {
                        Label(MDMI18n.t("归档可能损坏"), systemImage: "exclamationmark.triangle.fill")
                            .foregroundStyle(.orange).font(.caption)
                        Text(detail).font(.caption2).foregroundStyle(.secondary)
                            .textSelection(.enabled)
                        Button {
                            redownload()
                        } label: {
                            Label(MDMI18n.t("重新下载"), systemImage: "arrow.clockwise")
                        }
                        .accessibilityLabel(MDMI18n.t("重新下载"))
                    }
                case .missingTool(let hint):
                    Text("\(MDMI18n.t("缺少校验工具"))：\(hint)")
                        .font(.caption).foregroundStyle(.orange)
                case .unsupported:
                    Text(MDMI18n.t("此格式没有可用的结构校验，请用下载校验和判断。"))
                        .font(.caption).foregroundStyle(.secondary)
                case .missingFile:
                    Text(MDMI18n.t("目标文件不存在，无法校验。"))
                        .font(.caption).foregroundStyle(.orange)
                }
            }
        }
    }

    /// Re-submit the original source with the original options and checksum.
    /// The existing destination-conflict policy produces a fresh filename, so a
    /// corrupt copy is never overwritten in place before the new one completes.
    ///
    /// `exactDirectory` pins the new task to the folder the original landed in:
    /// that folder already contains the category / file-type subfolder, so going
    /// through the normal save-to resolution again would either nest
    /// `视频/视频` or silently drop the file into the default download folder.
    private func redownload() {
        store.add(urlString: task.source.absoluteString,
                  name: task.name,
                  queueName: task.queueName,
                  options: task.options,
                  checksum: task.checksum,
                  priority: task.priority,
                  exactDirectory: task.destination.deletingLastPathComponent())
    }
}
