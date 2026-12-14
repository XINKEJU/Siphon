//! 产品身份、分类树与队列语义（MDM 契约）。
//!
//! 移植自 `macos/Sources/Siphon/MDM/{ProductIdentity,ProductStatus,CategoryStore}.swift`。
//!
//! # 与 Swift 版的差异
//!
//! Swift 版把「持久化」「UserDefaults」「SF Symbol」「本地化」与分类解析揉在
//! `@MainActor` 单例里；这里只保留**纯解析与判定**：落盘、符号名渲染、i18n
//! 查表由上层负责。
//!
//! 另有两处刻意不同：
//! - **应用标识与数据目录**改为 `com.xinkeju.siphon.rust` / `SiphonRust`，
//!   使两版可共存（见 `docs/DEVELOPMENT.md` 共存隔离约定）；
//! - **自定义分类的 key** 由调用方生成（Swift 用 `UUID()`），本模块不引入
//!   随机数依赖。

use crate::model::TaskRecord;
use crate::state::DownloadState;
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, BTreeSet};

/// 产品身份常量。
pub mod identity {
    /// 对外名称。
    pub const NAME: &str = "Siphon";
    /// 版本号。MCP 的 `serverInfo.version` 与 `/ping` 都用它 —— 写死两份必然漂移。
    pub const VERSION: &str = env!("CARGO_PKG_VERSION");
    /// 完整名称。
    pub const LONG_NAME: &str = "Siphon Download Manager";
    /// 应用标识（偏好域 / bundle id）。
    ///
    /// 与 Swift 版的 `com.xinkeju.siphon.macos` **不同**：两版共用同一个
    /// Native Messaging 主机名 `com.xinkeju.siphon`，属于替代关系，
    /// 但偏好域与数据目录必须隔离。
    pub const APP_ID: &str = "com.xinkeju.siphon.rust";
    /// 数据目录名（位于各平台的 Application Support / AppData 下）。
    pub const DATA_DIR_NAME: &str = "SiphonRust";
    /// 覆盖数据目录的环境变量。
    pub const DATA_DIR_ENV: &str = "SIPHON_DATA_DIR";

    /// 新任务使用的分片后缀（MDM 拼写）。
    pub const PART_SUFFIX: &str = "mdm.part";
    /// 新任务使用的状态后缀。
    pub const STATE_SUFFIX: &str = "mdm.json";
    /// 历史分片后缀，仍需可读。
    pub const LEGACY_PART_SUFFIX: &str = "part";

    /// 数据目录：`SIPHON_DATA_DIR` 覆盖，否则按平台惯例落到 `SiphonRust`。
    ///
    /// 与 Swift 版 `Siphon` 错位，避免同机共存时互相读到令牌与任务文件。
    pub fn data_dir() -> std::path::PathBuf {
        if let Some(raw) = std::env::var_os(DATA_DIR_ENV) {
            return raw.into();
        }
        #[cfg(target_os = "macos")]
        {
            home_dir()
                .map(|home| home.join("Library/Application Support").join(DATA_DIR_NAME))
                .unwrap_or_else(|| std::path::PathBuf::from("/tmp").join(DATA_DIR_NAME))
        }
        #[cfg(target_os = "windows")]
        {
            std::env::var_os("APPDATA")
                .map(std::path::PathBuf::from)
                .or_else(|| home_dir().map(|home| home.join("AppData/Roaming")))
                .map(|dir| dir.join(DATA_DIR_NAME))
                .unwrap_or_else(|| std::path::PathBuf::from(DATA_DIR_NAME))
        }
        #[cfg(not(any(target_os = "macos", target_os = "windows")))]
        {
            std::env::var_os("XDG_DATA_HOME")
                .map(std::path::PathBuf::from)
                .or_else(|| home_dir().map(|home| home.join(".local/share")))
                .map(|dir| dir.join(DATA_DIR_NAME))
                .unwrap_or_else(|| std::path::PathBuf::from(DATA_DIR_NAME))
        }
    }

    #[cfg_attr(target_os = "windows", allow(dead_code))]
    fn home_dir() -> Option<std::path::PathBuf> {
        #[cfg(windows)]
        let raw = std::env::var_os("USERPROFILE").or_else(|| std::env::var_os("HOME"));
        #[cfg(not(windows))]
        let raw = std::env::var_os("HOME");
        raw.map(std::path::PathBuf::from)
    }

