import SwiftUI
import AppKit

/// ⌘K command palette. Searchable action list; invoking an action is routed
/// back to ContentView so the palette itself has no store dependency.
struct CommandPaletteView: View {
    @EnvironmentObject var theme: MDMThemeStore
    @Binding var isPresented: Bool
    let onAction: (String) -> Void

    @State private var query = ""
    @State private var selection = 0
    @State private var keyMonitor: Any?
    @FocusState private var fieldFocused: Bool

    private var results: [CommandRegistry.Action] {
        CommandRegistry.matches(query) { MDMI18n.t($0) }
    }

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 8) {
                Image(systemName: "magnifyingglass").foregroundStyle(.secondary)
                TextField(MDMI18n.t("palette.title"), text: $query)
                    .textFieldStyle(.plain)
                    .font(.system(size: 14))
                    .focused($fieldFocused)
                    .onSubmit { runSelected() }
                    .accessibilityLabel(MDMI18n.t("palette.title"))
                Text(GlobalHotKeyManager.paletteText)
                    .font(.caption).foregroundStyle(.tertiary)
            }
            .padding(12)

            Divider()

            if results.isEmpty {
                Text(MDMI18n.t("palette.empty"))
                    .font(.caption).foregroundStyle(.secondary)
                    .frame(maxWidth: .infinity, minHeight: 60)
            } else {
                List(Array(results.enumerated()), id: \.element.id) { index, action in
                    Button {
                        onAction(action.id)
                        isPresented = false
                    } label: {
                        HStack(spacing: 10) {
                            Image(systemName: action.symbol)
                                .frame(width: 20)
                            Text(MDMI18n.t(action.title))
                            Spacer()
                            if index == selection {
                                Image(systemName: "return").foregroundStyle(.tertiary)
                            }
                        }
                        .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .listRowBackground(index == selection
                        ? theme.color(.selection).opacity(0.35) : Color.clear)
                    .onHover { hovering in if hovering { selection = index } }
                }
                .listStyle(.plain)
                .frame(maxHeight: 320)
            }

            Divider()
            HStack {
                Text(MDMI18n.t("palette.hint"))
                    .font(.caption2).foregroundStyle(.tertiary)
                Spacer()
                Button(MDMI18n.t("palette.cancel")) { isPresented = false }
                    .keyboardShortcut(.cancelAction)
            }
            .padding(10)
        }
        .frame(width: 460)
        .background(theme.color(.listBackground))
        .onAppear {
            fieldFocused = true
            // The search field keeps focus, so arrow navigation must be read
            // from a local monitor rather than a SwiftUI key modifier.
            keyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { event in
                if event.keyCode == 125 { move(1); return nil }   // ↓
                if event.keyCode == 126 { move(-1); return nil }  // ↑
                return event
            }
        }
        .onDisappear {
            if let keyMonitor { NSEvent.removeMonitor(keyMonitor) }
            keyMonitor = nil
        }
        .onChange(of: query) { _, _ in selection = 0 }
    }

    private func move(_ delta: Int) {
        guard !results.isEmpty else { return }
        selection = (selection + delta + results.count) % results.count
    }

    private func runSelected() {
        guard results.indices.contains(selection) else { return }
        onAction(results[selection].id)
        isPresented = false
    }
}
