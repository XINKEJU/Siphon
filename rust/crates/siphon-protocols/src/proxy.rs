//! 代理路由：**纯决策**部分（手动代理 / 静态系统代理 / 旁路列表）。
//!
//! 移植自 `macos/Sources/Siphon/Protocols/ProxyRouter.swift` 里与网络栈无关的
//! 那一半。Swift 版把「读系统设置」和「算出某主机该不该走代理」揉在一个类里，
//! 前者依赖 `CFNetworkCopySystemProxySettings`，后者是纯函数。这里把它拆开：
//!
//! - 本模块：[`ManualProxy`]、[`ProxySettings::route`]、[`is_loopback`]、
//!   [`bypassed`]、[`ProxySettings::environment`] —— 全部可离线确定性测试；
//! - `siphon-runtime::system_proxy`：读环境变量 / `scutil --proxy` /
//!   Windows 注册表，把结果填进 [`ManualProxy`]；
//! - 各引擎：拿 [`ProxyRoute`] 决定怎么连（ureq 的 `Agent` 代理、curl 的
//!   `--proxy`、外部工具的 `HTTP_PROXY` 环境）。
//!
//! # PAC 的诚实边界
//!
//! PAC 脚本要执行 JavaScript（`FindProxyForURL`）。[`crate::pac`] 只做**指令解析**
//! （`"PROXY h:p; DIRECT"` → `[Directive]`），求值需要一个 JS 引擎
//! （`boa_engine` / `rquickjs`，属 C 级依赖，与「体积优先」冲突）。
//! 因此本模块**不求值 PAC**：
//!
//! - 系统里配了 PAC 而没有静态代理时，[`ProxySettings::route`] 返回
//!   [`ProxyRoute::Direct`]（不比浏览器更糟：直连仍然能通，只是没走代理），
//!   同时 [`ProxySettings::pac_unevaluated`] 返回 `true`，供 `/rules` 如实上报；
//! - 一旦有上层实现 [`crate::pac::PacEvaluator`]，把它接到
//!   [`ProxySettings::pac_route`] 即可，本模块的其余部分不用改。
//!
//! # 旁路（`NO_PROXY`）
//!
//! 大小写不敏感，支持四种形状（与 curl 的语义一致）：`*`（全部旁路）、
//! `example.com`（精确或子域后缀）、`.example.com`（仅后缀）、`host:port`
//! （带端口的精确匹配）。回环地址**永远**直连，不必写进列表。

use crate::uri::Uri;

/// 代理协议族。只支持 Swift 版有的两种：HTTP 与 SOCKS5。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ProxyKind {
    Http,
    Socks5,
}

impl ProxyKind {
    /// URL scheme（写进 `HTTP_PROXY` / `--proxy` / ureq 的代理串）。
    pub const fn scheme(self) -> &'static str {
        match self {
            Self::Http => "http",
            Self::Socks5 => "socks5",
        }
    }

    pub fn parse(text: &str) -> Option<Self> {
        match text.to_ascii_lowercase().as_str() {
            "http" | "https" => Some(Self::Http),
            "socks" | "socks5" | "socks5h" => Some(Self::Socks5),
            _ => None,
        }
    }
}

/// 手动代理配置（对应 Swift `ManualProxy`）。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ManualProxy {
    pub kind: ProxyKind,
    pub host: String,
    pub port: u16,
    pub username: String,
    pub password: String,
}

impl ManualProxy {
    pub fn new(kind: ProxyKind, host: impl Into<String>, port: u16) -> Self {
        Self {
            kind,
            host: host.into(),
            port,
            username: String::new(),
            password: String::new(),
        }
    }

    /// 带认证。
    pub fn with_auth(mut self, username: impl Into<String>, password: impl Into<String>) -> Self {
        self.username = username.into();
        self.password = password.into();
        self
    }

    /// 主机非空且端口非 0 才算可用。**不校验主机名能否解析** —— 那是连接时的事。
    pub fn is_valid(&self) -> bool {
        !self.host.trim().is_empty() && self.port > 0
    }

