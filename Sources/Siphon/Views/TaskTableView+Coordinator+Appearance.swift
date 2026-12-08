import SwiftUI
import AppKit

@MainActor
extension TaskTableRepresentable.Coordinator {

        /// Cheap identity for "the palette and metrics the cells were built with".
        /// `updateNSView` runs on every store mutation — four times a second per
        /// active download — so the full `applyTheme()` (which walks every
        /// available row view and forces `tile()`) must not run unless one of
        /// these actually changed.
        var themeSignature: String {
            let custom = theme.customTheme.map { "\($0.name)/\($0.roles.count)" } ?? "-"
            return "\(theme.theme.rawValue)|\(theme.appearance.rawValue)|\(theme.isDark)|\(theme.scale)|\(custom)"
        }

        func applyThemeIfNeeded() {
            let signature = themeSignature
            guard lastThemeSignature != signature else { return }
            lastThemeSignature = signature
            applyTheme()
        }

        func applyTheme() {
            guard let tableView = (self.tableView as TaskNativeTableView?), let headerView else { return }
            lastThemeSignature = themeSignature
            tableView.backgroundColor = color(.listBackground)
            tableView.gridColor = color(.groupLine)
            tableView.rowHeight = theme.scaled(22)
            tableView.intercellSpacing = NSSize(width: theme.scaled(6), height: theme.scaled(2))
            scrollView?.backgroundColor = color(.listBackground)
            // Neither reloadData nor reloadData(forRowIndexes:) recreates row
            // views, so their cached backgrounds would keep the old palette.
            tableView.enumerateAvailableRowViews { rowView, row in
                guard let rowView = rowView as? TaskTableRowView else { return }
                rowView.rowBackground = self.color(row.isMultiple(of: 2) ? .listRow : .listRowAlternate)
                rowView.selectionBackground = self.color(.selection)
                rowView.needsDisplay = true
            }
            headerView.sync(columns: tableView.tableColumns, theme: theme)
            scrollView?.tile()
            lastDarkState = theme.isDark
        }

        /// Triggered by the table view's own appearance change (system dark/light
        /// switch or an in-app appearance choice). Repaints cells and row views
        /// even if SwiftUI has not re-evaluated the representable yet.
        func appearanceDidChange() {
            guard let tableView = (self.tableView as TaskNativeTableView?) else { return }
            let dark = theme.isDark
            guard dark != lastDarkState else { return }
            applyTheme()
            refreshRows()
            tableView.needsDisplay = true
        }

        func color(_ role: MDMRole) -> NSColor {
            NSColor(theme.color(role))
        }

        func normalizedColumnOrder() -> [String] {
            let all = TaskTableColumn.allCases.map(\.rawValue)
            var result = layoutState.order.filter { all.contains($0) }
            var seen = Set(result)
            result = result.filter { seen.remove($0) != nil }
            result.append(contentsOf: all.filter { !result.contains($0) })
            return result
        }

        func saveLayout() {
            guard let tableView = (self.tableView as TaskNativeTableView?) else { return }
            layoutState.order = tableView.tableColumns.map { $0.identifier.rawValue }
            layoutState.widths = Dictionary(uniqueKeysWithValues: tableView.tableColumns.map {
                ($0.identifier.rawValue, Double($0.width))
            })
            layoutState.hidden = tableView.tableColumns.filter(\.isHidden).map {
                $0.identifier.rawValue
            }
            layoutState.sortColumn = sortColumn.rawValue
            layoutState.sortAscending = sortAscending
            layoutState.filters = filters
            TaskTableLayoutStore.save(layoutState)
        }

        @objc func columnGeometryChanged() {
            guard !isConfiguring else { return }
            saveLayout()
            if let tableView {
                headerView?.sync(columns: tableView.tableColumns, theme: theme)
            }
        }

        /// Applies a layout written by the 「显示列…」dialog without echoing our
        /// own column state back to disk.
        func reloadColumnVisibility() {
            guard let tableView = (self.tableView as TaskNativeTableView?) else { return }
            layoutState = TaskTableLayoutStore.load()
            let hidden = Set(layoutState.hidden)
            for column in tableView.tableColumns {
                column.isHidden = hidden.contains(column.identifier.rawValue)
            }
            applyTheme()
            refreshRows()
        }

        func makeHeaderMenu(clickedColumn: Int) -> NSMenu {
            let menu = NSMenu()
            guard let tableView = (self.tableView as TaskNativeTableView?) else { return menu }

            if clickedColumn >= 0, tableView.tableColumns.indices.contains(clickedColumn),
               let kind = TaskTableColumn(rawValue: tableView.tableColumns[clickedColumn].identifier.rawValue) {
                let filterItem = TaskActionMenuItem(title: "过滤「\(kind.title)」…") { [weak self] in
                    self?.promptFilter(kind)
                }
                menu.addItem(filterItem)
                if filters[kind.rawValue] != nil {
                    let clearItem = TaskActionMenuItem(title: "清除该列过滤") { [weak self] in
                        guard let self else { return }
                        self.filters.removeValue(forKey: kind.rawValue)
                        self.saveLayout()
                        self.refreshRows()
                    }
                    menu.addItem(clearItem)
                }
                menu.addItem(.separator())
            }

            for column in tableView.tableColumns {
                guard let kind = TaskTableColumn(rawValue: column.identifier.rawValue) else { continue }
                let item = TaskActionMenuItem(title: kind.title) { [weak self, weak column] in
                    guard let self, let column else { return }
                    let visibleCount = tableView.tableColumns.filter { !$0.isHidden }.count
                    if !column.isHidden && visibleCount <= 1 {
                        NSSound.beep()
                        return
                    }
                    column.isHidden.toggle()
                    self.saveLayout()
                    self.applyTheme()
                    self.refreshRows()
                }
                item.state = column.isHidden ? .off : .on
                menu.addItem(item)
            }

            if !filters.isEmpty {
                menu.addItem(.separator())
                menu.addItem(TaskActionMenuItem(title: "清除所有过滤器") { [weak self] in
                    self?.clearFilters()
                })
            }
            menu.addItem(.separator())
            menu.addItem(TaskActionMenuItem(title: "显示列…") {
                NotificationCenter.default.post(name: .mdmShowColumns, object: nil)
            })
            return menu
        }
}
