//! 按主机缓存的 Cookie 罐。
//!
//! 移植自 `macos/Sources/Siphon/Managers/CookieJar.swift`。
//!
//! # 为什么需要它
//!
//! 浏览器扩展提交链接时会把当时的 `Cookie` 头一起带过来。但**一次提交会扇出
//! 成多个请求**：播放列表的每个分片、镜像、重定向后的落点 —— 这些请求都不是
//! 浏览器发出来的，扩展没机会替它们带 Cookie。没有罐子的话，扩展给的那一份
//! Cookie 只对第一条请求有效，分片就会掉进 401 / 403。
//!
//! 罐子按**精确主机**记住最后已知的 Cookie，后续请求按同一主机取用。
//!
//! # 边界（刻意收窄，与 macOS 同口径）
//!
//! - 按**精确**主机存，不做子域通配：host-only 的 Cookie 绝不能漏给兄弟子域；
//! - 有界：最多 [`MAX_HOSTS`] 个主机、每主机 [`MAX_COOKIES_PER_HOST`] 条，
//!   超出按「最近最少使用」淘汰；
//! - 值落 `cookies.json`，**0600** —— Cookie 是凭据，不是缓存。macOS 侧落在
//!   Application Support（默认 0644），这里比它严一档。
//!
//! # 两条纪律（与 [`crate::credentials`] 相同）
//!
//! 1. **读要容错**：文件不存在、被手改坏、JSON 损坏都当作「没有 Cookie」。
//!    一份坏缓存只该让后续请求少带一个 Cookie，不该让程序起不来。
//! 2. **写要原子且 0600**：临时文件（同目录、`0600`）+ rename；符号链接一律
//!    拒绝覆盖。

use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::RwLock;

use serde::{Deserialize, Serialize};

/// 罐子文件名（与 `config.json` / `tasks.json` / `credentials.json` 同级）。
pub const FILE_NAME: &str = "cookies.json";

/// 最多记多少个主机。超出时按「最近最少访问」整主机淘汰。
pub const MAX_HOSTS: usize = 200;

/// 每个主机最多记多少条 Cookie。
pub const MAX_COOKIES_PER_HOST: usize = 100;

/// 一条 Cookie。
///
/// 字段全部 `#[serde(default)]`：老文件缺字段读成默认值，新版本加字段也不会让
/// 旧文件解析失败。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct Cookie {
    /// Cookie 名。
    pub name: String,
    /// Cookie 值。
    pub value: String,
    /// 精确主机（小写，不含端口）。host-only：不会漏给兄弟子域。
    pub host: String,
    /// 路径前缀。`/` 表示全站。
    pub path: String,
    /// 只在 https 上发送。
    pub secure: bool,
    /// 过期时刻（epoch 秒）。`None` = 会话 Cookie。
    pub expires_at: Option<i64>,
    /// 最近一次被使用/写入的时刻（epoch 秒）。淘汰按它排序。
    pub last_access: i64,
}

impl Cookie {
    /// RFC 6265 §5.1.4 的路径匹配。
    ///
    /// `/` 匹配一切；否则按**路径边界**前缀匹配 —— `/api` 匹配 `/api` 与
    /// `/api/x`，但不匹配 `/apix`。
    pub fn path_matches(&self, request_path: &str) -> bool {
        let cookie_path = if self.path.is_empty() {
            "/"
        } else {
            &self.path
        };
        if cookie_path == "/" {
            return true;
        }
        if request_path == cookie_path {
            return true;
        }
        if !request_path.starts_with(cookie_path) {
            return false;
        }
        cookie_path.ends_with('/') || request_path[cookie_path.len()..].starts_with('/')
    }
}

/// 罐子。
///
/// 内部用 `RwLock` 而不是管理器那把 `Mutex`：取 Cookie 是**读多写少**的路径，
/// 且不能占着管理器的锁去碰磁盘（写盘在锁外做）。
pub struct CookieJar {
    path: PathBuf,
    cookies: RwLock<Vec<Cookie>>,
}

impl std::fmt::Debug for CookieJar {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("CookieJar")
            .field("path", &self.path)
            .field("hosts", &self.host_count())
            .finish()
    }
}

impl CookieJar {
    /// 打开任务库目录下的罐子。文件不存在 / 读坏都当作空的。
    pub fn open(directory: &Path) -> Self {
        let path = path_in(directory);
        let cookies = load(&path);
        Self {
            path,
            cookies: RwLock::new(cookies),
        }
    }