    /// 代理串：`scheme://[user:pass@]host:port`。
    ///
    /// 凭据按 RFC 3986 编码（密码里常有 `@` / `/` / `:`，不编码会把 URL 拆坏）。
    pub fn url(&self) -> Option<String> {
        if !self.is_valid() {
            return None;
        }
        let host = self.host.trim().to_ascii_lowercase();
        if self.username.is_empty() {
            return Some(format!("{}://{host}:{}", self.kind.scheme(), self.port));
        }
        Some(format!(
            "{}://{}:{}@{host}:{}",
            self.kind.scheme(),
            crate::percent::encode_rfc3986(&self.username),
            crate::percent::encode_rfc3986(&self.password),
            self.port
        ))
    }

    /// 解析 `http://user:pass@host:3128` / `socks5://127.0.0.1:1080`。
    ///
    /// 环境变量（`HTTP_PROXY` / `ALL_PROXY`）就是这个形状。**不带 scheme 的
    /// `host:port` 按 HTTP 处理**（curl 的惯例），没有端口返回 `None`。
    pub fn parse(text: &str) -> Option<Self> {
        let text = text.trim();
        if text.is_empty() {
            return None;
        }
        if let Some(proxy) = Self::parse_once(text) {
            return Some(proxy);
        }
        // 不带 scheme 的 `host:port`：`Uri` 会把 `host` 当成 scheme（`proxy.corp`
        // 是合法的 scheme 形状），因此**不是**解析错误，而是 scheme 不认识。
        // 补一个默认 scheme 再试一次（curl 的惯例）。
        Self::parse_once(&format!("http://{text}"))
    }

    fn parse_once(text: &str) -> Option<Self> {
        let uri = Uri::parse(text).ok()?;
        let kind = ProxyKind::parse(uri.scheme())?;
        let port = uri.port()?;
        let (username, password) = match uri.userinfo() {
            Some(info) => match info.split_once(':') {
                Some((user, pass)) => (
                    crate::percent::decode_lossy(user),
                    crate::percent::decode_lossy(pass),
                ),
                None => (crate::percent::decode_lossy(info), String::new()),
            },
            None => (String::new(), String::new()),
        };
        let proxy = Self {
            kind,
            host: uri.host().to_string(),
            port,
            username,
            password,
        };
        proxy.is_valid().then_some(proxy)
    }
}

/// 一次路由决策。
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ProxyRoute {
    /// 直连。
    Direct,
    /// 走这个代理。
    Proxy {
        kind: ProxyKind,
        host: String,
        port: u16,
    },
}

impl ProxyRoute {
    pub const fn is_direct(&self) -> bool {
        matches!(self, Self::Direct)
    }

    /// 代理的 `host:port`（直连时 `None`）。
    pub fn endpoint(&self) -> Option<(&str, u16)> {
        match self {
            Self::Direct => None,
            Self::Proxy { host, port, .. } => Some((host.as_str(), *port)),
        }
    }

    /// 代理串（直连时 `None`）。带认证的完整串由 [`ManualProxy::url`] 给出。
    pub fn url(&self) -> Option<String> {
        match self {
            Self::Direct => None,
            Self::Proxy { kind, host, port } => Some(format!("{}://{host}:{port}", kind.scheme())),
        }
    }
}

/// 默认旁路：与 Swift `ProxyRouter.processEnvironment` 的 `NO_PROXY` 一致。
pub const DEFAULT_NO_PROXY: &str = "localhost,127.0.0.1,::1,.local";

/// 回环 / 本地地址：这些**永远**直连。
///
/// 与 Swift `isLoopback` 对齐（`localhost` / `127.0.0.1` / `::1` / `.local`），
/// 额外认整个 `127.0.0.0/8`（`127.0.0.2` 之类同样是本地）与 `[::1]` 方括号形式。
pub fn is_loopback(host: &str) -> bool {
    let host = host.trim().trim_start_matches('[').trim_end_matches(']');
    if host.is_empty() {
        return false;
    }
    let lower = host.to_ascii_lowercase();
    if lower == "localhost" || lower == "::1" || lower.ends_with(".local") {
        return true;
    }
    // `127.0.0.0/8`：按前四字符判断即可（host 一定不含斜杠）。
    lower.starts_with("127.")
}

