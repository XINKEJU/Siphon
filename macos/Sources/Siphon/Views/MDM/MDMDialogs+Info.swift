import SwiftUI
import AppKit

// MARK: - 最近下载（MDM Recent 视图）

/// In-app Recent view: MDM's recent list is a data view with on-disk info, not
/// only an automation endpoint. Newest completion first; actions act on files.
struct MDMRecentDialog: View {
    @Environment(DownloadStore.self) private var store
    @ObservedObject private var theme = MDMThemeStore.shared
    @Binding var isPresented: Bool

    private static let relative: RelativeDateTimeFormatter = {
        let formatter = RelativeDateTimeFormatter()
        formatter.unitsStyle = .short
        return formatter
    }()

    private var recent: [DownloadTask] {
        Array(store.tasks
            .filter { $0.state == .completed }
            .sorted { lhs, rhs in
                let l = lhs.completedAt ?? lhs.lastAttemptAt ?? lhs.createdAt
                let r = rhs.completedAt ?? rhs.lastAttemptAt ?? rhs.createdAt
                return l > r
            }
            .prefix(50))
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text(MDMI18n.t("最近下载")).font(.headline)
                Spacer()
                Text(MDMI18n.t("%@ 项", recent.count)).font(.caption).foregroundStyle(.secondary)
            }

            if recent.isEmpty {
                ContentUnavailableView("还没有完成的下载", systemImage: "clock",
                                       description: Text(MDMI18n.t("任务完成后会按完成时间出现在这里。")))
                    .frame(height: 260)
            } else {
                ScrollView {
                    VStack(spacing: 0) {
                        ForEach(recent) { task in
                            row(task)
                            Divider()
                        }
                    }
                }
                .frame(height: 320)
            }

            HStack {
                Spacer()
                Button(MDMI18n.t("action.close")) { isPresented = false }
                    .keyboardShortcut(.defaultAction)
            }
        }
        .padding(18)
        .frame(width: 600)
        .background(theme.color(.surface))
        .foregroundStyle(theme.color(.text))
        .dynamicTypeSize(theme.dynamicTypeSize)
    }

    private func row(_ task: DownloadTask) -> some View {
        HStack(spacing: 10) {
            Image(systemName: icon(task))
                .font(theme.font(size: 16))
                .foregroundStyle(Color.accentColor)
                .frame(width: 22)
            VStack(alignment: .leading, spacing: 2) {
                Text(task.name)
                    .font(theme.font(size: 12, weight: .medium))
                    .lineLimit(1)
                    .truncationMode(.middle)
                HStack(spacing: 6) {
                    if task.progress.totalBytes > 0 {
                        Text(Formatting.bytes(task.progress.totalBytes))
                    }
                    Text(Self.relative.localizedString(
                        for: task.completedAt ?? task.lastAttemptAt ?? task.createdAt,
                        relativeTo: Date()))
                }
                .font(theme.font(size: 10))
                .foregroundStyle(.secondary)
            }
            Spacer(minLength: 6)
            Button(MDMI18n.t("打开")) { store.openWithDefaultApp(task) }
                .disabled(!FileManager.default.fileExists(atPath: task.destination.path))
            Button(MDMI18n.t("显示")) {
                NSWorkspace.shared.activateFileViewerSelecting([task.destination])
            }
            .disabled(!FileManager.default.fileExists(atPath: task.destination.path))
        }
        .buttonStyle(.borderless)
        .controlSize(.small)
        .padding(.vertical, 6)
    }

    private func icon(_ task: DownloadTask) -> String {
        switch MDMCategory.categorize(fileName: task.name) {
        case .video: return "film"
        case .music: return "music.note"
        case .compressed: return "archivebox"
        case .documents: return "doc.text"
        case .programs: return "app.dashed"
        default: return "doc"
        }
    }
}

// MARK: - 键盘快捷键表（MDM Help → Keyboard shortcuts）

/// The shortcut table MDM keeps in `docs/keyboard-shortcuts.md` and shows in
/// Help. Keys mirror Siphon's actual menu bindings (Ctrl on MDM maps to ⌘).
struct MDMShortcutsDialog: View {
    @ObservedObject private var theme = MDMThemeStore.shared
    @Binding var isPresented: Bool

    private struct Item: Identifiable {
        let keys: String
        let action: String
        var id: String { keys + action }
    }

    private struct Group: Identifiable {
        let title: String
        let items: [Item]
        var id: String { title }
    }

    private let groups: [Group] = [
        Group(title: "添加与查找", items: [
            Item(keys: "⌘N", action: "添加 URL"),
            Item(keys: "⌘O", action: "添加种子 / Metalink"),
            Item(keys: "⌘B", action: "从剪贴板批量导入"),
            Item(keys: "⌘F", action: "查找"),
            Item(keys: "⌘G", action: "查找下一个"),
            Item(keys: "⌘K", action: MDMI18n.t("palette.shortcut"))
        ]),
        Group(title: "所选任务", items: [
            Item(keys: "⌥↩", action: "属性"),
            Item(keys: "⌘Y", action: "快速查看"),
            Item(keys: "⌘A", action: MDMI18n.t("全选")),
            Item(keys: "⌘⌫", action: "删除（先确认）"),
            Item(keys: "⇧⌘C", action: "拷贝所选链接"),
            Item(keys: "Esc", action: "取消选择")
        ]),
        Group(title: "传输", items: [
            Item(keys: "⌃⌘P", action: "暂停所选"),
            Item(keys: "⌃⌘R", action: "继续所选"),
            Item(keys: "⇧⌘Q", action: "启动队列"),
            Item(keys: "⌥⌘Q", action: "停止队列"),
            Item(keys: "⇧⌘K", action: "删除已完成")
        ]),
        Group(title: "视图与窗口", items: [
            Item(keys: "⌥⌘I", action: "显示 / 隐藏侧边栏"),
            Item(keys: "⌥⌘P", action: "显示 / 隐藏预览窗格"),
            Item(keys: "⇧⌘D", action: "下载弹窗"),
            Item(keys: "⌘,", action: "设置"),
            Item(keys: "⌘Q", action: "退出 Siphon")
        ])
    ]

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(MDMI18n.t("键盘快捷键")).font(.headline)

            ScrollView {
                VStack(alignment: .leading, spacing: 14) {
                    ForEach(groups) { group in
                        VStack(alignment: .leading, spacing: 4) {
                            Text(group.title)
                                .font(.caption.weight(.semibold))
                                .foregroundStyle(.secondary)
                            ForEach(group.items) { item in
                                HStack(spacing: 10) {
                                    Text(item.keys)
                                        .font(theme.monoFont(size: 11))
                                        .padding(.horizontal, 6)
                                        .padding(.vertical, 2)
                                        .background(theme.color(.surfaceRaised),
                                                    in: RoundedRectangle(cornerRadius: 4))
                                        .frame(width: 74, alignment: .leading)
                                    Text(item.action).font(theme.font(size: 12))
                                    Spacer()
                                }
                            }
                        }
                    }
                }
                .padding(.trailing, 4)
            }
            .frame(height: 360)

            HStack {
                Text(MDMI18n.t("MDM 文档中的 Ctrl 在 macOS 上对应 ⌘。"))
                    .font(.caption).foregroundStyle(.secondary)
                Spacer()
                Button(MDMI18n.t("action.close")) { isPresented = false }
                    .keyboardShortcut(.defaultAction)
            }
        }
        .padding(18)
        .frame(width: 480)
        .background(theme.color(.surface))
        .foregroundStyle(theme.color(.text))
        .dynamicTypeSize(theme.dynamicTypeSize)
    }
}
