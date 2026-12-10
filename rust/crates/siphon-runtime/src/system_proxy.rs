//! 系统代理发现：环境变量 → macOS `scutil --proxy` → Windows 注册表。
//!
//! 为什么不用 `CFNetworkCopySystemProxySettings`（Swift 版的做法）：那要拖进
//! `core-foundation`。`scutil --proxy` 是同一个系统配置的文本出口，解析代码
//! 二十行，而且**可以拿固定文本来测**（真调系统 API 的版本在 CI 上没法测）。
//!
//! 三档顺序（先到先得）：
//!
//! 1. **环境变量** `HTTPS_PROXY` / `HTTP_PROXY` / `ALL_PROXY`（+ `NO_PROXY`）——
//!    命令行启动、容器、CI 都靠这个，跨平台一致，优先级最高（显式覆盖）；
//! 2. **macOS**：`scutil --proxy`（静态代理或 PAC 地址）；
//! 3. **Windows**：`HKCU\...\Internet Settings` 的 `ProxyEnable` / `ProxyServer`
//!    / `AutoConfigURL` / `ProxyOverride`。
//!
//! Linux 没有统一的「系统代理」概念（GNOME/KDE 各有一套），只认环境变量，
//! 这一点在文档里明说，不做假装。
//!
//! 全部失败时返回 [`Discovered::none`]：直连。**不猜、不编**。

use siphon_protocols::proxy::{ManualProxy, ProxyKind};

/// 一次发现的结果。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Discovered {
    /// 静态代理（HTTP 或 SOCKS5）。
    pub proxy: Option<ManualProxy>,
    /// PAC 脚本地址（存在的意思是「系统想用 PAC」，本实现不求值）。
    pub pac_url: Option<String>,
    /// 系统给的旁路列表（可能为空）。
    pub no_proxy: String,
    /// 哪儿来的：`"env"` / `"scutil"` / `"registry"` / `"none"`。
    pub source: &'static str,
}

impl Discovered {
    pub const fn none() -> Self {
        Self {
            proxy: None,
            pac_url: None,
            no_proxy: String::new(),
            source: "none",
        }
    }

    /// 什么都没发现。
    pub fn is_empty(&self) -> bool {
        self.proxy.is_none() && self.pac_url.is_none()
    }
}

/// 按平台顺序发现。**不发网络请求**，最多起一个 `scutil` / `reg` 子进程。
///
/// `use_system` 为假时只读环境变量（不碰系统设置）：那是一档可能起子进程、
/// 在某些环境（沙箱、CI、无桌面会话）会慢甚至失败的读操作。
pub fn discover(use_system: bool) -> Discovered {
    let from_env = from_environment(|key| std::env::var(key).ok());
    if !from_env.is_empty() {
        return from_env;
    }
    if !use_system {
        return Discovered::none();
    }
    platform_discover()
}

/// 从环境变量读（`lookup` 便于测试注入）。
pub fn from_environment(lookup: impl Fn(&str) -> Option<String>) -> Discovered {
    let pick = |keys: &[&str]| -> Option<String> {
        keys.iter()
            .find_map(|key| lookup(key))
            .map(|value| value.trim().to_string())
            .filter(|value| !value.is_empty())
    };
    // `HTTPS_PROXY` 优先于 `HTTP_PROXY`：绝大多数下载走 https。
    let raw = pick(&[
        "HTTPS_PROXY",
        "https_proxy",
        "HTTP_PROXY",
        "http_proxy",
        "ALL_PROXY",
        "all_proxy",
    ]);
    let no_proxy = pick(&["NO_PROXY", "no_proxy"]).unwrap_or_default();
    let Some(raw) = raw else {
        return Discovered {
            no_proxy,
            source: "env",
            ..Discovered::none()
        };
    };
    if raw.eq_ignore_ascii_case("none") {
        // `ALL_PROXY=none` 是「明确不用代理」的写法。
        return Discovered {
            no_proxy,
            source: "env",
            ..Discovered::none()
        };
    }
    match ManualProxy::parse(&raw) {
        Some(proxy) => Discovered {
            proxy: Some(proxy),
            pac_url: None,
            no_proxy,
            source: "env",
        },
        None => Discovered {
            no_proxy,
            source: "env",
            ..Discovered::none()
        },
    }
}

#[cfg(target_os = "macos")]
fn platform_discover() -> Discovered {
    let text = run(&["--proxy"], "scutil").unwrap_or_default();
    let (proxy, pac_url, no_proxy) = parse_scutil(&text);
    Discovered {
        source: if proxy.is_some() || pac_url.is_some() {
            "scutil"
        } else {
            "none"
        },
        proxy,
        pac_url,
        no_proxy,
    }
}

