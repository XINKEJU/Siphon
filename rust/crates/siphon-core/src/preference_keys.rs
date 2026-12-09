//! 配置键的唯一定义处。
//!
//! 移植自 `macos/Sources/Siphon/Managers/PreferenceKey.swift`。
//!
//! 为什么集中：同一个键曾以字面量散落在 store、设置页和弹窗控制器里。任何一个
//! 拼写不一致都不会崩，症状只是「设置保存了但重启后失效」—— 最难查的一类回归。
//! 键值本身是**持久化契约**，改动会丢掉用户已有设置，因此只允许在这里增删，
//! 并保持字符串不变。
//!
//! 命名规则：`Siphon.<域><用途>`，与历史版本保持一致（不改名，只集中）。
//!
//! Rust 版的偏好域与 Swift 版**不同**（`com.xinkeju.siphon.rust` / 目录
//! `SiphonRust`），因此这些键在两版之间不互通 —— 它们各自读写自己的配置层，
//! 这里保留原字符串只是为了让迁移脚本能按名映射。

// 任务列表持久化
/// 上次成功落盘的任务条数：区分「用户主动删空」和「启动时被误写空」。
pub const PERSISTED_TASK_COUNT: &str = "Siphon.persistedTaskCount";
/// 旧版本的偏好域任务快照，只用于一次性迁移。
pub const TASKS_BLOB: &str = "Siphon.tasks";

// 下载位置与命名
pub const DOWNLOAD_DIRECTORY: &str = "Siphon.downloadDirectory";
pub const AUTO_CATEGORIZE: &str = "Siphon.autoCategorize";
pub const ONE_FOLDER: &str = "Siphon.oneDownloadFolder";
pub const KEEP_PRIVATE: &str = "Siphon.keepPrivateDownloads";

// 集成开关
pub const CLIPBOARD_ENABLED: &str = "Siphon.clipboardEnabled";
pub const CLIPBOARD_MODE: &str = "Siphon.clipboardMode";
pub const CLIPBOARD_SMART_DETECTION: &str = "Siphon.clipboardSmartDetection";
pub const BROWSER_CAPTURE: &str = "Siphon.browserCaptureEnabled";
pub const MCP_ENABLED: &str = "Siphon.mcpEnabled";
pub const MDXP_ENABLED: &str = "Siphon.mdxpEnabled";
/// GitHub release/raw 链接追加国内镜像候选（官方源始终排第一）。
pub const GITHUB_MIRRORS_ENABLED: &str = "Siphon.githubMirrorsEnabled";

// 调度与限速
pub const SCHEDULE_WINDOW: &str = "Siphon.scheduleWindow";
pub const SPEED_LIMIT_TEXT: &str = "Siphon.globalSpeedLimitText";
/// 最多三个最近自定义上限（KB/s），规则与 Windows / Rust 共享。
pub const SPEED_LIMIT_RECENT: &str = "Siphon.globalSpeedLimitRecent";
pub const LIMIT_ONLY_ACTIVE: &str = "Siphon.globalLimitOnlyActive";
pub const TURTLE: &str = "Siphon.turtleConfig";
pub const HOURLY_QUOTA_MB: &str = "Siphon.hourlyQuotaMB";
pub const SEED_RATIO: &str = "Siphon.seedRatio";
pub const SEED_TIME: &str = "Siphon.seedTime";

// 完成动作
pub const COMPLETION_ACTION: &str = "Siphon.completionAction";
/// 本次「全部完成」是否已触发过一次动作，避免每 15 秒重复关机。
pub const COMPLETION_ACTION_FIRED: &str = "Siphon.completionActionFired";

// 其它
pub const YTDLP: &str = "Siphon.ytdlp";
pub const AUTO_RESUME_INTERRUPTED: &str = "Siphon.autoResumeInterrupted";

// 下载默认值（`MDM/DownloadDefaults.swift`）
pub const DEFAULT_CONNECTIONS: &str = "Siphon.defaultConnections";
pub const MANY_CONNECTIONS: &str = "Siphon.manyConnections";
pub const USER_AGENT_AUTOMATIC: &str = "Siphon.userAgentAutomatic";
pub const DEFAULT_USER_AGENT: &str = "Siphon.defaultUserAgent";
pub const CONNECTION_TIMEOUT: &str = "Siphon.connectionTimeout";
pub const MAX_TRIES: &str = "Siphon.maxTries";
pub const RETRY_WAIT: &str = "Siphon.retryWait";
pub const ADD_TO_QUEUE_ONLY: &str = "Siphon.addToQueueOnly";
pub const CONFIRM_DELETE: &str = "Siphon.confirmDelete";
pub const SET_SERVER_CREATION_DATE: &str = "Siphon.setServerCreationDate";
pub const TRAY_PANEL: &str = "Siphon.trayPanel";

