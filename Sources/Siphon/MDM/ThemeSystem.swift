import SwiftUI
import AppKit

/// MDM separates *roles* from colours: drawing code asks for
/// `list.row.hot` or `meter.fill`, never for a literal colour. Themes then
/// supply role values. Siphon's views adopt the same contract so a theme can
/// be swapped without touching layout code.
public enum MDMRole: String, CaseIterable, Sendable {
    case listBackground, listRow, listRowAlternate, listRowHot
    case selection, selectionFocus
    case caption, text, secondaryText
    case buttonHot, buttonPressed, defaultButtonBorder
    case meterFill, progressBar
    case error, warning, success
    case tabPage, groupLine, fieldBorder
    case surface, surfaceRaised
}

public enum MDMTheme: String, CaseIterable, Sendable, Identifiable {
    case classic, native, highContrast, metro, adwaita, breeze
    case luna, aero, aqua, emerald, custom

    public var id: String { rawValue }

    public var displayName: String {
        MDMI18n.t("theme.\(rawValue)")
    }
}

public enum MDMAppearance: String, CaseIterable, Sendable {
    case system, light, dark
}

/// A user-supplied palette. MDM accepts theme files (TOML/JSON), Base16 schemes
/// and pywal exports; all three collapse into role→hex maps here. `dark` is
/// optional so a single palette can serve both appearances.
public struct MDMCustomTheme: Codable, Equatable, Sendable {
    public var name: String
    public var roles: [String: String]
    public var darkRoles: [String: String]

    public init(name: String, roles: [String: String], darkRoles: [String: String] = [:]) {
        self.name = name
        self.roles = roles
        self.darkRoles = darkRoles
    }
}

/// Observable theme state, persisted with the same `Siphon.*` key convention
/// as the rest of the app. Interface size follows MDM's 100–200% range.
@MainActor
public final class MDMThemeStore: ObservableObject {
    public static let shared = MDMThemeStore()

    @Published public var theme: MDMTheme {
        didSet { UserDefaults.standard.set(theme.rawValue, forKey: "Siphon.mdm.theme") }
    }
    @Published public var appearance: MDMAppearance {
        didSet {
            UserDefaults.standard.set(appearance.rawValue, forKey: "Siphon.mdm.appearance")
            applyAppearance()
        }
    }
    @Published public var scale: Double {
        didSet { UserDefaults.standard.set(scale, forKey: "Siphon.mdm.interfaceScale") }
    }
    @Published public var customTheme: MDMCustomTheme? {
        didSet {
            if let theme = customTheme, let data = try? JSONEncoder().encode(theme) {
                UserDefaults.standard.set(data, forKey: Self.customThemeKey)
            } else {
                UserDefaults.standard.removeObject(forKey: Self.customThemeKey)
            }
        }
    }

    private static let customThemeKey = "Siphon.mdm.customTheme"

    /// `isDark` reads `NSApp.effectiveAppearance`, which changes without any
    /// @Published value being written when the app follows the system. Without
    /// this bridge SwiftUI keeps the previous palette while AppKit-drawn chrome
    /// (toolbar, menus, scrollers) switches, leaving a half-dark window.
    private var appearanceObservation: NSKeyValueObservation?

    public func importCustomTheme(from url: URL) throws {
        let data = try Data(contentsOf: url)
        let parsed = try MDMCustomThemeParser.parse(data: data, filename: url.lastPathComponent)
        customTheme = parsed
        theme = .custom
    }

    public func clearCustomTheme() {
        customTheme = nil
        if theme == .custom { theme = .classic }
    }

