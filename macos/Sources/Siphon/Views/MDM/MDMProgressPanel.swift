import SwiftUI
import AppKit

import SwiftUI
import AppKit

/// MDM shows a separate progress window per active download with three tabs:
/// Status (segment bitmap + connection table), Limiter and Completion.
/// Siphon already exposes segment snapshots and per-task limits; this window
/// is the presentation layer on top of them.
@MainActor
public final class MDMProgressPanelController: NSObject, NSWindowDelegate {
    public static let shared = MDMProgressPanelController()

    private var windows: [UUID: NSWindow] = [:]

    private override init() { super.init() }

    public func show(taskID: UUID, store: DownloadStore) {
        if let panel = windows[taskID] {
            panel.makeKeyAndOrderFront(nil)
            NSApp.activate(ignoringOtherApps: true)
            return
        }

        let theme = MDMThemeStore.shared
        let panel = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 520, height: 460),
                             styleMask: [.titled, .closable, .miniaturizable, .resizable],
                             backing: .buffered, defer: false)
        if let taskName = store.tasks.first(where: { $0.id == taskID })?.name, !taskName.isEmpty {
            panel.title = "\(taskName) — " + MDMI18n.t("progress.window")
        } else {
            panel.title = MDMI18n.t("progress.window")
        }
        panel.center()
        panel.isReleasedWhenClosed = false
        panel.minSize = NSSize(width: 420, height: 360)
        panel.delegate = self

        let root = MDMProgressView(taskID: taskID, onClose: { [weak self] in
            self?.hide(taskID: taskID)
        })
        .environment(store)
        .environmentObject(theme)
        let host = NSHostingView(rootView: root)
        host.frame = panel.contentLayoutRect
        panel.contentView = host
        windows[taskID] = panel

        panel.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    public func hide(taskID: UUID) {
        guard let panel = windows.removeValue(forKey: taskID) else { return }
        panel.close()
        panel.delegate = nil
    }

    public func hide() {
        let panels = Array(windows.values)
        windows.removeAll()
        for panel in panels {
            panel.close()
            panel.delegate = nil
        }
    }

    public func windowWillClose(_ notification: Notification) {
        guard let panel = notification.object as? NSWindow,
              let taskID = windows.first(where: { $0.value === panel })?.key else { return }
        windows.removeValue(forKey: taskID)
        panel.delegate = nil
    }
}

struct MDMProgressView: View {
    @Environment(DownloadStore.self) var store
    @EnvironmentObject var theme: MDMThemeStore
    let taskID: UUID
    let onClose: () -> Void
    @State var tab: Tab = .status
    @State var limitText = ""
    @State var torrentSnapshot = TorrentSnapshot()
    @State var torrentRefreshTask: Task<Void, Never>?
    /// Per-task seeding goals, seeded from the snapshot so the fields reflect
    /// what aria2 actually holds rather than a stale local default.
    @State var seedRatioText: Double = 0
    @State var seedTimeText: Int = 0
    @State var uploadLimitText: Int64 = 0
    @State var seedingError: String?
    /// MDM lets each progress window hide tabs and later bring them back.
    @State var hiddenTabs: Set<Tab> = []

    enum Tab: String, CaseIterable, Identifiable {
        case status, events, limiter, completion
        case files, peers, trackers, pieces, general

        var id: String { rawValue }
        var title: String {
            switch self {
            case .status: return MDMI18n.t("progress.status")
            case .events: return MDMI18n.t("progress.events")
            case .limiter: return MDMI18n.t("progress.limiter")
            case .completion: return MDMI18n.t("progress.completion")
            case .files: return MDMI18n.t("torrent.files")
            case .peers: return MDMI18n.t("torrent.peers")
            case .trackers: return MDMI18n.t("torrent.trackers")
            case .pieces: return MDMI18n.t("torrent.pieces")
            case .general: return MDMI18n.t("torrent.general")
            }
        }

