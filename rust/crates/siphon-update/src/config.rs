//! 更新配置与跨会话偏好。
//!
//! 刻意与界面偏好（`ui-preferences.json`）分开：主题/缩放属于界面，更新源、
//! 自动检查、上次检查时间属于**更新策略**，无界面宿主（`siphon-rust`）与
//! CLI 也要读同一份。
//!
//! 默认值：GitHub Releases（`XINKEJU/Siphon`）+ 启动检查。默认源是编译期
//! 常量，可以用 `SIPHON_UPDATE_REPO` 覆盖，不必改代码。

use std::path::{Path, PathBuf};

use serde_json::{Value, json};

use crate::signature::decode_public_key;

/// 默认 GitHub 仓库。
pub const DEFAULT_REPO: &str = "XINKEJU/Siphon";

/// 两次启动检查之间的最小间隔（秒）。崩溃重启循环不该反复打更新源。
pub const AUTO_CHECK_INTERVAL_SECS: u64 = 6 * 3600;

/// 资产名必须包含的标记。
///
/// Rust 版与 Swift 版发布在同一个仓库，`latest` 很可能只有 Swift 的资产。
/// 不带这个标记就会「发现 0.6.4」然后下载一个别的产品线的包。用资产名里的
/// `rust` 区分是唯一不需要额外约定 tag 命名、也不依赖发布顺序的办法。
pub const ASSET_HINT: &str = "rust";

/// 偏好文件：数据目录下的 `update-preferences.json`。
pub fn preferences_path(data_dir: &Path) -> PathBuf {
    data_dir.join("update-preferences.json")
}

/// 更新源选择。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum SourceChoice {
    #[default]
    Github,
    Feed,
    Disabled,
}

impl SourceChoice {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Github => "github",
            Self::Feed => "feed",
            Self::Disabled => "disabled",
        }
    }

    pub fn parse(raw: &str) -> Option<Self> {
        match raw {
            "github" => Some(Self::Github),
            "feed" => Some(Self::Feed),
            "disabled" => Some(Self::Disabled),
            _ => None,
        }
    }

    pub fn label(self) -> &'static str {
        match self {
            Self::Github => "GitHub Releases",
            Self::Feed => "自定义 JSON 更新源",
            Self::Disabled => "不检查",
        }
    }
}

/// 落盘的偏好。所有字段都可能来自被手工改过的文件，因此读取时逐项兜底，
/// 不因一个字段坏掉就丢掉整份配置。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Preferences {
    pub source: SourceChoice,
    /// `None` → 用 [`DEFAULT_REPO`]。空串按「未配置」处理。
    pub repo: Option<String>,
    /// `None` → 从未配置；`Some("")` → 用户显式清空（保持关源语义）。
    pub feed_url: Option<String>,
    pub auto_check: bool,
    /// 上次启动检查的 Unix 秒。
    pub last_check_epoch: Option<u64>,
    /// `releases/latest` 的 ETag，用于条件请求（304 不计配额）。
    pub release_etag: Option<String>,
}

impl Default for Preferences {
    fn default() -> Self {
        Self {
            source: SourceChoice::Github,
            repo: None,
            feed_url: None,
            auto_check: true,
            last_check_epoch: None,
            release_etag: None,
        }
    }
}

impl Preferences {
    /// 从磁盘读；文件不存在或损坏都退回默认值（更新不该阻止应用启动）。
    pub fn load(path: &Path) -> Self {
        let Ok(text) = std::fs::read_to_string(path) else {
            return Self::default();
        };
        let Ok(root) = serde_json::from_str::<Value>(&text) else {
            return Self::default();
        };
        let mut prefs = Self::default();
        if let Some(source) = root.get("source").and_then(Value::as_str)
            && let Some(choice) = SourceChoice::parse(source)
        {
            prefs.source = choice;
        }
        prefs.repo = root
            .get("repo")
            .and_then(Value::as_str)
            .map(str::trim)
            .filter(|repo| !repo.is_empty())
            .map(str::to_string);
        prefs.feed_url = root
            .get("feedUrl")
            .and_then(Value::as_str)
            .map(str::to_string);
        if let Some(auto) = root.get("autoCheck").and_then(Value::as_bool) {
            prefs.auto_check = auto;
        }
        prefs.last_check_epoch = root.get("lastCheckEpoch").and_then(Value::as_u64);
        prefs.release_etag = root
            .get("releaseETag")
            .and_then(Value::as_str)
            .filter(|tag| !tag.is_empty())
            .map(str::to_string);
        prefs
    }

    /// 原子写（同目录临时文件 + rename）。
    pub fn save(&self, path: &Path) -> std::io::Result<()> {
        if let Some(dir) = path.parent() {
            std::fs::create_dir_all(dir)?;
        }
        let body = json!({
            "source": self.source.as_str(),
            "repo": self.repo,
            "feedUrl": self.feed_url,
            "autoCheck": self.auto_check,
            "lastCheckEpoch": self.last_check_epoch,
            "releaseETag": self.release_etag,
        });
        let text = serde_json::to_string_pretty(&body).map_err(std::io::Error::other)?;
        let temp = path.with_extension("json.tmp");
        std::fs::write(&temp, text)?;
        std::fs::rename(&temp, path)
    }

    /// 实际使用的仓库名。
    pub fn repo_or_default(&self) -> String {
        self.repo
            .clone()
            .filter(|repo| !repo.trim().is_empty())
            .unwrap_or_else(|| {
                std::env::var("SIPHON_UPDATE_REPO")
                    .ok()
                    .map(|repo| repo.trim().to_string())
                    .filter(|repo| !repo.is_empty())
                    .unwrap_or_else(|| DEFAULT_REPO.to_string())
            })
    }
}

