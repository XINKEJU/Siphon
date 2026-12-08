import SwiftUI
import AppKit

/// with the native sort indicator. Right-click opens the column visibility menu.
@MainActor
final class TaskTableHeaderView: NSTableHeaderView {
    /// Called with the clicked column index (-1 for the empty area).
    var visibilityMenu: (@MainActor (Int) -> NSMenu)?

    private var titleHeight: CGFloat = 22

    override var isFlipped: Bool { true }

    override func headerRect(ofColumn column: Int) -> NSRect {
        var rect = super.headerRect(ofColumn: column)
        rect.origin.y = 0
        rect.size.height = titleHeight
        return rect
    }

    func sync(columns: [NSTableColumn], theme: MDMThemeStore) {
        titleHeight = theme.scaled(22)
        if frame.height != titleHeight {
            frame.size.height = titleHeight
            invalidateIntrinsicContentSize()
        }
        for column in columns {
            column.headerCell.font = .systemFont(ofSize: theme.scaled(11), weight: .medium)
        }
    }

    override func rightMouseDown(with event: NSEvent) {
        let index = column(at: convert(event.locationInWindow, from: nil))
        guard let menu = visibilityMenu?(index) else {
            super.rightMouseDown(with: event)
            return
        }
        NSMenu.popUpContextMenu(menu, with: event, for: self)
    }
}

@MainActor
final class TaskNativeTableView: NSTableView {
    var contextMenuForRow: (@MainActor (Int) -> NSMenu?)?
    var dropProviders: @MainActor ([NSItemProvider]) -> Bool = { _ in false }
    var dropTargeted: @MainActor (Bool) -> Void = { _ in }
    var cancelSelection: @MainActor () -> Void = {}
    var appearanceChanged: (@MainActor () -> Void)?

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        registerForDraggedTypes([.fileURL, .URL, .string])
    }

    /// Row views and cells cache their palette; AppKit redraws the table chrome
    /// on an appearance switch but never re-asks the data source, so the
    /// coordinator has to repaint them itself.
    override func viewDidChangeEffectiveAppearance() {
        super.viewDidChangeEffectiveAppearance()
        guard let appearanceChanged else { return }
        DispatchQueue.main.async {
            MainActor.assumeIsolated { appearanceChanged() }
        }
    }

    required init?(coder: NSCoder) {
        super.init(coder: coder)
        registerForDraggedTypes([.fileURL, .URL, .string])
    }

    override func rightMouseDown(with event: NSEvent) {
        let row = row(at: convert(event.locationInWindow, from: nil))
        guard row >= 0, let menu = contextMenuForRow?(row) else {
            super.rightMouseDown(with: event)
            return
        }
        window?.makeFirstResponder(self)
        NSMenu.popUpContextMenu(menu, with: event, for: self)
    }

    override func cancelOperation(_ sender: Any?) {
        cancelSelection()
    }

    override func draggingEntered(_ sender: any NSDraggingInfo) -> NSDragOperation {
        dropTargeted(true)
        return .copy
    }

    override func draggingUpdated(_ sender: any NSDraggingInfo) -> NSDragOperation {
        .copy
    }

    override func draggingExited(_ sender: (any NSDraggingInfo)?) {
        dropTargeted(false)
    }

    override func prepareForDragOperation(_ sender: any NSDraggingInfo) -> Bool {
        true
    }

    override func performDragOperation(_ sender: any NSDraggingInfo) -> Bool {
        dropTargeted(false)
        let pasteboard = sender.draggingPasteboard
        if let urls = pasteboard.readObjects(forClasses: [NSURL.self], options: nil) as? [NSURL],
           !urls.isEmpty {
            return dropProviders(urls.map { NSItemProvider(object: $0) })
        }
        if let strings = pasteboard.readObjects(forClasses: [NSString.self], options: nil) as? [NSString],
           !strings.isEmpty {
            return dropProviders(strings.map { NSItemProvider(object: $0) })
        }
        return false
    }
}

@MainActor
final class TaskTableRowView: NSTableRowView {
    var rowBackground = NSColor.clear
    var selectionBackground = NSColor.selectedContentBackgroundColor

    override func drawBackground(in dirtyRect: NSRect) {
        rowBackground.setFill()
        dirtyRect.fill()
    }

    override func drawSelection(in dirtyRect: NSRect) {
        selectionBackground.setFill()
        dirtyRect.fill()
    }
}

@MainActor
final class TaskActionMenuItem: NSMenuItem {
    private let handler: () -> Void

    init(title: String, handler: @escaping () -> Void) {
        self.handler = handler
        super.init(title: title, action: #selector(run), keyEquivalent: "")
        target = self
    }

    required init(coder: NSCoder) {
        fatalError("init(coder:) has not been implemented")
    }

    @objc private func run() { handler() }
}
