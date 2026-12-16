//! 设置落盘：`/config` 写下的值重启后仍然生效。
//!
//! # 为什么需要
//!
//! 下载目录、全局并发、限速、乌龟开关原本只活在 [`DownloadManager`] 的内存里，
//! 进程一退就退回默认值 —— 用户在设置页改完，重启后发现「设置没保存」。
//! `tasks.json` 只存任务行，不存设置，所以这里单独一个 `config.json`，与
//! `tasks.json` / `automation-idempotency.json` 同级。
//!
//! # 两条纪律
//!
//! 1. **读要容错**：文件不存在、被手改坏、JSON 损坏都当作「没有设置」。
//!    一份坏配置不该阻止程序启动 —— 设置丢了只是回到默认值，程序起不来是事故。
//! 2. **写要原子**：临时文件 + rename。进程被强杀时最多留下一个 `.tmp`，
//!    下次启动仍读得到上一份完整 JSON，不会把设置读成半截。
//!
//! # 谁写、谁读
//!
//! 写：控制面（[`crate::control_backend::ControlFace::set_config`]）在每次改完
//! 配置后落一份当前快照。读：启动方（`siphon-app` 的 `open_manager`）在打开
//! 管理器之后套回去 —— 命令行显式给的落点优先于落盘值，所以 `apply` 留了
//! `keep_download_dir` 这个开关。

use std::path::{Path, PathBuf};
use std::sync::Arc;

use serde::{Deserialize, Serialize};

use crate::manager::DownloadManager;

/// 落盘的一份设置。
///
/// 限速用数字（字节/秒）而不是 `ConfigView` 里的文本：文件是给机器读的，
/// `"1M"` 这类写法留给用户输入框，落到磁盘上再解析一次只会多一个出错面。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct PersistedSettings {
    pub download_directory: String,
    pub global_concurrent: usize,
    /// 手动全局限速；`null` = 不限速。
    pub speed_limit: Option<i64>,
    /// 乌龟模式限速；`null` = 没开。
    pub turtle_limit: Option<i64>,
    /// 「只在用电脑时限速」：用户离开时不限速。
    pub only_when_active: bool,
    /// 「保存与分类」：新任务按分类落到子目录。
    #[serde(default)]
    pub auto_categorize: bool,
    /// 分类 key → 子目录名（空串 = 根目录）。空表 = 用内置目录名。
    #[serde(default)]
    pub category_folders: std::collections::BTreeMap<String, String>,
    /// 队列定义（并发/优先级/串行/限速/启用）。空数组 = 没存过，沿用默认队列。
    #[serde(default)]
    pub queues: Vec<siphon_core::scheduler::QueueSpec>,
    /// IPFS / IPNS 网关。空串 = 用内置默认（`https://ipfs.io`）。
    #[serde(default)]
    pub ipfs_gateway: String,
    /// S3 兼容存储的连接配置。`None` = 没配过，`s3://` 链接会如实报「凭据未配置」。
    ///
    /// Secret Key **不在这里**：它在 [`crate::credentials`] 的 0600 文件里。
    #[serde(default)]
    pub s3: Option<PersistedS3>,
    /// 手动代理。`None` = 用户没在设置里配过，启动时沿用环境变量 / 系统发现。
    ///
    /// 代理密码同样不在这个文件里，见 [`crate::credentials::Credentials::proxy_password`]。
    #[serde(default)]
    pub proxy: Option<PersistedProxy>,
    /// 站点规则（Referer / UA / 自定义头 / 文件名前后缀）。空数组 = 没配过。
    #[serde(default)]
    pub site_rules: Vec<siphon_protocols::site_rules::SiteRule>,
}

/// `config.json` 里的 S3 连接配置（端点/区域/Access Key，**不含** Secret Key）。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct PersistedS3 {
    pub endpoint: String,
    pub region: String,
    pub access_key: String,
    /// `true`（默认）走 https。
    pub use_https: bool,
}