    /// 自报 User-Agent。站点拒绝浏览器式请求时使用，**绝不冒充浏览器**。
    pub fn user_agent(version: &str) -> String {
        format!("{NAME}/{version}")
    }

    /// 把目标路径的扩展名换成 MDM 分片后缀：`foo.zip` → `foo.mdm.part`。
    pub fn part_path(destination: &str) -> String {
        replace_extension(destination, PART_SUFFIX)
    }

    /// `foo.zip` → `foo.mdm.json`。
    pub fn state_path(destination: &str) -> String {
        replace_extension(destination, STATE_SUFFIX)
    }

    /// 已有下载可能使用的分片候选，MDM 拼写优先。
    ///
    /// 顺序与 Swift 版一致：`foo.mdm.part`、`foo.zip.mdm.part`、`foo.zip.part`。
    /// 迁移是显式操作，因此这里**不做任何静默改名**。
    pub fn existing_part_candidates(destination: &str) -> Vec<String> {
        vec![
            part_path(destination),
            format!("{destination}.{PART_SUFFIX}"),
            format!("{destination}.{LEGACY_PART_SUFFIX}"),
        ]
    }

    /// 替换最后一个扩展名；无扩展名时直接追加。
    fn replace_extension(path: &str, suffix: &str) -> String {
        // 只看最后一个路径分量里的最后一个点，避免把目录名里的点当扩展名。
        let (dir, file) = match path.rfind('/') {
            Some(i) => (&path[..=i], &path[i + 1..]),
            None => ("", path),
        };
        let stem = match file.rfind('.') {
            Some(i) if i > 0 => &file[..i],
            _ => file,
        };
        format!("{dir}{stem}.{suffix}")
    }
}

/// MDM 的两条内置队列。用户自建队列按名字识别；这两条按语义识别，
/// 不依赖本地化标签。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Queue {
    Main,
    Synchronization,
}

impl Queue {
    pub const ALL: [Self; 2] = [Self::Main, Self::Synchronization];

    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Main => "main",
            Self::Synchronization => "synchronization",
        }
    }

    pub fn parse(s: &str) -> Option<Self> {
        Self::ALL.into_iter().find(|q| q.as_str() == s)
    }

    pub const fn i18n_key(self) -> &'static str {
        match self {
            Self::Main => "queue.main",
            Self::Synchronization => "queue.synchronization",
        }
    }

    /// 同步队列在任务完成后保留条目，主队列完成后移除。
    /// 这是**行为差异**，不是 UI 提示。
    pub const fn keeps_completed(self) -> bool {
        matches!(self, Self::Synchronization)
    }
}

/// 分类树的四个根分支 + 内置文件类型分类。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Category {
    All,
    Unfinished,
    Finished,
    Queues,
    General,
    Compressed,
    Documents,
    Music,
    Programs,
    Video,
    Torrents,
}

impl Category {
    pub const ALL: [Self; 11] = [
        Self::All,
        Self::Unfinished,
        Self::Finished,
        Self::Queues,
        Self::General,
        Self::Compressed,
        Self::Documents,
        Self::Music,
        Self::Programs,
        Self::Video,
        Self::Torrents,
    ];

