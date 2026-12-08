import SwiftUI
import AppKit
import UniformTypeIdentifiers

extension ContentView {

    /// Dialog sheets are split off from the layout chain so the compiler does
    /// not have to type-check every `.sheet` plus every `.onReceive` at once.
    /// Kept in two groups: one long modifier chain times out the type checker.
    var dialogChain: some View {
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
            .sheet(isPresented: $showingCommandPalette) {
                CommandPaletteView(isPresented: $showingCommandPalette) { action in
                    runCommand(action)
                }
                .environmentObject(theme)
            }
    }

    var primaryDialogs: some View {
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
    }

    var interactionChain: some View {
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
    var menuNotificationChain: some View {
        viewNotificationChain
            .onReceive(NotificationCenter.default.publisher(for: .siphonOpenAddSheet)) { _ in
                showingAddURL = true
            }
            // Menu-bar commands post notifications because the dialog state lives
            // in the window: every toolbar command stays reachable from the menu,
            // without duplicating @State in two scenes.
            .onReceive(NotificationCenter.default.publisher(for: .mdmOpenAddURL)) { _ in showingAddURL = true }
            .onReceive(NotificationCenter.default.publisher(for: .mdmOpenLinkGrabber)) { _ in showingLinkGrabber = true }
            .onReceive(NotificationCenter.default.publisher(for: .mdmOpenFind)) { _ in showingFind = true }
            .onReceive(NotificationCenter.default.publisher(for: .mdmOpenScheduler)) { _ in showingScheduler = true }
            .onReceive(NotificationCenter.default.publisher(for: .mdmOpenCommandPalette)) { _ in
                showingCommandPalette = true
            }
    }

    var viewNotificationChain: some View {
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

}