    private init() {
        let d = UserDefaults.standard
        theme = MDMTheme(rawValue: d.string(forKey: "Siphon.mdm.theme") ?? "") ?? .classic
        appearance = MDMAppearance(rawValue: d.string(forKey: "Siphon.mdm.appearance") ?? "") ?? .system
        scale = min(2.0, max(1.0, d.double(forKey: "Siphon.mdm.interfaceScale") == 0
                             ? 1.0 : d.double(forKey: "Siphon.mdm.interfaceScale")))
        if let data = d.data(forKey: Self.customThemeKey) {
            customTheme = try? JSONDecoder().decode(MDMCustomTheme.self, from: data)
        }
        // A theme's light/dark choice must reach every window (dialogs, popup,
        // settings), not just the main view. Setting the application appearance
        // makes AppKit controls and system semantic colours follow as well.
        applyAppearance()
        appearanceObservation = NSApplication.shared.observe(
            \.effectiveAppearance, options: [.new]
        ) { [weak self] _, _ in
            MainActor.assumeIsolated { self?.objectWillChange.send() }
        }
    }

    private func applyAppearance() {
        switch appearance {
        case .system: NSApp.appearance = nil
        case .light: NSApp.appearance = NSAppearance(named: .aqua)
        case .dark: NSApp.appearance = NSAppearance(named: .darkAqua)
        }
    }

    public var isDark: Bool {
        switch appearance {
        case .light: return false
        case .dark: return true
        case .system:
            return NSApp.effectiveAppearance.bestMatch(from: [.aqua, .darkAqua]) == .darkAqua
        }
    }

    /// Role lookup. Every value is explicit: SwiftUI has no fallback colour
    /// here, and an accidental `.clear` would make the list unreadable.
    public func color(_ role: MDMRole) -> Color {
        let dark = isDark
        switch theme {
        case .classic: return classic(role, dark: dark)
        case .highContrast: return highContrast(role, dark: dark)
        case .native: return native(role, dark: dark)
        case .metro: return tinted(role, dark: dark, hue: 0.58, sat: 0.62)
        case .adwaita: return tinted(role, dark: dark, hue: 0.60, sat: 0.48)
        case .breeze: return tinted(role, dark: dark, hue: 0.56, sat: 0.55)
        case .luna: return tinted(role, dark: dark, hue: 0.57, sat: 0.70)
        case .aero: return tinted(role, dark: dark, hue: 0.55, sat: 0.58)
        case .aqua: return tinted(role, dark: dark, hue: 0.52, sat: 0.66)
        case .emerald: return tinted(role, dark: dark, hue: 0.38, sat: 0.55)
        case .custom:
            guard let palette = customTheme else { return classic(role, dark: dark) }
            let hex = (dark ? palette.darkRoles[role.rawValue] : nil)
                ?? palette.roles[role.rawValue]
            if let hex, let color = Color(themeHex: hex) { return color }
            return classic(role, dark: dark)
        }
    }

    public func scaled(_ points: CGFloat) -> CGFloat { points * CGFloat(scale) }

    /// Font that actually grows with the interface scale, instead of a bitmap
    /// `scaleEffect` that only stretches pixels.
    public func font(size: CGFloat, weight: Font.Weight = .regular) -> Font {
        .system(size: size * CGFloat(scale), weight: weight)
    }

    /// Monospaced variant for paths, sizes and hashes.
    public func monoFont(size: CGFloat, weight: Font.Weight = .regular) -> Font {
        .system(size: size * CGFloat(scale), weight: weight, design: .monospaced)
    }

    /// Text styles (`.caption`, `.body`, …) follow the same interface scale, so
    /// panes that rely on system styles grow with the list and dialogs.
    public var dynamicTypeSize: DynamicTypeSize {
        switch scale {
        case ..<1.10: return .large
        case ..<1.20: return .xLarge
        case ..<1.35: return .xxLarge
        case ..<1.60: return .xxxLarge
        case ..<1.80: return .accessibility1
        default: return .accessibility2
        }
    }

    /// Scaled metrics for controls, rows and spacing.
    public var metrics: MDMMetrics { MDMMetrics(scale: CGFloat(scale)) }

    // MARK: - Palettes