impl PersistedS3 {
    fn from_config(config: &siphon_protocols::s3::Config) -> Self {
        Self {
            endpoint: config.endpoint.clone(),
            region: config.region.clone(),
            access_key: config.access_key.clone(),
            use_https: config.use_https,
        }
    }

    /// 与内置默认一致且没有 Access Key：这种「从没配过」的状态不写进文件。
    fn is_default(&self, config: &siphon_protocols::s3::Config) -> bool {
        self.access_key.trim().is_empty()
            && self.endpoint == config.endpoint
            && self.region == config.region
            && self.use_https
    }
}

/// `config.json` 里的代理配置（**不含**密码）。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct PersistedProxy {
    /// `off` / `manual` / `system`。
    pub mode: String,
    /// `http` / `https` / `socks5`（`manual` 模式才有意义）。
    pub kind: String,
    pub host: String,
    pub port: u16,
    pub username: String,
    pub no_proxy: String,
}

impl Default for PersistedProxy {
    fn default() -> Self {
        Self {
            mode: "off".into(),
            kind: "http".into(),
            host: String::new(),
            port: 0,
            username: String::new(),
            no_proxy: String::new(),
        }
    }
}

/// 设置文件在任务库目录里的位置。
pub fn path_in(directory: &Path) -> PathBuf {
    directory.join("config.json")
}

/// 读设置。文件不存在、读失败、JSON 损坏都回 `None`（= 用默认值）。
pub fn load(path: &Path) -> Option<PersistedSettings> {
    let bytes = std::fs::read(path).ok()?;
    serde_json::from_slice::<PersistedSettings>(&bytes).ok()
}

/// 写设置。临时文件与目标同目录，rename 在同一文件系统内是原子的。
///
/// 权限 **0600**：第 12 轮起站点规则的自定义头（`extraHeaders`）落在这个文件里，
/// 用户写进来的值可能是防盗链 Cookie / Bearer token。0644 会让本机其他用户读到，
/// 与 `credentials.json` 守秘密的口径不一致，因此这里一并对齐到 0600。
/// 同时拒符号链接：不跟随别人的链接写到别处。
pub fn save(path: &Path, settings: &PersistedSettings) -> std::io::Result<()> {
    if let Ok(meta) = std::fs::symlink_metadata(path)
        && meta.file_type().is_symlink()
    {
        return Err(std::io::Error::new(
            std::io::ErrorKind::InvalidInput,
            "配置文件是符号链接，拒绝覆盖",
        ));
    }
    let bytes = serde_json::to_vec_pretty(settings).map_err(std::io::Error::other)?;
    let tmp = path.with_extension("json.tmp");
    let mut options = std::fs::OpenOptions::new();
    options.write(true).create(true).truncate(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.mode(0o600);
    }
    let mut file = options.open(&tmp)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        // 已存在的 `.tmp` 可能带着旧权限：mode() 只对新建文件生效。
        std::fs::set_permissions(&tmp, std::fs::Permissions::from_mode(0o600))?;
    }
    use std::io::Write as _;
    file.write_all(&bytes)?;
    file.sync_all()?;
    drop(file);
    std::fs::rename(&tmp, path)
}

