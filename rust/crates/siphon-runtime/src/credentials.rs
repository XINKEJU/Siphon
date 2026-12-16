//! 凭据存储：只放**秘密**，与 `config.json` 分开。
//!
//! # 为什么单独一个文件
//!
//! `config.json` 是给客户端读的：`GET /config` 会把整份设置回给调用方，而回环
//! 控制面同时服务浏览器扩展与自动化脚本 —— 一条 `GET /config` 就能把 S3 Secret
//! Key 或代理密码带走。因此秘密不写进 `config.json`：
//!
//! | 文件 | 内容 | 权限 |
//! |---|---|---|
//! | `config.json` | 端点、区域、Access Key、代理主机端口、模式、站点规则自定义头 | **0600** |
//! | `credentials.json` | S3 Secret Key、代理密码 | **0600** |
//!
//! 两个文件都是 0600：站点规则的自定义头可能含防盗链 Cookie / Bearer，所以
//! `config.json` 不再按 0644 写（第 16 轮起）。密钥类仍只进 `credentials.json`。
//!
//! 控制面的应答里只出现 `secretSet: true/false`，从不回显秘密本身；写入是单向的
//! （`POST /config` 给空串 = 清除，不给该键 = 保持原值）。
//!
//! # 两条纪律（与 [`crate::settings`] 相同）
//!
//! 1. **读要容错**：文件不存在、被手改坏、JSON 损坏都当作「没有凭据」。一份坏
//!    凭据只该让需要它的协议报「凭据未配置」，不该让程序起不来。
//! 2. **写要原子且 0600**：临时文件（同目录、`0600`）+ rename。进程被强杀时
//!    最多留下一个 `.tmp`，下次启动仍读得到上一份完整 JSON；权限在建文件那一刻
//!    就设好，不存在「先 0644 再 chmod」的窗口。
//!
//! 符号链接一律拒绝覆盖：`credentials.json` 指向别处时写进去等于把秘密写到
//! 用户没预期的地方（令牌文件 `local_auth::write_token_file` 同一条规则）。

use std::collections::BTreeMap;
use std::io::Write;
use std::path::{Path, PathBuf};

use serde::{Deserialize, Serialize};

/// 凭据文件名（与 `config.json` / `tasks.json` 同级）。
pub const FILE_NAME: &str = "credentials.json";

/// 落盘的一份凭据。
///
/// 字段全部 `#[serde(default)]`：老文件缺字段读成空串，新版本加字段也不会让
/// 旧文件解析失败。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct Credentials {
    /// S3 / S3 兼容存储的 Secret Key。
    pub s3_secret_key: String,
    /// 手动代理的密码（用户名不算秘密，留在 `config.json` 里）。
    pub proxy_password: String,
    /// HTTP Basic 站点登录凭据（用户名 + 密码都不回显）。
    ///
    /// 密码与用户名都在这里：站点登录后者的用户名也算敏感信息，不像代理用户名
    /// 那样可以放进 `config.json`。
    #[serde(default)]
    pub site_logins: Vec<SiteLogin>,
    /// debrid 服务商 API token，键是 `DebridProvider::id()`（如 `real-debrid`）。
    ///
    /// token 是秘密，和 S3 Secret / 代理密码一起落在 0600 的 credentials.json，
    /// 绝不进 config.json 或 tasks.json。空串表示未配置该服务商。
    #[serde(default)]
    pub debrid_tokens: BTreeMap<String, String>,
}

/// 一条 HTTP Basic 站点凭据（落在 0600 的 `credentials.json` 里）。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct SiteLogin {
    /// 精确主机（`example.com`）或通配（`*.example.com`，匹配裸域）。
    pub host: String,
    pub username: String,
    pub password: String,
}

impl SiteLogin {
    /// 该规则是否匹配这个主机：精确优先，其次 `*.domain` 标签边界通配。
    pub fn matches(&self, host: &str) -> bool {
        let host = host.trim().to_ascii_lowercase();
        let pattern = self.host.trim().to_ascii_lowercase();
        if pattern.is_empty() || host.is_empty() {
            return false;
        }
        if let Some(domain) = pattern.strip_prefix("*.") {
            host == domain || host.ends_with(&format!(".{domain}"))
        } else {
            host == pattern
        }
    }

    /// 构造 `Authorization: Basic <base64(user:pass)>` 的值。
    pub fn authorization_header(&self) -> String {
        let token = siphon_protocols::base64::encode(
            format!("{}:{}", self.username, self.password).as_bytes(),
        );
        format!("Basic {token}")
    }
}

impl Credentials {
    /// 一份凭据里没有任何秘密。
    pub fn is_empty(&self) -> bool {
        self.s3_secret_key.trim().is_empty()
            && self.proxy_password.is_empty()
            && self.site_logins.is_empty()
            && self
                .debrid_tokens
                .values()
                .all(|token| token.trim().is_empty())
    }

