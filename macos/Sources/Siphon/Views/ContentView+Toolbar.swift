import SwiftUI
import AppKit
import UniformTypeIdentifiers

extension ContentView {

    // MARK: - Toolbar

    @ToolbarContentBuilder
    var toolbarContent: some ToolbarContent {
        if #available(macOS 26.0, *) {
            // Search + title + sidebar toggle form the leading unit; the four
            // actions keep macOS 26's native glass pills, split by fixed gaps
            // and centred in the free space.
            toolbarSidebarLeftToggle.sharedBackgroundVisibility(.hidden)
            toolbarTitleAndAdd.sharedBackgroundVisibility(.hidden)
            ToolbarSpacer(.flexible, placement: .primaryAction)
            toolbarPopupAction
            ToolbarSpacer(.fixed, placement: .primaryAction)
            toolbarTransferAction
            ToolbarSpacer(.fixed, placement: .primaryAction)
            Group {
                toolbarDeleteAction
                ToolbarSpacer(.fixed, placement: .primaryAction)
                toolbarMoreAction
                ToolbarSpacer(.flexible, placement: .primaryAction)
                toolbarSearch
            }
            ToolbarSpacer(.fixed, placement: .primaryAction)
            toolbarSidebarRightToggle.sharedBackgroundVisibility(.hidden)
        } else {
            toolbarSidebarLeftToggle
            toolbarTitleAndAdd
            toolbarPopupAction
            toolbarTransferAction
            toolbarDeleteAction
            toolbarMoreAction
            toolbarSearch
            toolbarSidebarRightToggle
        }
    }

    /// The green “new download” button, with no toolbar glass behind it.
    var greenAddButton: some View {
        Button {
            showingAddURL = true
        } label: {
            ZStack {
                Circle()
                    .fill(Color(red: 0.16, green: 0.66, blue: 0.36))
                    .frame(width: 32, height: 32)
                Image(systemName: "plus")
                    .font(.system(size: 15, weight: .bold))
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
    var toolbarTitleAndAdd: some ToolbarContent {
        ToolbarItem(placement: .navigation) {
            HStack(spacing: 17) {
                Text(MDMI18n.t("下载"))
                    .font(.system(size: 13, weight: .semibold))
                greenAddButton
            }
        }
    }

    /// Category pane collapse control, pinned to the leading edge.
    @ToolbarContentBuilder
    var toolbarSidebarLeftToggle: some ToolbarContent {
        ToolbarItem(placement: .navigation) { sidebarLeftButton }
    }

    /// Detail pane collapse control, pinned to the trailing edge.
    @ToolbarContentBuilder
    var toolbarSidebarRightToggle: some ToolbarContent {
        ToolbarItem(placement: .primaryAction) { sidebarRightButton }
    }

    var sidebarLeftButton: some View {
        ToolbarGhostButton(symbol: "sidebar.left",
                           help: showSidebar ? "收起分类栏" : "展开分类栏") {
            withAnimation(.easeInOut(duration: 0.18)) { showSidebar.toggle() }
        }
    }

    var sidebarRightButton: some View {
        ToolbarGhostButton(symbol: "sidebar.right",
                           help: (showingInspector || showingPreview) ? "收起详情栏" : "展开详情栏") {
            withAnimation(.easeInOut(duration: 0.18)) {
                if showingInspector || showingPreview {
                    showingPreview = false
                    showingInspector = false
                } else {
                    showingInspector = true
                }
            }
        }
    }

    /// 窗口级开关：默认无底，悬停才浮出浅底，和中间的玻璃操作按钮区分主次。
    private struct ToolbarGhostButton: View {
        let symbol: String
        let help: String
        let action: () -> Void
        @State var hovering = false

        var body: some View {
            Button(action: action) {
                Image(systemName: symbol)
                    .font(.system(size: 15, weight: .medium))
                    .foregroundStyle(hovering ? Color.primary : Color.secondary)
                    .frame(width: 32, height: 32)
                    .background(hovering ? Color.primary.opacity(0.08) : Color.clear,
                                in: Circle())
                    .contentShape(Circle())
            }
            .buttonStyle(.plain)
            .help(help)
            // Icon-only: `.help` becomes a tooltip, not a VoiceOver name.
            .accessibilityLabel(help)
            .onHover { hovering = $0 }
        }
    }

    @ToolbarContentBuilder
    var toolbarPopupAction: some ToolbarContent {
        ToolbarItem(placement: .primaryAction) {
            Button {
                DownloadPopupController.shared.toggle(store: store)
            } label: {
                Image(systemName: "macwindow")
                    .font(.system(size: 14))
                    .foregroundStyle(.blue)
            }
            .help("显示或收起下载小窗 (⇧⌘D)")
            .accessibilityLabel("下载小窗")
        }
    }

    @ToolbarContentBuilder
    var toolbarTransferAction: some ToolbarContent {
        ToolbarItem(placement: .primaryAction) {
            Button {
                toggleSelectedTransfer()
            } label: {
                Image(systemName: canPauseSelection ? "pause.fill" : "play.fill")
                    .font(.system(size: 13))
                    .foregroundStyle(canPauseSelection ? Color.orange
                                     : (canResumeSelection ? Color.green : Color.green.opacity(0.35)))
            }
            .help(canPauseSelection ? "暂停所选任务" : "继续所选任务")
            .accessibilityLabel(canPauseSelection ? "暂停所选任务" : "继续所选任务")
            .disabled(!canPauseSelection && !canResumeSelection)
        }
    }

    @ToolbarContentBuilder
    var toolbarDeleteAction: some ToolbarContent {
        ToolbarItem(placement: .primaryAction) {
            Button {
                store.requestDelete(store.selectedTaskIDs)
            } label: {
                Image(systemName: "trash")
                    .font(.system(size: 13))
                    .foregroundStyle(Color.red.opacity(store.selectedTaskIDs.isEmpty ? 0.35 : 1))
            }
            .help("删除所选任务 (⌘⌫)")
            .accessibilityLabel("删除所选任务")
            .disabled(store.selectedTaskIDs.isEmpty)
        }
    }

    @ToolbarContentBuilder
    var toolbarMoreAction: some ToolbarContent {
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
            .accessibilityLabel("更多操作")
        }
    }

    /// Search field on the right, 260pt (40pt narrower than the 300pt detail
    /// column); the toolbar gives it the native liquid-glass capsule.
    @ToolbarContentBuilder
    var toolbarSearch: some ToolbarContent {
        ToolbarItem(placement: .primaryAction) {
            searchField
        }
    }

    var searchField: some View {
        HStack(spacing: 6) {
                Image(systemName: "magnifyingglass")
                    .font(.system(size: 11))
                    .foregroundStyle(.secondary)
                TextField(MDMI18n.t("dialog.find"), text: $searchText)
                    .textFieldStyle(.plain)
                    .font(.system(size: 12))
                    .onSubmit { findNext() }
                    .accessibilityLabel(MDMI18n.t("dialog.find"))
                if !searchText.isEmpty {
                    Button {
                        searchText = ""
                    } label: {
                        Image(systemName: "xmark.circle.fill")
                            .font(.system(size: 11))
                            .foregroundStyle(.tertiary)
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel(MDMI18n.t("action.cancel"))
                }
            }
            .padding(.horizontal, 10)
            .frame(width: 260, height: 28)
    }

    @ViewBuilder
    var moreActions: some View {
        Button(MDMI18n.t("删除已完成")) { store.removeCompleted() }
            .disabled(!store.tasks.contains { $0.state == .completed })
        Button(MDMI18n.t("停止全部")) { store.pauseAll() }
            .disabled(!store.tasks.contains { $0.state == .active || $0.state == .pending })
        Divider()
        Button(MDMI18n.t("启动全部队列")) { store.startQueue(nil) }
        Button(MDMI18n.t("停止全部队列")) { store.stopQueue(nil) }
        Divider()
        Button(MDMI18n.t("计划任务…")) { showingScheduler = true }
    }

    var canPauseSelection: Bool {
        store.selectedTasks.contains { $0.state == .active || $0.state == .pending }
    }

    var canResumeSelection: Bool {
        store.selectedTasks.contains { $0.state == .paused || $0.state == .error }
    }

    func toggleSelectedTransfer() {
        if canPauseSelection {
            store.pauseTasks(store.selectedTaskIDs)
        } else {
            store.resumeTasks(store.selectedTaskIDs)
        }
    }

    var selectedTask: DownloadTask? {
        guard let id = store.selectedTaskID else { return nil }
        return store.tasks.first { $0.id == id }
    }
}

/// macOS 15 can drop the built-in toolbar title so the custom 下载 ＋ unit
/// can sit in its place; older systems keep the native title.
struct ToolbarTitleRemoval: ViewModifier {
    func body(content: Content) -> some View {
        if #available(macOS 15.0, *) {
            content.toolbar(removing: .title)
        } else {
            content
        }
    }
}
