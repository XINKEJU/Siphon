import Foundation
import AppKit
import Combine
import OSLog
import Observation

let storeLog = Logger(subsystem: "com.xinkeju.siphon.macos", category: "store")

/// 中央（主线程）下载仓库。
///
/// 职责：持有任务列表、把每个任务路由到合适的引擎、把引擎回调汇入 SwiftUI 状态。
///
/// 文件组织：`macos/Sources/Siphon/Managers/DownloadStore/` 下每个文件只按职责分组，
/// `DownloadStore+*.swift` 全是本类型的扩展，不引入新的层级或包装类型。
///   - `DownloadStore.swift`              类型声明、全部存储属性、init
///   - `DownloadStore+Lifecycle.swift`    启动 / 停止 / aria2 / 定时器
///   - `DownloadStore+RSS.swift`          RSS 订阅轮询
///   - `DownloadStore+Policy.swift`       调度 tick、时段窗口、限额、Boost、网络切换
///   - `DownloadStore+AddTask.swift`      新建任务的入口与归一化
///   - `DownloadStore+Destination.swift`  目标文件名 / 冲突策略
///   - `DownloadStore+TaskActions.swift`  暂停 / 继续 / 删除 / 批量操作
///   - `DownloadStore+Preview.swift`      边下边播
///   - `DownloadStore+Scheduler.swift`    引擎路由与并发槽位分配
///   - `DownloadStore+EngineCallbacks.swift`  EngineDelegate 回调
///   - `DownloadStore+Torrent.swift`      BT 文件选择 / 快照
///   - `DownloadStore+SpeedControl.swift` 全局与单任务限速、任务属性设置
///   - `DownloadStore+Integrations.swift` 剪贴板 / 浏览器接管 / MDXP 开关
///   - `DownloadStore+MCP.swift`          MCP 工具面
///   - `DownloadStore+RESTAPI.swift`      回环 REST API
///   - `DownloadStore+Persistence.swift`  tasks.json 读写与备份轮转
///   - `DownloadStore+MDXPBackend.swift`  MDXP 适配器
///
/// 状态属性之所以是 internal 而非 private：Swift 的 private 是文件级可见性，
/// 扩展分散在同目录的多个文件里。约定：这些扩展之外不要直接读写状态，统一走
/// 下面这些方法（新加成员时也照此办理：状态放这里，逻辑放对应的 `+` 文件）。

