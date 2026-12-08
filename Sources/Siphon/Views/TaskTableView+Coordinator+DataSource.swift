import SwiftUI
import AppKit

@MainActor
extension TaskTableRepresentable.Coordinator {

        func refreshRows() {
            guard let tableView = (self.tableView as TaskNativeTableView?) else { return }
            let previousIDs = rowIDs
            // Empty in, empty out: a download list with nothing in it must not
            // pay for a sort and a reload on every store mutation.
            if tasks.isEmpty && rows.isEmpty {
                restoreSelection()
                return
            }
            rows = tasks.filter { matchesFilters($0) }
            rows.sort { lhs, rhs in
                let result = compare(lhs, rhs, column: sortColumn)
                if result == .orderedSame {
                    return lhs.id.uuidString < rhs.id.uuidString
                }
                return sortAscending ? result == .orderedAscending : result == .orderedDescending
            }
            let newIDs = rows.map(\.id)
            rowIDs = newIDs
            if previousIDs != newIDs {
                tableView.reloadData()
            } else if !rows.isEmpty {
                // Repaint only what is on screen. Off-screen rows are rebuilt
                // from `rows` by `viewFor` when they scroll in, so reloading the
                // whole table here was pure waste — at 4 Hz per active download
                // it was the main source of scroll jank with large lists.
                let visible = tableView.rows(in: tableView.visibleRect)
                if visible.location != NSNotFound, visible.length > 0 {
                    let start = max(0, visible.location)
                    let end = min(NSMaxRange(visible), rows.count)
                    if start < end {
                        tableView.reloadData(
                            forRowIndexes: IndexSet(integersIn: start..<end),
                            columnIndexes: IndexSet(integersIn: 0..<tableView.numberOfColumns))
                    }
                }
            }
            restoreSelection()
            syncFilterBadgesIfNeeded()
        }

        func matchesFilters(_ task: DownloadTask) -> Bool {
            for (key, needle) in filters where !needle.isEmpty {
                guard let column = TaskTableColumn(rawValue: key) else { continue }
                if !text(for: task, column: column)
                    .localizedCaseInsensitiveContains(needle) { return false }
            }
            return true
        }

        /// Rebuild the header only when the filter set or the UI language moved:
        /// column titles and the "▾" marker do not depend on task state.
        func syncFilterBadgesIfNeeded() {
            let signature = MDMI18n.shared.language + "|" + filters.keys.sorted()
                .map { "\($0)=\(filters[$0] ?? "")" }
                .joined(separator: "\u{1}")
            guard lastFilterSignature != signature else { return }
            lastFilterSignature = signature
            syncFilterBadges()
        }

        func syncFilterBadges() {
            guard let tableView = (self.tableView as TaskNativeTableView?) else { return }
            for column in tableView.tableColumns {
                guard let kind = TaskTableColumn(rawValue: column.identifier.rawValue) else { continue }
                column.title = filters[kind.rawValue].map { _ in kind.title + " ▾" } ?? kind.title
            }
            headerView?.sync(columns: tableView.tableColumns, theme: theme)
        }

        func promptFilter(_ column: TaskTableColumn) {
            let alert = NSAlert()
            alert.messageText = "过滤「\(column.title)」"
            alert.informativeText = "只显示该列包含此文本的任务。留空则清除该列过滤。"
            let field = NSTextField(frame: NSRect(x: 0, y: 0, width: 260, height: 24))
            field.stringValue = filters[column.rawValue] ?? ""
            alert.accessoryView = field
            alert.addButton(withTitle: "应用")
            alert.addButton(withTitle: "取消")
            guard alert.runModal() == .alertFirstButtonReturn else { return }
            let value = field.stringValue.trimmingCharacters(in: .whitespaces)
            if value.isEmpty {
                filters.removeValue(forKey: column.rawValue)
            } else {
                filters[column.rawValue] = value
            }
            saveLayout()
            refreshRows()
        }

        func clearFilters() {
            filters.removeAll()
            saveLayout()
            refreshRows()
        }

        func restoreSelection() {
            guard let tableView = (self.tableView as TaskNativeTableView?), let selection else { return }
            let ids = selection.wrappedValue
            let indexes = IndexSet(rows.enumerated().compactMap { index, task in
                ids.contains(task.id) ? index : nil
            })
            guard tableView.selectedRowIndexes != indexes else { return }
            isSynchronizingSelection = true
            tableView.selectRowIndexes(indexes, byExtendingSelection: false)
            isSynchronizingSelection = false
        }

        func numberOfRows(in tableView: NSTableView) -> Int { rows.count }

