import SwiftUI
import AppKit
import UniformTypeIdentifiers

/// keeps the thumbnail visible while the list is being scanned.
struct MDMPreviewPane: View {
    @Environment(DownloadStore.self) private var store
    @ObservedObject private var theme = MDMThemeStore.shared
    let task: DownloadTask?

    @State private var thumbnail: NSImage?

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 6) {
                Label("预览", systemImage: "eye")
                    .font(theme.font(size: 13, weight: .semibold))
                Spacer()
            }
            .padding(.horizontal, 14)
            .padding(.vertical, 10)
            Divider()

            if let task {
                content(task)
            } else {
                VStack(spacing: 8) {
                    Image(systemName: "eye.slash")
                        .font(theme.font(size: 30))
                        .foregroundStyle(.tertiary)
                    Text("未选择任务")
                        .font(theme.font(size: 12, weight: .semibold))
                    Text("选中一个下载后在这里预览缩略图。")
                        .font(theme.font(size: 11))
                        .foregroundStyle(.secondary)
                        .multilineTextAlignment(.center)
                }
                .padding(24)
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            }
        }
        .background(theme.color(.surface))
        .foregroundStyle(theme.color(.text))
        .task(id: task?.id) { await loadThumbnail() }
    }

    private func content(_ task: DownloadTask) -> some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 14) {
                ZStack {
                    RoundedRectangle(cornerRadius: 10)
                        .fill(theme.color(.surfaceRaised))
                    if let thumbnail {
                        Image(nsImage: thumbnail)
                            .resizable()
                            .scaledToFit()
                            .clipShape(RoundedRectangle(cornerRadius: 10))
                    } else {
                        Image(systemName: placeholderSymbol(task))
                            .font(theme.font(size: 48))
                            .foregroundStyle(.tertiary)
                    }
                }
                .frame(height: 190)

                VStack(alignment: .leading, spacing: 6) {
                    Text(task.name)
                        .font(theme.font(size: 13, weight: .semibold))
                        .lineLimit(3)
                    HStack(spacing: 6) {
                        ProtocolBadge(proto: task.protocol)
                        Text(task.state.displayName)
                            .font(theme.font(size: 11))
                            .foregroundStyle(.secondary)
                    }
                    infoRow("大小", Formatting.bytes(task.progress.totalBytes))
                    infoRow("已下载", Formatting.bytes(task.progress.downloadedBytes))
                    infoRow("进度", Formatting.percent(task.progress.percent))
                    if let host = task.source.host {
                        infoRow("来源", host)
                    }
                }

                if task.state == .completed {
                    HStack(spacing: 8) {
                        Button {
                            store.openWithDefaultApp(task)
                        } label: {
                            Label("打开", systemImage: "arrow.up.forward.app")
                        }
                        .disabled(!FileManager.default.fileExists(atPath: task.destination.path))

                        Button {
                            NSWorkspace.shared.activateFileViewerSelecting([task.destination])
                        } label: {
                            Label("在访达中显示", systemImage: "folder")
                        }
                        .disabled(!FileManager.default.fileExists(atPath: task.destination.path))
                    }
                    .buttonStyle(.bordered)
                    .controlSize(.small)
                } else {
                    Text("下载完成后可在此预览缩略图。")
                        .font(theme.font(size: 11))
                        .foregroundStyle(.tertiary)
                }
            }
            .padding(14)
            .frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    private func infoRow(_ title: String, _ value: String) -> some View {
        HStack(alignment: .firstTextBaseline) {
            Text(title)
                .font(theme.font(size: 11))
                .foregroundStyle(.secondary)
            Spacer(minLength: 8)
            Text(value)
                .font(theme.monoFont(size: 11))
                .lineLimit(1)
                .truncationMode(.middle)
        }
    }

    private func placeholderSymbol(_ task: DownloadTask) -> String {
        switch task.protocol {
        case .hls, .dash: return "film"
        case .bittorrent, .magnet, .metalink, .ed2k: return "arrow.triangle.2.circlepath"
        default:
            switch MDMCategory.categorize(fileName: task.name) {
            case .video: return "film"
            case .music: return "music.note"
            case .compressed: return "archivebox"
            case .documents: return "doc.text"
            default: return "doc"
            }
        }
    }

    private func loadThumbnail() async {
        thumbnail = nil
        guard let task,
              FileManager.default.fileExists(atPath: task.destination.path) else { return }
        let url = task.destination
        // Images preview in place; other types fall back to the Finder icon
        // (Quick Look's full preview is still available via ⌘Y).
        if UTType(filenameExtension: url.pathExtension.lowercased())?.conforms(to: .image) == true,
           let image = NSImage(contentsOf: url) {
            thumbnail = image
        } else {
            let icon = NSWorkspace.shared.icon(forFile: url.path)
            icon.size = NSSize(width: 256, height: 256)
            thumbnail = icon
        }
    }
}

/// macOS 15 can drop the built-in toolbar title so the custom “下载 ＋” unit
/// can sit in its place; older systems keep the native title.