        static var torrentTabs: [Tab] { [.files, .peers, .trackers, .pieces, .general] }
        static var normalTabs: [Tab] { [.status, .events, .limiter, .completion] }
    }

    private var baseTabs: [Tab] { isTorrent ? Tab.torrentTabs : Tab.normalTabs }
    private var visibleTabs: [Tab] { baseTabs.filter { !hiddenTabs.contains($0) } }
    private var task: DownloadTask? { store.tasks.first { $0.id == taskID } }
    private var isTorrent: Bool {
        guard let p = task?.protocol else { return false }
        return p == .bittorrent || p == .magnet || p == .metalink
    }
    private var colorScheme: ColorScheme? {
        switch theme.appearance {
        case .system: return nil
        case .light: return .light
        case .dark: return .dark
        }
    }

    var body: some View {
        panelContent
            .background(theme.color(.surface))
            .preferredColorScheme(colorScheme)
            .environment(\.layoutDirection, MDMI18n.shared.isRTL ? .rightToLeft : .leftToRight)
            .onChange(of: isTorrent) { _, _ in
                hiddenTabs.removeAll()
                tab = baseTabs.first ?? .status
            }
    }

    func hideTab(_ item: Tab) {
        guard visibleTabs.count > 1 else { return }
        hiddenTabs.insert(item)
        if tab == item { tab = visibleTabs.first ?? .status }
    }