        func tableView(_ tableView: NSTableView, viewFor tableColumn: NSTableColumn?,
                       row: Int) -> NSView? {
            guard let tableColumn, rows.indices.contains(row),
                  let column = TaskTableColumn(rawValue: tableColumn.identifier.rawValue) else {
                return nil
            }
            let identifier = NSUserInterfaceItemIdentifier("TaskTableCell.\(column.rawValue)")
            let cell: NSTableCellView
            if let reused = tableView.makeView(withIdentifier: identifier, owner: self) as? NSTableCellView {
                cell = reused
            } else {
                cell = NSTableCellView()
                cell.identifier = identifier
                let text = NSTextField(labelWithString: "")
                text.translatesAutoresizingMaskIntoConstraints = false
                text.maximumNumberOfLines = 1
                text.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
                cell.addSubview(text)
                cell.textField = text
                NSLayoutConstraint.activate([
                    text.leadingAnchor.constraint(equalTo: cell.leadingAnchor, constant: 3),
                    text.trailingAnchor.constraint(lessThanOrEqualTo: cell.trailingAnchor, constant: -3),
                    text.centerYAnchor.constraint(equalTo: cell.centerYAnchor)
                ])
            }
            let task = rows[row]
            let value = text(for: task, column: column)
            cell.textField?.stringValue = value
            cell.textField?.font = font(for: column)
            cell.textField?.textColor = textColor(for: task, column: column)
            cell.textField?.lineBreakMode = [.fileName, .source, .saveTo].contains(column)
                ? .byTruncatingMiddle : .byTruncatingTail
            cell.toolTip = value == "—" ? nil : value
            // A native cell exposes its raw string to VoiceOver ("1.2 MB"), which
            // is meaningless without the column it belongs to. Say both.
            cell.setAccessibilityElement(true)
            cell.setAccessibilityRole(.staticText)
            cell.setAccessibilityLabel(column.title)
            cell.setAccessibilityValue(value)
            return cell
        }

        func tableView(_ tableView: NSTableView, rowViewForRow row: Int) -> NSTableRowView? {
            let view = TaskTableRowView()
            view.rowBackground = color(row.isMultiple(of: 2) ? .listRow : .listRowAlternate)
            view.selectionBackground = color(.selection)
            return view
        }

        func tableViewSelectionDidChange(_ notification: Notification) {
            guard !isSynchronizingSelection, let tableView, let selection else { return }
            selection.wrappedValue = Set(tableView.selectedRowIndexes.compactMap { index in
                rows.indices.contains(index) ? rows[index].id : nil
            })
        }

        func tableView(_ tableView: NSTableView,
                       sortDescriptorsDidChange oldDescriptors: [NSSortDescriptor]) {
            guard !isConfiguring, let descriptor = tableView.sortDescriptors.first,
                  let key = descriptor.key, let column = TaskTableColumn(rawValue: key) else { return }
            sortColumn = column
            sortAscending = descriptor.ascending
            saveLayout()
            refreshRows()
        }

        @objc func doubleClicked(_ sender: NSTableView) {
            let row = sender.clickedRow
            guard rows.indices.contains(row) else { return }
            let task = rows[row]
            isSynchronizingSelection = true
            sender.selectRowIndexes(IndexSet(integer: row), byExtendingSelection: false)
            isSynchronizingSelection = false
            selection?.wrappedValue = [task.id]
            onOpen?(task)
        }

        func font(for column: TaskTableColumn) -> NSFont {
            switch column {
            case .size, .timeLeft, .transferRate, .peers, .shareRatio, .uploadSpeed:
                return .monospacedDigitSystemFont(ofSize: theme.scaled(11), weight: .regular)
            default:
                return .systemFont(ofSize: theme.scaled(11))
            }
        }

        func textColor(for task: DownloadTask, column: TaskTableColumn) -> NSColor {
            if column == .status {
                switch task.state {
                case .completed: return color(.success)
                case .error: return color(.error)
                case .paused: return color(.warning)
                default: return color(.progressBar)
                }
            }
            switch column {
            case .queue, .description, .peers, .shareRatio, .uploadSpeed:
                return color(.secondaryText)
            default:
                return color(.text)
            }
        }

        func isBT(_ task: DownloadTask) -> Bool {
            [.bittorrent, .magnet, .metalink].contains(task.protocol)
        }

        func shareRatio(for task: DownloadTask) -> Double? {
            guard isBT(task), let uploaded = task.progress.uploadedBytes,
                  task.progress.downloadedBytes > 0 else { return nil }
            return Double(uploaded) / Double(task.progress.downloadedBytes)
        }

