import SwiftUI
import AppKit

struct MDMFindDialog: View {
    @Binding var isPresented: Bool
    @Binding var query: String
    var onFind: () -> Void
    @ObservedObject private var theme = MDMThemeStore.shared

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(MDMI18n.t("dialog.find")).font(.headline)
            HStack {
                TextField(MDMI18n.t("column.fileName"), text: $query)
                    .textFieldStyle(.roundedBorder)
                Button("查找下一个") { onFind() }
                    .keyboardShortcut(.defaultAction)
            }
            HStack {
                Spacer()
                Button(MDMI18n.t("action.close")) { isPresented = false }
            }
        }
        .padding(18)
        .frame(width: 400)
        .background(theme.color(.surface))
        .foregroundStyle(theme.color(.text))
        .dynamicTypeSize(theme.dynamicTypeSize)
    }
}

struct MDMSchedulerDialog: View {
    @Environment(DownloadStore.self) private var store
    @ObservedObject private var theme = MDMThemeStore.shared
    @Binding var isPresented: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(MDMI18n.t("dialog.scheduler")).font(.headline)
            Toggle("仅在指定时段下载", isOn: Binding(
                get: { store.scheduleWindow.enabled },
                set: { store.scheduleWindow.enabled = $0 }
            ))
            HStack {
                Text("从")
                TextField("22:00", text: Binding(
                    get: { store.scheduleWindow.start },
                    set: { store.scheduleWindow.start = $0 }
                )).textFieldStyle(.roundedBorder).frame(width: 80)
                Text("到")
                TextField("07:00", text: Binding(
                    get: { store.scheduleWindow.end },
                    set: { store.scheduleWindow.end = $0 }
                )).textFieldStyle(.roundedBorder).frame(width: 80)
            }
            HStack(spacing: 6) {
                ForEach(0..<7, id: \.self) { index in
                    let day = index + 1
                    Toggle(["日", "一", "二", "三", "四", "五", "六"][index], isOn: Binding(
                        get: { store.scheduleWindow.effectiveDays.contains(day) },
                        set: { on in
                            var days = store.scheduleWindow.effectiveDays
                            if on { days.insert(day) } else { days.remove(day) }
                            store.scheduleWindow.daysOfWeek = days.count == 7 ? [] : days
                        }))
                    .toggleStyle(.button)
                    .controlSize(.mini)
                }
            }
            Text("不勾选任何星期 = 每天；跨零点时段按开始那天计算。")
                .font(.caption).foregroundStyle(theme.color(.secondaryText))
            if !store.scheduleWindow.isValid && store.scheduleWindow.enabled {
                Text("时段无效：请输入 HH:mm，且起止时间不同。")
                    .font(.caption).foregroundStyle(theme.color(.error))
            }
            Picker("全部完成后", selection: Binding(
                get: { store.completionAction },
                set: { store.completionAction = $0 }
            )) {
                ForEach(CompletionAction.allCases) { Text($0.rawValue).tag($0) }
            }
            HStack {
                Spacer()
                Button(MDMI18n.t("action.close")) { isPresented = false }
                    .keyboardShortcut(.defaultAction)
            }
        }
        .padding(18)
        .frame(width: 420)
        .background(theme.color(.surface))
        .foregroundStyle(theme.color(.text))
        .dynamicTypeSize(theme.dynamicTypeSize)
    }
}

struct MDMPropertiesDialog: View {
    @Environment(DownloadStore.self) private var store
    @ObservedObject private var theme = MDMThemeStore.shared
    let task: DownloadTask
    @Binding var isPresented: Bool
    @State private var name = ""
    @State private var queue = "Default"
    @State private var priority = 0
    @State private var connections = 8

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text(MDMI18n.t("dialog.properties")).font(.headline)
            detail(MDMI18n.t("column.source"), task.source.absoluteString)
            detail(MDMI18n.t("column.saveTo"), task.destination.path)
            detail(MDMI18n.t("column.size"), Formatting.bytes(task.progress.totalBytes))
            detail(MDMI18n.t("column.status"), MDMStatus(task.state).displayName)
            Divider()
            HStack {
                Text(MDMI18n.t("column.fileName")).frame(width: 78, alignment: .leading)
                TextField("", text: $name).textFieldStyle(.roundedBorder)
            }
            HStack {
                Picker(MDMI18n.t("column.queue"), selection: $queue) {
                    ForEach(store.queues.queues.map(\.name), id: \.self) { Text($0).tag($0) }
                }
                Picker("优先级", selection: $priority) {
                    Text("高").tag(1); Text("普通").tag(0); Text("低").tag(-1)
                }
            }
            Stepper("连接数：\(connections)", value: $connections,
                    in: 1...DownloadDefaults.maxAllowedConnections)
            HStack {
                Spacer()
                Button(MDMI18n.t("action.cancel")) { isPresented = false }
                Button("应用") {
                    // In-place edit: remove+add here deleted the engine's .part
                    // and reset progress while keeping the old state.
                    store.updateTask(id: task.id, name: name, queueName: queue,
                                     priority: priority, connections: connections)
                    isPresented = false
                }
                .keyboardShortcut(.defaultAction)
            }
        }
        .padding(18)
        .frame(width: 520)
        .background(theme.color(.surface))
        .foregroundStyle(theme.color(.text))
        .dynamicTypeSize(theme.dynamicTypeSize)
        .onAppear {
            name = task.name
            queue = task.queueName
            priority = task.priority
            connections = task.connections
        }
    }

    private func detail(_ title: String, _ value: String) -> some View {
        HStack(alignment: .firstTextBaseline) {
            Text(title).frame(width: 78, alignment: .leading).foregroundStyle(theme.color(.secondaryText))
            Text(value).font(theme.monoFont(size: 11)).lineLimit(1).truncationMode(.middle)
        }
        .font(.caption)
    }
}

struct MDMVerifyChecksumDialog: View {
    @Environment(DownloadStore.self) private var store
    @ObservedObject private var theme = MDMThemeStore.shared
    @Binding var isPresented: Bool
    @State private var selectedID: UUID?
    @State private var spec = ""
    @State private var result = ""

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text(MDMI18n.t("dialog.verifyChecksum")).font(.headline)
            Picker(MDMI18n.t("column.fileName"), selection: $selectedID) {
                Text("—").tag(nil as UUID?)
                ForEach(store.tasks.filter { $0.state == .completed }) { task in
                    Text(task.name).tag(task.id as UUID?)
                }
            }
            TextField("sha256:hex / md5:hex", text: $spec).textFieldStyle(.roundedBorder)
            if !result.isEmpty {
                Text(result).font(.caption)
                    .foregroundStyle(result.hasPrefix("✓") ? theme.color(.success) : theme.color(.error))
            }
            HStack {
                Spacer()
                Button(MDMI18n.t("action.cancel")) { isPresented = false }
                Button("验证") { verify() }
                    .keyboardShortcut(.defaultAction)
                    .disabled(selectedID == nil || spec.isEmpty)
            }
        }
        .padding(18)
        .frame(width: 460)
        .background(theme.color(.surface))
        .foregroundStyle(theme.color(.text))
        .dynamicTypeSize(theme.dynamicTypeSize)
        .onAppear { selectedID = store.selectedTaskID }

    }

    private func verify() {
        guard let id = selectedID,
              let task = store.tasks.first(where: { $0.id == id }) else { return }
        do {
            result = try ChecksumVerifier.verify(fileAt: task.destination, spec: spec)
                ? "✓ 校验和匹配" : "✗ 校验和不匹配"
        } catch {
            result = "✗ \(error.localizedDescription)"
        }
    }
}