#[cfg(target_os = "windows")]
fn platform_discover() -> Discovered {
    const KEY: &str = r"HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    let text = run(&["query", KEY], "reg").unwrap_or_default();
    let (proxy, pac_url, no_proxy) = parse_registry(&text);
    Discovered {
        source: if proxy.is_some() || pac_url.is_some() {
            "registry"
        } else {
            "none"
        },
        proxy,
        pac_url,
        no_proxy,
    }
}

#[cfg(not(any(target_os = "macos", target_os = "windows")))]
fn platform_discover() -> Discovered {
    // Linux / BSD：没有统一的系统代理存储，只认环境变量（上面已经试过）。
    Discovered::none()
}

/// 起一个只读子进程并取 stdout。失败（命令不存在、非 0 退出）一律 `None`。
fn run(args: &[&str], program: &str) -> Option<String> {
    let output = std::process::Command::new(program)
        .args(args)
        .output()
        .ok()?;
    if !output.status.success() {
        return None;
    }
    Some(String::from_utf8_lossy(&output.stdout).into_owned())
}

/// 解析 `scutil --proxy` 的输出。
///
/// 形状（真实输出，`<array>` 里是指数编号的条目）：
///
/// ```text
/// <dictionary> {
///   ExceptionsList : <array> {
///     0 : *.local
///     1 : 169.254/16
///   }
///   HTTPEnable : 1
///   HTTPPort : 8888
///   HTTPProxy : 127.0.0.1
///   HTTPSEnable : 1
///   ...
///   ProxyAutoConfigEnable : 1
///   ProxyAutoConfigURLString : http://wpad/wpad.dat
/// }
/// ```
pub fn parse_scutil(text: &str) -> (Option<ManualProxy>, Option<String>, String) {
    let mut https: (Option<String>, Option<u16>, bool) = (None, None, false);
    let mut http: (Option<String>, Option<u16>, bool) = (None, None, false);
    let mut socks: (Option<String>, Option<u16>, bool) = (None, None, false);
    let mut pac: Option<String> = None;
    let mut pac_enabled = false;
    let mut exceptions: Vec<String> = Vec::new();
    let mut in_exceptions = false;

    for line in text.lines() {
        let line = line.trim();
        if line.is_empty() {
            continue;
        }
        if in_exceptions {
            if line.starts_with('}') {
                in_exceptions = false;
                continue;
            }
            // `0 : *.local`
            if let Some((_, value)) = line.split_once(':') {
                let value = unquote(value.trim());
                if !value.is_empty() {
                    exceptions.push(value);
                }
            }
            continue;
        }
        let Some((key, value)) = line.split_once(" : ") else {
            continue;
        };
        let key = key.trim();
        let value = value.trim();
        if value.starts_with("<array>") {
            if key == "ExceptionsList" {
                in_exceptions = true;
            }
            continue;
        }
        let value = unquote(value);
        match key {
            "HTTPSEnable" => https.2 = value != "0",
            "HTTPSProxy" => https.0 = non_empty(&value),
            "HTTPSPort" => https.1 = value.parse().ok(),
            "HTTPEnable" => http.2 = value != "0",
            "HTTPProxy" => http.0 = non_empty(&value),
            "HTTPPort" => http.1 = value.parse().ok(),
            "SOCKSEnable" => socks.2 = value != "0",
            "SOCKSProxy" => socks.0 = non_empty(&value),
            "SOCKSPort" => socks.1 = value.parse().ok(),
            "ProxyAutoConfigEnable" => pac_enabled = value != "0",
            "ProxyAutoConfigURLString" => pac = non_empty(&value),
            _ => {}
        }
    }

    // 与 Swift `systemProxy` 一致：HTTPS 优先，其次 HTTP，再次 SOCKS5。
    let proxy = if https.2 {
        build(ProxyKind::Http, &https)
    } else if http.2 {
        build(ProxyKind::Http, &http)
    } else if socks.2 {
        build(ProxyKind::Socks5, &socks)
    } else {
        None
    };
    let pac_url = pac_enabled.then_some(pac).flatten();
    (proxy, pac_url, exceptions.join(","))
}

fn build(kind: ProxyKind, slot: &(Option<String>, Option<u16>, bool)) -> Option<ManualProxy> {
    let host = slot.0.clone()?;
    let port = slot.1?;
    let proxy = ManualProxy::new(kind, host, port);
    proxy.is_valid().then_some(proxy)
}

fn non_empty(value: &str) -> Option<String> {
    (!value.is_empty()).then(|| value.to_string())
}