    private func classic(_ role: MDMRole, dark: Bool) -> Color {
        switch role {
        case .listBackground: return dark ? Color(0.11, 0.12, 0.14) : Color(1, 1, 1)
        case .listRow: return dark ? Color(0.13, 0.14, 0.17) : Color(1, 1, 1)
        case .listRowAlternate: return dark ? Color(0.15, 0.16, 0.19) : Color(0.96, 0.97, 0.99)
        case .listRowHot: return dark ? Color(0.20, 0.24, 0.30) : Color(0.88, 0.94, 1.0)
        case .selection: return dark ? Color(0.20, 0.36, 0.58) : Color(0.82, 0.90, 1.0)
        case .selectionFocus: return Color(0.95, 0.55, 0.20)
        case .caption: return dark ? Color(0.72, 0.75, 0.80) : Color(0.40, 0.43, 0.48)
        case .text: return dark ? Color(0.94, 0.95, 0.97) : Color(0.11, 0.12, 0.15)
        case .secondaryText: return dark ? Color(0.68, 0.71, 0.76) : Color(0.40, 0.42, 0.47)
        case .buttonHot: return dark ? Color(0.22, 0.26, 0.32) : Color(0.94, 0.95, 0.97)
        case .buttonPressed: return dark ? Color(0.30, 0.35, 0.42) : Color(0.84, 0.87, 0.92)
        case .defaultButtonBorder: return Color(0.20, 0.42, 0.78)
        case .meterFill: return Color(0.22, 0.66, 0.32)
        case .progressBar: return Color(0.20, 0.44, 0.82)
        case .error: return Color(0.82, 0.24, 0.24)
        case .warning: return Color(0.86, 0.55, 0.12)
        case .success: return Color(0.20, 0.62, 0.30)
        case .tabPage: return dark ? Color(0.17, 0.19, 0.23) : Color(0.97, 0.97, 0.98)
        case .groupLine: return dark ? Color(0.30, 0.32, 0.36) : Color(0.78, 0.79, 0.82)
        case .fieldBorder: return dark ? Color(0.38, 0.40, 0.44) : Color(0.66, 0.68, 0.72)
        case .surface: return dark ? Color(0.14, 0.15, 0.18) : Color(0.99, 0.99, 1.0)
        case .surfaceRaised: return dark ? Color(0.18, 0.20, 0.24) : Color(0.95, 0.96, 0.98)
        }
    }

    private func highContrast(_ role: MDMRole, dark: Bool) -> Color {
        switch role {
        case .listBackground, .surface: return dark ? .black : .white
        case .listRow, .tabPage: return dark ? .black : .white
        case .listRowAlternate: return dark ? Color(0.08, 0.08, 0.08) : Color(0.92, 0.92, 0.92)
        case .listRowHot, .buttonHot: return dark ? Color(0.25, 0.25, 0.25) : Color(0.80, 0.80, 0.80)
        case .selection: return dark ? Color(0.00, 0.55, 1.0) : Color(0.70, 0.85, 1.0)
        case .selectionFocus: return dark ? Color.yellow : Color(0.70, 0.30, 0)
        case .caption, .text, .secondaryText: return dark ? .white : .black
        case .buttonPressed: return dark ? Color(0.40, 0.40, 0.40) : Color(0.65, 0.65, 0.65)
        case .defaultButtonBorder: return dark ? .white : .black
        case .meterFill: return dark ? Color(0.20, 1.0, 0.30) : Color(0, 0.55, 0)
        case .progressBar: return dark ? Color(0.20, 0.70, 1.0) : Color(0, 0.25, 0.75)
        case .error: return dark ? Color(1.0, 0.35, 0.35) : Color(0.65, 0, 0)
        case .warning: return dark ? Color(1.0, 0.75, 0.10) : Color(0.60, 0.35, 0)
        case .success: return dark ? Color(0.30, 1.0, 0.40) : Color(0, 0.50, 0)
        case .groupLine, .fieldBorder, .surfaceRaised: return dark ? .white : .black
        }
    }