/// `host`（含可选端口）是否命中 `no_proxy` 列表。
///
/// 列表用逗号（也容忍空格/分号）分隔，大小写不敏感。条目形状：
/// - `*` —— 全部旁路；
/// - `example.com` —— 精确匹配或子域（`a.example.com`）；
/// - `.example.com` —— 仅子域（`example.com` 自己不算，与 curl 一致）；
/// - `host:port` —— 端口也要一致。
pub fn bypassed(no_proxy: &str, host: &str, port: u16) -> bool {
    let host = host
        .trim()
        .trim_start_matches('[')
        .trim_end_matches(']')
        .to_ascii_lowercase();
    if host.is_empty() {
        return false;
    }
    for raw in no_proxy.split([',', ';', ' ', '\t', '\n']) {
        let entry = raw.trim().to_ascii_lowercase();
        if entry.is_empty() {
            continue;
        }
        if entry == "*" {
            return true;
        }
        // 条目可能带端口。只在「恰好一个冒号」时才当端口拆：`::1` 这种裸 IPv6
        // 有两个以上冒号，拆开会把地址毁掉。
        let (name, wanted_port) = match entry.rsplit_once(':') {
            Some((name, tail))
                if entry.matches(':').count() == 1
                    && !tail.is_empty()
                    && tail.chars().all(|c| c.is_ascii_digit()) =>
            {
                (name.trim(), tail.parse::<u16>().ok())
            }
            _ => (entry.as_str(), None),
        };
        if let Some(wanted) = wanted_port
            && wanted != port
        {
            continue;
        }
        if name.is_empty() {
            continue;
        }
        let name = name.trim_start_matches('[').trim_end_matches(']');
        if name.starts_with('.') {
            // 仅后缀：`.example.com` 匹配 `a.example.com`，不匹配 `example.com`。
            if host.ends_with(name) {
                return true;
            }
        } else if host == name || host.ends_with(&format!(".{name}")) {
            return true;
        }
    }
    false
}

/// 代理配置（对应 Swift `ProxyRouter` 的可配置部分）。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct ProxySettings {
    /// 手动代理；`Some` 且合法即启用，**优先级最高**（与 Swift 版一致）。
    pub manual: Option<ManualProxy>,
    /// 是否使用系统代理（静态或 PAC）。默认关：读系统设置在某些环境会阻塞。
    pub use_system: bool,
    /// 系统里的静态代理（由 `siphon-runtime` 发现后填入）。
    pub system_proxy: Option<ManualProxy>,
    /// 系统里的 PAC 脚本地址（只用于如实上报，不参与求值）。
    pub pac_url: Option<String>,
    /// 额外旁路（叠加在 [`DEFAULT_NO_PROXY`] 之上）。
    pub no_proxy: String,
}

impl ProxySettings {
    /// 全部关闭：所有主机直连。
    pub fn disabled() -> Self {
        Self::default()
    }

    /// 手动代理优先。
    pub fn with_manual(manual: ManualProxy) -> Self {
        Self {
            manual: Some(manual),
            ..Self::default()
        }
    }

    /// 是否配了**无法求值**的 PAC：系统开了代理但只给了 PAC 脚本。
    ///
    /// 这就是「比浏览器差一点」的那一档，必须能被 `/rules` 如实说出来。
    pub fn pac_unevaluated(&self) -> bool {
        self.use_system && self.pac_url.is_some() && self.system_proxy.is_none()
    }

    /// 旁路列表（默认值 + 用户额外项）。
    pub fn no_proxy_list(&self) -> String {
        if self.no_proxy.trim().is_empty() {
            DEFAULT_NO_PROXY.to_string()
        } else {
            format!("{DEFAULT_NO_PROXY},{}", self.no_proxy.trim())
        }
    }

    /// 某主机的路由决策。
    ///
    /// 顺序：回环 → 旁路 → 手动 → 系统静态 → 直连（PAC 不求值）。
    pub fn route(&self, host: &str, port: u16) -> ProxyRoute {
        if is_loopback(host) || bypassed(&self.no_proxy_list(), host, port) {
            return ProxyRoute::Direct;
        }
        if let Some(manual) = self.manual.as_ref().filter(|p| p.is_valid()) {
            return ProxyRoute::Proxy {
                kind: manual.kind,
                host: manual.host.trim().to_ascii_lowercase(),
                port: manual.port,
            };
        }
        if self.use_system
            && let Some(system) = self.system_proxy.as_ref().filter(|p| p.is_valid())
        {
            return ProxyRoute::Proxy {
                kind: system.kind,
                host: system.host.trim().to_ascii_lowercase(),
                port: system.port,
            };
        }
        ProxyRoute::Direct
    }