fn unquote(value: &str) -> String {
    let trimmed = value.trim();
    let trimmed = trimmed.strip_prefix('"').unwrap_or(trimmed);
    let trimmed = trimmed.strip_suffix('"').unwrap_or(trimmed);
    trimmed.trim().to_string()
}

/// 解析 `reg query ...\Internet Settings` 的输出。
///
/// 形状：
///
/// ```text
/// HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Internet Settings
///     AutoConfigURL    REG_SZ    http://wpad/wpad.dat
///     ProxyEnable    REG_DWORD    0x1
///     ProxyOverride    REG_SZ    *.local;<local>
///     ProxyServer    REG_SZ    http=1.2.3.4:8080;https=1.2.3.4:8080
/// ```
pub fn parse_registry(text: &str) -> (Option<ManualProxy>, Option<String>, String) {
    let mut enabled = false;
    let mut server: Option<String> = None;
    let mut pac: Option<String> = None;
    let mut override_list = String::new();

    for line in text.lines() {
        let mut parts = line.split_whitespace();
        let Some(name) = parts.next() else { continue };
        let Some(kind) = parts.next() else { continue };
        if !kind.starts_with("REG_") {
            continue;
        }
        // 值里可能有空格（`ProxyServer` 一般没有，但 `Override` 可能被写坏），
        // 因此把剩下的全拼回去。
        let value = parts.collect::<Vec<_>>().join(" ");
        match name {
            "ProxyEnable" => enabled = value.trim() != "0" && value.trim() != "0x0",
            "ProxyServer" => server = non_empty(value.trim()),
            "AutoConfigURL" => pac = non_empty(value.trim()),
            "ProxyOverride" => override_list = value,
            _ => {}
        }
    }

    let proxy = if enabled {
        server.as_deref().and_then(parse_registry_server)
    } else {
        None
    };
    // `<local>` 是 IE 时代的「旁路本地地址」写法，回环本来就直连，去掉它。
    let no_proxy = override_list
        .split(';')
        .map(|entry| entry.trim())
        .filter(|entry| !entry.is_empty() && *entry != "<local>")
        .collect::<Vec<_>>()
        .join(",");
    (proxy, pac, no_proxy)
}

/// `ProxyServer` 的两种写法：`host:port` 或 `scheme=host:port;scheme=host:port`。
///
/// 选择顺序与 `parse_scutil` 一致：`https=` → `http=` → `socks=`（浏览器对
/// https 与 http 会分别用各自的入口，我们只有一个代理位，先取 https 入口）。
fn parse_registry_server(value: &str) -> Option<ManualProxy> {
    if !value.contains('=') {
        return ManualProxy::parse(value);
    }
    let mut https: Option<ManualProxy> = None;
    let mut http: Option<ManualProxy> = None;
    let mut socks: Option<ManualProxy> = None;
    for pair in value.split(';') {
        let Some((scheme, endpoint)) = pair.split_once('=') else {
            continue;
        };
        let endpoint = endpoint.trim();
        if endpoint.is_empty() {
            continue;
        }
        match scheme.trim().to_ascii_lowercase().as_str() {
            "https" => https = https.or(ManualProxy::parse(&format!("http://{endpoint}"))),
            "http" => http = http.or(ManualProxy::parse(&format!("http://{endpoint}"))),
            "socks" | "socks5" => {
                socks = socks.or(ManualProxy::parse(&format!("socks5://{endpoint}")));
            }
            _ => {}
        }
    }
    https.or(http).or(socks)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::HashMap;

    fn lookup<'a>(map: &'a HashMap<&'a str, &'a str>) -> impl Fn(&str) -> Option<String> + 'a {
        move |key| map.get(key).map(|value| value.to_string())
    }

    #[test]
    fn environment_proxy_is_read_from_the_usual_variables() {
        let map = HashMap::from([
            ("HTTPS_PROXY", "http://corp:3128"),
            ("NO_PROXY", "corp.internal"),
        ]);
        let found = from_environment(lookup(&map));
        assert_eq!(found.source, "env");
        assert_eq!(found.proxy.as_ref().unwrap().host, "corp");
        assert_eq!(found.proxy.as_ref().unwrap().port, 3128);
        assert_eq!(found.no_proxy, "corp.internal");
    }

    #[test]
    fn https_proxy_wins_over_http_proxy() {
        let map = HashMap::from([("HTTP_PROXY", "http://a:1"), ("HTTPS_PROXY", "http://b:2")]);
        assert_eq!(from_environment(lookup(&map)).proxy.unwrap().port, 2);
    }

    #[test]
    fn proxy_none_means_explicitly_direct() {
        let map = HashMap::from([("ALL_PROXY", "none")]);
        let found = from_environment(lookup(&map));
        assert!(found.proxy.is_none());
        assert!(found.is_empty());
    }

    #[test]
    fn garbage_environment_value_is_ignored_not_fatal() {
        let map = HashMap::from([("HTTP_PROXY", "not-a-proxy")]);
        assert!(from_environment(lookup(&map)).proxy.is_none());
        // 空值也算没配。
        let map = HashMap::from([("HTTP_PROXY", "   ")]);
        assert!(from_environment(lookup(&map)).proxy.is_none());
    }

    const SCUTIL: &str = r#"<dictionary> {
  ExceptionsList : <array> {
    0 : *.local
    1 : 169.254/16
  }
  FTPPassive : 1
  HTTPEnable : 1
  HTTPPort : 8888
  HTTPProxy : 127.0.0.1
  HTTPSEnable : 1
  HTTPSPort : 8888
  HTTPSProxy : 127.0.0.1
  ProxyAutoConfigEnable : 1
  ProxyAutoConfigURLString : http://wpad.example/wpad.dat
  SOCKSEnable : 0
  SOCKSPort : 0
}
"#;

    #[test]
    fn scutil_output_yields_the_https_proxy_and_the_pac_url() {
        let (proxy, pac, no_proxy) = parse_scutil(SCUTIL);
        let proxy = proxy.unwrap();
        assert_eq!(proxy.kind, ProxyKind::Http);
        assert_eq!(proxy.host, "127.0.0.1");
        assert_eq!(proxy.port, 8888);
        assert_eq!(pac.as_deref(), Some("http://wpad.example/wpad.dat"));
        assert_eq!(no_proxy, "*.local,169.254/16");
    }

    #[test]
    fn scutil_disabled_flags_do_not_produce_a_proxy() {
        let text =
            "<dictionary> {\n  HTTPEnable : 0\n  HTTPProxy : 10.0.0.1\n  HTTPPort : 8080\n}\n";
        let (proxy, pac, no_proxy) = parse_scutil(text);
        assert!(proxy.is_none());
        assert!(pac.is_none());
        assert_eq!(no_proxy, "");
    }

    #[test]
    fn scutil_socks_is_used_when_http_is_absent() {
        let text =
            "<dictionary> {\n  SOCKSEnable : 1\n  SOCKSProxy : 127.0.0.1\n  SOCKSPort : 1080\n}\n";
        let proxy = parse_scutil(text).0.unwrap();
        assert_eq!(proxy.kind, ProxyKind::Socks5);
        assert_eq!(proxy.port, 1080);
    }

    const REGISTRY: &str = r#"
HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Internet Settings
    AutoConfigURL    REG_SZ    http://wpad.example/wpad.dat
    MigrateProxy    REG_DWORD    0x1
    ProxyEnable    REG_DWORD    0x1
    ProxyOverride    REG_SZ    *.local;<local>;10.*
    ProxyServer    REG_SZ    http=10.1.2.3:8080;https=10.1.2.3:8443
"#;

    #[test]
    fn registry_output_yields_an_http_proxy() {
        let (proxy, pac, no_proxy) = parse_registry(REGISTRY);
        let proxy = proxy.unwrap();
        // `https=` 段优先：浏览器对 https 会走它，我们只有一个代理位。
        assert_eq!(proxy.kind, ProxyKind::Http);
        assert_eq!(proxy.host, "10.1.2.3");
        assert_eq!(proxy.port, 8443);
        assert_eq!(pac.as_deref(), Some("http://wpad.example/wpad.dat"));
        // `<local>` 被丢掉，其余保留。
        assert_eq!(no_proxy, "*.local,10.*");
    }

    #[test]
    fn registry_proxy_disabled_or_plain_server() {
        let disabled = "    ProxyEnable    REG_DWORD    0x0\n    ProxyServer    REG_SZ    h:1\n";
        assert!(parse_registry(disabled).0.is_none());
        let plain = "    ProxyEnable    REG_DWORD    0x1\n    ProxyServer    REG_SZ    h:3128\n";
        let proxy = parse_registry(plain).0.unwrap();
        assert_eq!(proxy.host, "h");
        assert_eq!(proxy.port, 3128);
        // 只有 socks 段时用 SOCKS5。
        let socks = "    ProxyEnable    REG_DWORD    0x1\n    ProxyServer    REG_SZ    socks=127.0.0.1:1080\n";
        assert_eq!(parse_registry(socks).0.unwrap().kind, ProxyKind::Socks5);
    }

    #[test]
    fn empty_registry_text_is_not_an_error() {
        let (proxy, pac, no_proxy) = parse_registry("");
        assert!(proxy.is_none());
        assert!(pac.is_none());
        assert_eq!(no_proxy, "");
    }
}