    pub const fn as_str(self) -> &'static str {
        match self {
            Self::All => "all",
            Self::Unfinished => "unfinished",
            Self::Finished => "finished",
            Self::Queues => "queues",
            Self::General => "general",
            Self::Compressed => "compressed",
            Self::Documents => "documents",
            Self::Music => "music",
            Self::Programs => "programs",
            Self::Video => "video",
            Self::Torrents => "torrents",
        }
    }

    pub fn parse(s: &str) -> Option<Self> {
        Self::ALL.into_iter().find(|c| c.as_str() == s)
    }

    pub const fn is_root(self) -> bool {
        matches!(
            self,
            Self::All | Self::Unfinished | Self::Finished | Self::Queues
        )
    }

    /// 图标名（Swift 版是 SF Symbol；Rust 版由 UI 层决定如何渲染）。
    pub const fn symbol_name(self) -> &'static str {
        match self {
            Self::All => "tray.full",
            Self::Unfinished => "arrow.down.circle",
            Self::Finished => "checkmark.circle",
            Self::Queues => "list.bullet.indent",
            Self::General => "doc",
            Self::Compressed => "archivebox",
            Self::Documents => "doc.text",
            Self::Music => "music.note",
            Self::Programs => "app.dashed",
            Self::Video => "film",
            Self::Torrents => "arrow.triangle.2.circlepath",
        }
    }

    pub const fn i18n_key(self) -> &'static str {
        match self {
            Self::All => "category.all",
            Self::Unfinished => "category.unfinished",
            Self::Finished => "category.finished",
            Self::Queues => "category.queues",
            Self::General => "category.general",
            Self::Compressed => "category.compressed",
            Self::Documents => "category.documents",
            Self::Music => "category.music",
            Self::Programs => "category.programs",
            Self::Video => "category.video",
            Self::Torrents => "category.torrents",
        }
    }

    /// 按**最后一个**扩展名分类（`NSString.pathExtension` 语义）。
    ///
    /// 与 [`CategorySet::category_for_file`] 的「最长后缀优先」不同：
    /// 这里是 MDM 分类树的既有规则，用于没有自定义分类记录时的兜底。
    pub fn categorize(file_name: &str) -> Self {
        let ext = extension_of(file_name);
        let ext = ext.as_str();
        const COMPRESSED: [&str; 10] = [
            "zip", "rar", "7z", "tar", "gz", "xz", "bz2", "tgz", "iso", "dmg",
        ];
        const MUSIC: [&str; 8] = ["mp3", "m4a", "flac", "wav", "ogg", "opus", "aac", "alac"];
        const VIDEO: [&str; 8] = ["mp4", "mkv", "mov", "avi", "webm", "m4v", "ts", "flv"];
        const TORRENTS: [&str; 3] = ["torrent", "magnet", "metalink"];
        const DOCUMENTS: [&str; 12] = [
            "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "rtf", "odt", "csv", "epub",
        ];
        const PROGRAMS: [&str; 9] = [
            "exe", "msi", "app", "pkg", "deb", "rpm", "dmg", "apk", "bin",
        ];
        if COMPRESSED.contains(&ext) {
            Self::Compressed
        } else if MUSIC.contains(&ext) {
            Self::Music
        } else if VIDEO.contains(&ext) {
            Self::Video
        } else if TORRENTS.contains(&ext) {
            Self::Torrents
        } else if DOCUMENTS.contains(&ext) {
            Self::Documents
        } else if PROGRAMS.contains(&ext) {
            Self::Programs
        } else {
            Self::General
        }
    }

    /// 自动分类偏好使用的落盘子目录。
    ///
    /// 复用 [`crate::task_policy::auto_category`] 写入的名字，让显式分类与
    /// 派生分类落在同一个目录。根分支与 General 没有目录。
    pub const fn folder_name(self) -> Option<&'static str> {
        match self {
            Self::Compressed => Some("压缩包"),
            Self::Documents => Some("文档"),
            Self::Music => Some("音乐"),
            Self::Programs => Some("软件"),
            Self::Video => Some("视频"),
            Self::Torrents => Some("种子"),
            _ => None,
        }
    }

    /// 任务是否属于该分类。
    pub fn contains(&self, task: &TaskFacts<'_>) -> bool {
        match self {
            Self::All => true,
            Self::Unfinished => matches!(
                task.state,
                DownloadState::Pending
                    | DownloadState::Active
                    | DownloadState::Paused
                    | DownloadState::Error
            ),
            Self::Finished => task.state == DownloadState::Completed,
            Self::Queues => !task.queue_name.is_empty(),
            _ => match task.category {
                Some(explicit) => explicit == self.as_str(),
                None => Self::categorize(task.name) == *self,
            },
        }
    }
}

/// 分类判定需要的任务事实（从 `TaskRecord` 投影）。
#[derive(Debug, Clone, Copy)]
pub struct TaskFacts<'a> {
    pub name: &'a str,
    pub state: DownloadState,
    pub category: Option<&'a str>,
    pub queue_name: &'a str,
}

impl<'a> TaskFacts<'a> {
    /// 从磁盘记录投影。`state` 无法解析时返回 `None` —— 调用方必须拒绝，
    /// 而不是回退到某个默认状态。
    pub fn from_record(record: &'a TaskRecord) -> Option<Self> {
        Some(Self {
            name: &record.name,
            state: DownloadState::parse(&record.state)?,
            category: record.category.as_deref(),
            queue_name: &record.queue_name,
        })
    }
}

/// 一条分类记录。`key` 是 `TaskRecord.category` 里的稳定标识；内置 key 等于
/// [`Category`] 的 raw value，因此既有任务列表在迁移后仍能解析。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct UserCategory {
    pub key: String,
    pub name: String,
    #[serde(rename = "symbolName")]
    pub symbol_name: String,
    #[serde(rename = "folderName")]
    pub folder_name: String,
    pub extensions: Vec<String>,
    #[serde(rename = "autoStart")]
    pub auto_start: bool,
    #[serde(rename = "isBuiltin")]
    pub is_builtin: bool,
}

