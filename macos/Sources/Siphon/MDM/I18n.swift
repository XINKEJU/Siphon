import Foundation
import Observation

/// MDM routes every user-visible string through `crate::i18n`. Siphon's
/// existing views still contain literal Chinese strings; all newly written
/// MDM-aligned views use this catalog instead. The catalog is intentionally a
/// plain key→text map so `tools/i18n/extract.py` can regenerate `en.tsv` and
/// translators can work without Swift tooling.
@Observable
public final class MDMI18n {
    public static let shared = MDMI18n()

    /// Mirrors `Siphon.mdm.language`. Stored so views that read `language` or
    /// `isRTL` re-render the moment the picker changes (UserDefaults alone is
    /// not observable).
    public private(set) var languageCode: String

    /// 87 BCP-47 languages, matching MDM's coverage. The first 12 are the
    /// priority-review set; the rest are machine-translated and tracked by
    /// `status` in the per-language manifest.
    public static let availableLanguages: [(code: String, name: String)] = [
        ("zh-Hans", "简体中文"), ("zh-Hant", "繁體中文"), ("en", "English"),
        ("ja", "日本語"), ("ko", "한국어"), ("de", "Deutsch"), ("fr", "Français"),
        ("es", "Español"), ("pt-BR", "Português (Brasil)"), ("ru", "Русский"),
        ("ar", "العربية"), ("tr", "Türkçe"),
        ("it", "Italiano"), ("nl", "Nederlands"), ("pl", "Polski"), ("sv", "Svenska"),
        ("da", "Dansk"), ("fi", "Suomi"), ("no", "Norsk"), ("cs", "Čeština"),
        ("hu", "Magyar"), ("ro", "Română"), ("el", "Ελληνικά"), ("he", "עברית"),
        ("th", "ไทย"), ("vi", "Tiếng Việt"), ("id", "Bahasa Indonesia"), ("ms", "Bahasa Melayu"),
        ("uk", "Українська"), ("bg", "Български"), ("hr", "Hrvatski"), ("sr", "Српски"),
        ("sk", "Slovenčina"), ("sl", "Slovenščina"), ("et", "Eesti"), ("lv", "Latviešu"),
        ("lt", "Lietuvių"), ("fa", "فارسی"), ("hi", "हिन्दी"), ("bn", "বাংলা"),
        ("ta", "தமிழ்"), ("te", "తెలుగు"), ("ml", "മലയാളം"), ("mr", "मराठी"),
        ("gu", "ગુજરાતી"), ("pa", "ਪੰਜਾਬੀ"), ("kn", "ಕನ್ನಡ"), ("ur", "اردو"),
        ("ne", "नेपाली"), ("si", "සිංහල"), ("my", "မြန်မာ"), ("km", "ខ្មែរ"),
        ("lo", "ລາວ"), ("ka", "ქართული"), ("am", "አማርኛ"), ("sw", "Kiswahili"),
        ("zu", "isiZulu"), ("xh", "isiXhosa"), ("af", "Afrikaans"), ("sq", "Shqip"),
        ("hy", "Հայերեն"), ("az", "Azərbaycan"), ("eu", "Euskara"), ("be", "Беларуская"),
        ("bs", "Bosanski"), ("ca", "Català"), ("cy", "Cymraeg"), ("eo", "Esperanto"),
        ("fo", "Føroyskt"), ("gl", "Galego"), ("is", "Íslenska"), ("ga", "Gaeilge"),
        ("kk", "Қазақ"), ("ky", "Кыргызча"), ("lb", "Lëtzebuergesch"), ("mk", "Македонски"),
        ("mt", "Malti"), ("mn", "Монгол"), ("oc", "Occitan"), ("se", "Davvisámegiella"),
        ("tl", "Tagalog"), ("br", "Brezhoneg"), ("co", "Corsu"), ("gd", "Gàidhlig"),
        ("fy", "Frysk"), ("yi", "ייִדיש"), ("ps", "پښتو"), ("sd", "سنڌي"),
        ("ug", "ئۇيغۇرچە"), ("bo", "བོད་སྐད་"), ("dz", "རྫོང་ཁ"), ("iu", "ᐃᓄᒃᑎᑐᑦ"),
    ]

    /// Languages whose layout direction is right-to-left.
    public static let rtlLanguages: Set<String> = ["ar", "he", "fa", "ur", "ug", "ps", "sd", "yi"]

    public var language: String {
        get { languageCode }
        set {
            guard newValue != languageCode else { return }
            languageCode = newValue
            UserDefaults.standard.set(newValue, forKey: "Siphon.mdm.language")
            NotificationCenter.default.post(name: Self.languageDidChange, object: nil)
        }
    }

    public static let languageDidChange = Notification.Name("SiphonMDMLanguageDidChange")

    private var catalogs: [String: [String: String]] = [:]
    /// Per-language review state, read from each TSV's `# status=` header.
    /// The language picker shows which entries are machine-translated instead
    /// of pretending all 87 are equally finished.
    private var statuses: [String: String] = [:]
    private let bundle: Bundle

