import Foundation

/// Recent *custom* global speed limits, newest first (KB/s).
///
/// Adapted from FluxDown `crates/downloads/src/model/speed_limit_recent.rs`
/// (https://github.com/zerx-lab/FluxDown, AGPL-3.0-only). The rule is kept as a pure,
/// dependency-free value type so the macOS app, the Windows port and the
/// reserved Rust port can all be checked against the same fixture in
/// `shared/specs/speed_limit_recent_cases.tsv`.
///
/// Two differences from a naive "last three values" list matter:
/// - built-in presets never occupy a slot, so a preset picked later does not
///   evict a genuinely custom value;
/// - recording a value already in the list moves it to the front instead of
///   inserting a duplicate, and returns `nil` when nothing would change (so
///   the caller can skip a redundant preference write).
enum SpeedLimitRecent {
    static let limit = 3

    /// Presets exposed by the UI, in KB/s. Values are shared with the fixture.
    static let presetsKBps: Set<Int> = [1024, 5120, 10240, 51200]

    static func isRecordable(_ kbps: Int) -> Bool {
        kbps > 0 && !presetsKBps.contains(kbps)
    }

    /// Normalize a persisted preference value. Anything that is not an array of
    /// positive integers becomes an empty list; non-integers, presets and
    /// duplicates are dropped while keeping document order.
    static func read(_ value: Any?) -> [Int] {
        guard let items = value as? [Any] else { return [] }
        var recent: [Int] = []
        recent.reserveCapacity(limit)
        for item in items {
            guard let kbps = integerValue(item) else { continue }
            guard recent.count < limit else { break }
            if isRecordable(kbps), !recent.contains(kbps) { recent.append(kbps) }
        }
        return recent
    }

    /// Record a custom value. `nil` means no preference write is necessary.
    static func push(_ recent: [Int], _ kbps: Int) -> [Int]? {
        guard isRecordable(kbps), recent.first != kbps else { return nil }
        var next: [Int] = [kbps]
        next.append(contentsOf: recent.filter { $0 != kbps }.prefix(limit - 1))
        return next
    }

    /// NSNumber-backed values from `UserDefaults` are accepted, but `Bool` is
    /// an `NSNumber` subclass in Foundation and must not count as an integer.
    private static func integerValue(_ value: Any) -> Int? {
        if value is Bool { return nil }
        if let int = value as? Int { return int }
        if let number = value as? NSNumber {
            guard CFGetTypeID(number) != CFBooleanGetTypeID() else { return nil }
            let doubled = number.doubleValue
            guard doubled.isFinite, doubled == doubled.rounded() else { return nil }
            return Int(doubled)
        }
        return nil
    }
}