    private var panelContent: some View {
        VStack(spacing: 0) {
            HStack(spacing: 2) {
                ForEach(visibleTabs) { item in
                    Button(item.title) { tab = item }
                        .buttonStyle(.plain)
                        .font(theme.font(size: 12, weight: tab == item ? .semibold : .regular))
                        .padding(.horizontal, 12)
                        .padding(.vertical, 6)
                        .background(tab == item ? Color.accentColor.opacity(0.16) : Color.clear,
                                    in: RoundedRectangle(cornerRadius: 4))
                        .contextMenu {
                            Button("隐藏此标签页") { hideTab(item) }
                                .disabled(visibleTabs.count <= 1)
                        }
                }
                if !hiddenTabs.isEmpty {
                    Menu {
                        ForEach(baseTabs.filter { hiddenTabs.contains($0) }) { item in
                            Button("显示 \(item.title)") { hiddenTabs.remove(item) }
                        }
                    } label: {
                        Image(systemName: "eye.slash")
                    }
                    .menuStyle(.borderlessButton)
                    .menuIndicator(.hidden)
                    .frame(width: 24)
                    .help("显示隐藏的标签页")
                }
                Spacer()
                Button(MDMI18n.t("action.close")) { onClose() }
                    .keyboardShortcut(.escape)
            }
            .padding(.horizontal, 10)
            .padding(.top, 8)

            Divider()

            if let task {
                ScrollView {
                    switch tab {
                    case .status: statusTab(task)
                    case .events: eventsTab(task)
                    case .limiter: limiterTab(task)
                    case .completion: completionTab(task)
                    case .files: torrentFilesTab(task)
                    case .peers: torrentPeersTab(task)
                    case .trackers: torrentTrackersTab(task)
                    case .pieces: torrentPiecesTab(task)
                    case .general: torrentGeneralTab(task)
                    }
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                ContentUnavailableView("任务已移除", systemImage: "tray")
            }
        }
        .padding(.bottom, 10)
        .onAppear {
            limitText = store.speedLimitText
            if isTorrent {
                if tab == .status || tab == .limiter || tab == .completion { tab = .files }
                startTorrentRefresh()
            }
        }
        .onDisappear { torrentRefreshTask?.cancel() }
        .onChange(of: isTorrent) { _, newValue in
            if newValue {
                tab = .files
                startTorrentRefresh()
            } else {
                torrentRefreshTask?.cancel()
                if Tab.torrentTabs.contains(tab) { tab = .status }
            }
        }
    }

    func startTorrentRefresh() {
        torrentRefreshTask?.cancel()
        torrentRefreshTask = Task {
            var seeded = false
            while !Task.isCancelled {
                let snap = await store.torrentSnapshot(for: taskID)
                if !Task.isCancelled {
                    torrentSnapshot = snap
                    // Load the seeding fields once, so the 2 s refresh never
                    // overwrites what the user is typing.
                    if !seeded, snap.infoHash != nil || snap.numPieces > 0 {
                        seedRatioText = snap.seedRatioTarget
                        seedTimeText = snap.seedTimeTarget
                        uploadLimitText = snap.uploadLimit
                        seeded = true
                    }
                }
                try? await Task.sleep(nanoseconds: 2_000_000_000)
            }
        }
    }

    @ViewBuilder
    func eventsTab(_ task: DownloadTask) -> some View {
        let events = TaskEventLog.shared.recent(for: task.id, limit: 30)
        VStack(alignment: .leading, spacing: 8) {
            GroupBox(MDMI18n.t("progress.events")) {
                if events.isEmpty {
                    Text(MDMI18n.t("暂无事件。任务状态变化会显示在这里。"))
                        .font(.caption).foregroundStyle(.secondary)
                        .frame(maxWidth: .infinity, alignment: .leading)
                } else {
                    ForEach(events) { event in
                        HStack(alignment: .firstTextBaseline, spacing: 8) {
                            Text(Self.eventTime(event.at))
                                .font(.caption2.monospacedDigit())
                                .foregroundStyle(.tertiary)
                            Text(event.text).font(.caption)
                            Spacer()
                        }
                    }
                }
            }
            Spacer()
        }
        .padding(14)
    }

    private static func eventTime(_ date: Date) -> String {
        let formatter = DateFormatter()
        formatter.dateFormat = "HH:mm:ss"
        return formatter.string(from: date)
    }

    func statusTab(_ task: DownloadTask) -> some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack {
                Text(task.name).font(.headline).lineLimit(1).truncationMode(.middle)
                Spacer()
                Text(MDMStatus(task.state).displayName).font(.caption).foregroundStyle(.secondary)
            }

            ProgressView(value: task.progress.percent)
                .progressViewStyle(.linear)
                .accessibilityLabel(task.name)
                .accessibilityValue(Formatting.percent(task.progress.percent))

            HStack(spacing: 18) {
                stat(MDMI18n.t("column.rate"), Formatting.speed(task.progress.speedBytesPerSec))
                stat(MDMI18n.t("column.size"),
                     "\(Formatting.bytes(task.progress.downloadedBytes)) / \(Formatting.bytes(task.progress.totalBytes))")
                stat(MDMI18n.t("column.timeLeft"),
                     Formatting.eta(downloaded: task.progress.downloadedBytes,
                                    total: task.progress.totalBytes,
                                    speed: task.progress.speedBytesPerSec))
            }

            GroupBox(MDMI18n.t("progress.segments")) {
                segmentGrid(task)
            }

            GroupBox(MDMI18n.t("progress.connections")) {
                let snapshot = MDMEngineSnapshot(task: task,
                                                 segments: store.segmentSnapshot(for: task.id))
                if let country = snapshot.serverCountry {
                    HStack(spacing: 8) {
                        Text(MDMI18n.t("服务器：%@", country))
                        if let rtt = snapshot.serverRTT {
                            Text(MDMI18n.t("往返 %@ ms", String(Int(rtt * 1000))))
                        }
                    }
                    .font(.caption2).foregroundStyle(.secondary)
                }
                if snapshot.connections.isEmpty {
                    Text(MDMI18n.t("该引擎不提供逐连接视图。"))
                        .font(.caption).foregroundStyle(.secondary)
                        .frame(maxWidth: .infinity, alignment: .leading)
                } else {
                    ForEach(snapshot.connections) { conn in
                        HStack {
                            Text("#\(conn.index + 1)").font(.caption.monospacedDigit())
                            Text("\(Formatting.bytes(conn.cursor - conn.start)) / \(Formatting.bytes(max(0, conn.end - conn.start)))")
                                .font(.caption.monospacedDigit())
                            Spacer()
                            Text(conn.speed > 0 ? Formatting.speed(conn.speed) : "—")
                                .font(.caption.monospacedDigit())
                                .foregroundStyle(conn.speed > 0 ? .primary : .secondary)
                        }
                    }
                    if snapshot.connections.allSatisfy({ $0.speed == 0 }) {
                        Text(MDMI18n.t("当前引擎不提供逐连接速度。"))
                            .font(.caption2).foregroundStyle(.tertiary)
                    }
                }
            }

            HStack {
                Label(MDMI18n.t("progress.resumeCapability"),
                      systemImage: task.state == .completed ? "checkmark.circle" : "arrow.triangle.branch")
                    .font(.caption)
                Spacer()
                if task.state == .active || task.state == .pending {
                    Button(MDMI18n.t("progress.stopAndKeep")) { store.pause(task.id) }
                        .controlSize(.small)
                }
            }
        }
        .padding(14)
    }

    @ViewBuilder
    func limiterTab(_ task: DownloadTask) -> some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("全局限速（字节/秒，留空为不限速）").font(.subheadline.weight(.semibold))
            HStack {
                TextField("例如 1048576", text: $limitText).textFieldStyle(.roundedBorder)
                Button("应用") {
                    store.applySpeedLimit(limitText)
                    if store.speedLimitError == nil { limitText = store.speedLimitText }
                }
            }
            if let err = store.speedLimitError {
                Text(err).font(.caption).foregroundStyle(.red)
            }
            Divider()
            Text("此任务").font(.subheadline.weight(.semibold))
            HStack(spacing: 8) {
                Button("不限速") { store.setTaskSpeedLimit(task.id, nil) }
                Button("512 KB/s") { store.setTaskSpeedLimit(task.id, 524288) }
                Button("1 MB/s") { store.setTaskSpeedLimit(task.id, 1048576) }
                Button("5 MB/s") { store.setTaskSpeedLimit(task.id, 5242880) }
            }
            .buttonStyle(.bordered)
            .controlSize(.small)
            Spacer(minLength: 20)
        }
        .padding(14)
    }

    @ViewBuilder
    func completionTab(_ task: DownloadTask) -> some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("全部完成后").font(.subheadline.weight(.semibold))
            Picker("", selection: Binding(
                get: { store.completionAction },
                set: { store.completionAction = $0 }
            )) {
                ForEach(CompletionAction.allCases) { Text($0.rawValue).tag($0) }
            }
            .pickerStyle(.radioGroup)
            Divider()
            HStack {
                Text("连接数").frame(width: 70, alignment: .leading)
                Stepper("\(task.connections)", value: Binding(
                    get: { task.connections },
                    set: { store.setTaskConnections(task.id, $0) }
                ), in: 1...32)
            }
            HStack {
                Text("优先级").frame(width: 70, alignment: .leading)
                Picker("", selection: Binding(
                    get: { task.priority },
                    set: { store.setTaskPriority(task.id, $0) }
                )) {
                    Text("高").tag(1); Text("普通").tag(0); Text("低").tag(-1)
                }
                .pickerStyle(.segmented)
            }
            Spacer(minLength: 20)
        }
        .padding(14)
    }

    /// Clicking a file row really changes which files the backend downloads.
    func toggleFile(_ task: DownloadTask, index: Int) {
        guard let backend = store.torrentBackend else { return }
        var indexes = Set(torrentSnapshot.files.filter(\.selected).map(\.index))
        if !indexes.insert(index).inserted { indexes.remove(index) }
        Task {
            try? await backend.selectFiles(taskID: task.id, indexes: Array(indexes).sorted())
        }
    }

    func stat(_ title: String, _ value: String) -> some View {
        VStack(alignment: .leading, spacing: 2) {
            Text(title).font(.caption2).foregroundStyle(.secondary)
            Text(value).font(.caption.monospacedDigit())
        }
    }

}