        func text(for task: DownloadTask, column: TaskTableColumn) -> String {
            switch column {
            case .fileName:
                return task.name
            case .queue:
                return task.queueName
            case .size:
                return task.progress.totalBytes > 0 ? Formatting.bytes(task.progress.totalBytes) : "—"
            case .status:
                return MDMStatus(task.state).displayName
            case .timeLeft:
                return Formatting.eta(downloaded: task.progress.downloadedBytes,
                                      total: task.progress.totalBytes,
                                      speed: task.progress.speedBytesPerSec)
            case .transferRate:
                return task.progress.speedBytesPerSec > 0
                    ? Formatting.speed(task.progress.speedBytesPerSec) : "—"
            case .lastTry:
                return task.lastAttemptAt.map(dateFormatter.string(from:)) ?? "—"
            case .description:
                return task.note ?? task.errorDescription ?? "—"
            case .added:
                return dateFormatter.string(from: task.createdAt)
            case .source:
                return task.origin ?? task.source.absoluteString
            case .peers:
                return isBT(task) && task.progress.connectedPeers > 0
                    ? String(task.progress.connectedPeers) : "—"
            case .shareRatio:
                return shareRatio(for: task).map { String(format: "%.2f", $0) } ?? "—"
            case .uploadSpeed:
                guard isBT(task), let speed = task.progress.uploadSpeedBytesPerSec, speed > 0 else {
                    return "—"
                }
                return Formatting.speed(speed)
            case .saveTo:
                return task.destination.path
            }
        }

        func compare(_ lhs: DownloadTask, _ rhs: DownloadTask,
                             column: TaskTableColumn) -> ComparisonResult {
            switch column {
            case .fileName:
                return lhs.name.localizedCaseInsensitiveCompare(rhs.name)
            case .queue:
                return lhs.queueName.localizedCaseInsensitiveCompare(rhs.queueName)
            case .size:
                return compareValues(lhs.progress.totalBytes, rhs.progress.totalBytes)
            case .status:
                return MDMStatus(lhs.state).rawValue.compare(MDMStatus(rhs.state).rawValue)
            case .timeLeft:
                return compareOptionals(eta(for: lhs), eta(for: rhs))
            case .transferRate:
                return compareValues(lhs.progress.speedBytesPerSec, rhs.progress.speedBytesPerSec)
            case .lastTry:
                return compareOptionals(lhs.lastAttemptAt, rhs.lastAttemptAt)
            case .description:
                return text(for: lhs, column: .description).localizedCaseInsensitiveCompare(
                    text(for: rhs, column: .description))
            case .added:
                return compareValues(lhs.createdAt, rhs.createdAt)
            case .source:
                return text(for: lhs, column: .source).localizedCaseInsensitiveCompare(
                    text(for: rhs, column: .source))
            case .peers:
                return compareOptionals(isBT(lhs) && lhs.progress.connectedPeers > 0 ? lhs.progress.connectedPeers : nil,
                                        isBT(rhs) && rhs.progress.connectedPeers > 0 ? rhs.progress.connectedPeers : nil)
            case .shareRatio:
                return compareOptionals(shareRatio(for: lhs), shareRatio(for: rhs))
            case .uploadSpeed:
                return compareOptionals(isBT(lhs) ? lhs.progress.uploadSpeedBytesPerSec : nil,
                                        isBT(rhs) ? rhs.progress.uploadSpeedBytesPerSec : nil)
            case .saveTo:
                return lhs.destination.path.localizedCaseInsensitiveCompare(rhs.destination.path)
            }
        }

        func eta(for task: DownloadTask) -> Double? {
            let progress = task.progress
            guard progress.speedBytesPerSec > 0,
                  progress.totalBytes > progress.downloadedBytes else { return nil }
            return Double(progress.totalBytes - progress.downloadedBytes)
                / Double(progress.speedBytesPerSec)
        }

        func compareValues<T: Comparable>(_ lhs: T, _ rhs: T) -> ComparisonResult {
            if lhs < rhs { return .orderedAscending }
            if lhs > rhs { return .orderedDescending }
            return .orderedSame
        }

        func compareOptionals<T: Comparable>(_ lhs: T?, _ rhs: T?) -> ComparisonResult {
            switch (lhs, rhs) {
            case let (lhs?, rhs?): return compareValues(lhs, rhs)
            case (nil, nil): return .orderedSame
            case (nil, _?): return .orderedDescending
            case (_?, nil): return .orderedAscending
            }
        }
}