impl UserCategory {
    fn builtin(cat: Category, name: &str, folder: &str, exts: &[&str]) -> Self {
        Self {
            key: cat.as_str().to_string(),
            name: name.to_string(),
            symbol_name: cat.symbol_name().to_string(),
            folder_name: folder.to_string(),
            extensions: normalize_extensions(exts.iter().map(|s| s.to_string())),
            auto_start: true,
            is_builtin: true,
        }
    }
}

/// 扩展名归一化：小写、去首尾空白、去前导点、丢弃空串、**长的在前**。
pub fn normalize_extensions(exts: impl IntoIterator<Item = String>) -> Vec<String> {
    let mut out: Vec<String> = exts
        .into_iter()
        .map(|e| e.trim().to_lowercase().trim_matches('.').trim().to_string())
        .filter(|e| !e.is_empty())
        .collect();
    out.sort_by_key(|e| std::cmp::Reverse(e.chars().count()));
    out
}

/// 默认内置分类（与 Swift `CategoryStore.defaultBuiltins()` 逐项一致）。
pub fn default_builtins() -> Vec<UserCategory> {
    vec![
        UserCategory::builtin(Category::General, "通用", "", &[]),
        UserCategory::builtin(
            Category::Compressed,
            "压缩包",
            "压缩包",
            &[
                "zip", "rar", "7z", "tar", "gz", "bz2", "xz", "zst", "tgz", "iso", "dmg",
            ],
        ),
        UserCategory::builtin(
            Category::Documents,
            "文档",
            "文档",
            &[
                "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "rtf", "odt", "csv",
                "epub", "md",
            ],
        ),
        UserCategory::builtin(
            Category::Music,
            "音乐",
            "音乐",
            &[
                "mp3", "m4a", "flac", "wav", "ogg", "opus", "aac", "alac", "wma",
            ],
        ),
        UserCategory::builtin(
            Category::Programs,
            "软件",
            "软件",
            &[
                "exe", "msi", "app", "pkg", "deb", "rpm", "apk", "bin", "ipa",
            ],
        ),
        UserCategory::builtin(
            Category::Video,
            "视频",
            "视频",
            &[
                "mp4", "mkv", "mov", "avi", "webm", "m4v", "ts", "flv", "wmv", "m2ts",
            ],
        ),
        UserCategory::builtin(
            Category::Torrents,
            "种子",
            "种子",
            &["torrent", "magnet", "metalink", "meta4"],
        ),
    ]
}

/// 分类集合：解析与判定的唯一事实源。落盘由 store 层负责。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(transparent)]
pub struct CategorySet {
    categories: Vec<UserCategory>,
}

impl Default for CategorySet {
    fn default() -> Self {
        Self::with_builtins()
    }
}

impl CategorySet {
    pub fn with_builtins() -> Self {
        Self {
            categories: default_builtins(),
        }
    }

    pub fn from_categories(categories: Vec<UserCategory>) -> Self {
        Self { categories }
    }

    pub fn categories(&self) -> &[UserCategory] {
        &self.categories
    }

    /// key 匹配的分类。空 key 返回 `None`。
    pub fn category_for_key(&self, key: Option<&str>) -> Option<&UserCategory> {
        let key = key?;
        if key.is_empty() {
            return None;
        }
        self.categories.iter().find(|c| c.key == key)
    }

    /// 扩展名匹配的分类。**最长匹配扩展名胜出**（`.tar.gz` 胜过 `.gz`），
    /// 与哪个分类声明它无关。无匹配返回 `None`（→ General）。
    pub fn category_for_file(&self, file_name: &str) -> Option<&UserCategory> {
        let lower = file_name.to_lowercase();
        let mut best: Option<(&UserCategory, usize)> = None;
        for cat in &self.categories {
            for ext in &cat.extensions {
                if lower.ends_with(&format!(".{ext}")) {
                    let len = ext.chars().count();
                    if best.is_none_or(|(_, best_len)| len > best_len) {
                        best = Some((cat, len));
                    }
                }
            }
        }
        best.map(|(cat, _)| cat)
    }

