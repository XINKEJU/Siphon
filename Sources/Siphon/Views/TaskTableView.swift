import SwiftUI
import AppKit

import SwiftUI
import AppKit

/// Native task grid: SwiftUI owns the surrounding chrome, while AppKit provides
/// fourteen real columns, native multi-selection and persistent column geometry.
@MainActor
struct TaskTableRepresentable: NSViewRepresentable {
    let tasks: [DownloadTask]
    let store: DownloadStore
    @Binding var selectedTaskIDs: Set<UUID>
    @Binding var previewTask: DownloadTask?
    @Binding var isDropTargeted: Bool
    let onDrop: ([NSItemProvider]) -> Bool
    let onOpen: ((DownloadTask) -> Void)?

    func makeCoordinator() -> Coordinator { Coordinator() }

    func makeNSView(context: Context) -> NSScrollView {
        context.coordinator.makeScrollView()
    }

    func updateNSView(_ scrollView: NSScrollView, context: Context) {
        context.coordinator.update(
            tasks: tasks,
            store: store,
            selection: $selectedTaskIDs,
            preview: $previewTask,
            dropTargeted: $isDropTargeted,
            onDrop: onDrop,
            onOpen: onOpen
        )
    }

    static func dismantleNSView(_ scrollView: NSScrollView, coordinator: Coordinator) {
        coordinator.dismantle()
    }
}

enum TaskTableColumn: String, CaseIterable {
    case fileName, queue, size, status, timeLeft, transferRate, lastTry
    case description, added, source, peers, shareRatio, uploadSpeed, saveTo

    var title: String {
        switch self {
        case .fileName: return MDMI18n.t("column.fileName")
        case .queue: return MDMI18n.t("column.queue")
        case .size: return MDMI18n.t("column.size")
        case .status: return MDMI18n.t("column.status")
        case .timeLeft: return MDMI18n.t("column.timeLeft")
        case .transferRate: return MDMI18n.t("column.rate")
        case .lastTry: return MDMI18n.t("column.lastTry")
        case .description: return MDMI18n.t("column.description")
        case .added: return MDMI18n.t("column.added")
        case .source: return MDMI18n.t("column.source")
        case .peers: return MDMI18n.t("column.peers")
        case .shareRatio: return MDMI18n.t("column.shareRatio")
        case .uploadSpeed: return MDMI18n.t("column.uploadSpeed")
        case .saveTo: return MDMI18n.t("column.saveTo")
        }
    }

    var defaultWidth: CGFloat {
        switch self {
        case .fileName: return 260
        case .queue: return 70
        case .size: return 86
        case .status: return 110
        case .timeLeft: return 84
        case .transferRate: return 100
        case .lastTry: return 140
        case .description: return 140
        case .added: return 140
        case .source: return 180
        case .peers: return 70
        case .shareRatio: return 90
        case .uploadSpeed: return 105
        case .saveTo: return 220
        }
    }
}

struct TaskTableLayout: Codable {
    var order: [String] = TaskTableColumn.allCases.map(\.rawValue)
    var widths: [String: Double] = [:]
    var hidden: [String] = []
    /// Per-column filters: column rawValue → substring. MDM keeps one filter
    /// per column instead of a single global search field. Optional so layout
    /// files written before this field existed still decode.
    var filters: [String: String]?
    var sortColumn: String? = TaskTableColumn.added.rawValue
    var sortAscending = false
}

/// Single source of truth for the persisted 14-column layout, shared by the
/// list and the 「显示列…」dialog.
enum TaskTableLayoutStore {
    static let defaultsKey = "Siphon.mdm.taskTable.layout.v1"

    static func load() -> TaskTableLayout {
        guard let data = UserDefaults.standard.data(forKey: defaultsKey),
              let decoded = try? JSONDecoder().decode(TaskTableLayout.self, from: data) else {
            return TaskTableLayout()
        }
        return decoded
    }

    static func save(_ layout: TaskTableLayout) {
        if let data = try? JSONEncoder().encode(layout) {
            UserDefaults.standard.set(data, forKey: defaultsKey)
        }
    }
}

/// The header is a single compact strip: clicking a column title sorts by it,
