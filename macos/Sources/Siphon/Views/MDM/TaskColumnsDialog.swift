import SwiftUI

/// MDM's 「显示列」window: toggles the fourteen persisted columns without
/// touching filters, widths or order.
struct TaskColumnsDialog: View {
    @ObservedObject private var theme = MDMThemeStore.shared
    @Binding var isPresented: Bool
    @State private var hidden: Set<String> = []
    @State private var loaded = false

    private var columns: [TaskTableColumn] { TaskTableColumn.allCases }

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .firstTextBaseline) {
                VStack(alignment: .leading, spacing: 2) {
                    Text("显示列").font(.headline)
                    Text("勾选要显示的列；顺序、宽度与过滤条件保持不变。")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
                Spacer()
                Button("全部显示") { hidden.removeAll() }
                    .disabled(hidden.isEmpty)
            }
            .padding(18)

            Divider()

            ScrollView {
                LazyVGrid(columns: [GridItem(.flexible(), alignment: .leading),
                                    GridItem(.flexible(), alignment: .leading)],
                          alignment: .leading,
                          spacing: 10) {
                    ForEach(columns, id: \.rawValue) { column in
                        Toggle(column.title, isOn: visibleBinding(column))
                            .toggleStyle(.checkbox)
                    }
                }
                .padding(18)
            }

            Divider()

            HStack {
                if hidden.count == columns.count {
                    Label("至少保留一列", systemImage: "exclamationmark.triangle")
                        .font(.caption)
                        .foregroundStyle(theme.color(.warning))
                }
                Spacer()
                Button("取消") { isPresented = false }
                Button("应用") { apply() }
                    .keyboardShortcut(.defaultAction)
                    .disabled(hidden.count == columns.count)
            }
            .padding(18)
        }
        .frame(width: 560, height: 460)
        .background(theme.color(.surface))
        .foregroundStyle(theme.color(.text))
        .dynamicTypeSize(theme.dynamicTypeSize)
        .onAppear {
            guard !loaded else { return }
            hidden = Set(TaskTableLayoutStore.load().hidden)
            loaded = true
        }
    }

    private func visibleBinding(_ column: TaskTableColumn) -> Binding<Bool> {
        Binding(
            get: { !hidden.contains(column.rawValue) },
            set: { visible in
                if visible { hidden.remove(column.rawValue) }
                else { hidden.insert(column.rawValue) }
            }
        )
    }

    private func apply() {
        var layout = TaskTableLayoutStore.load()
        layout.hidden = columns.map(\.rawValue).filter(hidden.contains)
        TaskTableLayoutStore.save(layout)
        NotificationCenter.default.post(name: .mdmTaskColumnsChanged, object: nil)
        isPresented = false
    }
}