impl PersistedSettings {
    /// 管理器当前的设置快照（落盘用）。
    pub fn snapshot(manager: &DownloadManager) -> Self {
        let protocol = manager.protocol_settings();
        Self {
            download_directory: manager.download_dir().to_string_lossy().into_owned(),
            global_concurrent: manager.global_concurrent(),
            speed_limit: manager.global_limit(),
            turtle_limit: manager.turtle_limit(),
            only_when_active: manager.only_when_active(),
            auto_categorize: manager.auto_categorize(),
            category_folders: manager.category_folders(),
            queues: manager.queues().1,
            // 默认网关不写进文件：空串就是默认，写死一遍反而会在默认值变化后
            // 变成一份过时的覆盖值。
            ipfs_gateway: {
                let gateway = protocol.ipfs_gateway.trim().to_string();
                if gateway == siphon_protocols::Settings::default().ipfs_gateway {
                    String::new()
                } else {
                    gateway
                }
            },
            s3: {
                let persisted = PersistedS3::from_config(&protocol.s3);
                if persisted.is_default(&siphon_protocols::s3::Config::default()) {
                    None
                } else {
                    Some(persisted)
                }
            },
            // 环境变量发现的代理不算「用户配过」：写进文件会让之后改环境变量
            // 再也起不到作用。只有走过设置页写入的才落盘。
            proxy: manager
                .proxy_settings()
                .filter(|_| manager.proxy_configured())
                .map(|proxy| PersistedProxy {
                    mode: if proxy.manual.as_ref().is_some_and(|p| p.is_valid()) {
                        "manual".into()
                    } else if proxy.use_system {
                        "system".into()
                    } else {
                        "off".into()
                    },
                    kind: proxy
                        .manual
                        .as_ref()
                        .map(|p| p.kind.scheme().to_string())
                        .unwrap_or_else(|| "http".into()),
                    host: proxy
                        .manual
                        .as_ref()
                        .map(|p| p.host.clone())
                        .unwrap_or_default(),
                    port: proxy.manual.as_ref().map(|p| p.port).unwrap_or(0),
                    username: proxy
                        .manual
                        .as_ref()
                        .map(|p| p.username.clone())
                        .unwrap_or_default(),
                    no_proxy: proxy.no_proxy.clone(),
                }),
            site_rules: manager.site_rules().to_vec(),
        }
    }

    /// 把落盘的设置套回管理器，返回必须告诉用户的注意事项。
    ///
    /// `keep_download_dir` 为真时不动下载目录：命令行显式给了 `--download-dir`
    /// 就该压过落盘值，否则用户「这次临时换个目录」会顺手把默认目录改掉。
    ///
    /// 落盘目录已不存在时**不**报错退出，而是沿用默认目录并说明 —— 用户删掉
    /// 了一个旧目录，不该导致下载器起不来。
    ///
    /// `credentials` 是 [`crate::credentials`] 里读到的秘密：S3 Secret Key 与代理
    /// 密码不在 `config.json` 里，要在这里合进来才算完整的一份配置。
    pub fn apply(
        &self,
        manager: &Arc<DownloadManager>,
        keep_download_dir: bool,
        credentials: &crate::credentials::Credentials,
    ) -> Vec<String> {
        let mut notices = Vec::new();
        if !keep_download_dir
            && !self.download_directory.trim().is_empty()
            && let Err(error) = manager.set_download_dir(PathBuf::from(&self.download_directory))
        {
            notices.push(format!(
                "上次的下载目录 {} 已不可用（{error}），沿用 {}",
                self.download_directory,
                manager.download_dir().display()
            ));
        }
        // 0 不是合法并发（`set_global_concurrent` 会抬到 1），多半是手改坏的，
        // 直接跳过而不是悄悄把并发改成 1。
        if self.global_concurrent > 0 {
            manager.set_global_concurrent(self.global_concurrent);
        }
        manager.set_global_limit(self.speed_limit);
        manager.set_turtle_limit(self.turtle_limit);
        manager.set_only_when_active(self.only_when_active);
        manager.set_auto_categorize(self.auto_categorize);
        manager.set_category_folders(self.category_folders.clone());
        manager.replace_site_rules(self.site_rules.clone());
        // 站点登录凭据从 0600 凭据文件恢复（不进 config.json）。
        manager.replace_site_logins(credentials.site_logins.clone());
        // 队列在启动时先建了一个默认 `main`；有落盘值时整表替换。
        let dropped = manager.restore_queues(self.queues.clone());
        if !dropped.is_empty() {
            notices.push(format!(
                "{} 个队列名无效或重复（{}），已跳过",
                dropped.len(),
                dropped.join("、")
            ));
        }
        notices.extend(self.apply_protocol(manager, credentials));
        notices
    }

