//! 检查与安装的编排：把策略、HTTP、摘要、签名、包校验串成一条可断言的路径。
//!
//! 全部是**同步阻塞**接口：GUI 把它放进后台线程，CLI 直接跑。这样网络超时
//! 与安装步骤的顺序在测试里是确定的，不需要为了可测性引入异步运行时。

use std::path::{Path, PathBuf};

use crate::bundle::{self, BundleError, BundleFacts};
use crate::config::{
    AUTO_CHECK_INTERVAL_SECS, Config, Preferences, SourceChoice, preferences_path,
};
use crate::digest;
use crate::http::{Http, HttpError};
use crate::install;
use crate::signature::{self, Verdict};
use crate::source::{
    self, Origin, ReleaseAsset, TrustedUrl, UpdateInfo, is_valid_sha256, parse_expanded_assets,
    parse_feed, parse_github_atom, parse_github_release, pick_asset, trusted_url,
};
use crate::version::is_newer;

/// 一次检查的结论。**没有布尔式的 `ok`**：`Failed` 与 `UpToDate` 是两件事，
/// 混在一起会让「连不上网」看起来像「已是最新」。
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum CheckOutcome {
    UpToDate { current: String },
    Available(Box<UpdateInfo>),
    Disabled,
    Failed(String),
}

impl CheckOutcome {
    pub fn available(&self) -> Option<&UpdateInfo> {
        match self {
            Self::Available(info) => Some(info),
            _ => None,
        }
    }

    /// 给界面/终端的一行结论。
    pub fn message(&self) -> String {
        match self {
            Self::UpToDate { current } => format!("已是最新版本（{current}）"),
            Self::Available(info) if info.installable() => format!("发现新版本 {}", info.version),
            Self::Available(info) => format!(
                "发现新版本 {}（该版本未提供校验值，只能打开发布页）",
                info.version
            ),
            Self::Disabled => "更新检查已关闭".to_string(),
            Self::Failed(reason) => format!("检查更新失败：{reason}"),
        }
    }
}