    /// 按 URL 决策。取不到主机名 → 直连（没有可代理的对象）。
    pub fn route_for(&self, url: &str) -> ProxyRoute {
        match Uri::parse(url) {
            Ok(uri) => {
                let default = default_port(uri.scheme());
                self.route(uri.host(), uri.port().unwrap_or(default))
            }
            Err(_) => ProxyRoute::Direct,
        }
    }

    /// 某 URL 的代理串（含认证）；直连时为 `None`。
    ///
    /// 与 [`Self::route`] 的差别只在**认证**：路由决策里不带凭据（决策比较要
    /// 稳定），而真正连出去时需要。凭据来自匹配的那一份配置。
    pub fn proxy_url_for(&self, url: &str) -> Option<String> {
        let route = self.route_for(url);
        let route = match route {
            ProxyRoute::Direct => return None,
            route => route,
        };
        if let Some(manual) = self.manual.as_ref().filter(|p| p.is_valid())
            && route.endpoint()
                == Some((
                    manual.host.trim().to_ascii_lowercase().as_str(),
                    manual.port,
                ))
        {
            return manual.url();
        }
        if let Some(system) = self.system_proxy.as_ref().filter(|p| p.is_valid())
            && route.endpoint()
                == Some((
                    system.host.trim().to_ascii_lowercase().as_str(),
                    system.port,
                ))
        {
            return system.url();
        }
        route.url()
    }

    /// 交给子进程（curl / yt-dlp / gallery-dl / scp / rsync）的环境变量。
    ///
    /// Swift `ProxyRouter.processEnvironment` 的对应物：按 URL 决策，代理存在
    /// 就设 `HTTP_PROXY` / `HTTPS_PROXY` / `ALL_PROXY`，并总是写 `NO_PROXY`。
    /// 直连时只写 `NO_PROXY=*`（三个变量置空，避免**继承**外面的代理设置）。
    pub fn environment(&self, url: &str) -> Vec<(String, String)> {
        process_environment(self.proxy_url_for(url).as_deref(), &self.no_proxy_list())
    }
}

/// 由**已解析的代理串**生成子进程环境。
///
/// 单独成函数是因为上层通常只带着结果（任务上的 `proxy` 字段），手里没有
/// 整份 [`ProxySettings`]；而子进程要的环境变量与配置形态无关。
///
/// - `proxy = Some(url)`：三个变量（大小写各一份）都设成它，`NO_PROXY` 用
///   `no_proxy`（空时用 [`DEFAULT_NO_PROXY`]）；
/// - `proxy = None`：三个变量置**空串**并写 `NO_PROXY=*` —— 子进程若从父环境
///   继承了代理，这两条会把它压住。这是「直连」在环境变量层面唯一可靠的表达。
pub fn process_environment(proxy: Option<&str>, no_proxy: &str) -> Vec<(String, String)> {
    let list = if no_proxy.trim().is_empty() {
        DEFAULT_NO_PROXY.to_string()
    } else {
        format!("{DEFAULT_NO_PROXY},{}", no_proxy.trim())
    };
    let mut out: Vec<(String, String)> = Vec::new();
    match proxy.filter(|p| !p.trim().is_empty()) {
        Some(proxy) => {
            for key in [
                "HTTP_PROXY",
                "HTTPS_PROXY",
                "ALL_PROXY",
                "http_proxy",
                "https_proxy",
                "all_proxy",
            ] {
                out.push((key.to_string(), proxy.to_string()));
            }
            out.push(("NO_PROXY".to_string(), list.clone()));
            out.push(("no_proxy".to_string(), list));
        }
        None => {
            for key in [
                "HTTP_PROXY",
                "HTTPS_PROXY",
                "ALL_PROXY",
                "http_proxy",
                "https_proxy",
                "all_proxy",
            ] {
                out.push((key.to_string(), String::new()));
            }
            out.push(("NO_PROXY".to_string(), "*".to_string()));
            out.push(("no_proxy".to_string(), "*".to_string()));
        }
    }
    out
}

