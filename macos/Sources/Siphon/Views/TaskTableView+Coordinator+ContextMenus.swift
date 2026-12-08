import SwiftUI
import AppKit

@MainActor
extension TaskTableRepresentable.Coordinator {

        // MARK: - Native context menus

        func contextMenu(at row: Int) -> NSMenu? {
            guard let tableView = (self.tableView as TaskNativeTableView?), rows.indices.contains(row), let store else { return nil }
            if !tableView.isRowSelected(row) {
                isSynchronizingSelection = true
                tableView.selectRowIndexes(IndexSet(integer: row), byExtendingSelection: false)
                isSynchronizingSelection = false
                selection?.wrappedValue = [rows[row].id]
            }
            return store.selectedTasks.count > 1
                ? batchContextMenu(store: store) : singleContextMenu(for: rows[row], store: store)
        }

        func action(_ title: String, _ handler: @escaping () -> Void) -> NSMenuItem {
            TaskActionMenuItem(title: title, handler: handler)
        }

        func reveal(_ tasks: [DownloadTask]) {
            let urls = tasks.map(\.destination).filter {
                FileManager.default.fileExists(atPath: $0.path)
            }
            if !urls.isEmpty { NSWorkspace.shared.activateFileViewerSelecting(urls) }
        }

        func batchContextMenu(store: DownloadStore) -> NSMenu {
            let menu = NSMenu()
            let ids = store.selectedTaskIDs
            let selected = store.selectedTasks
            let canPause = selected.contains { $0.state == .active || $0.state == .pending }
            let canResume = selected.contains { $0.state == .paused || $0.state == .error }
            let heading = NSMenuItem(title: "已选 \(selected.count) 项", action: nil, keyEquivalent: "")
            heading.isEnabled = false
            menu.addItem(heading)
            menu.addItem(.separator())
            if canPause { menu.addItem(action("暂停") { store.pauseTasks(ids) }) }
            if canResume { menu.addItem(action("继续") { store.resumeTasks(ids) }) }
            menu.addItem(action("拷贝 \(selected.count) 条链接") { _ = store.copyLinks(ids) })
            let revealItem = action("在访达中显示") { [weak self] in self?.reveal(selected) }
            revealItem.isEnabled = selected.contains {
                FileManager.default.fileExists(atPath: $0.destination.path)
            }
            menu.addItem(revealItem)
            menu.addItem(.separator())
            menu.addItem(speedMenu(store: store, ids: ids))
            menu.addItem(priorityMenu(store: store, ids: ids))
            menu.addItem(.separator())
            menu.addItem(action("从列表移除（保留文件）") { store.removeTasks(ids) })
            menu.addItem(action("删除任务及文件") { store.requestDelete(ids) })
            menu.addItem(.separator())
            menu.addItem(action("取消选择") { store.clearSelection() })
            return menu
        }

        func singleContextMenu(for task: DownloadTask, store: DownloadStore) -> NSMenu {
            let menu = NSMenu()
            if task.state == .active || task.state == .pending {
                menu.addItem(action("暂停") { store.pause(task.id) })
            }
            if task.state == .paused || task.state == .error {
                menu.addItem(action("继续") { store.resume(task.id) })
            }
            if FileManager.default.fileExists(atPath: task.destination.path) {
                menu.addItem(action("快速查看") {
                    QuickLookController.shared.present(urls: [task.destination])
                })
            }
            if task.state == .completed {
                menu.addItem(action("用默认应用打开") { store.openWithDefaultApp(task) })
                menu.addItem(action("在访达中显示") {
                    NSWorkspace.shared.activateFileViewerSelecting([task.destination])
                })
            } else if store.isPreviewable(task) {
                menu.addItem(action("边下边播") { [weak self] in self?.preview?.wrappedValue = task })
            }
            menu.addItem(action("显示详情…") { [weak self] in self?.onOpen?(task) })
            menu.addItem(.separator())
            menu.addItem(speedMenu(store: store, ids: [task.id], task: task))
            menu.addItem(priorityMenu(store: store, ids: [task.id], task: task))
            menu.addItem(.separator())
            menu.addItem(action("拷贝链接") {
                NSPasteboard.general.clearContents()
                NSPasteboard.general.setString(task.source.absoluteString, forType: .string)
            })
            if !store.selectedTaskIDs.isEmpty {
                menu.addItem(action("取消选择") { store.clearSelection() })
            }
            menu.addItem(action("从列表移除（保留文件）") { store.remove(task.id) })
            menu.addItem(action("删除任务及文件") { store.requestDelete([task.id]) })
            return menu
        }

        func speedMenu(store: DownloadStore, ids: Set<UUID>,
                               task: DownloadTask? = nil) -> NSMenuItem {
            let submenu = NSMenu(title: "限速")
            func setLimit(_ value: Int64?) {
                if let task { store.setTaskSpeedLimit(task.id, value) }
                else { store.setSpeedLimit(ids, bytesPerSec: value) }
            }
            submenu.addItem(action("不限速") { setLimit(nil) })
            submenu.addItem(action("512 KB/s") { setLimit(524288) })
            submenu.addItem(action("1 MB/s") { setLimit(1_048_576) })
            submenu.addItem(action("5 MB/s") { setLimit(5_242_880) })
            let item = NSMenuItem(title: "限速", action: nil, keyEquivalent: "")
            item.submenu = submenu
            return item
        }

        func priorityMenu(store: DownloadStore, ids: Set<UUID>,
                                  task: DownloadTask? = nil) -> NSMenuItem {
            let submenu = NSMenu(title: "优先级")
            for (title, value) in [("高", 1), ("普通", 0), ("低", -1)] {
                let item = action(title) {
                    if let task { store.setTaskPriority(task.id, value) }
                    else { store.setPriority(ids, value) }
                }
                if let task, task.priority == value { item.state = .on }
                submenu.addItem(item)
            }
            let item = NSMenuItem(title: "优先级", action: nil, keyEquivalent: "")
            item.submenu = submenu
            return item
        }
}