    /// 罐子文件在任务库目录里的位置。
    pub fn path(&self) -> &Path {
        &self.path
    }

    /// 已缓存 Cookie 的主机数（设置页显示的那个数）。
    pub fn host_count(&self) -> usize {
        let cookies = self.read();
        let mut hosts: Vec<&str> = cookies.iter().map(|c| c.host.as_str()).collect();
        hosts.sort_unstable();
        hosts.dedup();
        hosts.len()
    }

    /// 记下一批 Cookie（`Cookie` 头的原文：`a=1; b=2`）。
    ///
    /// 同名同路径的条目被**覆盖**（浏览器刷新后的值才是新的）。解析不出来的
    /// 片段直接跳过，绝不把畸形值塞进请求头 —— 那既是无效请求，也是头注入。
    pub fn ingest(&self, cookie_header: &str, host: &str) {
        // 罐子文件是符号链接时直接丢弃：写会被 `save_to` 拒，留在内存里也没意义
        // —— 下次 `open` 依然读为空，等于这次收的 Cookie 用不上。与 `load` /
        // `save_to` 的「不跟随符号链接」保持同一口径。
        if is_symlink(&self.path) {
            return;
        }
        let key = host_key(host);
        if key.is_empty() {
            return;
        }
        let pairs = parse_pairs(cookie_header);
        if pairs.is_empty() {
            return;
        }
        let now = now_epoch();
        {
            let mut cookies = self.write();
            for (name, value) in pairs {
                match cookies
                    .iter_mut()
                    .find(|c| c.host == key && c.name == name && c.path == "/")
                {
                    Some(existing) => {
                        existing.value = value;
                        existing.last_access = now;
                        // 重新收到 = 会话又活了：清掉过期时间。
                        existing.expires_at = None;
                    }
                    None => cookies.push(Cookie {
                        name,
                        value,
                        host: key.clone(),
                        path: "/".to_string(),
                        secure: false,
                        expires_at: None,
                        last_access: now,
                    }),
                }
            }
            enforce_limits(&mut cookies);
        }
        self.save();
    }

    /// 这个 URL 该带哪个 `Cookie` 头。没有匹配的返回 `None`。
    ///
    /// 命中的条件：主机精确相等、路径匹配、传输方式满足 `secure`、未过期。
    pub fn header_for(&self, url: &siphon_protocols::Uri) -> Option<String> {
        let scheme = url.scheme().to_ascii_lowercase();
        if scheme != "http" && scheme != "https" {
            return None;
        }
        let key = host_key(url.host());
        if key.is_empty() {
            return None;
        }
        let secure_transport = scheme == "https";
        let path = if url.path().is_empty() {
            "/"
        } else {
            url.path()
        };
        let now = now_epoch();

        let mut cookies = self.write();
        // 顺手清掉过期的：省得每次都要单独扫一遍。
        cookies.retain(|cookie| match cookie.expires_at {
            Some(expiry) => expiry > now,
            None => true,
        });
        let mut matched: Vec<Cookie> = cookies
            .iter()
            .filter(|cookie| {
                cookie.host == key
                    && cookie.path_matches(path)
                    && (secure_transport || !cookie.secure)
            })
            .cloned()
            .collect();
        if matched.is_empty() {
            return None;
        }
        for cookie in &mut matched {
            if let Some(stored) = cookies
                .iter_mut()
                .find(|c| c.host == cookie.host && c.name == cookie.name && c.path == cookie.path)
            {
                stored.last_access = now;
            }
        }
        // 路径越具体越靠前（与浏览器一致）。
        matched.sort_by_key(|cookie| std::cmp::Reverse(cookie.path.len()));
        Some(
            matched
                .iter()
                .map(|cookie| format!("{}={}", cookie.name, cookie.value))
                .collect::<Vec<_>>()
                .join("; "),
        )
    }

    /// 清空罐子。
    pub fn clear(&self) {
        if is_symlink(&self.path) {
            return;
        }
        {
            let mut cookies = self.write();
            cookies.clear();
        }
        self.save();
    }

    fn read(&self) -> std::sync::RwLockReadGuard<'_, Vec<Cookie>> {
        self.cookies
            .read()
            .unwrap_or_else(std::sync::PoisonError::into_inner)
    }

    fn write(&self) -> std::sync::RwLockWriteGuard<'_, Vec<Cookie>> {
        self.cookies
            .write()
            .unwrap_or_else(std::sync::PoisonError::into_inner)
    }

    /// 落盘。失败不影响使用：罐子只是缓存，丢了下次重新收。
    fn save(&self) {
        let cookies = self.read();
        let _ = save_to(&self.path, &cookies);
    }
}

