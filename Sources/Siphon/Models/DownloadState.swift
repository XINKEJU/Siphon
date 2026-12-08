import Foundation

public enum DownloadState: String, CaseIterable, Identifiable, Sendable {
    case pending, active, paused, completed, error, removed

    public var id: String { rawValue }

    /// Localized label. The detail/popup views used to call this while the
    /// table used `MDMStatus.displayName`, producing mixed Chinese/English in
    /// a non-Chinese UI. Both now resolve through the same i18n catalog.
    public var displayName: String {
        switch self {
        case .pending:   return MDMI18n.t("status.queued")
        case .active:    return MDMI18n.t("status.downloading")
        case .paused:    return MDMI18n.t("status.stopped")
        case .completed: return MDMI18n.t("status.complete")
        case .error:     return MDMI18n.t("status.error")
        case .removed:   return MDMI18n.t("status.removed")
        }
    }

    public var isTerminal: Bool { self == .completed || self == .removed }
}