/// 安装失败的类别。每一类都对应一句用户能据此行动的话。
#[derive(Debug, thiserror::Error)]
pub enum InstallError {
    #[error("当前程序不在 .app 内，无法自动替换；请从发布页手动下载")]
    NotInstalled,
    #[error("当前平台不支持自动安装：{0}")]
    Unsupported(&'static str),
    #[error("更新包地址无效（要求 HTTPS 公网地址）")]
    UnsafeUrl,
    #[error("更新源缺少有效的 SHA-256 校验值，已取消")]
    MissingDigest,
    #[error("更新包签名校验未通过：{0}")]
    Signature(Verdict),
    #[error("更新包校验失败（SHA-256 不匹配），已取消")]
    DigestMismatch { expected: String, actual: String },
    #[error("下载失败：{0}")]
    Http(#[from] HttpError),
    #[error("{0}")]
    Bundle(#[from] BundleError),
    #[error("读写失败：{0}")]
    Io(#[from] std::io::Error),
}

/// 安装进度。GUI 拿它画进度条，CLI 拿它打百分比。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Stage {
    Downloading,
    Verifying,
    Unpacking,
    Checking,
}

impl Stage {
    pub fn label(self) -> &'static str {
        match self {
            Self::Downloading => "正在下载更新…",
            Self::Verifying => "正在校验更新包…",
            Self::Unpacking => "正在解压更新…",
            Self::Checking => "正在校验新版本…",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Progress {
    pub stage: Stage,
    pub done: u64,
    pub total: Option<u64>,
}

/// 安装已就绪：helper 已启动，调用方应立刻退出进程。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct InstallOutcome {
    pub version: String,
    /// installer 日志路径 —— 安装失败时唯一可查的线索。
    pub log: PathBuf,
}

pub struct Checker {
    config: Config,
    prefs: Preferences,
    prefs_path: PathBuf,
    http: Http,
}

impl Checker {
    pub fn new(config: Config) -> Self {
        let prefs_path = preferences_path(&config.data_dir);
        let prefs = Preferences::load(&prefs_path);
        let http = Http::new(format!(
            "Siphon/{}",
            if config.current_version.is_empty() {
                "0"
            } else {
                config.current_version.as_str()
            }
        ));
        Self {
            config,
            prefs,
            prefs_path,
            http,
        }
    }

    pub fn config(&self) -> &Config {
        &self.config
    }

    pub fn preferences(&self) -> &Preferences {
        &self.prefs
    }

    /// 改更新源并落盘。`feed_url` 为 `Some("")` 表示显式清空（保留「已配置」
    /// 语义，与「从未配置」区分）。
    pub fn set_source(
        &mut self,
        choice: SourceChoice,
        repo: Option<String>,
        feed_url: Option<String>,
    ) -> std::io::Result<()> {
        self.prefs.source = choice;
        self.prefs.repo = repo
            .map(|repo| repo.trim().to_string())
            .filter(|repo| !repo.is_empty());
        self.prefs.feed_url = feed_url;
        self.prefs.save(&self.prefs_path)
    }

    pub fn set_auto_check(&mut self, enabled: bool) -> std::io::Result<()> {
        self.prefs.auto_check = enabled;
        self.prefs.save(&self.prefs_path)
    }

    /// 手动检查：不看限速，一定访问更新源。
    pub fn check(&mut self) -> CheckOutcome {
        let outcome = self.check_inner();
        self.record_check();
        outcome
    }

    /// 启动检查：尊重开关与 6 小时间隔，**先记时间再请求** —— 否则一个挂起
    /// 或报错的更新源会在每次重启时被重新请求一遍。
    pub fn check_on_launch(&mut self) -> Option<CheckOutcome> {
        if !self.prefs.auto_check || self.prefs.source == SourceChoice::Disabled {
            return None;
        }
        let now = epoch_seconds();
        if let Some(last) = self.prefs.last_check_epoch
            && now.saturating_sub(last) < AUTO_CHECK_INTERVAL_SECS
        {
            return None;
        }
        self.prefs.last_check_epoch = Some(now);
        let _ = self.prefs.save(&self.prefs_path);
        Some(self.check_inner())
    }

    fn record_check(&mut self) {
        self.prefs.last_check_epoch = Some(epoch_seconds());
        let _ = self.prefs.save(&self.prefs_path);
    }

    fn check_inner(&mut self) -> CheckOutcome {
        if self.config.current_version.is_empty() {
            return CheckOutcome::Failed("无法确定当前版本".to_string());
        }
        match self.prefs.source {
            SourceChoice::Disabled => CheckOutcome::Disabled,
            SourceChoice::Github => self.check_github(),
            SourceChoice::Feed => self.check_feed(),
        }
    }

    // ---- GitHub ----

    /// Atom 优先：`api.github.com` 的匿名配额是每 IP 每小时 60 次，很容易在
    /// Siphon 自己没发请求的情况下就被同出口的其他流量耗尽。Atom 没有配额。
    fn check_github(&mut self) -> CheckOutcome {
        let repo = self.prefs.repo_or_default();
        if let Some(outcome) = self.check_github_atom(&repo) {
            return outcome;
        }
        self.check_github_rest(&repo)
    }

    /// 返回 `None` 表示「这条路径不可用」，让调用方走 REST。
    fn check_github_atom(&mut self, repo: &str) -> Option<CheckOutcome> {
        let url = trusted_url(&format!("https://github.com/{repo}/releases.atom"))?;
        let (status, body) = self
            .http
            .get_text(&url, "application/atom+xml, application/xml;q=0.9")
            .ok()?;
        if !(200..300).contains(&status) {
            return None;
        }
        let info = parse_github_atom(&body, repo)?;
        Some(self.decide_github(info, repo))
    }

    fn check_github_rest(&mut self, repo: &str) -> CheckOutcome {
        let Some(url) = trusted_url(&format!(
            "https://api.github.com/repos/{repo}/releases/latest"
        )) else {
            return CheckOutcome::Failed("更新源地址无效".to_string());
        };
        let etag = self.prefs.release_etag.clone().unwrap_or_default();
        let mut headers: Vec<(&str, &str)> = vec![("X-GitHub-Api-Version", "2022-11-28")];
        if !etag.is_empty() {
            headers.push(("If-None-Match", &etag));
        }
        match self
            .http
            .get_with(&url, "application/vnd.github+json", &headers)
        {
            Ok((status, new_etag, body)) => {
                if (200..300).contains(&status) {
                    if let Some(new_etag) = new_etag {
                        self.prefs.release_etag = Some(new_etag);
                        let _ = self.prefs.save(&self.prefs_path);
                    }
                    match parse_github_release(&body) {
                        Some(info) => self.decide_github(info, repo),
                        None => CheckOutcome::Failed("GitHub 返回了无法识别的内容".to_string()),
                    }
                } else if status == 304 {
                    // 内容未变，但没缓存上次的解析结果 → 用 Atom 拿到 tag 再比一次。
                    self.check_github_atom(repo).unwrap_or_else(|| {
                        CheckOutcome::Failed("GitHub 无响应（条件请求 304）".to_string())
                    })
                } else if status == 404 {
                    CheckOutcome::Failed("GitHub 上还没有发布版本".to_string())
                } else {
                    CheckOutcome::Failed(format!("GitHub 返回 HTTP {status}"))
                }
            }
            Err(HttpError::Status(403 | 429)) => {
                // 配额耗尽：Atom 是另一条不限额的路径，先试它再报错。
                self.check_github_atom(repo).unwrap_or_else(|| {
                    CheckOutcome::Failed("GitHub API 已限流，且 Atom 不可用".into())
                })
            }
            Err(HttpError::Status(404)) => {
                CheckOutcome::Failed("GitHub 上还没有发布版本".to_string())
            }
            Err(HttpError::Status(code)) => {
                CheckOutcome::Failed(format!("GitHub 返回 HTTP {code}"))
            }
            Err(error) => self
                .check_github_atom(repo)
                .unwrap_or_else(|| CheckOutcome::Failed(error.to_string())),
        }
    }

    /// 比版本；比出更新时再补资产（Atom 不带资产列表）。
    ///
    /// 资产必须通过 `asset_hint` 筛选：同仓库的另一条产品线版本更高，不代表
    /// 本构建有对应的包。没有匹配资产时返回「已是最新」而不是「发现新版本」，
    /// 否则用户点安装只会拿到一次注定失败的下载。
    fn decide_github(&mut self, mut info: UpdateInfo, repo: &str) -> CheckOutcome {
        if !is_newer(&info.version, &self.config.current_version) {
            return self.up_to_date();
        }
        let hint = self.config.asset_hint.clone();
        let lookup = match info.tag.clone() {
            Some(tag) => self.load_github_asset(repo, &tag),
            None => AssetLookup::Unavailable,
        };
        match lookup {
            AssetLookup::Found(asset) => {
                info.url = asset.url;
                info.sha256 = asset.sha256;
            }
            AssetLookup::NoMatch => return self.up_to_date(),
            AssetLookup::Unavailable => {
                // 拿不到资产列表时，只能相信 REST 预选的资产 —— 但它可能属于
                // 另一条产品线，所以用名字再挡一次，退化成「只能打开发布页」。
                if let Some(hint) = hint.as_deref()
                    && !url_matches_hint(&info.url, hint)
                {
                    match info.page_url.clone() {
                        Some(page) => {
                            info.url = page;
                            info.sha256 = None;
                        }
                        None => return self.up_to_date(),
                    }
                }
            }
        }
        CheckOutcome::Available(Box::new(info))
    }

    fn up_to_date(&self) -> CheckOutcome {
        CheckOutcome::UpToDate {
            current: self.config.current_version.clone(),
        }
    }

    /// `releases/expanded_assets/{tag}`：无配额，且每行印着 `sha256:`。
    fn load_github_asset(&mut self, repo: &str, tag: &str) -> AssetLookup {
        let Some(url) = source::expanded_assets_url(tag, repo) else {
            return AssetLookup::Unavailable;
        };
        let Ok((status, body)) = self.http.get_text(&url, "text/html,application/xhtml+xml") else {
            return AssetLookup::Unavailable;
        };
        if !(200..300).contains(&status) {
            return AssetLookup::Unavailable;
        }
        let assets = parse_expanded_assets(&body, tag, repo);
        if assets.is_empty() {
            return AssetLookup::NoMatch;
        }
        match pick_asset(&assets, self.config.asset_hint.as_deref()) {
            Some(asset) => AssetLookup::Found(asset.clone()),
            None => AssetLookup::NoMatch,
        }
    }

    // ---- 自定义 JSON 源 ----

    fn check_feed(&mut self) -> CheckOutcome {
        let raw = self.prefs.feed_url.clone().unwrap_or_default();
        let trimmed = raw.trim();
        if trimmed.is_empty() {
            return CheckOutcome::Failed("未配置更新源".to_string());
        }
        let Some(url) = trusted_url(trimmed) else {
            return CheckOutcome::Failed(
                "更新源必须是 HTTPS 公网地址（不接受本地/内网地址）".into(),
            );
        };
        let (status, body) = match self.http.get_text(&url, "application/json") {
            Ok(result) => result,
            Err(error) => return CheckOutcome::Failed(error.to_string()),
        };
        if !(200..300).contains(&status) {
            return CheckOutcome::Failed(format!("更新源返回 HTTP {status}"));
        }
        let Some(info) = parse_feed(&body) else {
            return CheckOutcome::Failed("更新源返回了无法识别的内容".to_string());
        };
        if !is_valid_sha256(info.sha256.as_deref()) {
            return CheckOutcome::Failed("更新源缺少有效的 SHA-256 校验值，已拒绝更新".into());
        }
        // 有内置公钥时，没有签名的源不可用：在检查阶段就拒绝，避免下载几十 MB
        // 之后才发现装不了。
        if self.config.public_key.is_some() && info.signature.is_none() {
            return CheckOutcome::Failed("更新源缺少签名，已拒绝更新".to_string());
        }
        if trusted_url(&info.url).is_none() {
            return CheckOutcome::Failed("更新包地址必须是 HTTPS 公网地址".to_string());
        }
        if is_newer(&info.version, &self.config.current_version) {
            CheckOutcome::Available(Box::new(info))
        } else {
            CheckOutcome::UpToDate {
                current: self.config.current_version.clone(),
            }
        }
    }

    // ---- 安装 ----

    /// 下载 → [`Self::prepare`] → 启动替换 helper。
    ///
    /// 返回成功后调用方**必须退出进程**：helper 在等这个 PID 消失才动手。
    pub fn install(
        &mut self,
        info: &UpdateInfo,
        progress: &mut dyn FnMut(Progress),
    ) -> Result<InstallOutcome, InstallError> {
        #[cfg(not(target_os = "macos"))]
        {
            return Err(InstallError::Unsupported(
                "自动替换应用包目前只实现了 macOS（.app / zip / dmg）",
            ));
        }
        #[cfg(target_os = "macos")]
        {
            let Some(url) = trusted_url(&info.url) else {
                return Err(InstallError::UnsafeUrl);
            };
            // 需要签名却拿不到公钥/签名时，在下载前就拒绝，省几十 MB 流量。
            self.reject_unusable_signature(info)?;

            let work = self.work_dir(&info.version);
            let _ = std::fs::remove_dir_all(&work);
            std::fs::create_dir_all(&work)?;
            let package = work.join(format!("update.{}", package_extension(&url)));

            progress(Progress {
                stage: Stage::Downloading,
                done: 0,
                total: None,
            });
            let downloaded = self.http.download(&url, &package, |done, total| {
                progress(Progress {
                    stage: Stage::Downloading,
                    done,
                    total,
                })
            })?;
            // 下载阶段已经算过摘要；文件不再重读一遍。
            let staged =
                self.prepare_with_digest(&package, info, Some(&downloaded.sha256), progress)?;
            self.launch(staged)
        }
    }

    /// 从**已经在磁盘上**的包完成校验、解包与暂存（不发网络请求）。
    ///
    /// 与 [`Self::install`] 分开是为了可测：下载需要 HTTPS 公网地址，而这里
    /// 的全部危险动作（摘要比对、验签、解包、替换对象校验）都能用本地包验证。
    pub fn prepare(
        &mut self,
        package: &Path,
        info: &UpdateInfo,
        progress: &mut dyn FnMut(Progress),
    ) -> Result<StagedArtifact, InstallError> {
        self.reject_unusable_signature(info)?;
        self.prepare_with_digest(package, info, None, progress)
    }

    /// `known_digest` 是下载时边写边算的结果；给出它就不再重读文件。
    fn prepare_with_digest(
        &mut self,
        package: &Path,
        info: &UpdateInfo,
        known_digest: Option<&str>,
        progress: &mut dyn FnMut(Progress),
    ) -> Result<StagedArtifact, InstallError> {
        #[cfg(not(target_os = "macos"))]
        {
            let _ = (package, info, known_digest, progress);
            return Err(InstallError::Unsupported(
                "自动替换应用包目前只实现了 macOS（.app / zip / dmg）",
            ));
        }
        #[cfg(target_os = "macos")]
        {
            let Some(current_app) = self.config.bundle.clone() else {
                return Err(InstallError::NotInstalled);
            };
            let Some(expected) = source::normalize_sha256(info.sha256.as_deref()) else {
                return Err(InstallError::MissingDigest);
            };

            progress(Progress {
                stage: Stage::Verifying,
                done: 0,
                total: None,
            });
            let actual = match known_digest {
                Some(digest) => digest.to_ascii_lowercase(),
                None => digest::of_file(package)?,
            };
            if actual != expected {
                return Err(InstallError::DigestMismatch { expected, actual });
            }

            let verdict = match info.signed_payload() {
                Some(payload) => signature::verify(
                    info.signature.as_deref(),
                    &payload,
                    self.config.public_key.as_ref(),
                ),
                None => Verdict::Invalid,
            };
            match verdict {
                Verdict::Valid => {}
                // GitHub 来源的信任锚是「资产摘要 + 暂存包代码签名」，签名不是必需。
                Verdict::Missing if info.origin == Origin::Github => {}
                other => return Err(InstallError::Signature(other)),
            }

            progress(Progress {
                stage: Stage::Unpacking,
                done: 0,
                total: None,
            });
            let unpacked = bundle::unpack(package, &self.work_dir(&info.version).join("unpacked"))?;
            let staged = install::staging_dir(&self.config.data_dir)
                .join(format!("Siphon-{}.app", info.version));
            let _ = std::fs::remove_dir_all(&staged);
            copy_bundle(&unpacked, &staged)?;

            progress(Progress {
                stage: Stage::Checking,
                done: 0,
                total: None,
            });
            let installed = bundle::read_facts(&current_app)?;
            bundle::verify_staged(&staged, &installed)?;
            Ok(StagedArtifact {
                app: staged,
                version: info.version.clone(),
            })
        }
    }

    /// 启动 helper。`staged` 已通过全部校验，此后才允许动当前应用。
    pub fn launch(&self, staged: StagedArtifact) -> Result<InstallOutcome, InstallError> {
        #[cfg(not(target_os = "macos"))]
        {
            let _ = staged;
            return Err(InstallError::Unsupported(
                "自动替换应用包目前只实现了 macOS（.app / zip / dmg）",
            ));
        }
        #[cfg(target_os = "macos")]
        {
            let Some(current_app) = self.config.bundle.clone() else {
                return Err(InstallError::NotInstalled);
            };
            let log = install::launch_installer(&current_app, &staged.app, &self.config.data_dir)?;
            Ok(InstallOutcome {
                version: staged.version,
                log,
            })
        }
    }

    /// 自定义源必须有签名，且本构建必须有公钥。
    fn reject_unusable_signature(&self, info: &UpdateInfo) -> Result<(), InstallError> {
        if info.origin != Origin::Feed {
            return Ok(());
        }
        if self.config.public_key.is_none() {
            return Err(InstallError::Signature(Verdict::Unavailable));
        }
        if info.signature.is_none() {
            return Err(InstallError::Signature(Verdict::Missing));
        }
        Ok(())
    }

    fn work_dir(&self, version: &str) -> PathBuf {
        install::staging_dir(&self.config.data_dir).join(format!("work-{version}"))
    }
}

/// 已校验并暂存的新应用包。拿到它就说明所有信任检查都过了。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct StagedArtifact {
    pub app: PathBuf,
    pub version: String,
}

/// 资产列表查询的三种结果 —— 「没查到」与「查到了但没有适用的包」必须分开：
/// 前者可以退化成「打开发布页」，后者只能算「没有本构建的更新」。
enum AssetLookup {
    Found(ReleaseAsset),
    NoMatch,
    Unavailable,
}

/// URL 的文件名部分是否带某个标记。仅用于「拿不到资产列表时」的最后一道筛选。
fn url_matches_hint(url: &str, hint: &str) -> bool {
    let path = url.split(['?', '#']).next().unwrap_or(url);
    let name = path.rsplit('/').next().unwrap_or(path).to_ascii_lowercase();
    name.contains(&hint.to_ascii_lowercase())
}

/// `.zip` 与 `.dmg` 两种包；URL 自己没给扩展名时按 zip 处理。
fn package_extension(url: &TrustedUrl) -> &'static str {
    let path = url.raw.split(['?', '#']).next().unwrap_or(&url.raw);
    if path.to_ascii_lowercase().ends_with(".dmg") {
        "dmg"
    } else {
        "zip"
    }
}

/// `ditto` 保留签名与扩展属性；`std::fs` 的递归复制不保证。
fn copy_bundle(from: &Path, to: &Path) -> Result<(), BundleError> {
    let status = std::process::Command::new("/usr/bin/ditto")
        .arg(from)
        .arg(to)
        .status()?;
    if status.success() {
        Ok(())
    } else {
        Err(BundleError::Unpack(format!("复制 {} 失败", from.display())))
    }
}

fn epoch_seconds() -> u64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|duration| duration.as_secs())
        .unwrap_or(0)
}