    /// 分类 key 对应的落盘子目录；根分支 / General 返回 `None`。
    ///
    /// **只返回单个路径分量**：被手改过的 `categories.json` 里写
    /// `../../Library` 也无法逃出下载根目录。
    pub fn folder_name_for_key(&self, key: Option<&str>) -> Option<String> {
        let folder = &self.category_for_key(key)?.folder_name;
        safe_folder_name(folder)
    }

    pub fn display_name_for_key(&self, key: Option<&str>) -> String {
        self.category_for_key(key)
            .map(|c| c.name.clone())
            .unwrap_or_else(|| "通用".to_string())
    }

    /// 任务归属哪个分类：显式指定优先，否则按文件名派生；都不匹配 → General。
    pub fn resolved_key(&self, name: &str, explicit: Option<&str>) -> String {
        if let Some(key) = explicit
            && !key.is_empty()
        {
            return key.to_string();
        }
        self.category_for_file(name)
            .map(|c| c.key.clone())
            .unwrap_or_else(|| Category::General.as_str().to_string())
    }

    /// 新增一个自定义分类，返回它的记录。`key` 由调用方生成。
    pub fn add(
        &mut self,
        key: impl Into<String>,
        name: impl Into<String>,
        symbol_name: impl Into<String>,
        folder_name: impl Into<String>,
        extensions: impl IntoIterator<Item = String>,
        auto_start: bool,
    ) -> UserCategory {
        let cat = UserCategory {
            key: key.into(),
            name: name.into(),
            symbol_name: symbol_name.into(),
            folder_name: folder_name.into(),
            extensions: normalize_extensions(extensions),
            auto_start,
            is_builtin: false,
        };
        self.categories.push(cat.clone());
        cat
    }

    /// 更新已有分类（按 key 定位）；扩展名会被重新归一化。key 不存在时无操作。
    pub fn update(&mut self, updated: UserCategory) {
        let Some(i) = self.categories.iter().position(|c| c.key == updated.key) else {
            return;
        };
        let mut copy = updated;
        copy.extensions = normalize_extensions(copy.extensions);
        self.categories[i] = copy;
    }

    /// 移除自定义分类，返回是否移除。**内置分类不可移除。**
    ///
    /// 调用方必须把原本指向它的任务 `category` 清空（迁移到 General）；
    /// 已下载的文件永不移动。
    pub fn remove(&mut self, key: &str) -> bool {
        match self.category_for_key(Some(key)) {
            Some(cat) if !cat.is_builtin => {
                self.categories.retain(|c| c.key != key);
                true
            }
            _ => false,
        }
    }

    /// 恢复内置分类（名字、文件类型、目录回到出厂状态）；自定义分类保留。
    pub fn restore_builtins(&mut self) {
        let custom: Vec<UserCategory> = self
            .categories
            .iter()
            .filter(|c| !c.is_builtin)
            .cloned()
            .collect();
        self.categories = default_builtins();
        self.categories.extend(custom);
    }
}

/// 把存储的目录名收敛成**一个**安全的路径分量。
///
/// 解析不出可用值（空、`.`、`..`）时返回 `None`。
pub fn safe_folder_name(raw: &str) -> Option<String> {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return None;
    }
    // 取最后一个路径分量（同时兼容 Windows 分隔符）。
    let name = trimmed.rsplit(['/', '\\']).next().unwrap_or(trimmed).trim();
    if name.is_empty() || name == "." || name == ".." {
        return None;
    }
    if name.contains('/') || name.contains('\\') {
        return None;
    }
    Some(name.to_string())
}

/// 内置分类的目录表（key → 目录名；`general` 固定空串 = 根目录）。
///
/// 这张表给的是**生效值**而不是「用户改过的差量」：设置页要把它填进输入框，
/// `/config` 客户端要能一眼看出每个分类落到哪个目录，不能让调用方自己去猜
/// 某个分类的默认目录叫什么。
pub fn default_category_folders() -> BTreeMap<String, String> {
    let mut out = BTreeMap::new();
    for category in Category::ALL {
        if category.is_root() {
            continue;
        }
        out.insert(
            category.as_str().to_string(),
            category.folder_name().unwrap_or_default().to_string(),
        );
    }
    out
}

/// 生效目录表：内置目录名 + 用户覆盖。
///
/// 覆盖值经 [`safe_folder_name`] 收敛成**单个**路径分量；`..`、`a/b`、纯空白
/// 一律折成空串（= 根目录），被手改过的 `config.json` 无法把文件写出下载目录。
/// 覆盖表里多出来的 key（例如将来要支持的自定义分类）原样保留，不静默丢弃。
pub fn category_folders(overrides: &BTreeMap<String, String>) -> BTreeMap<String, String> {
    let mut out = default_category_folders();
    for (key, raw) in overrides {
        let key = key.trim();
        if key.is_empty() {
            continue;
        }
        out.insert(key.to_string(), safe_folder_name(raw).unwrap_or_default());
    }
    out
}