    /// 去掉首尾空白后的副本。密码只去掉首尾空白：中间的空格是密码的一部分。
    pub fn trimmed(&self) -> Self {
        Self {
            s3_secret_key: self.s3_secret_key.trim().to_string(),
            proxy_password: self.proxy_password.clone(),
            site_logins: self
                .site_logins
                .iter()
                .map(|login| SiteLogin {
                    host: login.host.trim().to_string(),
                    username: login.username.trim().to_string(),
                    password: login.password.clone(),
                })
                .filter(|login| !login.host.is_empty())
                .collect(),
            debrid_tokens: self
                .debrid_tokens
                .iter()
                .map(|(id, token)| (id.trim().to_string(), token.trim().to_string()))
                .filter(|(id, _)| !id.is_empty())
                .collect(),
        }
    }

    /// 匹配这个主机的站点凭据（精确规则优先于通配，与 `SiteRuleStore` 同序）。
    pub fn site_login_for(&self, host: &str) -> Option<&SiteLogin> {
        let exact = self
            .site_logins
            .iter()
            .find(|login| !login.host.trim().starts_with("*.") && login.matches(host));
        exact.or_else(|| self.site_logins.iter().find(|login| login.matches(host)))
    }
}

/// 凭据文件在任务库目录里的位置。
pub fn path_in(directory: &Path) -> PathBuf {
    directory.join(FILE_NAME)
}

/// 读凭据。文件不存在、读失败、JSON 损坏都回默认值（= 没配过）。
pub fn load(path: &Path) -> Credentials {
    // 符号链接读也不跟随：读到的可能是别人的文件，宁可当作没配。
    if let Ok(meta) = std::fs::symlink_metadata(path)
        && meta.file_type().is_symlink()
    {
        return Credentials::default();
    }
    let Ok(bytes) = std::fs::read(path) else {
        return Credentials::default();
    };
    serde_json::from_slice::<Credentials>(&bytes)
        .map(|creds| creds.trimmed())
        .unwrap_or_default()
}