/// 供界面展示：暂存包的身份校验结果（用在安装前的预检/详情）。
pub fn staged_identity(app: &Path) -> Result<BundleFacts, BundleError> {
    bundle::read_facts(app)
}

/// 供界面展示：某个包的摘要（安装前预览用）。
pub fn package_digest(path: &Path) -> std::io::Result<String> {
    digest::of_file(path)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn info(version: &str, sha: Option<String>) -> UpdateInfo {
        UpdateInfo {
            version: version.into(),
            url: "https://example.com/a.zip".into(),
            sha256: sha,
            notes: None,
            signature: None,
            page_url: None,
            tag: None,
            origin: Origin::Feed,
        }
    }

    #[test]
    fn failure_is_not_reported_as_up_to_date() {
        let failed = CheckOutcome::Failed("断网".into());
        assert!(!failed.message().contains("已是最新"));
        assert!(failed.available().is_none());
        assert_eq!(CheckOutcome::Disabled.message(), "更新检查已关闭");
    }

    #[test]
    fn message_distinguishes_installable_from_page_only() {
        let sha = Some("a".repeat(64));
        assert!(
            CheckOutcome::Available(Box::new(info("0.2.0", sha)))
                .message()
                .contains("发现新版本 0.2.0")
        );
        let page_only = CheckOutcome::Available(Box::new(info("0.3.0", None)));
        assert!(page_only.message().contains("只能打开发布页"));
    }

    #[test]
    fn package_extension_prefers_dmg_and_defaults_to_zip() {
        assert_eq!(
            package_extension(&trusted_url("https://e.com/a.dmg").unwrap()),
            "dmg"
        );
        assert_eq!(
            package_extension(&trusted_url("https://e.com/a.dmg?x=1").unwrap()),
            "dmg"
        );
        assert_eq!(
            package_extension(&trusted_url("https://e.com/a.zip").unwrap()),
            "zip"
        );
        assert_eq!(
            package_extension(&trusted_url("https://e.com/download").unwrap()),
            "zip"
        );
    }

    /// `install()` 在非 macOS 上直接回 `Unsupported`（自动替换应用包只实现了 macOS），
    /// 这条用例验证的是 macOS 上的「下载前就拒绝」。
    #[test]
    #[cfg(target_os = "macos")]
    fn install_refuses_feed_without_key_before_downloading() {
        let dir = tempfile::tempdir().unwrap();
        let config = Config {
            current_version: "0.1.0".into(),
            bundle: None,
            data_dir: dir.path().to_path_buf(),
            public_key: None,
            asset_hint: None,
        };
        let mut checker = Checker::new(config);
        let mut calls = 0;
        let error = checker
            .install(&info("0.2.0", Some("a".repeat(64))), &mut |_| calls += 1)
            .unwrap_err();
        // 自定义源 + 无内置公钥 → 直接禁用自动安装；这条用例确认的是
        // 「下载之前就拒绝」，而不是先拉几十 MB 再报错。
        assert!(matches!(
            error,
            InstallError::Signature(Verdict::Unavailable)
        ));
        assert_eq!(calls, 0);

        // 有公钥但源没签名：同样是下载前拒绝。
        let config = Config {
            current_version: "0.1.0".into(),
            bundle: None,
            data_dir: dir.path().to_path_buf(),
            public_key: crate::config::baked_public_key(),
            asset_hint: None,
        };
        let mut checker = Checker::new(config);
        let error = checker
            .install(&info("0.2.0", Some("a".repeat(64))), &mut |_| calls += 1)
            .unwrap_err();
        assert!(matches!(error, InstallError::Signature(Verdict::Missing)));
        assert_eq!(calls, 0);
    }

    #[test]
    fn preferences_round_trip_through_checker() {
        let dir = tempfile::tempdir().unwrap();
        let config = Config {
            current_version: "0.1.0".into(),
            bundle: None,
            data_dir: dir.path().to_path_buf(),
            public_key: None,
            asset_hint: None,
        };
        let mut checker = Checker::new(config);
        checker
            .set_source(
                SourceChoice::Feed,
                Some(" me/fork ".into()),
                Some("https://e.com/u.json".into()),
            )
            .unwrap();
        assert_eq!(checker.preferences().repo.as_deref(), Some("me/fork"));
        let reloaded = Preferences::load(&preferences_path(dir.path()));
        assert_eq!(reloaded.source, SourceChoice::Feed);
        assert_eq!(reloaded.feed_url.as_deref(), Some("https://e.com/u.json"));
    }

    #[test]
    fn url_hint_only_looks_at_the_file_name() {
        assert!(url_matches_hint(
            "https://github.com/XINKEJU/Siphon/releases/download/v0.1.0/Siphon-Rust-0.1.0.zip",
            "rust"
        ));
        // 同一个仓库里 Swift 版的包不能被当成 Rust 版的更新。
        assert!(!url_matches_hint(
            "https://github.com/XINKEJU/Siphon/releases/download/v0.6.4/Siphon-0.6.4.zip",
            "rust"
        ));
        // 发布页地址不是包，不能因为路径里提到 else 就通过。
        assert!(!url_matches_hint(
            "https://github.com/XINKEJU/Siphon/releases/tag/v0.6.4",
            "rust"
        ));
        // 查询串不算文件名。
        assert!(!url_matches_hint("https://x/a.zip?tag=rust", "rust"));
        assert!(!url_matches_hint("https://x/", "rust"));
    }

    #[test]
    fn disabled_source_never_hits_the_network() {
        let dir = tempfile::tempdir().unwrap();
        let config = Config {
            current_version: "0.1.0".into(),
            bundle: None,
            data_dir: dir.path().to_path_buf(),
            public_key: None,
            asset_hint: None,
        };
        let mut checker = Checker::new(config);
        checker
            .set_source(SourceChoice::Disabled, None, None)
            .unwrap();
        assert_eq!(checker.check(), CheckOutcome::Disabled);
        assert!(checker.check_on_launch().is_none());
    }

    #[test]
    fn launch_check_is_rate_limited_after_first_run() {
        let dir = tempfile::tempdir().unwrap();
        let config = Config {
            current_version: "0.1.0".into(),
            bundle: None,
            data_dir: dir.path().to_path_buf(),
            public_key: None,
            asset_hint: None,
        };
        let mut checker = Checker::new(config);
        // 关掉网络路径影响：指向一个必然失败的源，只看「是否发生第二次检查」。
        checker
            .set_source(
                SourceChoice::Feed,
                None,
                Some("https://example.com/u.json".into()),
            )
            .unwrap();
        assert!(checker.check_on_launch().is_some());
        // 刚检查过 → 6 小时内不再检查，也不访问网络。
        assert!(checker.check_on_launch().is_none());
    }

    #[test]
    fn http_source_is_rejected_before_any_request() {
        let dir = tempfile::tempdir().unwrap();
        let config = Config {
            current_version: "0.1.0".into(),
            bundle: None,
            data_dir: dir.path().to_path_buf(),
            public_key: None,
            asset_hint: None,
        };
        let mut checker = Checker::new(config);
        checker
            .set_source(
                SourceChoice::Feed,
                None,
                Some("http://127.0.0.1:9/u.json".into()),
            )
            .unwrap();
        let outcome = checker.check();
        assert!(
            matches!(&outcome, CheckOutcome::Failed(reason) if reason.contains("HTTPS")),
            "{outcome:?}"
        );
    }

    // ---- 安装路径：用本地包走完除下载外的全部步骤 ----

    #[cfg(target_os = "macos")]
    fn write_signed_app(app: &Path, id: &str, exe: &str, version: &str) {
        std::fs::create_dir_all(app.join("Contents/MacOS")).unwrap();
        std::fs::write(
            app.join("Contents/Info.plist"),
            format!(
                r#"<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict>
<key>CFBundleIdentifier</key><string>{id}</string>
<key>CFBundleExecutable</key><string>{exe}</string>
<key>CFBundleShortVersionString</key><string>{version}</string>
</dict></plist>"#
            ),
        )
        .unwrap();
        let binary = app.join("Contents/MacOS").join(exe);
        std::fs::write(&binary, b"#!/bin/sh\nexit 0\n").unwrap();
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(&binary, std::fs::Permissions::from_mode(0o755)).unwrap();
        let status = std::process::Command::new("/usr/bin/codesign")
            .args(["--force", "--sign", "-"])
            .arg(app)
            .status()
            .unwrap();
        assert!(status.success(), "adhoc 签名失败");
    }

    #[cfg(target_os = "macos")]
    fn zip_app(zip: PathBuf, app: &Path) -> PathBuf {
        let status = std::process::Command::new("/usr/bin/ditto")
            .args(["-c", "-k", "--keepParent"])
            .arg(app)
            .arg(&zip)
            .status()
            .unwrap();
        assert!(status.success());
        zip
    }

    #[cfg(target_os = "macos")]
    fn installable(dir: &Path, version: &str) -> (Checker, UpdateInfo, PathBuf) {
        let installed = dir.join("Installed.app");
        write_signed_app(&installed, "com.xinkeju.siphon.rust", "Siphon", "0.1.0");
        let incoming = dir.join("Incoming.app");
        write_signed_app(&incoming, "com.xinkeju.siphon.rust", "Siphon", version);
        let zip = zip_app(dir.join("update.zip"), &incoming);
        let sha = digest::of_file(&zip).unwrap();
        let info = UpdateInfo {
            version: version.into(),
            url: "https://github.com/XINKEJU/Siphon/releases/download/v/update.zip".into(),
            sha256: Some(sha),
            notes: None,
            signature: None,
            page_url: None,
            tag: None,
            origin: Origin::Github,
        };
        let config = Config {
            current_version: "0.1.0".into(),
            bundle: Some(installed),
            data_dir: dir.join("data"),
            public_key: crate::config::baked_public_key(),
            asset_hint: None,
        };
        (Checker::new(config), info, zip)
    }

    #[cfg(target_os = "macos")]
    #[test]
    fn prepare_stages_a_verified_bundle() {
        let dir = tempfile::tempdir().unwrap();
        let (mut checker, info, zip) = installable(dir.path(), "0.2.0");
        let mut stages = Vec::new();
        let staged = checker
            .prepare(&zip, &info, &mut |progress| stages.push(progress.stage))
            .expect("同身份 adhoc 包应通过");
        assert_eq!(staged.version, "0.2.0");
        assert!(staged.app.exists());
        let facts = bundle::read_facts(&staged.app).unwrap();
        assert_eq!(facts.version, "0.2.0");
        // 进度必须如实报告「校验 → 解包 → 校验」三段。
        assert!(stages.contains(&Stage::Verifying));
        assert!(stages.contains(&Stage::Unpacking));
        assert!(stages.contains(&Stage::Checking));
    }

    #[cfg(target_os = "macos")]
    #[test]
    fn prepare_rejects_digest_mismatch() {
        let dir = tempfile::tempdir().unwrap();
        let (mut checker, mut info, zip) = installable(dir.path(), "0.2.0");
        info.sha256 = Some("c".repeat(64));
        let error = checker.prepare(&zip, &info, &mut |_| {}).unwrap_err();
        assert!(matches!(error, InstallError::DigestMismatch { .. }));
        // 失败不留下暂存包。
        assert!(
            !install::staging_dir(&checker.config.data_dir)
                .join("Siphon-0.2.0.app")
                .exists()
        );
    }

    #[cfg(target_os = "macos")]
    #[test]
    fn prepare_rejects_a_different_bundle_identity() {
        let dir = tempfile::tempdir().unwrap();
        let (mut checker, mut info, _) = installable(dir.path(), "0.2.0");
        // 换一个 bundle id 的包，并把摘要改成它的真值 —— 摘要正确也不能装。
        let impostor = dir.path().join("Impostor.app");
        write_signed_app(&impostor, "com.evil.app", "Siphon", "9.9.9");
        let zip = zip_app(dir.path().join("impostor.zip"), &impostor);
        info.sha256 = Some(digest::of_file(&zip).unwrap());
        let error = checker.prepare(&zip, &info, &mut |_| {}).unwrap_err();
        assert!(
            matches!(
                error,
                InstallError::Bundle(BundleError::IdentifierMismatch { .. })
            ),
            "{error:?}"
        );
    }

    #[cfg(target_os = "macos")]
    #[test]
    fn feed_install_requires_a_signature() {
        let dir = tempfile::tempdir().unwrap();
        let (mut checker, mut info, zip) = installable(dir.path(), "0.2.0");
        info.origin = Origin::Feed;
        // 有公钥但源没签名 → 拒绝；源"看起来是自家人"不能代替签名。
        let error = checker.prepare(&zip, &info, &mut |_| {}).unwrap_err();
        assert!(
            matches!(error, InstallError::Signature(Verdict::Missing)),
            "{error:?}"
        );
    }
}