// 集成策略
pub const WEBHOOKS_ALLOW_PRIVATE: &str = "Siphon.webhooksAllowPrivate";
pub const QUARANTINE_DOWNLOADS: &str = "Siphon.quarantineDownloads";
pub const TRACKER_SOURCES: &str = "Siphon.trackerSources";
pub const TRACKER_BLACKLIST: &str = "Siphon.trackerBlacklist";
pub const TRACKER_AUTO_UPDATE: &str = "Siphon.trackerAutoUpdate";

/// 全部键，用于迁移脚本与「拼写漂移」自检。
pub const ALL: [&str; 41] = [
    PERSISTED_TASK_COUNT,
    TASKS_BLOB,
    DOWNLOAD_DIRECTORY,
    AUTO_CATEGORIZE,
    ONE_FOLDER,
    KEEP_PRIVATE,
    CLIPBOARD_ENABLED,
    CLIPBOARD_MODE,
    CLIPBOARD_SMART_DETECTION,
    BROWSER_CAPTURE,
    MCP_ENABLED,
    MDXP_ENABLED,
    GITHUB_MIRRORS_ENABLED,
    SCHEDULE_WINDOW,
    SPEED_LIMIT_TEXT,
    SPEED_LIMIT_RECENT,
    LIMIT_ONLY_ACTIVE,
    TURTLE,
    HOURLY_QUOTA_MB,
    SEED_RATIO,
    SEED_TIME,
    COMPLETION_ACTION,
    COMPLETION_ACTION_FIRED,
    YTDLP,
    AUTO_RESUME_INTERRUPTED,
    DEFAULT_CONNECTIONS,
    MANY_CONNECTIONS,
    USER_AGENT_AUTOMATIC,
    DEFAULT_USER_AGENT,
    CONNECTION_TIMEOUT,
    MAX_TRIES,
    RETRY_WAIT,
    ADD_TO_QUEUE_ONLY,
    CONFIRM_DELETE,
    SET_SERVER_CREATION_DATE,
    TRAY_PANEL,
    WEBHOOKS_ALLOW_PRIVATE,
    QUARANTINE_DOWNLOADS,
    TRACKER_SOURCES,
    TRACKER_BLACKLIST,
    TRACKER_AUTO_UPDATE,
];

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::BTreeSet;

    #[test]
    fn keys_are_unique_and_namespaced() {
        let set: BTreeSet<&str> = ALL.into_iter().collect();
        assert_eq!(set.len(), ALL.len(), "存在重复键");
        for key in ALL {
            assert!(key.starts_with("Siphon."), "{key} 违反命名规则");
        }
    }

    #[test]
    fn all_covers_every_declared_constant() {
        // 声明了但没登记进 ALL 的键，会让迁移脚本漏掉它。
        let declared = [
            PERSISTED_TASK_COUNT,
            TASKS_BLOB,
            DOWNLOAD_DIRECTORY,
            AUTO_CATEGORIZE,
            ONE_FOLDER,
            KEEP_PRIVATE,
            CLIPBOARD_ENABLED,
            CLIPBOARD_MODE,
            CLIPBOARD_SMART_DETECTION,
            BROWSER_CAPTURE,
            MCP_ENABLED,
            MDXP_ENABLED,
            GITHUB_MIRRORS_ENABLED,
            SCHEDULE_WINDOW,
            SPEED_LIMIT_TEXT,
            SPEED_LIMIT_RECENT,
            LIMIT_ONLY_ACTIVE,
            TURTLE,
            HOURLY_QUOTA_MB,
            SEED_RATIO,
            SEED_TIME,
            COMPLETION_ACTION,
            COMPLETION_ACTION_FIRED,
            YTDLP,
            AUTO_RESUME_INTERRUPTED,
            DEFAULT_CONNECTIONS,
            MANY_CONNECTIONS,
            USER_AGENT_AUTOMATIC,
            DEFAULT_USER_AGENT,
            CONNECTION_TIMEOUT,
            MAX_TRIES,
            RETRY_WAIT,
            ADD_TO_QUEUE_ONLY,
            CONFIRM_DELETE,
            SET_SERVER_CREATION_DATE,
            TRAY_PANEL,
            WEBHOOKS_ALLOW_PRIVATE,
            QUARANTINE_DOWNLOADS,
            TRACKER_SOURCES,
            TRACKER_BLACKLIST,
            TRACKER_AUTO_UPDATE,
        ];
        for key in declared {
            assert!(ALL.contains(&key), "{key} 未登记进 ALL");
        }
    }
}
