import SwiftUI
import AppKit
import UniformTypeIdentifiers

/// MDM/IDM window layout: menu bar (in `SiphonCommands`), a 143pt category
/// tree, the 14-column download list, a status strip, and an optional preview
/// column. MDM has no top filter tabs: All/Unfinished/Finished live in the
/// category tree, and per-column filters live in the table header.
struct ContentView: View {
    @Environment(DownloadStore.self) private var store
    @Binding var showingAdd: Bool
    @Binding var showingInspector: Bool
    @Binding var showingPreview: Bool
    // Optional so a custom category (not representable by MDMCategory) can be
    // the active tree selection with no built-in node highlighted.
    @State private var category: MDMCategory? = .all
    @State private var selectedQueue: String?
    @State private var searchText = ""
    @AppStorage("Siphon.showSidebar") private var showSidebar = true
    @State private var showingAddURL = false
    @State private var showingTorrentImporter = false
    @State private var showingLinkGrabber = false
    @State private var showingFind = false
    @State private var showingScheduler = false
    @State private var showingOptions = false
    @State private var showingProperties = false
    @State private var showingVerify = false
    @State private var showingColumns = false
    @State private var showingRecent = false
    @State private var showingShortcuts = false
    @State private var network = NetworkMonitor.shared
    @ObservedObject private var theme = MDMThemeStore.shared

    private var torrentContentTypes: [UTType] {
        ["torrent", "metalink", "meta4"].compactMap { UTType(filenameExtension: $0) }
    }

    private func handleTorrentImport(_ result: Result<[URL], Error>) {
        guard case let .success(urls) = result else { return }
        let accessible = urls.filter { $0.startAccessingSecurityScopedResource() }
        defer { accessible.forEach { $0.stopAccessingSecurityScopedResource() } }
        store.addDropped(urls)
    }

    var body: some View {
        dialogChain
    }

    /// Dialog sheets are split off from the layout chain so the compiler does
    /// not have to type-check every `.sheet` plus every `.onReceive` at once.
    /// Kept in two groups: one long modifier chain times out the type checker.
    private var dialogChain: some View {
        primaryDialogs
            .sheet(isPresented: $showingProperties) {
                if let task = selectedTask {
                    MDMPropertiesDialog(task: task, isPresented: $showingProperties)
                        .environmentObject(theme)
                }
            }
            .sheet(isPresented: $showingVerify) {
                MDMVerifyChecksumDialog(isPresented: $showingVerify).environmentObject(theme)
            }
            .sheet(isPresented: $showingColumns) {
                TaskColumnsDialog(isPresented: $showingColumns).environmentObject(theme)
            }
            .sheet(isPresented: $showingRecent) {
                MDMRecentDialog(isPresented: $showingRecent).environmentObject(theme)
            }
            .sheet(isPresented: $showingShortcuts) {
                MDMShortcutsDialog(isPresented: $showingShortcuts).environmentObject(theme)
            }
    }

    private var primaryDialogs: some View {
        interactionChain
            .sheet(isPresented: $showingAdd) { AddTaskView().environmentObject(theme) }
            .sheet(isPresented: $showingAddURL) {
                MDMAddURLDialog(isPresented: $showingAddURL).environmentObject(theme)
            }
            .sheet(isPresented: $showingLinkGrabber) {
                MDMLinkGrabberDialog(isPresented: $showingLinkGrabber).environmentObject(theme)
            }
            .sheet(isPresented: $showingFind) {
                MDMFindDialog(isPresented: $showingFind, query: $searchText) {
                    findNext()
                }
                .environmentObject(theme)
            }
            .sheet(isPresented: $showingScheduler) {
                MDMSchedulerDialog(isPresented: $showingScheduler).environmentObject(theme)
            }
            .sheet(isPresented: $showingOptions) {
                MDMOptionsView(isPresented: $showingOptions).environmentObject(theme)
            }
    }

    private var interactionChain: some View {
        menuNotificationChain
            .fileImporter(isPresented: $showingTorrentImporter,
                          allowedContentTypes: torrentContentTypes,
                          allowsMultipleSelection: true,
                          onCompletion: handleTorrentImport)
            .task {
                await store.start()
                store.handleNetworkChange(NetworkMonitor.shared.status)
            }
    }