    /// Languages whose translations were reviewed by a human. `en` counts as
    /// reviewed because it is the source text, not a translation.
    public func isReviewed(_ code: String) -> Bool {
        if code == "en" { return true }
        if let status = statuses[code] { return status == "reviewed" }
        return code == "zh-Hans" || code == "zh-Hant"
    }

    /// How many of `availableLanguages` are human-reviewed.
    public static var reviewedCount: Int {
        availableLanguages.filter { shared.isReviewed($0.code) }.count
    }

    /// Suffix the picker appends to a language that is machine-translated.
    public static let machineTranslatedSuffix = "（机器翻译）"

    private init() {
        languageCode = UserDefaults.standard.string(forKey: "Siphon.mdm.language") ?? "zh-Hans"
        bundle = Bundle(for: BundleToken.self)
        loadEmbeddedCatalogs()
        loadTSVCatalogs()
    }

    private func loadEmbeddedCatalogs() {
        // Fallback embedded English so the app never shows raw keys when the
        // resource bundle is missing (e.g. unit tests compiled with swiftc).
        catalogs["en"] = English
        catalogs["zh-Hans"] = ChineseSimplified
        catalogs["zh-Hant"] = ChineseTraditional
    }

    private func loadTSVCatalogs() {
        guard let resourceURL = bundle.resourceURL else { return }
        let i18nURL = resourceURL.appendingPathComponent("i18n")
        guard let files = try? FileManager.default.contentsOfDirectory(at: i18nURL, includingPropertiesForKeys: nil) else { return }
        for file in files where file.pathExtension == "tsv" {
            let code = file.deletingPathExtension().lastPathComponent
            guard let dict = Self.parseTSV(at: file) else { continue }
            if let status = Self.parseStatus(at: file) { statuses[code] = status }
            // Merge over the embedded catalog instead of replacing it. The TSV
            // files are generated by `tools/i18n/extract.py`, which only sees
            // literal `t("…")` calls — keys built by interpolation, such as
            // `theme.\(rawValue)`, never reach the TSV. Replacing the catalog
            // therefore dropped them for *both* the active language and the
            // English fallback, and the UI rendered raw keys like
            // `theme.classic`. TSV still wins for the keys it does contain.
            catalogs[code] = (catalogs[code] ?? [:]).merging(dict) { _, tsv in tsv }
        }
    }

    /// `# status=reviewed|machine` from a translator file's header.
    static func parseStatus(at url: URL) -> String? {
        guard let text = try? String(contentsOf: url, encoding: .utf8) else { return nil }
        for line in text.components(separatedBy: .newlines).prefix(8) {
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            guard trimmed.hasPrefix("#"), let range = trimmed.range(of: "status=") else { continue }
            let value = String(trimmed[range.upperBound...])
                .trimmingCharacters(in: .whitespaces)
            return value.isEmpty ? nil : value
        }
        return nil
    }

    static func parseTSV(at url: URL) -> [String: String]? {
        guard let text = try? String(contentsOf: url, encoding: .utf8) else { return nil }
        var result: [String: String] = [:]
        for line in text.components(separatedBy: .newlines) {
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            if trimmed.isEmpty || trimmed.hasPrefix("#") { continue }
            let parts = trimmed.components(separatedBy: "\t")
            guard parts.count >= 2 else { continue }
            result[parts[0]] = parts[1]
        }
        return result
    }

    /// Lookup with deterministic fallback: requested language → English → key.
    ///
    /// Placeholders are positional `%@`; every argument is stringified first.
    /// Handing a numeric `CVarArg` to `String(format:)` under `%@` makes it treat
    /// the number as an object pointer — `t("界面缩放：%@%%", 100)` dereferenced
    /// address `0x64` and the settings page died with EXC_BAD_ACCESS
    /// (`objc_opt_respondsToSelector`) while SwiftUI was evaluating its body.
    /// No catalog key uses `%d` / `%f`, so stringifying costs nothing and makes
    /// the whole call-site family safe, including ones nobody has spotted.
    public static func t(_ key: String, _ args: CVarArg...) -> String {
        let value = shared.catalogs[shared.language]?[key]
            ?? shared.catalogs["en"]?[key]
            ?? key
        guard !args.isEmpty else { return value }
        return fill(value, with: args.map { String(describing: $0) })
    }

    /// Substitute `%@` in order, turn `%%` into `%`, and leave any other `%x`
    /// untouched — a stray specifier then renders as text instead of crashing.
    static func fill(_ format: String, with args: [String]) -> String {
        var out = ""
        var arguments = args.makeIterator()
        var index = format.startIndex
        while index < format.endIndex {
            let character = format[index]
            let next = format.index(after: index)
            guard character == "%", next < format.endIndex else {
                out.append(character)
                index = next
                continue
            }
            switch format[next] {
            case "%": out.append("%")
            case "@": out.append(arguments.next() ?? "%@")
            default:
                out.append("%")
                out.append(format[next])
            }
            index = format.index(after: next)
        }
        return out
    }

    public var isRTL: Bool { Self.rtlLanguages.contains(language) }
}

private final class BundleToken {}
