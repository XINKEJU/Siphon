import Foundation

/// 限速的合并规则。
///
/// 这些是“只算不做事”的纯函数：输入是配置值，输出是应该下发给引擎的字节/秒。
/// 抽出来的理由是可测 —— 之前它们散落在 `applyEffectiveGlobalLimit()` 与
/// `effectiveCap(for:)` 里，和 `SpeedLimitController.shared`、引擎通知缠在一起，
/// 想验证「乌龟模式 + 只在用电脑时限速」的组合只能靠手点界面。
enum SpeedPolicy {
    /// 解析用户输入的上限文本。
    /// 空字符串表示不限速；非数字或负数视为非法输入（旧版本会把非法值悄悄
    /// 变成“不限速”，让用户以为限速生效了）。
    enum LimitText: Equatable {
        case unlimited
        case bytesPerSecond(Int64)
        case invalid
    }

    static func parseLimitText(_ text: String) -> LimitText {
        let trimmed = text.trimmingCharacters(in: .whitespaces)
        if trimmed.isEmpty { return .unlimited }
        guard let value = Int64(trimmed), value >= 0 else { return .invalid }
        return .bytesPerSecond(value)
    }

    /// 全局上限 = 手动上限与乌龟模式上限取小。
    /// `onlyWhenActive` 为真且用户已离开电脑时完全放开（MDM 的
    /// `global_only_active` 语义：人在电脑前才限速）。
    static func effectiveGlobalLimit(manual: Int64?,
                                     turtle: Int64?,
                                     onlyWhenActive: Bool,
                                     userIsActive: Bool) -> Int64? {
        if onlyWhenActive && !userIsActive { return nil }
        switch (manual, turtle) {
        case let (.some(a), .some(b)): return min(a, b)
        case let (.some(a), .none): return a
        case let (.none, .some(b)): return b
        case (.none, .none): return nil
        }
    }

    /// 单任务上限：已保存的上限折叠进队列份额之下。
    ///
    /// 份额只在**同一队列**的活跃任务之间均分（与 `reapplyTaskCaps` 的记账一致），
    /// 不是按全库活跃任务数均分，否则跨队列会互相误伤。
    /// `activeInQueue` 不含当前任务自己，`starting` 是本轮即将启动的任务数。
    static func effectiveTaskCap(saved: Int64?,
                                 queueLimit: Int64,
                                 activeInQueue: Int,
                                 starting: Int) -> Int64? {
        guard queueLimit > 0 else { return saved }
        let share = max(1, queueLimit / Int64(max(1, activeInQueue + starting + 1)))
        return saved.map { min($0, share) } ?? share
    }
}