/// 写凭据：临时文件（`0600`）+ rename。
///
/// 不在这里判断「有没有秘密」——空凭据照样写一份 `{}`，这样「用户清掉了密码」
/// 本身也是一次可落盘的事实，而不是一个需要删除文件的特例。
pub fn save(path: &Path, credentials: &Credentials) -> std::io::Result<()> {
    if let Ok(meta) = std::fs::symlink_metadata(path)
        && meta.file_type().is_symlink()
    {
        return Err(std::io::Error::new(
            std::io::ErrorKind::InvalidInput,
            "凭据文件是符号链接，拒绝覆盖",
        ));
    }
    let bytes = serde_json::to_vec_pretty(&credentials.trimmed()).map_err(std::io::Error::other)?;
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
        // 已存在的 `.tmp` 可能带着旧权限：`mode()` 只对新建文件生效。
        std::fs::set_permissions(&tmp, std::fs::Permissions::from_mode(0o600))?;
    }
    file.write_all(&bytes)?;
    file.sync_all()?;
    drop(file);
    std::fs::rename(&tmp, path)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp() -> tempfile::TempDir {
        tempfile::tempdir().expect("tempdir")
    }

    #[test]
    fn round_trip_keeps_both_secrets() {
        let dir = temp();
        let path = path_in(dir.path());
        let creds = Credentials {
            s3_secret_key: "  wJalrXUtnFEMI/K7MDENG  ".into(),
            proxy_password: "p@ss word:1".into(),
            ..Default::default()
        };
        save(&path, &creds).expect("save");
        let back = load(&path);
        // Secret Key 去首尾空白；密码只保留原文（中间空格是密码的一部分）。
        assert_eq!(back.s3_secret_key, "wJalrXUtnFEMI/K7MDENG");
        assert_eq!(back.proxy_password, "p@ss word:1");
    }

    #[test]
    fn missing_or_broken_file_reads_as_empty() {
        let dir = temp();
        let path = path_in(dir.path());
        assert_eq!(load(&path), Credentials::default());

        std::fs::write(&path, b"{ not json").expect("write");
        assert_eq!(load(&path), Credentials::default());
        assert!(load(&path).is_empty());
    }

    #[test]
    fn unknown_fields_do_not_break_reading() {
        let dir = temp();
        let path = path_in(dir.path());
        std::fs::write(&path, br#"{"s3SecretKey":"k","futureField":1}"#).expect("write");
        assert_eq!(load(&path).s3_secret_key, "k");
    }

    #[cfg(unix)]
    #[test]
    fn file_is_written_0600() {
        use std::os::unix::fs::PermissionsExt;
        let dir = temp();
        let path = path_in(dir.path());
        save(
            &path,
            &Credentials {
                s3_secret_key: "k".into(),
                proxy_password: String::new(),
                ..Default::default()
            },
        )
        .expect("save");
        let mode = std::fs::metadata(&path).expect("meta").permissions().mode();
        assert_eq!(mode & 0o777, 0o600, "凭据文件必须是 0600，实际 {mode:o}");
    }

    #[cfg(unix)]
    #[test]
    fn symlink_is_never_overwritten() {
        let dir = temp();
        let real = dir.path().join("elsewhere.json");
        std::fs::write(&real, b"{}").expect("write");
        let link = path_in(dir.path());
        std::os::unix::fs::symlink(&real, &link).expect("symlink");

        let error = save(&link, &Credentials::default()).expect_err("必须拒绝");
        assert_eq!(error.kind(), std::io::ErrorKind::InvalidInput);
        // 被指向的文件没被写脏。
        assert_eq!(std::fs::read(&real).expect("read"), b"{}");
        // 链接读也当作没配。
        assert!(load(&link).is_empty());
    }

    #[test]
    fn empty_credentials_are_written_as_an_empty_object() {
        let dir = temp();
        let path = path_in(dir.path());
        save(&path, &Credentials::default()).expect("save");
        let text = std::fs::read_to_string(&path).expect("read");
        let value: serde_json::Value = serde_json::from_str(&text).expect("应是合法 JSON");
        // 空凭据照样是一份结构完整的 JSON：字段在、值为空串，读回来等于没配。
        assert_eq!(value["s3SecretKey"], "");
        assert_eq!(value["proxyPassword"], "");
        assert!(load(&path).is_empty());
    }

    #[test]
    fn site_login_matching_exact_wins_over_wildcard() {
        let creds = Credentials {
            site_logins: vec![
                SiteLogin {
                    host: "*.example.com".into(),
                    username: "wild".into(),
                    password: "wp".into(),
                },
                SiteLogin {
                    host: "cdn.example.com".into(),
                    username: "exact".into(),
                    password: "ep".into(),
                },
            ],
            ..Default::default()
        };
        assert_eq!(
            creds.site_login_for("CDN.EXAMPLE.COM").unwrap().username,
            "exact"
        );
        assert_eq!(
            creds.site_login_for("img.example.com").unwrap().username,
            "wild"
        );
        assert_eq!(
            creds.site_login_for("example.com").unwrap().username,
            "wild"
        );
        assert!(creds.site_login_for("notexample.com").is_none());
        assert!(creds.site_login_for("other.org").is_none());
    }

    #[test]
    fn basic_header_encodes_user_and_password() {
        let login = SiteLogin {
            host: "x.com".into(),
            username: "alice".into(),
            password: "p@ss".into(),
        };
        // alice:p@ss 的 base64 是 YWxpY2U6cEBzcw==
        assert_eq!(login.authorization_header(), "Basic YWxpY2U6cEBzcw==");
    }

    #[test]
    fn site_logins_survive_a_save_load_round_trip() {
        let dir = temp();
        let path = path_in(dir.path());
        let creds = Credentials {
            site_logins: vec![SiteLogin {
                host: "  example.com ".into(),
                username: " alice ".into(),
                password: " p@ss word ".into(),
            }],
            ..Default::default()
        };
        save(&path, &creds).expect("save");
        let back = load(&path);
        assert_eq!(back.site_logins.len(), 1);
        assert_eq!(back.site_logins[0].host, "example.com");
        assert_eq!(back.site_logins[0].username, "alice");
        // 密码只去首尾空白，中间空格保留。
        assert_eq!(back.site_logins[0].password, " p@ss word ");
    }

    #[test]
    fn debrid_tokens_survive_a_save_load_round_trip() {
        let dir = temp();
        let path = path_in(dir.path());
        let creds = Credentials {
            debrid_tokens: BTreeMap::from([
                ("real-debrid".into(), "  tok-abc  ".into()),
                ("torbox".into(), "tok-xyz".into()),
            ]),
            ..Default::default()
        };
        save(&path, &creds).expect("save");
        let back = load(&path);
        // token 只去首尾空白（中间字符原样）。
        assert_eq!(back.debrid_tokens.get("real-debrid").unwrap(), "tok-abc");
        assert_eq!(back.debrid_tokens.get("torbox").unwrap(), "tok-xyz");
        assert!(!back.is_empty(), "有 token 就不是空凭据");
        // token 不落进明文 config：这里只看凭据文件本身是 0600（unix）。
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            let mode = std::fs::metadata(&path).unwrap().permissions().mode() & 0o777;
            assert_eq!(mode, 0o600, "凭据文件必须 0600");
        }
    }
}
