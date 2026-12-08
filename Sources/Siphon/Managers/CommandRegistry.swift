import Foundation

/// Searchable action catalogue for the ⌘K palette.
///
/// The registry holds only metadata; invoking an action is the view's job so
/// this type stays dependency-free and independently testable. Scoring is
/// deterministic and stable: exact id/prefix matches outrank substring
/// matches, and the declaration order breaks ties.
struct CommandRegistry {
    struct Action: Sendable {
        var id: String
        var title: String
        var keywords: String
        var symbol: String

        init(_ id: String, _ title: String, _ keywords: String = "", _ symbol: String = "command") {
            self.id = id
            self.title = title
            self.keywords = keywords
            self.symbol = symbol
        }
    }

    /// Curated desktop actions. Keyboard users get these without hunting menus.
    static let actions: [Action] = [
        Action("add", "command.add", "new url download add tianjia xiazai", "plus"),
        Action("grabber", "command.grabber", "link grabber lianjie zhuaqu", "link"),
        Action("startAll", "command.startAll", "resume start play all kaishi quanbu", "play.fill"),
        Action("pauseAll", "command.pauseAll", "pause all zanting quanbu", "pause.fill"),
        Action("removeCompleted", "command.removeCompleted", "clean completed qingchu wancheng", "trash"),
        Action("find", "command.find", "search find chazhao sousuo", "magnifyingglass"),
        Action("settings", "command.settings", "preferences settings shezhi", "gearshape"),
        Action("shortcuts", "command.shortcuts", "keyboard shortcuts kuaijiejian", "keyboard"),
        Action("recent", "command.recent", "recent history zuijin wancheng", "clock"),
        Action("toggleSidebar", "command.toggleSidebar", "sidebar ce Bianlan", "sidebar.left")
    ]

    /// Ranked actions for a query. Empty query keeps declaration order.
    /// `title` is an i18n key at rest; translated titles are supplied by the
    /// caller so Chinese queries hit the displayed text without this registry
    /// growing a second copy of every translation.
    static func matches(_ query: String, in actions: [Action] = actions,
                        translated: (String) -> String = { $0 }) -> [Action] {
        let needle = query.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !needle.isEmpty else { return actions }
        let scored: [(Int, Int, Action)] = actions.enumerated().compactMap { index, action in
            let title = "\(action.title) \(translated(action.title))".lowercased()
            let id = action.id.lowercased()
            let keywords = action.keywords.lowercased()
            var score: Int?
            if id == needle { score = 0 }
            else if title == needle { score = 1 }
            else if title.hasPrefix(needle) { score = 2 }
            else if id.hasPrefix(needle) { score = 3 }
            else if keywords.split(separator: " ").contains(where: { $0.hasPrefix(needle) }) { score = 4 }
            else if title.contains(needle) || id.contains(needle) { score = 5 }
            else if keywords.contains(needle) { score = 6 }
            guard let score else { return nil }
            return (score, index, action)
        }
        return scored
            .sorted { $0.0 != $1.0 ? $0.0 < $1.0 : $0.1 < $1.1 }
            .map(\.2)
    }
}