/// 某个分类 key 的落盘子目录。`None` = 存到下载根目录。
///
/// 覆盖表优先（设置页改过的名字），否则用内置目录名（`general` 没有目录）。
pub fn folder_for_category(key: &str, overrides: &BTreeMap<String, String>) -> Option<String> {
    if let Some(raw) = overrides.get(key) {
        return safe_folder_name(raw);
    }
    Category::parse(key)
        .and_then(Category::folder_name)
        .map(str::to_string)
}

/// 一条新任务该落到哪个子目录（`None` = 根目录）。
///
/// 判定顺序与界面上的分类列一致：**显式分类优先**，否则按文件名派生。
/// 显式分类的两种写法都认：
/// - 内置 key（`video`）→ 用它自己的目录；`general` 就是根目录，不再往下推断；
/// - 别的字符串（`视频`、`我的收藏`）→ 原文当目录名，净化后使用。
pub fn folder_for_task(
    file_name: &str,
    explicit: Option<&str>,
    overrides: &BTreeMap<String, String>,
) -> Option<String> {
    if let Some(key) = explicit.map(str::trim).filter(|key| !key.is_empty()) {
        if let Some(folder) = folder_for_category(key, overrides) {
            return Some(folder);
        }
        if Category::parse(key).is_some() {
            return None;
        }
        return safe_folder_name(key);
    }
    folder_for_category(Category::categorize(file_name).as_str(), overrides)
}

/// 文件名的最后一个扩展名（小写、无点）。无扩展名返回空串。
fn extension_of(file_name: &str) -> String {
    let file = file_name.rsplit('/').next().unwrap_or(file_name);
    match file.rfind('.') {
        Some(i) if i > 0 && i + 1 < file.len() => file[i + 1..].to_lowercase(),
        _ => String::new(),
    }
}

