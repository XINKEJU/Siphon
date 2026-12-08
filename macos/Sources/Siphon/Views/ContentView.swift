import SwiftUI
import AppKit
import UniformTypeIdentifiers

import SwiftUI
import AppKit
import UniformTypeIdentifiers


/// MDM/IDM window layout: menu bar (in `SiphonCommands`), a 143pt category
/// tree, the 14-column download list, a status strip, and an optional preview
/// column. MDM has no top filter tabs: All/Unfinished/Finished live in the
/// category tree, and per-column filters live in the table header.
struct ContentView: View {
    @Environment(DownloadStore.self) var store
    @Binding var showingAdd: Bool
    @Binding var showingInspector: Bool
    @Binding var showingPreview: Bool
    // Optional so a custom category (not representable by MDMCategory) can be
    // the active tree selection with no built-in node highlighted.
    @State var category: MDMCategory? = .all
    @State var selectedQueue: String?
    @State var searchText = ""
    @AppStorage("Siphon.showSidebar") var showSidebar = true
    @State var showingAddURL = false
    @State var showingTorrentImporter = false
    @State var showingLinkGrabber = false
    @State var showingFind = false
    @State var showingScheduler = false
    @State var showingProperties = false
    @State var showingVerify = false
    @State var showingColumns = false
    @State var showingRecent = false
    @State var showingShortcuts = false
    @State var showingCommandPalette = false
    @State var network = NetworkMonitor.shared
    @ObservedObject var theme = MDMThemeStore.shared

    var torrentContentTypes: [UTType] {
        ["torrent", "metalink", "meta4"].compactMap { UTType(filenameExtension: $0) }
    }

    func handleTorrentImport(_ result: Result<[URL], Error>) {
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

    var baseLayer: some View {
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
    var mainLayout: some View {
        HStack(spacing: 0) {
            if showSidebar {
                VStack(spacing: 0) {
                    MDMCategoryTreeView(selection: $category, selectedQueue: $selectedQueue)
                }
                .frame(width: theme.scaled(143))
                .transition(.move(edge: .leading).combined(with: .opacity))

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

}
