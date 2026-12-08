import SwiftUI
import AppKit

@MainActor
extension TaskTableRepresentable {
    @MainActor
    final class Coordinator: NSObject, NSTableViewDelegate, NSTableViewDataSource {
        weak var scrollView: NSScrollView?
        weak var tableView: TaskNativeTableView?
        weak var headerView: TaskTableHeaderView?
        var observers: [NSObjectProtocol] = []

        var tasks: [DownloadTask] = []
        var rows: [DownloadTask] = []
        /// Ids of `rows`, cached so `refreshRows` does not allocate two arrays
        /// per call just to detect "same order as last time".
        var rowIDs: [UUID] = []
        var store: DownloadStore?
        var selection: Binding<Set<UUID>>?
        var preview: Binding<DownloadTask?>?
        var dropTargeted: Binding<Bool>?
        var onOpen: ((DownloadTask) -> Void)?
        let theme = MDMThemeStore.shared

        var layoutState = TaskTableLayoutStore.load()
        var sortColumn: TaskTableColumn = .added
        var sortAscending = false
        var filters: [String: String] = [:]
        var isConfiguring = false
        var isSynchronizingSelection = false
        var lastDarkState: Bool?
        /// Last palette/metrics signature `applyTheme()` was run for.
        var lastThemeSignature: String?
        /// Last `filters` contents `syncFilterBadges()` was run for, so the header
        /// is not rebuilt four times a second.
        var lastFilterSignature: String?

        let dateFormatter: DateFormatter = {
            let formatter = DateFormatter()
            formatter.dateStyle = .medium
            formatter.timeStyle = .short
            return formatter
        }()

        func makeScrollView() -> NSScrollView {
            isConfiguring = true
            defer { isConfiguring = false }

            if let saved = layoutState.sortColumn.flatMap(TaskTableColumn.init(rawValue:)) {
                sortColumn = saved
            }
            sortAscending = layoutState.sortAscending
            filters = layoutState.filters ?? [:]

            let table = TaskNativeTableView(frame: .zero)
            table.delegate = self
            table.dataSource = self
            table.target = self
            table.doubleAction = #selector(doubleClicked(_:))
            table.allowsMultipleSelection = true
            table.allowsEmptySelection = true
            table.allowsColumnSelection = false
            table.allowsColumnReordering = true
            table.allowsColumnResizing = true
            table.columnAutoresizingStyle = .noColumnAutoresizing
            table.usesAlternatingRowBackgroundColors = false
            table.selectionHighlightStyle = .regular
            table.gridStyleMask = [.solidHorizontalGridLineMask]
            table.intercellSpacing = NSSize(width: 6, height: 2)
            table.rowSizeStyle = .custom

            let header = TaskTableHeaderView(frame: NSRect(x: 0, y: 0, width: 0, height: 22))
            table.headerView = header
            self.tableView = table
            self.headerView = header

            for columnID in normalizedColumnOrder() {
                guard let kind = TaskTableColumn(rawValue: columnID) else { continue }
                let column = NSTableColumn(identifier: NSUserInterfaceItemIdentifier(kind.rawValue))
                column.title = kind.title
                column.minWidth = 42
                column.maxWidth = 1_500
                let savedWidth = layoutState.widths[kind.rawValue].map { CGFloat($0) }
                column.width = min(1_500, max(42, savedWidth ?? kind.defaultWidth))
                column.resizingMask = .userResizingMask
                column.sortDescriptorPrototype = NSSortDescriptor(key: kind.rawValue, ascending: true)
                column.isHidden = layoutState.hidden.contains(kind.rawValue)
                table.addTableColumn(column)
            }
            table.sortDescriptors = [NSSortDescriptor(key: sortColumn.rawValue,
                                                       ascending: sortAscending)]

            let scroll = NSScrollView(frame: .zero)
            scroll.documentView = table
            scroll.hasVerticalScroller = true
            scroll.hasHorizontalScroller = true
            scroll.autohidesScrollers = true
            scroll.borderType = .noBorder
            scroll.drawsBackground = true
            self.scrollView = scroll

            header.visibilityMenu = { [weak self] index in
                self?.makeHeaderMenu(clickedColumn: index) ?? NSMenu()
            }
            table.contextMenuForRow = { [weak self] row in
                self?.contextMenu(at: row)
            }
            table.dropProviders = { [weak self] providers in
                guard let self, let handler = self.onDrop else { return false }
                return handler(providers)
            }
            table.dropTargeted = { [weak self] targeted in
                self?.dropTargeted?.wrappedValue = targeted
            }
            table.cancelSelection = { [weak self] in
                guard let self, let selection = self.selection else { return }
                if selection.wrappedValue.count > 1 { self.store?.clearSelection() }
            }
            table.appearanceChanged = { [weak self] in self?.appearanceDidChange() }

            for name in [NSTableView.columnDidMoveNotification, NSTableView.columnDidResizeNotification] {
                let observer = NotificationCenter.default.addObserver(
                    forName: name, object: table, queue: .main
                ) { [weak self] _ in
                    Task { @MainActor in self?.columnGeometryChanged() }
                }
                observers.append(observer)
            }
            let columnsObserver = NotificationCenter.default.addObserver(
                forName: .mdmTaskColumnsChanged, object: nil, queue: .main
            ) { [weak self] _ in
                Task { @MainActor in self?.reloadColumnVisibility() }
            }
            observers.append(columnsObserver)
            applyTheme()
            return scroll
        }

        var onDrop: (([NSItemProvider]) -> Bool)?

        func update(tasks: [DownloadTask], store: DownloadStore,
                    selection: Binding<Set<UUID>>, preview: Binding<DownloadTask?>,
                    dropTargeted: Binding<Bool>, onDrop: @escaping ([NSItemProvider]) -> Bool,
                    onOpen: ((DownloadTask) -> Void)?) {
            self.tasks = tasks
            self.store = store
            self.selection = selection
            self.preview = preview
            self.dropTargeted = dropTargeted
            self.onDrop = onDrop
            self.onOpen = onOpen
            // Both of these used to run unconditionally on every store mutation.
            // `applyThemeIfNeeded` is a string comparison; `refreshRows` now
            // repaints only the rows actually on screen.
            applyThemeIfNeeded()
            refreshRows()
        }

        func dismantle() {
            observers.forEach(NotificationCenter.default.removeObserver)
            observers.removeAll()
            tableView?.delegate = nil
            tableView?.dataSource = nil
            tableView?.target = nil
            tableView?.contextMenuForRow = nil
            tableView?.dropProviders = { _ in false }
            tableView?.dropTargeted = { _ in }
            tableView?.cancelSelection = {}
            tableView?.appearanceChanged = nil
            headerView?.visibilityMenu = nil
            store = nil
            onOpen = nil
            onDrop = nil
        }
    }
}