    private func native(_ role: MDMRole, dark: Bool) -> Color {
        switch role {
        case .meterFill: return Color(nsColor: .systemGreen)
        case .progressBar, .selection, .defaultButtonBorder: return Color.accentColor
        case .error: return Color(nsColor: .systemRed)
        case .warning: return Color(nsColor: .systemOrange)
        case .success: return Color(nsColor: .systemGreen)
        case .caption, .secondaryText: return Color(nsColor: .secondaryLabelColor)
        case .text: return Color(nsColor: .labelColor)
        case .groupLine, .fieldBorder: return Color(nsColor: .separatorColor)
        case .surface, .surfaceRaised: return Color(nsColor: .controlBackgroundColor)
        case .selectionFocus: return Color(nsColor: .systemOrange)
        default: return classic(role, dark: dark)
        }
    }

    /// The remaining built-in themes share geometry with Classic and shift
    /// only the accent channel — MDM does the same: themes change colour
    /// roles, never the IDM pixel layout.
    private func tinted(_ role: MDMRole, dark: Bool, hue: Double, sat: Double) -> Color {
        let accent = Color(hue: hue, saturation: sat, brightness: dark ? 0.95 : 0.78)
        switch role {
        case .progressBar, .selection, .defaultButtonBorder, .buttonHot:
            return accent
        case .selectionFocus: return Color(hue: hue, saturation: sat, brightness: dark ? 0.70 : 0.55)
        case .meterFill, .success: return Color(hue: 0.34, saturation: 0.62, brightness: dark ? 0.80 : 0.62)
        default: return classic(role, dark: dark)
        }
    }
}

private extension Color {
    init(_ r: Double, _ g: Double, _ b: Double) {
        self.init(red: r, green: g, blue: b)
    }

    init?(themeHex raw: String) {
        var hex = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        if hex.hasPrefix("#") { hex.removeFirst() }
        guard hex.count == 3 || hex.count == 6 || hex.count == 8,
              let value = UInt64(hex, radix: 16) else { return nil }
        let r, g, b, a: Double
        if hex.count == 3 {
            r = Double((value >> 8) & 0xF) / 15
            g = Double((value >> 4) & 0xF) / 15
            b = Double(value & 0xF) / 15
            a = 1
        } else {
            let shift = hex.count == 8 ? 8 : 0
            r = Double((value >> (16 + shift)) & 0xFF) / 255
            g = Double((value >> (8 + shift)) & 0xFF) / 255
            b = Double((value >> shift) & 0xFF) / 255
            a = hex.count == 8 ? Double(value & 0xFF) / 255 : 1
        }
        self.init(red: r, green: g, blue: b, opacity: a)
    }
}

/// Parses the three formats MDM accepts: its own role map (JSON/TOML),
/// Base16 schemes (JSON/TOML) and pywal's `colors`/`special` export.
enum MDMThemeImportError: LocalizedError {
    case unsupported

    var errorDescription: String? {
        "无法识别的主题文件。支持 role 映射、Base16（base00–base0F）或 pywal 配色。"
    }
}

enum MDMCustomThemeParser {
    static func parse(data: Data, filename: String) throws -> MDMCustomTheme {
        if let any = try? JSONSerialization.jsonObject(with: data),
           let object = any as? [String: Any] {
            return try parseJSON(object, filename: filename)
        }
        let text = String(decoding: data, as: UTF8.self)
        return try parseTOML(text, filename: filename)
    }

    private static func parseJSON(_ object: [String: Any], filename: String) throws -> MDMCustomTheme {
        let name = (object["name"] as? String) ?? (filename as NSString).deletingPathExtension
        var roles: [String: String] = [:]
        var dark: [String: String] = [:]

        if let map = object["roles"] as? [String: String] {
            roles = map
        }
        if let map = object["darkRoles"] as? [String: String] {
            dark = map
        }
        if roles.isEmpty, let scheme = object["scheme"] as? [String: Any] {
            roles = base16(scheme.compactMapValues { $0 as? String })
        }
        if roles.isEmpty, object["base00"] != nil {
            roles = base16(object.compactMapValues { $0 as? String })
        }
        if roles.isEmpty, let colors = object["colors"] as? [String: String],
           colors["color0"] != nil {
            let special = object["special"] as? [String: String] ?? [:]
            roles = pywal(colors: colors, special: special)
        }
        guard !roles.isEmpty else { throw MDMThemeImportError.unsupported }
        return MDMCustomTheme(name: name, roles: roles, darkRoles: dark)
    }