    /// 协议网关（IPFS / S3）与代理。秘密来自 `credentials`。
    fn apply_protocol(
        &self,
        manager: &Arc<DownloadManager>,
        credentials: &crate::credentials::Credentials,
    ) -> Vec<String> {
        let mut notices = Vec::new();
        let gateway = self.ipfs_gateway.trim();
        let s3 = self.s3.clone();
        let secret = credentials.s3_secret_key.trim().to_string();
        manager.update_protocol_settings(|settings| {
            if !gateway.is_empty() {
                settings.ipfs_gateway = gateway.to_string();
            }
            if let Some(saved) = &s3 {
                // 端点/区域为空说明是手改坏的文件：保留内置默认值，不把空串
                // 交给签名器（那会得到 `https:///bucket/...` 这种 URL）。
                if !saved.endpoint.trim().is_empty() {
                    settings.s3.endpoint = saved.endpoint.trim().to_string();
                }
                if !saved.region.trim().is_empty() {
                    settings.s3.region = saved.region.trim().to_string();
                }
                settings.s3.access_key = saved.access_key.trim().to_string();
                settings.s3.use_https = saved.use_https;
                settings.s3.secret_key = secret.clone();
            }
        });
        if let Some(saved) = &s3
            && !saved.access_key.trim().is_empty()
            && credentials.s3_secret_key.trim().is_empty()
        {
            notices.push("S3 Access Key 已恢复，但 Secret Key 不在本机（凭据文件缺失或被删），s3:// 链接会失败".to_string());
        }

        if let Some(saved) = &self.proxy {
            let (settings, note) = self.build_proxy(saved, credentials);
            manager.set_proxy_settings(settings);
            manager.mark_proxy_configured();
            notices.extend(note);
        }
        notices
    }