/// scheme 的默认端口（用于 `https://h/p` 这种不写端口的 URL）。
pub fn default_port(scheme: &str) -> u16 {
    match scheme.to_ascii_lowercase().as_str() {
        "http" | "ws" => 80,
        "https" | "wss" => 443,
        "ftp" => 21,
        "ftps" => 990,
        "sftp" | "scp" | "ssh" => 22,
        "rsync" => 873,
        "smb" => 445,
        "afp" => 548,
        "nfs" => 2049,
        _ => 0,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn http_proxy() -> ManualProxy {
        ManualProxy::new(ProxyKind::Http, "proxy.corp", 3128)
    }

    #[test]
    fn manual_proxy_needs_a_host_and_a_port() {
        assert!(http_proxy().is_valid());
        assert!(!ManualProxy::new(ProxyKind::Http, "  ", 3128).is_valid());
        assert!(!ManualProxy::new(ProxyKind::Http, "h", 0).is_valid());
    }

    #[test]
    fn proxy_url_encodes_credentials() {
        let proxy = http_proxy().with_auth("user", "p@ss/w:rd");
        assert_eq!(
            proxy.url().unwrap(),
            "http://user:p%40ss%2Fw%3Ard@proxy.corp:3128"
        );
        // 没有凭据时不写 `@`。
        assert_eq!(http_proxy().url().unwrap(), "http://proxy.corp:3128");
        assert_eq!(
            ManualProxy::new(ProxyKind::Socks5, "127.0.0.1", 1080)
                .url()
                .unwrap(),
            "socks5://127.0.0.1:1080"
        );
    }

    #[test]
    fn proxy_url_parses_env_shapes() {
        let p = ManualProxy::parse("http://user:p%40ss@10.0.0.1:8080").unwrap();
        assert_eq!(p.kind, ProxyKind::Http);
        assert_eq!(p.host, "10.0.0.1");
        assert_eq!(p.port, 8080);
        assert_eq!(p.username, "user");
        assert_eq!(p.password, "p@ss");
        // 不带 scheme：curl 的惯例按 HTTP 处理。
        let p = ManualProxy::parse("proxy.corp:3128").unwrap();
        assert_eq!(p.kind, ProxyKind::Http);
        assert_eq!(p.port, 3128);
        // SOCKS5 的各种写法。
        for text in ["socks5://h:1", "socks5h://h:1", "socks://h:1"] {
            assert_eq!(
                ManualProxy::parse(text).unwrap().kind,
                ProxyKind::Socks5,
                "{text}"
            );
        }
        // 没有端口、空串、未知 scheme 都不算代理。
        assert!(ManualProxy::parse("http://proxy.corp").is_none());
        assert!(ManualProxy::parse("").is_none());
        assert!(ManualProxy::parse("ftp://h:21").is_none());
    }

    #[test]
    fn loopback_is_never_proxied() {
        for host in [
            "localhost",
            "LOCALHOST",
            "127.0.0.1",
            "127.0.0.5",
            "::1",
            "[::1]",
            "printer.local",
        ] {
            assert!(is_loopback(host), "{host}");
        }
        for host in ["example.com", "10.0.0.1", "", "localhost.example.com"] {
            assert!(!is_loopback(host), "{host}");
        }
    }

    #[test]
    fn no_proxy_shapes_follow_curls_rules() {
        let list = "example.com, .internal.net, host:8443, *";
        // `*` 在列表里：全部旁路。
        assert!(bypassed(list, "anything.test", 80));
        // 精确与子域。
        assert!(bypassed("example.com", "example.com", 80));
        assert!(bypassed("example.com", "a.example.com", 80));
        assert!(!bypassed("example.com", "notexample.com", 80));
        // `.` 前缀只认子域。
        assert!(bypassed(".internal.net", "db.internal.net", 80));
        assert!(!bypassed(".internal.net", "internal.net", 80));
        // 带端口的条目只在端口一致时命中。
        assert!(bypassed("host:8443", "host", 8443));
        assert!(!bypassed("host:8443", "host", 443));
        // 裸 IPv6 不能被当成「带端口」拆坏。
        assert!(bypassed("::1", "::1", 80));
        // 空格分隔与空项都容忍。
        assert!(bypassed(" a , , b ", "a", 80));
        assert!(!bypassed("", "a", 80));
    }

    #[test]
    fn manual_proxy_beats_system_proxy() {
        let mut settings = ProxySettings::with_manual(http_proxy());
        settings.use_system = true;
        settings.system_proxy = Some(ManualProxy::new(ProxyKind::Socks5, "sys.proxy", 1080));
        assert_eq!(
            settings.route("example.com", 443),
            ProxyRoute::Proxy {
                kind: ProxyKind::Http,
                host: "proxy.corp".into(),
                port: 3128
            }
        );
    }

    #[test]
    fn system_proxy_is_used_only_when_enabled() {
        let mut settings = ProxySettings {
            system_proxy: Some(ManualProxy::new(ProxyKind::Http, "sys.proxy", 8080)),
            ..ProxySettings::default()
        };
        assert!(settings.route("example.com", 443).is_direct());
        settings.use_system = true;
        assert_eq!(
            settings.route("example.com", 443).endpoint(),
            Some(("sys.proxy", 8080))
        );
    }

    #[test]
    fn loopback_wins_over_a_configured_proxy() {
        let settings = ProxySettings::with_manual(http_proxy());
        assert!(settings.route("127.0.0.1", 18801).is_direct());
        assert!(
            settings
                .route_for("http://localhost:18801/ping")
                .is_direct()
        );
    }

    #[test]
    fn route_for_uses_the_scheme_default_port() {
        let mut settings = ProxySettings::with_manual(http_proxy());
        // `https://h/p` 不写端口：按 443 判断旁路（列表里 `h:443` 才命中）。
        settings.no_proxy = "h.example:443".into();
        assert!(settings.route_for("https://h.example/p").is_direct());
        assert!(!settings.route_for("http://h.example/p").is_direct());
    }

    #[test]
    fn proxy_url_for_carries_credentials() {
        let settings = ProxySettings::with_manual(http_proxy().with_auth("u", "p"));
        assert_eq!(
            settings.proxy_url_for("https://example.com/a").unwrap(),
            "http://u:p@proxy.corp:3128"
        );
        assert!(settings.proxy_url_for("http://127.0.0.1/a").is_none());
        // 无法解析的 URL：直连，不 panic。
        assert!(settings.proxy_url_for("not a url").is_none());
    }

    #[test]
    fn environment_sets_and_clears_proxy_vars() {
        let settings = ProxySettings::with_manual(http_proxy());
        let env = settings.environment("https://example.com/a");
        let get = |key: &str| {
            env.iter()
                .find(|(k, _)| k == key)
                .map(|(_, v)| v.clone())
                .unwrap_or_default()
        };
        assert_eq!(get("HTTPS_PROXY"), "http://proxy.corp:3128");
        assert_eq!(get("ALL_PROXY"), "http://proxy.corp:3128");
        assert_eq!(get("http_proxy"), "http://proxy.corp:3128");
        assert!(get("NO_PROXY").contains("localhost"));

        // 直连：必须把可能继承来的代理**压掉**，否则 scp/rsync 会替用户走代理。
        let direct = ProxySettings::disabled().environment("https://example.com/a");
        let find = |key: &str| {
            direct
                .iter()
                .find(|(k, _)| k == key)
                .map(|(_, v)| v.clone())
        };
        assert_eq!(find("HTTPS_PROXY").as_deref(), Some(""));
        assert_eq!(find("NO_PROXY").as_deref(), Some("*"));
    }

    #[test]
    fn pac_without_a_static_proxy_is_reported_not_faked() {
        let mut settings = ProxySettings {
            use_system: true,
            pac_url: Some("http://wpad/wpad.dat".into()),
            ..ProxySettings::default()
        };
        assert!(settings.pac_unevaluated());
        // 不求值 PAC：只能直连，且这是可上报的已知缺口。
        assert!(settings.route("example.com", 443).is_direct());
        // 有静态代理时就不算缺口（我们退化为静态代理）。
        settings.system_proxy = Some(http_proxy());
        assert!(!settings.pac_unevaluated());
        assert!(!settings.route("example.com", 443).is_direct());
        // 没开系统代理时也不报缺口。
        settings.use_system = false;
        settings.system_proxy = None;
        assert!(!settings.pac_unevaluated());
    }

    #[test]
    fn default_ports_cover_the_supported_schemes() {
        assert_eq!(default_port("https"), 443);
        assert_eq!(default_port("HTTP"), 80);
        assert_eq!(default_port("sftp"), 22);
        assert_eq!(default_port("weird"), 0);
    }
}
