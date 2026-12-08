import SwiftUI
import AppKit
import UniformTypeIdentifiers

/// bar and the Tasks menu, so all three paths share one store implementation.
struct BatchSelectionPanel: View {
    @Environment(DownloadStore.self) private var store
    @ObservedObject private var theme = MDMThemeStore.shared

    var body: some View {
        let selected = store.selectedTasks
        let ids = store.selectedTaskIDs
        let totalBytes = selected.reduce(Int64(0)) { $0 + $1.progress.totalBytes }
        let doneBytes = selected.reduce(Int64(0)) { $0 + $1.progress.downloadedBytes }

        ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                VStack(alignment: .leading, spacing: 4) {
                    Text("已选 \(selected.count) 项").font(.title3.weight(.semibold))
                    Text("批量暂停、继续、拷贝链接或删除这一组任务")
                        .font(.caption).foregroundStyle(.secondary)
                }
                VStack(alignment: .leading, spacing: 7) {
                    row("总大小", totalBytes > 0 ? Formatting.bytes(totalBytes) : "—")
                    row("已下载", Formatting.bytes(doneBytes))
                    if totalBytes > 0 {
                        ProgressView(value: min(1, Double(doneBytes) / Double(max(1, totalBytes))))
                            .progressViewStyle(.linear)
                        row("完成度", Formatting.percent(Double(doneBytes) / Double(max(1, totalBytes))))
                    }
                }
                Divider()
                VStack(alignment: .leading, spacing: 8) {
                    HStack(spacing: 8) {
                        Button { store.pauseTasks(ids) } label: { Label("暂停", systemImage: "pause.fill") }
                        Button { store.resumeTasks(ids) } label: { Label("继续", systemImage: "play.fill") }
                    }
                    HStack(spacing: 8) {
                        Button { _ = store.copyLinks(ids) } label: { Label("拷贝链接", systemImage: "link") }
                        Button(role: .destructive) { store.requestDelete(ids) } label: {
                            Label("删除…", systemImage: "trash")
                        }
                    }
                    Button { store.clearSelection() } label: {
                        Label("取消选择", systemImage: "xmark.circle")
                    }
                }
                .buttonStyle(.bordered)
                .controlSize(.small)
                Divider()
                VStack(alignment: .leading, spacing: 5) {
                    Text("包含任务").font(.caption).foregroundStyle(.secondary)
                    ForEach(selected.prefix(12)) { task in
                        HStack(spacing: 6) {
                            Image(systemName: stateIcon(task.state))
                                .font(theme.font(size: 10))
                            Text(task.name).font(.caption).lineLimit(1).truncationMode(.middle)
                            Spacer(minLength: 4)
                            Text(Formatting.percent(task.progress.percent))
                                .font(.caption2.monospacedDigit()).foregroundStyle(.tertiary)
                        }
                    }
                    if selected.count > 12 {
                        Text("…还有 \(selected.count - 12) 项")
                            .font(.caption2).foregroundStyle(.tertiary)
                    }
                }
            }
            .padding(14)
            .frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    private func stateIcon(_ state: DownloadState) -> String {
        switch state {
        case .completed: return "checkmark.circle.fill"
        case .error: return "exclamationmark.circle.fill"
        case .paused: return "pause.circle.fill"
        default: return "arrow.down.circle.fill"
        }
    }

    private func row(_ title: String, _ value: String) -> some View {
        HStack {
            Text(title).font(.caption).foregroundStyle(.secondary)
            Spacer()
            Text(value).font(.caption.monospacedDigit())
        }
    }
}
