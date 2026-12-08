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
    private let bundle: Bundle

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
            if let dict = Self.parseTSV(at: file) {
                catalogs[code] = dict
            }
        }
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
    /// Format arguments use the standard `%@` style via String(format:).
    public static func t(_ key: String, _ args: CVarArg...) -> String {
        let value = shared.catalogs[shared.language]?[key]
            ?? shared.catalogs["en"]?[key]
            ?? key
        guard !args.isEmpty else { return value }
        return String(format: value, arguments: args)
    }

    public func localize(_ key: String, _ args: CVarArg...) -> String {
        let value = catalogs[language]?[key] ?? catalogs["en"]?[key] ?? key
        guard !args.isEmpty else { return value }
        return String(format: value, arguments: args)
    }

    /// Every key in the English catalog, sorted — used by the extractor and
    /// by the options page that reports translation completeness.
    public static var allKeys: [String] { Array(English.keys).sorted() }

    public var isRTL: Bool { Self.rtlLanguages.contains(language) }
}

private final class BundleToken {}