    /// Split into two short modifier chains: one chain carrying every
    /// `.onReceive` exceeds the type checker's reasonable time budget.
    private var menuNotificationChain: some View {
        viewNotificationChain
            .onReceive(NotificationCenter.default.publisher(for: .siphonOpenAddSheet)) { _ in
                showingAddURL = true
            }
            // Menu-bar commands post notifications because the dialog state lives
            // in the window: every toolbar command stays reachable from the menu,
            // without duplicating @State in two scenes.
            .onReceive(NotificationCenter.default.publisher(for: .mdmOpenAddURL)) { _ in showingAddURL = true }
            .onReceive(NotificationCenter.default.publisher(for: .mdmOpenLinkGrabber)) { _ in showingLinkGrabber = true }
            .onReceive(NotificationCenter.default.publisher(for: .mdmOpenOptions)) { _ in showingOptions = true }
            .onReceive(NotificationCenter.default.publisher(for: .mdmOpenFind)) { _ in showingFind = true }
            .onReceive(NotificationCenter.default.publisher(for: .mdmOpenScheduler)) { _ in showingScheduler = true }
    }

    private var viewNotificationChain: some View {
        baseLayer
            .onReceive(NotificationCenter.default.publisher(for: .mdmOpenProperties)) { _ in showingProperties = true }
            .onReceive(NotificationCenter.default.publisher(for: .mdmOpenVerify)) { _ in showingVerify = true }
            .onReceive(NotificationCenter.default.publisher(for: .mdmShowColumns)) { _ in showingColumns = true }
            .onReceive(NotificationCenter.default.publisher(for: .mdmOpenAddTorrent)) { _ in showingTorrentImporter = true }
            .onReceive(NotificationCenter.default.publisher(for: .mdmFindNext)) { _ in findNext() }
            .onReceive(NotificationCenter.default.publisher(for: .mdmShowRecent)) { _ in showingRecent = true }
            .onReceive(NotificationCenter.default.publisher(for: .mdmShowShortcuts)) { _ in showingShortcuts = true }
            .alert("无法添加任务", isPresented: Binding(
                get: { store.lastError != nil },
                set: { if !$0 { store.lastError = nil } }
            )) {
                Button("好", role: .cancel) { }
            } message: {
                Text(store.lastError ?? "")
            }
    }

    private var baseLayer: some View {
        // HSplitView lays out at its subviews' ideal height (~135pt) and
        // ignores a maxHeight:.infinity proposal, collapsing the whole
        // three-pane layout into a thin centred strip. Pin it to the real
        // available size reported by GeometryReader so it always fills the
        // window, at any window size.
        GeometryReader { geo in
            mainLayout
                .frame(width: geo.size.width, height: geo.size.height)
        }
        .background(theme.color(.listBackground))
        .toolbar { toolbarContent }
        .modifier(ToolbarTitleRemoval())
        // No min-only frame here: in a Window scene a min-only frame makes the
        // root view size to its ideal height (~135pt) and centre it. The window
        // scene (SiphonApp) already supplies min 700x450 and max:.infinity.
    }