    private static func parseTOML(_ text: String, filename: String) throws -> MDMCustomTheme {
        var roles: [String: String] = [:]
        var dark: [String: String] = [:]
        var rawValues: [String: String] = [:]
        var section = "roles"

        for rawLine in text.components(separatedBy: .newlines) {
            let line = rawLine.trimmingCharacters(in: .whitespaces)
            if line.isEmpty || line.hasPrefix("#") { continue }
            if line.hasPrefix("["), line.hasSuffix("]") {
                section = String(line.dropFirst().dropLast()).trimmingCharacters(in: .whitespaces)
                continue
            }
            guard let eq = line.firstIndex(of: "=") else { continue }
            let key = line[..<eq].trimmingCharacters(in: .whitespaces)
            var value = line[line.index(after: eq)...].trimmingCharacters(in: .whitespaces)
            if let comment = value.range(of: " #") {
                value = String(value[..<comment.lowerBound]).trimmingCharacters(in: .whitespaces)
            }
            value = value.trimmingCharacters(in: CharacterSet(charactersIn: "\"'"))
            switch section {
            case "dark", "darkRoles": dark[key] = value
            default:
                if key.lowercased().hasPrefix("base") { rawValues[key.lowercased()] = value }
                else { roles[key] = value }
            }
        }
        if roles.isEmpty, !rawValues.isEmpty { roles = base16(rawValues) }
        guard !roles.isEmpty else { throw MDMThemeImportError.unsupported }
        let name = (filename as NSString).deletingPathExtension
        return MDMCustomTheme(name: name, roles: roles, darkRoles: dark)
    }

    private static func base16(_ values: [String: String]) -> [String: String] {
        var roles: [String: String] = [:]
        func set(_ key: String, _ targets: [MDMRole]) {
            guard let value = values[key] else { return }
            for role in targets { roles[role.rawValue] = value }
        }
        set("base00", [.listBackground, .listRow, .surface])
        set("base01", [.listRowAlternate, .tabPage, .surfaceRaised])
        set("base02", [.listRowHot, .buttonHot, .groupLine])
        set("base03", [.caption, .buttonPressed, .fieldBorder])
        set("base04", [.secondaryText])
        set("base05", [.text])
        set("base06", [.text])
        set("base07", [.text])
        set("base08", [.error])
        set("base09", [.warning])
        set("base0a", [.warning])
        set("base0b", [.success, .meterFill])
        set("base0c", [.progressBar])
        set("base0d", [.progressBar, .selection, .defaultButtonBorder])
        set("base0e", [.selectionFocus])
        set("base0f", [.error])
        return roles
    }

    private static func pywal(colors: [String: String], special: [String: String]) -> [String: String] {
        var base: [String: String] = [:]
        for i in 0..<16 {
            let key = String(format: "color%x", i)
            let target = String(format: "base%02x", i)
            if let value = colors[key] { base[target] = value }
        }
        if let background = special["background"] { base["base00"] = background }
        if let foreground = special["foreground"] { base["base05"] = foreground }
        return base16(base)
    }
}

/// Scaled layout metrics consumed by SwiftUI and AppKit table cells.
public struct MDMMetrics: Sendable {
    public let scale: CGFloat

    public init(scale: CGFloat = 1.0) { self.scale = scale }

    public var rowHeight: CGFloat { 22 * scale }
    public var headerHeight: CGFloat { 24 * scale }
    public var cellPadding: CGFloat { 4 * scale }
    public var controlMinHeight: CGFloat { 20 * scale }
    public var buttonPadding: CGFloat { 6 * scale }
    public var sectionSpacing: CGFloat { 14 * scale }
    public var captionSize: CGFloat { 11 * scale }
    public var bodySize: CGFloat { 13 * scale }
    public var titleSize: CGFloat { 15 * scale }

    public func font(_ size: CGFloat, weight: Font.Weight = .regular) -> Font {
        .system(size: size * scale, weight: weight)
    }
}
