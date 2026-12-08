import SwiftUI

/// Controls how much technical detail the settings windows expose.
///
/// The default (简洁 / simple) view is written for people who just want to
/// download files: plain-language status, one clear action per task, and no
/// extension IDs, filesystem paths, command-line flags or protocol internals.
/// Switching to 高级 / advanced restores the full diagnostic view. Nothing is
/// removed from the app — the technical controls only move behind a disclosure
/// in simple mode, so troubleshooting stays possible without changing prefs.
@MainActor
final class SettingsExperience: ObservableObject {
    static let shared = SettingsExperience()

    static let defaultsKey = "Siphon.settingsAdvancedMode"

    @Published var advanced: Bool {
        didSet {
            guard oldValue != advanced else { return }
            UserDefaults.standard.set(advanced, forKey: Self.defaultsKey)
        }
    }

    private init() {
        advanced = UserDefaults.standard.bool(forKey: Self.defaultsKey)
    }
}

private struct SettingsAdvancedKey: EnvironmentKey {
    static let defaultValue = false
}

extension EnvironmentValues {
    /// Injected once by each settings window; read by `AdvancedDetails`.
    var settingsAdvanced: Bool {
        get { self[SettingsAdvancedKey.self] }
        set { self[SettingsAdvancedKey.self] = newValue }
    }
}

/// A short, plain-language explanation shown next to a group of controls.
struct MDMHint: View {
    let text: String

    var body: some View {
        HStack(alignment: .top, spacing: 6) {
            Image(systemName: "info.circle")
                .font(.caption)
            Text(text)
                .font(.caption)
                .fixedSize(horizontal: false, vertical: true)
        }
        .foregroundStyle(.secondary)
    }
}

/// Diagnostic information: IDs, paths, URLs, tokens, flags, timestamps.
///
/// 简洁 mode tucks it into a collapsed "技术细节" disclosure; 高级 mode shows
/// it inline. Wrapping rather than deleting keeps every existing diagnostic
/// reachable while making the default settings page readable.
struct AdvancedDetails<Content: View>: View {
    @Environment(\.settingsAdvanced) private var advanced
    @State private var expanded = false

    private let title: String
    private let content: Content

    init(_ title: String = "技术细节（排障时才需要）",
         @ViewBuilder content: () -> Content) {
        self.title = title
        self.content = content()
    }

    var body: some View {
        if advanced {
            VStack(alignment: .leading, spacing: 6) { content }
        } else {
            DisclosureGroup(isExpanded: $expanded) {
                VStack(alignment: .leading, spacing: 6) { content }
                    .padding(.top, 4)
            } label: {
                Text(title)
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
        }
    }
}
