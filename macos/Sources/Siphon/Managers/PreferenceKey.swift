import Foundation

/// `UserDefaults` 键的唯一定义处。
///
/// 为什么集中：同一个键曾以字面量散落在 Store、设置页和弹窗控制器里（例如
/// `"Siphon.clipboardMode"` 出现 6 次）。任何一个拼写不一致，症状不会崩，
/// 只会“设置保存了但重启后失效”，是最难查的一类回归。键值本身是持久化契约，
/// **改动会丢掉用户已有设置**，所以只允许在这里增删，并保持字符串不变。
///
/// 命名规则：`Siphon.<域><用途>`，与历史版本保持一致（不改名，只集中）。
enum PreferenceKey {
    // MARK: 任务列表持久化
    /// 上次成功落盘的任务条数：区分「用户主动删空」和「启动时被误写空」。
    static let persistedTaskCount = "Siphon.persistedTaskCount"
    /// 旧版本的 UserDefaults 任务快照，只用于一次性迁移。
    static let tasksBlob = "Siphon.tasks"

    // MARK: 下载位置与命名
    static let downloadDirectory = "Siphon.downloadDirectory"
    static let autoCategorize = "Siphon.autoCategorize"
    static let oneFolder = "Siphon.oneDownloadFolder"
    static let keepPrivate = "Siphon.keepPrivateDownloads"

    // MARK: 集成开关
    static let clipboardEnabled = "Siphon.clipboardEnabled"
    static let clipboardMode = "Siphon.clipboardMode"
    static let clipboardSmartDetection = "Siphon.clipboardSmartDetection"
    static let browserCapture = "Siphon.browserCaptureEnabled"
    static let mcpEnabled = "Siphon.mcpEnabled"
    static let mdxpEnabled = "Siphon.mdxpEnabled"
    /// GitHub release/raw 链接追加国内镜像候选（官方源始终排第一）。
    static let githubMirrorsEnabled = "Siphon.githubMirrorsEnabled"

    // MARK: 调度与限速
    static let scheduleWindow = "Siphon.scheduleWindow"
    static let speedLimitText = "Siphon.globalSpeedLimitText"
    /// Up to three recent custom caps (KB/s), shared rule with Windows / R.
    static let speedLimitRecent = "Siphon.globalSpeedLimitRecent"
    static let limitOnlyActive = "Siphon.globalLimitOnlyActive"
    static let turtle = "Siphon.turtleConfig"
    static let hourlyQuotaMB = "Siphon.hourlyQuotaMB"
    static let seedRatio = "Siphon.seedRatio"
    static let seedTime = "Siphon.seedTime"
    /// Global seeding upload cap in bytes/s (aria2 `max-overall-upload-limit`).
    /// 0 = unlimited; absent means the user never set one.
    static let globalUploadLimit = "Siphon.globalUploadLimit"

    // MARK: 完成动作
    static let completionAction = "Siphon.completionAction"
    /// 本次「全部完成」是否已触发过一次动作，避免每 15 秒重复关机。
    static let completionActionFired = "Siphon.completionActionFired"

    // MARK: 其它
    static let ytdlp = "Siphon.ytdlp"
    static let autoResumeInterrupted = "Siphon.autoResumeInterrupted"
    /// 关窗后继续运行 / 仅菜单栏 / 下载后隔离标记 / 多网卡聚合。
    /// 这几个键原本只以字面量出现在设置页，散落在 `Form` 的 Binding 里。
    static let backgroundRun = "Siphon.backgroundRun"
    static let menuBarOnly = "Siphon.menuBarOnly"
    static let quarantineDownloads = "Siphon.quarantineDownloads"
    static let multiNic = "Siphon.multiNic"
}