    /// The three-pane split itself. Kept as a separate expression so the
    /// GeometryReader frame above can size it without a type-check timeout.
    ///
    /// HStack, not HSplitView: on this toolchain HSplitView lays out at its
    /// subviews' ideal height (~135pt) and ignores an explicit frame height,
    /// collapsing the layout into a thin centred strip. An HStack with
    /// maxHeight:.infinity children fills the frame reliably.
    private var mainLayout: some View {
        HStack(spacing: 0) {
            if showSidebar {
                VStack(spacing: 0) {
                    paneHeader("分类", collapseIcon: "chevron.left", help: "收起分类栏") {
                        withAnimation(.easeInOut(duration: 0.18)) { showSidebar = false }
                    }
                    Divider().opacity(0.6)
                    MDMCategoryTreeView(selection: $category, selectedQueue: $selectedQueue)
                }
                .frame(width: theme.scaled(143))
                .transition(.move(edge: .leading).combined(with: .opacity))

                Divider()
            } else {
                collapsedRail(icon: "chevron.right", help: "展开分类栏") {
                    withAnimation(.easeInOut(duration: 0.18)) { showSidebar = true }
                }
                Divider()
            }

            VStack(spacing: 0) {
                taskList
                Divider()
                statusBar
            }
            .frame(minWidth: 420, maxWidth: .infinity, maxHeight: .infinity)

            if showingPreview || showingInspector {
                Divider()
                VStack(spacing: 0) {
                    paneHeader(showingPreview ? "预览" : "详情",
                               collapseIcon: "chevron.right",
                               help: "收起右侧栏") {
                        withAnimation(.easeInOut(duration: 0.18)) {
                            showingPreview = false
                            showingInspector = false
                        }
                    }
                    Divider().opacity(0.6)
                    Group {
                        if showingPreview {
                            MDMPreviewPane(task: selectedTask)
                        } else {
                            inspectorPanel
                        }
                    }
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
                }
                .frame(width: 300)
                .frame(maxHeight: .infinity)
                .background(theme.color(.surface))
                .transition(.move(edge: .trailing).combined(with: .opacity))
            } else {
                Divider()
                collapsedRail(icon: "chevron.left", help: "展开详情栏") {
                    withAnimation(.easeInOut(duration: 0.18)) { showingInspector = true }
                }
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .animation(.easeInOut(duration: 0.18), value: showSidebar)
        .animation(.easeInOut(duration: 0.18), value: showingInspector)
        .animation(.easeInOut(duration: 0.18), value: showingPreview)
        .environmentObject(theme)
        .dynamicTypeSize(theme.dynamicTypeSize)
        .environment(\.layoutDirection, MDMI18n.shared.isRTL ? .rightToLeft : .leftToRight)
    }

    /// Small title strip shared by the left and right panes, with its collapse control.
    private func paneHeader(_ title: String, collapseIcon: String, help: String,
                            action: @escaping () -> Void) -> some View {
        HStack(spacing: 6) {
            Text(title)
                .font(.system(size: 11, weight: .semibold))
                .foregroundStyle(.secondary)
            Spacer(minLength: 0)
            Button(action: action) {
                Image(systemName: collapseIcon)
                    .font(.system(size: 10, weight: .semibold))
                    .frame(width: 18, height: 18)
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .foregroundStyle(.secondary)
            .help(help)
        }
        .padding(.horizontal, 8)
        .frame(height: 28)
        .background(theme.color(.surfaceRaised))
    }

    /// A thin always-visible rail that reopens a collapsed pane.
    private func collapsedRail(icon: String, help: String,
                               action: @escaping () -> Void) -> some View {
        VStack(spacing: 0) {
            Button(action: action) {
                Image(systemName: icon)
                    .font(.system(size: 10, weight: .semibold))
                    .frame(width: 18, height: 24)
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .foregroundStyle(.secondary)
            .help(help)
            .padding(.top, 4)
            Spacer(minLength: 0)
        }
        .frame(width: 18)
        .frame(maxHeight: .infinity)
        .background(theme.color(.surfaceRaised))
    }

    // MARK: - List

    private var taskList: some View {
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

    private func findNext() {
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
    private var inspectorPanel: some View {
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

    private var statusBar: some View {
        HStack(spacing: 16) {
            let active = store.tasks.filter { $0.state == .active }
            let totalSpeed = active.map { $0.progress.speedBytesPerSec }.reduce(Int64(0), +)
            let queued = store.tasks.filter { $0.state == .pending || $0.state == .paused }.count

            Label {
                Text("\(active.count) \(MDMI18n.t("status.downloading"))")
                    .font(theme.font(size: 11))
            } icon: {
                Image(systemName: "arrow.down.circle.fill")
                    .foregroundStyle(theme.color(.success))
                    .font(theme.font(size: 10))
            }

            if queued > 0 {
                Label {
                    Text("\(queued) \(MDMI18n.t("status.queued"))")
                        .font(theme.font(size: 11))
                } icon: {
                    Image(systemName: "clock").foregroundStyle(.orange).font(theme.font(size: 10))
                }
            }

            if let note = network.status.displayText {
                Label {
                    Text(note).font(theme.font(size: 11, weight: .semibold))
                } icon: {
                    Image(systemName: network.status.symbolName)
                        .foregroundStyle(.orange).font(theme.font(size: 10))
                }
                .help(store.networkPauseReason?.displayText ?? "当前网络状态")
            }

            if store.selectedTaskIDs.count > 1 {
                Label {
                    Text("已选 \(store.selectedTaskIDs.count) 项")
                        .font(theme.font(size: 11, weight: .semibold))
                } icon: {
                    Image(systemName: "checkmark.circle.fill")
                        .foregroundStyle(Color.accentColor).font(theme.font(size: 10))
                }
                Button("取消") { store.clearSelection() }
                    .buttonStyle(.plain).font(theme.font(size: 11)).foregroundStyle(.secondary)
            }

            if totalSpeed > 0 {
                Label {
                    Text("\(formatBytes(totalSpeed))/s")
                        .font(theme.monoFont(size: 11))
                } icon: {
                    Image(systemName: "speedometer").foregroundStyle(.blue).font(theme.font(size: 10))
                }
            }

            Spacer()

            Button {
                NSWorkspace.shared.open(store.downloadDirectory)
            } label: {
                Label {
                    Text(store.downloadDirectory.lastPathComponent)
                        .font(theme.font(size: 11)).lineLimit(1).truncationMode(.middle)
                } icon: {
                    Image(systemName: "folder").font(theme.font(size: 10))
                }
                .foregroundStyle(.secondary)
            }
            .buttonStyle(.plain)
            .help("在访达中打开下载目录")
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 6)
        .background(theme.color(.surfaceRaised))
    }

    // MARK: - Toolbar

    @ToolbarContentBuilder
    private var toolbarContent: some ToolbarContent {
        if #available(macOS 26.0, *) {
            // Search + title + sidebar toggle form the leading unit; the four
            // actions keep macOS 26's native glass pills, split by fixed gaps
            // and centred in the free space.
            toolbarTitleAndAdd.sharedBackgroundVisibility(.hidden)
            ToolbarSpacer(.flexible, placement: .primaryAction)
            toolbarPopupAction
            ToolbarSpacer(.fixed, placement: .primaryAction)
            toolbarTransferAction
            ToolbarSpacer(.fixed, placement: .primaryAction)
            toolbarDeleteAction
            ToolbarSpacer(.fixed, placement: .primaryAction)
            toolbarMoreAction
            ToolbarSpacer(.flexible, placement: .primaryAction)
        } else {
            toolbarTitleAndAdd
            toolbarPopupAction
            toolbarTransferAction
            toolbarDeleteAction
            toolbarMoreAction
        }
    }

    /// The green “new download” button, with no toolbar glass behind it.
    private var greenAddButton: some View {
        Button {
            showingAddURL = true
        } label: {
            ZStack {
                Circle()
                    .fill(Color(red: 0.16, green: 0.66, blue: 0.36))
                    .frame(width: 28, height: 28)
                Image(systemName: "plus")
                    .font(.system(size: 13, weight: .bold))
                    .foregroundStyle(.white)
            }
            .contentShape(Circle())
        }
        .buttonStyle(.plain)
        .help("新建下载任务 (⌘N)")
        .accessibilityLabel("新建下载任务")
    }

    /// Window title and the add button read as one leading unit: “下载  ＋”.
    @ToolbarContentBuilder
    private var toolbarTitleAndAdd: some ToolbarContent {
        ToolbarItem(placement: .navigation) {
            HStack(spacing: 11) {
                searchField
                Text("下载")
                    .font(.system(size: 13, weight: .semibold))
                greenAddButton
                Button {
                    withAnimation(.easeInOut(duration: 0.18)) { showSidebar.toggle() }
                } label: {
                    Image(systemName: "sidebar.left")
                        .font(.system(size: 13, weight: .medium))
                        .foregroundStyle(.secondary)
                        .frame(width: 26, height: 26)
                        .background(.ultraThinMaterial, in: Circle())
                        .contentShape(Circle())
                }
                .buttonStyle(.plain)
                .help(showSidebar ? "收起分类栏" : "展开分类栏")
            }
        }
    }

    @ToolbarContentBuilder
    private var toolbarPopupAction: some ToolbarContent {
        ToolbarItem(placement: .primaryAction) {
            Button {
                DownloadPopupController.shared.toggle(store: store)
            } label: {
                Image(systemName: "macwindow")
                    .font(.system(size: 14))
                    .foregroundStyle(.blue)
            }
            .help("显示或收起下载小窗 (⇧⌘D)")
        }
    }

    @ToolbarContentBuilder
    private var toolbarTransferAction: some ToolbarContent {
        ToolbarItem(placement: .primaryAction) {
            Button {
                toggleSelectedTransfer()
            } label: {
                Image(systemName: canPauseSelection ? "pause.fill" : "play.fill")
                    .font(.system(size: 13))
                    .foregroundStyle(canPauseSelection ? Color.orange
                                     : (canResumeSelection ? Color.green : Color.secondary))
            }
            .help(canPauseSelection ? "暂停所选任务" : "继续所选任务")
            .disabled(!canPauseSelection && !canResumeSelection)
        }
    }

    @ToolbarContentBuilder
    private var toolbarDeleteAction: some ToolbarContent {
        ToolbarItem(placement: .primaryAction) {
            Button {
                store.requestDelete(store.selectedTaskIDs)
            } label: {
                Image(systemName: "trash")
                    .font(.system(size: 13))
                    .foregroundStyle(store.selectedTaskIDs.isEmpty ? Color.secondary : Color.red)
            }
            .help("删除所选任务 (⌘⌫)")
            .disabled(store.selectedTaskIDs.isEmpty)
        }
    }

    @ToolbarContentBuilder
    private var toolbarMoreAction: some ToolbarContent {
        ToolbarItem(placement: .primaryAction) {
            Menu {
                moreActions
            } label: {
                Image(systemName: "ellipsis")
                    .font(.system(size: 17))
                    .foregroundStyle(.secondary)
            }
            .menuIndicator(.hidden)
            .help("更多操作")
        }
    }

    /// Search field, same 300pt width as the detail column.
    private var searchField: some View {
        HStack(spacing: 6) {
                Image(systemName: "magnifyingglass")
                    .font(.system(size: 11))
                    .foregroundStyle(.secondary)
                TextField(MDMI18n.t("dialog.find"), text: $searchText)
                    .textFieldStyle(.plain)
                    .font(.system(size: 12))
                    .onSubmit { findNext() }
                if !searchText.isEmpty {
                    Button {
                        searchText = ""
                    } label: {
                        Image(systemName: "xmark.circle.fill")
                            .font(.system(size: 11))
                            .foregroundStyle(.tertiary)
                    }
                    .buttonStyle(.plain)
                }
            }
            .padding(.horizontal, 9)
            .frame(width: 300, height: 24)
            .background(
                RoundedRectangle(cornerRadius: 7, style: .continuous)
                    .fill(Color.primary.opacity(0.06))
            )
        .overlay(
            RoundedRectangle(cornerRadius: 7, style: .continuous)
                .strokeBorder(Color.primary.opacity(0.10), lineWidth: 1)
        )
    }

    @ViewBuilder
    private var moreActions: some View {
        Button("删除已完成") { store.removeCompleted() }
            .disabled(!store.tasks.contains { $0.state == .completed })
        Button("停止全部") { store.pauseAll() }
            .disabled(!store.tasks.contains { $0.state == .active || $0.state == .pending })
        Divider()
        Button("启动全部队列") { store.startQueue(nil) }
        Button("停止全部队列") { store.stopQueue(nil) }
        Divider()
        Button("计划任务…") { showingScheduler = true }
        Button("选项…") { showingOptions = true }
            .keyboardShortcut(",", modifiers: .command)
    }

    private var canPauseSelection: Bool {
        store.selectedTasks.contains { $0.state == .active || $0.state == .pending }
    }

    private var canResumeSelection: Bool {
        store.selectedTasks.contains { $0.state == .paused || $0.state == .error }
    }

    private func toggleSelectedTransfer() {
        if canPauseSelection {
            store.pauseTasks(store.selectedTaskIDs)
        } else {
            store.resumeTasks(store.selectedTaskIDs)
        }
    }

    private var selectedTask: DownloadTask? {
        guard let id = store.selectedTaskID else { return nil }
        return store.tasks.first { $0.id == id }
    }
}

// MARK: - 多选汇总面板

/// Right-hand summary for a multi-selection: same batch actions as the list
/// bar and the Tasks menu, so all three paths share one store implementation.
private struct BatchSelectionPanel: View {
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

private func formatBytes(_ bytes: Int64) -> String {
    let fmt = ByteCountFormatter()
    fmt.countStyle = .binary
    return fmt.string(fromByteCount: bytes)
}

// MARK: - 预览窗格（Alt+P）

/// MDM's preview pane: a thumbnail of the selected download plus its key
/// numbers. Quick Look (⌘Y) still opens the full system preview; this column
/// keeps the thumbnail visible while the list is being scanned.
private struct MDMPreviewPane: View {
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
private struct ToolbarTitleRemoval: ViewModifier {
    func body(content: Content) -> some View {
        if #available(macOS 15.0, *) {
            content.toolbar(removing: .title)
        } else {
            content
        }
    }
}
