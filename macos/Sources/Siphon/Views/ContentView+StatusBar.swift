import SwiftUI
import AppKit
import UniformTypeIdentifiers

extension ContentView {

    // MARK: - Status bar

    var statusBar: some View {
        HStack(spacing: 16) {
            let active = store.tasks.filter { $0.state == .active }
            let totalSpeed = active.map { $0.progress.speedBytesPerSec }.reduce(Int64(0), +)
            let totalRemaining = active.reduce(Int64(0)) {
                $0 + max(0, $1.progress.totalBytes - $1.progress.downloadedBytes)
            }
            let queued = store.tasks.filter { $0.state == .pending || $0.state == .paused }.count

            Label {
                Text("\(active.count) \(MDMI18n.t("status.downloading"))")
                    .font(theme.font(size: 11))
            } icon: {
                Image(systemName: "arrow.down.circle.fill")
                    .foregroundStyle(theme.color(.success))
                    .font(theme.font(size: 10))
            }

            if queued > 0 {
                Label {
                    Text("\(queued) \(MDMI18n.t("status.queued"))")
                        .font(theme.font(size: 11))
                } icon: {
                    Image(systemName: "clock").foregroundStyle(.orange).font(theme.font(size: 10))
                }
            }

            if let note = network.status.displayText {
                Label {
                    Text(note).font(theme.font(size: 11, weight: .semibold))
                } icon: {
                    Image(systemName: network.status.symbolName)
                        .foregroundStyle(.orange).font(theme.font(size: 10))
                }
                .help(store.networkPauseReason?.displayText ?? "当前网络状态")
            }

            if store.selectedTaskIDs.count > 1 {
                Label {
                    Text("已选 \(store.selectedTaskIDs.count) 项")
                        .font(theme.font(size: 11, weight: .semibold))
                } icon: {
                    Image(systemName: "checkmark.circle.fill")
                        .foregroundStyle(Color.accentColor).font(theme.font(size: 10))
                }
                Button("取消") { store.clearSelection() }
                    .buttonStyle(.plain).font(theme.font(size: 11)).foregroundStyle(.secondary)
            }

            if totalSpeed > 0 {
                Label {
                    Text("\(formatBytes(totalSpeed))/s")
                        .font(theme.monoFont(size: 11))
                } icon: {
                    Image(systemName: "speedometer").foregroundStyle(.blue).font(theme.font(size: 10))
                }
            }

            if totalSpeed > 0, totalRemaining > 0 {
                Label {
                    Text("剩余 \(Formatting.eta(downloaded: 0, total: totalRemaining, speed: totalSpeed))")
                        .font(theme.monoFont(size: 11))
                } icon: {
                    Image(systemName: "hourglass").foregroundStyle(.secondary).font(theme.font(size: 10))
                }
                .help("按当前总速度估算的剩余时间")
            }

            Spacer()

            Button {
                NSWorkspace.shared.open(store.downloadDirectory)
            } label: {
                Label {
                    Text(store.downloadDirectory.lastPathComponent)
                        .font(theme.font(size: 11)).lineLimit(1).truncationMode(.middle)
                } icon: {
                    Image(systemName: "folder").font(theme.font(size: 10))
                }
                .foregroundStyle(.secondary)
            }
            .buttonStyle(.plain)
            .help("在访达中打开下载目录")
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 6)
        .background(theme.color(.surfaceRaised))
    }

}