/// 一次检查/安装需要的运行时配置。
#[derive(Debug, Clone)]
pub struct Config {
    /// 当前版本（`0.1.0`）。空串会让所有比较失去意义，构造时拒绝。
    pub current_version: String,
    /// 当前运行的应用包。`None` 表示不在 `.app` 里（`cargo run` / CLI 直跑），
    /// 此时只能检查、不能安装。
    pub bundle: Option<PathBuf>,
    /// 数据目录（暂存目录与日志都在它下面）。
    pub data_dir: PathBuf,
    /// 内置的更新公钥（32 字节裸数据）。`None` = 本构建不带签名的发布流程。
    pub public_key: Option<[u8; 32]>,
    /// 只接受名字含该标记的发布资产；`None` 表示不筛选。
    pub asset_hint: Option<String>,
}

impl Default for Config {
    fn default() -> Self {
        Self {
            current_version: String::new(),
            bundle: None,
            data_dir: PathBuf::from("."),
            public_key: None,
            asset_hint: Some(ASSET_HINT.to_string()),
        }
    }
}

impl Config {
    /// 从运行环境推断：版本取 bundle 的 `CFBundleShortVersionString`，包路径
    /// 从可执行文件上溯。
    pub fn detect(data_dir: PathBuf) -> Self {
        Self {
            current_version: crate::bundle::current_version().unwrap_or_default(),
            bundle: crate::bundle::running_bundle(),
            data_dir,
            public_key: baked_public_key(),
            asset_hint: Some(ASSET_HINT.to_string()),
        }
    }
}

/// 编译期内置的公钥。
///
/// `build.rs` 把 `SIPHON_UPDATE_PUBLIC_KEY`（base64）或仓库里的
/// `keys/update-public-key.txt` 变成环境变量；运行时仍允许同名环境变量覆盖，
/// 以便在没有正式发布密钥的开发构建上演练签名路径。
pub fn baked_public_key() -> Option<[u8; 32]> {
    if let Ok(raw) = std::env::var("SIPHON_UPDATE_PUBLIC_KEY")
        && let Some(key) = decode_public_key(Some(&raw))
    {
        return Some(key);
    }
    decode_public_key(option_env!("SIPHON_UPDATE_PUBLIC_KEY_BAKED"))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn defaults_are_github_and_auto() {
        let prefs = Preferences::default();
        assert_eq!(prefs.source, SourceChoice::Github);
        assert!(prefs.auto_check);
        assert_eq!(prefs.repo_or_default(), DEFAULT_REPO);
        assert!(prefs.feed_url.is_none());
    }

    #[test]
    fn round_trip_preserves_fields() {
        let dir = tempfile::tempdir().unwrap();
        let path = preferences_path(dir.path());
        let prefs = Preferences {
            source: SourceChoice::Feed,
            repo: Some("me/fork".into()),
            feed_url: Some("".into()),
            auto_check: false,
            last_check_epoch: Some(1_700_000_000),
            release_etag: Some("W/\"abc\"".into()),
        };
        prefs.save(&path).unwrap();
        assert_eq!(Preferences::load(&path), prefs);
        // 写完不留临时文件。
        assert!(!path.with_extension("json.tmp").exists());
    }

    #[test]
    fn explicit_empty_feed_is_distinct_from_unset() {
        let dir = tempfile::tempdir().unwrap();
        let path = preferences_path(dir.path());
        let prefs = Preferences {
            feed_url: Some(String::new()),
            ..Preferences::default()
        };
        prefs.save(&path).unwrap();
        assert_eq!(Preferences::load(&path).feed_url.as_deref(), Some(""));
        let unset = Preferences::default();
        unset.save(&path).unwrap();
        assert_eq!(Preferences::load(&path).feed_url, None);
    }

    #[test]
    fn corrupt_or_partial_files_fall_back_per_field() {
        let dir = tempfile::tempdir().unwrap();
        let path = preferences_path(dir.path());
        std::fs::write(&path, "not json").unwrap();
        assert_eq!(Preferences::load(&path), Preferences::default());

        std::fs::write(
            &path,
            r#"{"source":"skynet","feedUrl":"https://e.com/u.json","autoCheck":"nope","lastCheckEpoch":-1}"#,
        )
        .unwrap();
        let prefs = Preferences::load(&path);
        // 坏字段各自回默认，好字段照读。
        assert_eq!(prefs.source, SourceChoice::Github);
        assert_eq!(prefs.feed_url.as_deref(), Some("https://e.com/u.json"));
        assert!(prefs.auto_check);
        assert_eq!(prefs.last_check_epoch, None);
    }

    #[test]
    fn blank_repo_falls_back_to_default() {
        let prefs = Preferences {
            repo: Some("   ".into()),
            ..Preferences::default()
        };
        assert_eq!(prefs.repo_or_default(), DEFAULT_REPO);
    }

    #[test]
    fn source_labels_cover_all_choices() {
        assert_eq!(SourceChoice::Github.label(), "GitHub Releases");
        assert_eq!(SourceChoice::parse("feed"), Some(SourceChoice::Feed));
        assert_eq!(SourceChoice::parse("FEED"), None);
    }

    #[test]
    fn detection_without_bundle_uses_cargo_version() {
        // 测试二进制不在 .app 里 → 没有 bundle 路径，版本回落到 CARGO_PKG_VERSION。
        let config = Config::detect(std::path::PathBuf::from("/tmp/siphon-test"));
        assert!(config.bundle.is_none());
        assert!(!config.current_version.is_empty());
    }
}