/// 罐子文件在任务库目录里的位置。
pub fn path_in(directory: &Path) -> PathBuf {
    directory.join(FILE_NAME)
}

/// 罐子路径是不是符号链接。读写都不跟随 —— 那可能是别人的文件。
fn is_symlink(path: &Path) -> bool {
    std::fs::symlink_metadata(path)
        .map(|meta| meta.file_type().is_symlink())
        .unwrap_or(false)
}

/// 读罐子。文件不存在、读失败、JSON 损坏都回空表。
fn load(path: &Path) -> Vec<Cookie> {
    // 符号链接读也不跟随：读到的可能是别人的文件，宁可当作没有。
    if is_symlink(path) {
        return Vec::new();
    }
    let Ok(bytes) = std::fs::read(path) else {
        return Vec::new();
    };
    serde_json::from_slice::<Vec<Cookie>>(&bytes).unwrap_or_default()
}

/// 写罐子：临时文件（`0600`）+ rename。
fn save_to(path: &Path, cookies: &[Cookie]) -> std::io::Result<()> {
    if is_symlink(path) {
        return Err(std::io::Error::new(
            std::io::ErrorKind::InvalidInput,
            "Cookie 文件是符号链接，拒绝覆盖",
        ));
    }
    let bytes = serde_json::to_vec_pretty(cookies).map_err(std::io::Error::other)?;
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

/// 主机键：小写、去掉端口。IPv6 字面量保留方括号。
fn host_key(host: &str) -> String {
    let h = host.trim().to_ascii_lowercase();
    if h.is_empty() {
        return String::new();
    }
    if let Some(end) = h.find(']') {
        // `[::1]:8080` → `[::1]`：方括号之后才是端口。
        return h[..=end].to_string();
    }
    match h.rfind(':') {
        Some(colon) => h[..colon].to_string(),
        None => h,
    }
}

/// 解析 `Cookie` 头的原文：`a=1; b=2`。
///
/// 只取第一对 `=` 之前当名字、之后当值（值里可以再带 `=`）。
/// 含 CR / LF 的一律丢弃 —— 那是被污染的头，不能进请求。
fn parse_pairs(header: &str) -> Vec<(String, String)> {
    let mut out = Vec::new();
    for part in header.split(';') {
        let piece = part.trim();
        let Some(eq) = piece.find('=') else {
            continue;
        };
        let name = piece[..eq].trim();
        let value = piece[eq + 1..].trim();
        if name.is_empty() {
            continue;
        }
        if name.contains('\r')
            || name.contains('\n')
            || value.contains('\r')
            || value.contains('\n')
        {
            continue;
        }
        out.push((name.to_string(), value.to_string()));
    }
    out
}

/// 容量上限：每主机 [`MAX_COOKIES_PER_HOST`] 条，全局 [`MAX_HOSTS`] 个主机。
///
/// 淘汰按「最近最少访问」：同主机内先丢最久没用的，整主机超限时丢最久没用的
/// 那个主机的**全部** Cookie（不留半截，免得下次又被当成有效）。
fn enforce_limits(cookies: &mut Vec<Cookie>) {
    // 同主机内按 last_access 升序，保留最近的。
    let mut hosts: Vec<String> = cookies.iter().map(|c| c.host.clone()).collect();
    hosts.sort_unstable();
    hosts.dedup();
    for host in hosts {
        let mut of_host: Vec<usize> = cookies
            .iter()
            .enumerate()
            .filter(|(_, c)| c.host == host)
            .map(|(index, _)| index)
            .collect();
        if of_host.len() <= MAX_COOKIES_PER_HOST {
            continue;
        }
        of_host.sort_by_key(|index| cookies[*index].last_access);
        let drop_count = of_host.len() - MAX_COOKIES_PER_HOST;
        let mut doomed: Vec<usize> = of_host.into_iter().take(drop_count).collect();
        doomed.sort_unstable();
        for index in doomed.into_iter().rev() {
            cookies.remove(index);
        }
    }
    // 全局主机数超限：整主机淘汰。
    while host_count_of(cookies) > MAX_HOSTS {
        let Some(victim) = oldest_host(cookies) else {
            break;
        };
        cookies.retain(|c| c.host != victim);
    }
}

fn host_count_of(cookies: &[Cookie]) -> usize {
    let mut hosts: Vec<&str> = cookies.iter().map(|c| c.host.as_str()).collect();
    hosts.sort_unstable();
    hosts.dedup();
    hosts.len()
}

/// 最近最少访问的主机名。
fn oldest_host(cookies: &[Cookie]) -> Option<String> {
    let mut ranked: Vec<(i64, &str)> = Vec::new();
    for cookie in cookies {
        if !ranked.iter().any(|(_, host)| *host == cookie.host.as_str()) {
            ranked.push((cookie.last_access, cookie.host.as_str()));
        }
    }
    ranked.sort_by_key(|(last, _)| *last);
    ranked.first().map(|(_, host)| (*host).to_string())
}

/// 当前时刻（epoch 秒）。
fn now_epoch() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn uri(text: &str) -> siphon_protocols::Uri {
        siphon_protocols::Uri::parse(text).expect("URL")
    }

    fn jar() -> (tempfile::TempDir, CookieJar) {
        let dir = tempfile::tempdir().expect("tempdir");
        let jar = CookieJar::open(dir.path());
        (dir, jar)
    }

    #[test]
    fn ingest_then_serve_for_the_same_host() {
        let (_dir, jar) = jar();
        jar.ingest("sid=abc; theme=dark", "example.com");
        let header = jar
            .header_for(&uri("https://example.com/a.zip"))
            .expect("应有 Cookie");
        assert!(header.contains("sid=abc"));
        assert!(header.contains("theme=dark"));
        // 另一个主机拿不到。
        assert!(jar.header_for(&uri("https://other.test/a.zip")).is_none());
    }

    #[test]
    fn host_only_never_leaks_to_a_sibling_subdomain() {
        let (_dir, jar) = jar();
        jar.ingest("sid=abc", "example.com");
        assert!(
            jar.header_for(&uri("https://img.example.com/a.png"))
                .is_none()
        );
        // 端口不算主机的一部分。
        assert!(
            jar.header_for(&uri("https://example.com:8443/a.png"))
                .is_some()
        );
    }

    #[test]
    fn the_same_name_is_overwritten_not_duplicated() {
        let (_dir, jar) = jar();
        jar.ingest("sid=first", "example.com");
        jar.ingest("sid=second", "example.com");
        let header = jar
            .header_for(&uri("https://example.com/"))
            .expect("Cookie");
        assert_eq!(header, "sid=second");
    }

    #[test]
    fn malformed_pairs_are_skipped() {
        let (_dir, jar) = jar();
        // 没有 `=`、空名字、带 CR/LF 的都不该进罐子。
        jar.ingest("novalue; =empty; bad\r\nX-Injected: 1", "example.com");
        assert!(jar.header_for(&uri("https://example.com/")).is_none());
    }

    #[test]
    fn secure_cookies_are_not_sent_over_plain_http() {
        let (_dir, jar) = jar();
        {
            let mut cookies = jar.write();
            cookies.push(Cookie {
                name: "sid".into(),
                value: "abc".into(),
                host: "example.com".into(),
                path: "/".into(),
                secure: true,
                expires_at: None,
                last_access: 0,
            });
        }
        assert!(jar.header_for(&uri("http://example.com/")).is_none());
        assert!(jar.header_for(&uri("https://example.com/")).is_some());
    }

    #[test]
    fn expired_cookies_are_dropped_and_never_served() {
        let (_dir, jar) = jar();
        {
            let mut cookies = jar.write();
            cookies.push(Cookie {
                name: "sid".into(),
                value: "abc".into(),
                host: "example.com".into(),
                path: "/".into(),
                secure: false,
                expires_at: Some(now_epoch() - 10),
                last_access: 0,
            });
        }
        assert!(jar.header_for(&uri("https://example.com/")).is_none());
        // 过期的也顺手清掉。
        assert!(jar.read().is_empty());
    }

    #[test]
    fn path_scoping_follows_rfc_6265() {
        let cookie = Cookie {
            path: "/api".into(),
            ..Cookie::default()
        };
        assert!(cookie.path_matches("/api"));
        assert!(cookie.path_matches("/api/v1"));
        assert!(!cookie.path_matches("/apix"));
        assert!(!cookie.path_matches("/other"));
    }

    #[test]
    fn per_host_cap_evicts_the_least_recently_used() {
        let mut cookies = Vec::new();
        for index in 0..(MAX_COOKIES_PER_HOST + 5) {
            cookies.push(Cookie {
                name: format!("c{index}"),
                value: "v".into(),
                host: "example.com".into(),
                path: "/".into(),
                secure: false,
                expires_at: None,
                last_access: index as i64,
            });
        }
        enforce_limits(&mut cookies);
        assert_eq!(cookies.len(), MAX_COOKIES_PER_HOST);
        // 最老的五个被丢掉。
        assert!(!cookies.iter().any(|c| c.name == "c0"));
        assert!(
            cookies
                .iter()
                .any(|c| c.name == format!("c{}", MAX_COOKIES_PER_HOST + 4))
        );
    }

    #[test]
    fn global_host_cap_drops_whole_hosts() {
        let mut cookies = Vec::new();
        for index in 0..(MAX_HOSTS + 3) {
            cookies.push(Cookie {
                name: "sid".into(),
                value: "v".into(),
                host: format!("h{index}.test"),
                path: "/".into(),
                secure: false,
                expires_at: None,
                last_access: index as i64,
            });
        }
        enforce_limits(&mut cookies);
        assert_eq!(host_count_of(&cookies), MAX_HOSTS);
        // 最老的主机整主机消失。
        assert!(!cookies.iter().any(|c| c.host == "h0.test"));
    }

    #[test]
    fn survives_a_save_load_round_trip() {
        let dir = tempfile::tempdir().expect("tempdir");
        let jar = CookieJar::open(dir.path());
        jar.ingest("sid=abc", "example.com");
        assert!(dir.path().join(FILE_NAME).exists());

        let reopened = CookieJar::open(dir.path());
        assert_eq!(reopened.host_count(), 1);
        let header = reopened
            .header_for(&uri("https://example.com/"))
            .expect("重启后仍在");
        assert!(header.contains("sid=abc"));
    }

    #[cfg(unix)]
    #[test]
    fn file_is_written_0600() {
        use std::os::unix::fs::PermissionsExt;
        let dir = tempfile::tempdir().expect("tempdir");
        let jar = CookieJar::open(dir.path());
        jar.ingest("sid=abc", "example.com");
        let path = dir.path().join(FILE_NAME);
        let mode = std::fs::metadata(&path).expect("meta").permissions().mode();
        assert_eq!(mode & 0o777, 0o600, "Cookie 文件必须是 0600，实际 {mode:o}");
    }

    #[cfg(unix)]
    #[test]
    fn symlink_is_never_overwritten() {
        let dir = tempfile::tempdir().expect("tempdir");
        let real = dir.path().join("elsewhere.json");
        std::fs::write(&real, b"[]").expect("write");
        let link = dir.path().join(FILE_NAME);
        std::os::unix::fs::symlink(&real, &link).expect("symlink");

        let jar = CookieJar::open(dir.path());
        jar.ingest("sid=abc", "example.com");
        // 被指向的文件没被写脏。
        assert_eq!(std::fs::read(&real).expect("read"), b"[]");
        // 链接读也当作空罐子。
        assert_eq!(jar.host_count(), 0);
    }

    #[test]
    fn a_broken_file_reads_as_an_empty_jar() {
        let dir = tempfile::tempdir().expect("tempdir");
        std::fs::write(dir.path().join(FILE_NAME), b"{ not json").expect("write");
        let jar = CookieJar::open(dir.path());
        assert_eq!(jar.host_count(), 0);
        assert!(jar.header_for(&uri("https://example.com/")).is_none());
    }

    #[test]
    fn clear_empties_the_jar_and_the_file() {
        let dir = tempfile::tempdir().expect("tempdir");
        let jar = CookieJar::open(dir.path());
        jar.ingest("sid=abc", "example.com");
        jar.clear();
        assert_eq!(jar.host_count(), 0);
        assert!(jar.header_for(&uri("https://example.com/")).is_none());
        let bytes = std::fs::read(dir.path().join(FILE_NAME)).expect("read");
        let value: serde_json::Value = serde_json::from_slice(&bytes).expect("合法 JSON");
        assert_eq!(value.as_array().map(|a| a.len()), Some(0));
    }

    #[test]
    fn host_key_strips_the_port_and_lowercases() {
        assert_eq!(host_key("Example.COM:8443"), "example.com");
        assert_eq!(host_key("  example.com  "), "example.com");
        assert_eq!(host_key("[::1]:8080"), "[::1]");
        assert_eq!(host_key(""), "");
    }
}