/// 全部内置分类 key（供迁移与自检使用）。
pub fn builtin_keys() -> BTreeSet<&'static str> {
    Category::ALL
        .into_iter()
        .filter(|c| !c.is_root())
        .map(|c| c.as_str())
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn identity_paths_match_swift_vectors() {
        assert_eq!(identity::part_path("/dl/foo.zip"), "/dl/foo.mdm.part");
        assert_eq!(identity::state_path("/dl/foo.zip"), "/dl/foo.mdm.json");
        assert_eq!(identity::part_path("/dl/foo"), "/dl/foo.mdm.part");
        assert_eq!(identity::part_path("/dl.d/foo"), "/dl.d/foo.mdm.part");
        assert_eq!(identity::part_path("/dl/.hidden"), "/dl/.hidden.mdm.part");
        assert_eq!(
            identity::existing_part_candidates("/dl/foo.zip"),
            vec![
                "/dl/foo.mdm.part".to_string(),
                "/dl/foo.zip.mdm.part".to_string(),
                "/dl/foo.zip.part".to_string(),
            ]
        );
        assert_eq!(identity::user_agent("1.2.3"), "Siphon/1.2.3");
    }

    #[test]
    fn category_categorize_matches_swift_vectors() {
        assert_eq!(Category::categorize("a.zip"), Category::Compressed);
        assert_eq!(Category::categorize("a.dmg"), Category::Compressed);
        assert_eq!(Category::categorize("a.mp3"), Category::Music);
        assert_eq!(Category::categorize("a.MKV"), Category::Video);
        assert_eq!(Category::categorize("a.torrent"), Category::Torrents);
        assert_eq!(Category::categorize("a.metalink"), Category::Torrents);
        assert_eq!(Category::categorize("a.pdf"), Category::Documents);
        assert_eq!(Category::categorize("a.exe"), Category::Programs);
        assert_eq!(Category::categorize("a.unknown"), Category::General);
        assert_eq!(Category::categorize("noext"), Category::General);
        // pathExtension 只看最后一个扩展名：`.tar.gz` 落到 compressed（gz），
        // 而 CategorySet 的最长后缀规则会另外处理。
        assert_eq!(Category::categorize("a.tar.gz"), Category::Compressed);
    }

    #[test]
    fn category_contains_roots_and_types() {
        let facts = TaskFacts {
            name: "movie.mkv",
            state: DownloadState::Active,
            category: None,
            queue_name: "",
        };
        assert!(Category::All.contains(&facts));
        assert!(Category::Unfinished.contains(&facts));
        assert!(!Category::Finished.contains(&facts));
        assert!(!Category::Queues.contains(&facts));
        assert!(Category::Video.contains(&facts));
        assert!(!Category::Music.contains(&facts));

        // 显式分类优先于派生分类。
        let explicit = TaskFacts {
            category: Some("music"),
            ..facts
        };
        assert!(Category::Music.contains(&explicit));
        assert!(!Category::Video.contains(&explicit));

        let done = TaskFacts {
            state: DownloadState::Completed,
            ..facts
        };
        assert!(Category::Finished.contains(&done));
        assert!(!Category::Unfinished.contains(&done));

        let queued = TaskFacts {
            queue_name: "night",
            ..facts
        };
        assert!(Category::Queues.contains(&queued));
    }

    #[test]
    fn longest_extension_wins() {
        let mut set = CategorySet::with_builtins();
        // 内置里没有 tar.gz；自定义分类声明它后应压过 compressed 的 gz。
        set.add(
            "custom-tgz",
            "源码包",
            "archivebox",
            "源码包",
            ["tar.gz".into()],
            true,
        );
        assert_eq!(set.category_for_file("x.tar.gz").unwrap().key, "custom-tgz");
        assert_eq!(set.category_for_file("x.gz").unwrap().key, "compressed");
        assert_eq!(set.category_for_file("x.unknown"), None);
    }

    #[test]
    fn folder_names_cannot_escape_download_root() {
        assert_eq!(safe_folder_name("视频"), Some("视频".to_string()));
        assert_eq!(safe_folder_name("  视频  "), Some("视频".to_string()));
        assert_eq!(
            safe_folder_name("../../Library"),
            Some("Library".to_string())
        );
        assert_eq!(safe_folder_name("a/b/c"), Some("c".to_string()));
        assert_eq!(safe_folder_name("a\\b"), Some("b".to_string()));
        assert_eq!(safe_folder_name(".."), None);
        assert_eq!(safe_folder_name("."), None);
        assert_eq!(safe_folder_name("   "), None);
        assert_eq!(safe_folder_name(""), None);

        let mut set = CategorySet::with_builtins();
        set.add("evil", "恶意", "doc", "../../Library", [], true);
        assert_eq!(
            set.folder_name_for_key(Some("evil")),
            Some("Library".to_string())
        );
        assert_eq!(set.folder_name_for_key(Some("general")), None);
        assert_eq!(set.folder_name_for_key(None), None);
    }

    #[test]
    fn resolved_key_prefers_explicit_then_derives() {
        let set = CategorySet::with_builtins();
        assert_eq!(set.resolved_key("a.mp4", None), "video");
        assert_eq!(set.resolved_key("a.mp4", Some("music")), "music");
        assert_eq!(set.resolved_key("a.qqq", None), "general");
        assert_eq!(set.resolved_key("a.qqq", Some("")), "general");
    }

    #[test]
    fn builtins_cannot_be_removed_and_restore_keeps_custom() {
        let mut set = CategorySet::with_builtins();
        assert!(!set.remove("video"));
        set.add("custom", "自定义", "doc", "自定义", ["foo".into()], false);
        assert!(set.remove("custom"));
        assert!(set.category_for_key(Some("custom")).is_none());

        let mut set = CategorySet::with_builtins();
        set.add("custom", "自定义", "doc", "自定义", ["foo".into()], false);
        // 破坏一个内置项后恢复。
        set.categories[1].name = "被改坏".into();
        set.restore_builtins();
        assert_eq!(set.categories[1].name, "压缩包");
        assert!(set.category_for_key(Some("custom")).is_some());
        assert_eq!(set.categories().len(), default_builtins().len() + 1);
    }

    #[test]
    fn extension_normalization() {
        assert_eq!(
            normalize_extensions(vec![
                " .ZIP ".to_string(),
                "tar.gz".to_string(),
                "".to_string(),
                "..".to_string(),
                "mp4".to_string(),
            ]),
            vec!["tar.gz".to_string(), "zip".to_string(), "mp4".to_string()]
        );
    }

    #[test]
    fn builtin_keys_match_seeded_categories() {
        let set = CategorySet::with_builtins();
        let seeded: BTreeSet<&str> = set
            .categories()
            .iter()
            .filter(|c| c.is_builtin)
            .map(|c| c.key.as_str())
            .collect();
        assert_eq!(seeded, builtin_keys());
        // General 的目录为空 → 不产生子目录。
        assert_eq!(set.folder_name_for_key(Some("general")), None);
        assert_eq!(
            set.folder_name_for_key(Some("video")),
            Some("视频".to_string())
        );
    }

    #[test]
    fn default_category_folders_match_builtin_names() {
        let table = default_category_folders();
        assert_eq!(table.get("general").map(String::as_str), Some(""));
        assert_eq!(table.get("video").map(String::as_str), Some("视频"));
        assert_eq!(table.get("compressed").map(String::as_str), Some("压缩包"));
        // 根分支（all/unfinished/finished/queues）不是内容分类，不该出现在表里。
        assert!(!table.contains_key("all"));
        assert!(!table.contains_key("queues"));
    }

    #[test]
    fn category_folders_apply_overrides_and_neutralize_escapes() {
        let mut overrides = BTreeMap::new();
        overrides.insert("video".to_string(), "Movies".to_string());
        overrides.insert("documents".to_string(), "../../Library".to_string());
        overrides.insert("music".to_string(), "   ".to_string());
        overrides.insert("custom".to_string(), "自定义".to_string());
        let table = category_folders(&overrides);
        assert_eq!(table.get("video").map(String::as_str), Some("Movies"));
        assert_eq!(
            table.get("documents").map(String::as_str),
            Some("Library"),
            "覆盖值只能留下最后一个路径分量"
        );
        assert_eq!(table.get("music").map(String::as_str), Some(""));
        assert_eq!(table.get("compressed").map(String::as_str), Some("压缩包"));
        assert_eq!(table.get("custom").map(String::as_str), Some("自定义"));
    }

    #[test]
    fn folder_for_task_prefers_explicit_category_then_derives() {
        let overrides = BTreeMap::new();
        // 按文件名派生。
        assert_eq!(
            folder_for_task("movie.mkv", None, &overrides).as_deref(),
            Some("视频")
        );
        assert_eq!(folder_for_task("a.unknown", None, &overrides), None);
        // 显式内置 key 优先于派生。
        assert_eq!(
            folder_for_task("movie.mkv", Some("music"), &overrides).as_deref(),
            Some("音乐")
        );
        // 显式 general = 根目录，不再往下推断成「视频」。
        assert_eq!(
            folder_for_task("movie.mkv", Some("general"), &overrides),
            None
        );
        // 非内置 key：原文当目录名（净化后）。
        assert_eq!(
            folder_for_task("a.zip", Some("我的收藏"), &overrides).as_deref(),
            Some("我的收藏")
        );
        assert_eq!(
            folder_for_task("a.zip", Some("../etc"), &overrides).as_deref(),
            Some("etc")
        );
        // 覆盖表对派生分类同样生效。
        let mut overrides = BTreeMap::new();
        overrides.insert("video".to_string(), "Movies".to_string());
        assert_eq!(
            folder_for_task("movie.mkv", None, &overrides).as_deref(),
            Some("Movies")
        );
    }

    #[test]
    fn queue_semantics() {
        assert!(!Queue::Main.keeps_completed());
        assert!(Queue::Synchronization.keeps_completed());
        assert_eq!(Queue::parse("main"), Some(Queue::Main));
    }

    #[test]
    fn task_facts_rejects_unknown_state() {
        let mut record = TaskRecord {
            id: "1".into(),
            name: "a.mp4".into(),
            source: "https://x/a.mp4".into(),
            destination: "/dl/a.mp4".into(),
            proto: "https".into(),
            state: "active".into(),
            queue_name: String::new(),
            downloaded: 0,
            total: 0,
            error: None,
            last_attempt_at: None,
            completed_at: None,
            uploaded: None,
            origin: None,
            options: None,
            checksum: None,
            mirrors: None,
            piece_hashes: None,
            piece_length: None,
            speed_limit: None,
            priority: None,
            boost: None,
            connections: None,
            ytdlp: None,
            ytdlp_format: None,
            gallerydl: None,
            hls_bandwidth: None,
            category: None,
            note: None,
            start_at: None,
            was_active: None,
            created_at: None,
            extra: Default::default(),
        };
        assert!(TaskFacts::from_record(&record).is_some());
        record.state = "bogus".into();
        assert!(TaskFacts::from_record(&record).is_none());
    }
}