    /// 把落盘的代理配置还原成 [`ProxySettings`]。
    ///
    /// `system` 模式在这里才真的去读系统代理（`scutil` / 注册表）：那可能起子
    /// 进程，只在用户显式选了这个模式时做。
    fn build_proxy(
        &self,
        saved: &PersistedProxy,
        credentials: &crate::credentials::Credentials,
    ) -> (siphon_protocols::proxy::ProxySettings, Option<String>) {
        use siphon_protocols::proxy::{ManualProxy, ProxyKind, ProxySettings};
        let mut settings = ProxySettings {
            no_proxy: saved.no_proxy.trim().to_string(),
            ..ProxySettings::default()
        };
        match saved.mode.trim() {
            "manual" => {
                let proxy = ManualProxy::new(
                    ProxyKind::parse(&saved.kind).unwrap_or(ProxyKind::Http),
                    saved.host.trim(),
                    saved.port,
                )
                .with_auth(saved.username.trim(), &credentials.proxy_password);
                if proxy.is_valid() {
                    settings.manual = Some(proxy);
                    (settings, None)
                } else {
                    (
                        settings,
                        Some(format!(
                            "上次的代理 {}:{} 不是有效的地址（主机为空或端口为 0），本次直连",
                            saved.host, saved.port
                        )),
                    )
                }
            }
            "system" => {
                let discovered = crate::proxy::ProxyRouter::discover(true).settings();
                settings.use_system = true;
                settings.system_proxy = discovered.system_proxy;
                settings.pac_url = discovered.pac_url;
                if settings.pac_unevaluated() {
                    (
                        settings,
                        Some("系统只配置了 PAC 脚本，本实现不求值 JS，代理不会生效".to_string()),
                    )
                } else {
                    (settings, None)
                }
            }
            _ => (settings, None),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn test_path(name: &str) -> PathBuf {
        std::env::temp_dir().join(format!(
            "siphon-settings-{}-{name}.json",
            std::process::id()
        ))
    }

    #[test]
    fn round_trips_through_disk() {
        let path = test_path("round-trip");
        let settings = PersistedSettings {
            download_directory: "/tmp/dl".into(),
            global_concurrent: 7,
            speed_limit: Some(2048),
            turtle_limit: None,
            only_when_active: true,
            auto_categorize: true,
            category_folders: [("video".to_string(), "Movies".to_string())]
                .into_iter()
                .collect(),
            queues: vec![siphon_core::scheduler::QueueSpec {
                name: "bt".into(),
                priority: 1,
                max_concurrent: 3,
                sequential: true,
                speed_limit: 0,
                active: false,
            }],
            ..Default::default()
        };
        save(&path, &settings).expect("应能落盘");
        assert_eq!(load(&path), Some(settings));
        let _ = std::fs::remove_file(&path);
    }

    #[test]
    fn missing_or_corrupt_file_means_no_settings() {
        let path = test_path("corrupt");
        let _ = std::fs::remove_file(&path);
        assert!(load(&path).is_none(), "文件不存在应当是「没有设置」");

        std::fs::write(&path, b"{ not json").unwrap();
        assert!(load(&path).is_none(), "损坏的 JSON 不得让启动失败");
        let _ = std::fs::remove_file(&path);
    }

    #[test]
    fn unknown_and_missing_fields_fall_back_to_defaults() {
        let path = test_path("partial");
        // 旧版本写下的文件可能缺字段；新版本写下的可能带旧版本不认识的字段。
        std::fs::write(&path, br#"{"globalConcurrent": 5, "somethingNew": true}"#).unwrap();
        let settings = load(&path).expect("部分字段也该能读");
        assert_eq!(settings.global_concurrent, 5);
        assert_eq!(settings.speed_limit, None);
        assert!(!settings.only_when_active);
        let _ = std::fs::remove_file(&path);
    }

    #[test]
    fn old_files_without_queues_still_load() {
        // 旧版本写下的 `config.json` 没有 queues 字段：读成空表，启动沿用默认队列，
        // 不能因为缺字段就丢掉用户其它设置。
        let path = test_path("no-queues");
        std::fs::write(&path, br#"{"globalConcurrent": 6}"#).unwrap();
        let settings = load(&path).expect("缺 queues 也要能读");
        assert_eq!(settings.global_concurrent, 6);
        assert!(settings.queues.is_empty());
        let _ = std::fs::remove_file(&path);
    }

    #[test]
    fn save_leaves_no_temp_file_behind() {
        let path = test_path("atomic");
        save(&path, &PersistedSettings::default()).unwrap();
        assert!(path.exists());
        assert!(
            !path.with_extension("json.tmp").exists(),
            "临时文件必须已 rename 掉"
        );
        let _ = std::fs::remove_file(&path);
    }

    /// 站点规则自定义头会落进 config.json，权限必须是 0600（第 16 轮）。
    #[cfg(unix)]
    #[test]
    fn saved_config_is_owner_only() {
        use std::os::unix::fs::PermissionsExt;
        let path = test_path("owner-only");
        save(&path, &PersistedSettings::default()).unwrap();
        let mode = std::fs::metadata(&path).unwrap().permissions().mode() & 0o777;
        assert_eq!(mode, 0o600, "config.json 必须是 0600，实际 {mode:o}");
        // 已存在的目标被重新写入后仍是 0600（不能因 truncate 放宽权限）。
        save(&path, &PersistedSettings::default()).unwrap();
        let mode = std::fs::metadata(&path).unwrap().permissions().mode() & 0o777;
        assert_eq!(mode, 0o600);
        let _ = std::fs::remove_file(&path);
    }

    /// 符号链接一律拒绝覆盖（与 credentials / cookie_jar 同口径）。
    #[cfg(unix)]
    #[test]
    fn save_refuses_a_symlink_target() {
        let dir = tempfile::tempdir().unwrap();
        let target = dir.path().join("elsewhere.json");
        let link = dir.path().join("config.json");
        std::os::unix::fs::symlink(&target, &link).unwrap();
        let err = save(&link, &PersistedSettings::default()).unwrap_err();
        assert_eq!(err.kind(), std::io::ErrorKind::InvalidInput);
        assert!(!target.exists(), "不能跟着符号链接写到别处");
    }
}
