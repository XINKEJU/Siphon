import SwiftUI
import AppKit
import UniformTypeIdentifiers

extension ContentView {

    // MARK: - List

    var taskList: some View {
        TaskListView(searchText: searchText,
                     category: category,
                     selectedQueue: selectedQueue,
                     onSelect: { task in
                        store.selectedTaskID = task.id
                        // MDM: double-clicking a row opens that task's own
                        // progress window (one window per download).
                        MDMProgressPanelController.shared.show(taskID: task.id, store: store)
                     })
    }

    func findNext() {
        guard !searchText.isEmpty else { return }
        let needle = searchText.lowercased()
        let tasks = store.tasks.sorted { $0.createdAt > $1.createdAt }
        let start = tasks.firstIndex { $0.id == store.selectedTaskID } ?? -1
        if let match = tasks.dropFirst(start + 1).first(where: {
            $0.name.lowercased().contains(needle)
                || $0.source.absoluteString.lowercased().contains(needle)
        }) {
            store.selectedTaskID = match.id
        }
    }

    // MARK: - Preview column

    @ViewBuilder
    var inspectorPanel: some View {
        if store.selectedTaskIDs.count > 1 {
            BatchSelectionPanel()
        } else if let task = selectedTask {
            TaskDetailView(task: task)
        } else {
            VStack(spacing: 10) {
                Image(systemName: "sidebar.right")
                    .font(theme.font(size: 34))
                    .foregroundStyle(.tertiary)
                Text("未选择任务")
                    .font(.headline)
                Text("点击列表中的任务，详情会显示在这里。")
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .multilineTextAlignment(.center)
            }
            .padding(24)
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        }
    }

    // MARK: - Status bar

}