@MainActor
@Observable
public final class DownloadStore: EngineDelegate {
    public var tasks: [DownloadTask] = []
    /// 任务列表落盘：文件定位、备份轮转与“读不出来的现场不覆盖”都由它负责。
    /// Store 只决定“什么时候要保存”。
    let taskRepository = TaskRepository()
    /// SQLite 派生索引：按状态计数和增量写。JSON 仍是权威快照，索引可在任何时候重建。
    @ObservationIgnored
    let taskIndex = TaskIndexDatabase()
    /// 编码与写盘的后台串行器；`save()` 只把快照交给它，不在主线程碰 JSON。
    @ObservationIgnored
    lazy var persistence = TaskPersistenceWriter(repository: taskRepository,
                                                 index: taskIndex)
    /// `taskRepository.hasLoaded` 的主线程影子：写盘移到后台后，主线程不能再直接
    /// 读它的可变状态。语义相同——「本次会话是否已经拿到过磁盘上的事实」。
    @ObservationIgnored
    var hasLoadedSnapshot = false
    /// 冲突 / 重下询问的实现。默认 AppKit 弹窗；自动化或测试环境可换成静默实现，
    /// Store 自身不 import AppKit。
    @ObservationIgnored var _conflictPrompter: (any ConflictPrompting)? = AppKitConflictPrompter()
    /// 列表选中项。批量暂停 / 继续 / 删除 / 拷贝链接都以这组 id 为准；
    /// 单选只是它的退化情形，所以选择状态只存这一份，避免两套状态漂移。
    public var selectedTaskIDs: Set<UUID> = []
    /// 「恰好选中一个」时的便捷视图：详情列、弹窗、通知都按它取任务。
    /// 多选时返回 nil —— 与其随便挑其中一个假装是「当前任务」，不如明确没有。
    public var selectedTaskID: UUID? {
        get { selectedTaskIDs.count == 1 ? selectedTaskIDs.first : nil }
        set {
            if let newValue { selectedTaskIDs = [newValue] }
            else if !selectedTaskIDs.isEmpty { selectedTaskIDs = [] }
        }
    }
    /// 等待二次确认的批量删除目标（菜单和列表都能触发同一个确认框）。
    public var pendingDeleteIDs: Set<UUID> = []
    /// Selected custom-category key (MDM custom categories are not representable
    /// by the `MDMCategory` enum). When set, the list filters to tasks whose
    /// resolved category key matches; selecting a built-in/root node clears it.
    public var selectedCategoryKey: String? = nil
    public var aria2Status: String = "未启动"
    /// Prefer this over string-matching `aria2Status`: the human-readable status
    /// text changes, but the readiness flag stays a reliable source of truth.
    public var aria2Ready: Bool = false
    public var startupError: String?
    /// Last link-normalization failure (bad vendor link, missing S3 credentials, …).
    public var lastError: String?
    /// Manual global cap in bytes/sec as text. Persisted: the UI promise was a
    /// restart-resistant limit, but the value used to live only in memory.
    public var speedLimitText: String =
        UserDefaults.standard.string(forKey: PreferenceKey.speedLimitText) ?? "" {
        didSet {
            guard speedLimitText != oldValue else { return }
            UserDefaults.standard.set(speedLimitText, forKey: PreferenceKey.speedLimitText)
        }
    }
    /// Recent custom caps (KB/s, newest first). Invalid/preset/duplicate values
    /// are filtered by the shared `SpeedLimitRecent` rule, so a corrupt
    /// preference can never make the menu show a meaningless entry.
    public var speedLimitRecent: [Int] =
        SpeedLimitRecent.read(UserDefaults.standard.array(forKey: PreferenceKey.speedLimitRecent)) {
        didSet {
            guard speedLimitRecent != oldValue else { return }
            UserDefaults.standard.set(speedLimitRecent, forKey: PreferenceKey.speedLimitRecent)
        }
    }
    /// Validation feedback for the global-cap text field. An invalid string is
    /// rejected instead of being persisted and silently treated as unlimited.
    public var speedLimitError: String?
    /// Global seeding upload cap (aria2 `max-overall-upload-limit`), bytes/s.
    /// Empty = unlimited. Seeding is the one thing that can saturate a home
    /// uplink for hours, and aria2 owns that rate, so this is a separate knob
    /// from the download cap (no token bucket involved).
    public var globalUploadLimitText: String =
        UserDefaults.standard.object(forKey: PreferenceKey.globalUploadLimit) == nil
            ? "" : String(UserDefaults.standard.integer(forKey: PreferenceKey.globalUploadLimit))
    /// Validation feedback for the upload-cap field, same contract as
    /// `speedLimitError`.
    public var globalUploadLimitError: String?
    /// MDM's "only while I'm using the computer": lift the global cap when there
    /// has been no keyboard/mouse input for a minute. Re-evaluated on the 15 s tick.
    public var limitOnlyWhenActive: Bool =
        UserDefaults.standard.bool(forKey: PreferenceKey.limitOnlyActive) {
        didSet {
            UserDefaults.standard.set(limitOnlyWhenActive, forKey: PreferenceKey.limitOnlyActive)
            applyEffectiveGlobalLimit()
        }
    }
    var lastActiveState = true
    public var clipboardEnabled = false
    /// Smart detection must live on the store, not only in `UserDefaults` and on
    /// the monitor: the settings switch reads this property, so writing it is
    /// what makes the switch actually move. "Never set" keeps meaning on.
    public var clipboardSmartDetection: Bool =
        UserDefaults.standard.object(forKey: PreferenceKey.clipboardSmartDetection) == nil
        || UserDefaults.standard.bool(forKey: PreferenceKey.clipboardSmartDetection)
    public var browserCaptureEnabled = false
    public var mcpEnabled = false
    /// MDXP bridge (paired remote devices) shares the loopback control port.
    public var mdxpEnabled = false
    /// Append GitHub mirror candidates to release/raw downloads (default on).
    public var githubMirrorsEnabled: Bool {
        get {
            UserDefaults.standard.object(forKey: PreferenceKey.githubMirrorsEnabled) == nil
                ? true : UserDefaults.standard.bool(forKey: PreferenceKey.githubMirrorsEnabled)
        }
        set { UserDefaults.standard.set(newValue, forKey: PreferenceKey.githubMirrorsEnabled) }
    }
    /// Per-task speed caps (bytes/s). `nil` / absent = unlimited. Folds under the
    /// global (and turtle) cap: effective = min(global, perTask).
    public var taskSpeedLimits: [UUID: Int64] = [:]
    /// Turtle three-tier mode config (Motrix speed-limit-controller).
    public var turtleConfig: TurtleConfig = {
        if let d = UserDefaults.standard.data(forKey: PreferenceKey.turtle),
           let c = try? JSONDecoder().decode(TurtleConfig.self, from: d) { return c }
        return TurtleConfig()
    }() {
        didSet {
            if let d = try? JSONEncoder().encode(turtleConfig) {
                UserDefaults.standard.set(d, forKey: PreferenceKey.turtle)
            }
            applySpeedLimit(speedLimitText) // re-fold global cap
        }
    }
    /// 下载根目录。持久化到 UserDefaults：重启后仍沿用用户上次选择的目录，
    /// 而不是悄悄回落到 ~/Downloads。
    public var downloadDirectory: URL = {
        if let raw = UserDefaults.standard.string(forKey: PreferenceKey.downloadDirectory),
           !raw.isEmpty {
            return URL(fileURLWithPath: (raw as NSString).expandingTildeInPath,
                       isDirectory: true)
        }
        return FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask)[0]
    }() {
        didSet {
            guard downloadDirectory != oldValue else { return }
            UserDefaults.standard.set(downloadDirectory.path, forKey: PreferenceKey.downloadDirectory)
        }
    }

    public let queues = QueueManager()
    public let clipboard = ClipboardMonitor()

    var engines: [DownloadProtocol: DownloadEngine] = [:]
    /// yt-dlp 专用引擎：不按协议注册，由 `task.ytdlp` 标记显式路由。
    let ytdlpEngine = YtDlpEngine()
    /// gallery-dl 专用引擎：由 `task.gallerydl` 标记显式路由。
    let galleryEngine = GalleryDlEngine()
    var aria2: Aria2Engine?
    var nativeMessaging: NativeMessagingServer?
    var mcpServer: MCPServer?
    var previewServer: PreviewServer?
    /// Strong reference to the MDXP adapter; it holds the store weakly.
    var storeMDXPBackend: StoreMDXPBackend?
    /// id→index cache for engineDidUpdate. Progress ticks are high-frequency;
    /// a shifted array (insert/delete) is caught by the id check and rebuilt.
    var indexByID: [UUID: Int] = [:]

    /// Tasks already handed to an engine. Resuming these must call `resume(id)`,
    /// never `submit(task)` again (that would create a duplicate aria2 GID).
    var submitted: Set<UUID> = []
    /// Tasks that were running (active/pending) when the previous session ended.
    /// They are restored as paused — engines cannot keep handles across a relaunch
    /// — and handed back to the scheduler once engines are up, if the preference
    /// 「启动时自动恢复」is enabled.
    var interruptedIDs: Set<UUID> = []

    /// Tasks whose finished bytes are being hashed off the main actor, tasks
    /// that already failed that check, and tasks marked completed without a
    /// verifiable single file (e.g. multi-file torrents). Only the native
    /// URLSession engine verifies inline; every other engine is checked here.
    var checksumVerifying: Set<UUID> = []
    var checksumFailed: Set<UUID> = []
    public internal(set) var checksumUnverified: Set<UUID> = []
    /// Throttles SSE progress frames to ~1 Hz per task instead of每次轮询.
    var lastProgressPush: [UUID: Date] = [:]
    var didStart = false
    /// True once start() has run at least once. Distinguishes a cold launch
    /// (nothing was submitted yet) from a stop()/start() cycle.
    var didStartBefore = false
    var isScheduling = false
    var needsReschedule = false
    var lastTurtleEffective: Int64?
    /// 因 Boost 独占而让位的任务；Boost 结束后按此集合恢复。
    var boostPausedIDs: Set<UUID> = []
    /// 每个任务上次记账的已下载字节数，用于持久化传输统计的增量。
    var statsLastBytes: [UUID: Int64] = [:]
    /// Throttled progress persistence: last write time and the byte counts it
    /// was based on, so an idle or unchanged list is not re-encoded at all.
    var lastProgressSaveAt: Date = .distantPast
    /// 批量操作期间抑制逐条保存，结束时只落盘一次。
    var saveSuppressionDepth = 0
    var lastSavedProgress: [UUID: Int64] = [:]

    /// Rolling aggregate-speed samples for the live sparkline (HyperDM speed_graph).
    public var speedHistory: [Int64] = []
    var speedTimer: AnyCancellable?
    let speedHistoryMax = 120

    public init() {
        load()
        // The automation contract was previously unreachable: no entry point
        // assigned `store`, so the remote server always answered "store
        // unavailable" and the idempotency cache was never loaded. Wire both
        // once here; every adapter (REST/MCP/MDXP/remote) funnels through it.
        AutomationService.shared.store = self
        AutomationService.shared.loadIdempotency()
        clipboard.onURLDetected = { [weak self] url, isDefinite in
            Task { @MainActor in self?.handleDetectedURL(url, isDefinite: isDefinite) }
        }
        // RSS subscriptions: new feed entries become download tasks automatically.
        feedManager.onNewItems = { [weak self] feed, items in
            Task { @MainActor in self?.enqueueFeedItems(feed, items) }
        }
    }

    public let feedManager = FeedManager()
    var feedRefreshTimer: AnyCancellable?

    // MARK: - policy state (schedule window / completion action / keep-awake)
    public var scheduleWindow = ScheduleWindow() {
        didSet { UserDefaults.standard.set(
            (try? JSONEncoder().encode(scheduleWindow)) ?? Data(), forKey: PreferenceKey.scheduleWindow) }
    }
    public var completionAction: CompletionAction = {
        CompletionAction(rawValue: UserDefaults.standard.string(
            forKey: PreferenceKey.completionAction) ?? "") ?? .none
    }() {
        didSet { UserDefaults.standard.set(completionAction.rawValue,
                                           forKey: PreferenceKey.completionAction) }
    }
    /// Tasks auto-paused by the schedule window; resumed when it reopens.
    var autoPausedByWindow: Set<UUID> = []
    /// 因所属队列时段结束而被自动暂停的任务；时段重新开启后恢复。
    var autoPausedByQueue: Set<UUID> = []
    /// 被网络事件（断网 / 计费网络）自动暂停的任务。只恢复这一组：
    /// 用户自己按暂停的任务不该被“网络恢复”偷偷继续。
    var autoPausedByNetwork: Set<UUID> = []
    /// 当前生效的网络暂停原因，状态栏据此显示提示。
    public internal(set) var networkPauseReason: NetworkPauseReason?
    var schedulerTimer: AnyCancellable?
    var wakeObserver: NSObjectProtocol?
    let keepAwake = KeepAwakeToken()

    /// 每小时下载限额（MB，0 = 不限）。达到后暂停所有活动任务，整点自动恢复
    /// 这一批（不会恢复用户手动暂停的任务）。
    public var hourlyQuotaMB: Int = UserDefaults.standard.integer(forKey: "Siphon.hourlyQuotaMB") {
        didSet {
            UserDefaults.standard.set(hourlyQuotaMB, forKey: PreferenceKey.hourlyQuotaMB)
            quotaHourBucket = Self.currentHourBucket()
            hourlyQuotaUsedBytes = 0
            resumeQuotaPaused()
        }
    }
    public internal(set) var hourlyQuotaUsedBytes: Int64 = 0
    var quotaHourBucket = Int64(Date().timeIntervalSince1970 / 3600)
    var quotaPaused: Set<UUID> = []

    // MARK: - derived
    public var aggregateSpeed: Int64 {
        tasks.filter { $0.state == .active }.reduce(0) { $0 + $1.progress.speedBytesPerSec }
    }
}
