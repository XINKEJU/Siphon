//! PAC（Proxy Auto-Config）指令解析。
//!
//! 移植自 `macos/Sources/Siphon/Protocols/PACResolver.swift` 的**纯解析部分**。
//!
//! PAC 脚本定义 `FindProxyForURL(url, host) -> String`，返回值是 `;` 分隔的
//! 回退列表，例如 `"PROXY proxy.example:8080; DIRECT"` 或
//! `"SOCKS5 127.0.0.1:1080"`。这里把它解析成有序的 [`Directive`]，调用方按顺序
//! 取第一个网络栈支持的那一条。
//!
//! # 未移植的部分（明确记录）
//!
//! **脚本求值**依赖 JavaScriptCore（Swift 版）或一个内嵌 JS 引擎
//! （Rust 侧可选 `boa_engine` / `rquickjs`，属 C 级依赖）。本模块**只**提供
//! 指令解析，因此：
//! - 调用方需要自己实现 [`PacEvaluator`]（把 `FindProxyForURL` 的返回值交给
//!   [`parse`]）；
//! - Swift 版注入的 PAC 辅助函数（`dnsDomainIs` / `shExpMatch` / `isInNet` …）
//!   属于 JS 运行时环境，不在这里。
//!
//! 这样切分是为了让「解析」这一半可以完全离线、确定性测试，而把「要不要为一个
//! PAC 脚本付出一整个 JS 引擎的体积」这个决策留给上层。

/// 一条解析后的指令。
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Directive {
    /// `PROXY host:port` —— HTTP/HTTPS 代理。
    Proxy { host: String, port: u16 },
    /// `SOCKS` / `SOCKS5` / `SOCKS4`。
    Socks {
        host: String,
        port: u16,
        version: u8,
    },
    /// `HTTP host:port` —— 与 `PROXY` 同义。
    Http { host: String, port: u16 },
    /// `HTTPS host:port`。
    Https { host: String, port: u16 },
    /// `DIRECT` —— 不走代理。
    Direct,
}

impl Directive {
    /// 是否是 `DIRECT`（终端「不代理」回退）。
    pub const fn is_direct(&self) -> bool {
        matches!(self, Self::Direct)
    }

    /// 代理主机与端口；`DIRECT` 返回 `None`。
    pub fn endpoint(&self) -> Option<(&str, u16)> {
        match self {
            Self::Proxy { host, port }
            | Self::Socks { host, port, .. }
            | Self::Http { host, port }
            | Self::Https { host, port } => Some((host.as_str(), *port)),
            Self::Direct => None,
        }
    }
}

/// 脚本求值后端：给定 `(url, host)` 返回 `FindProxyForURL` 的原始字符串。
pub trait PacEvaluator {
    /// 返回 `None` 表示脚本出错或没有返回可用字符串（等价于 Swift 的 `[]`）。
    fn find_proxy_for_url(&self, url: &str, host: &str) -> Option<String>;
}

/// 解析 PAC 结果字符串。
///
/// 处理 `PROXY`、`HTTP`、`HTTPS`、`SOCKS`/`SOCKS5`/`SOCKS4` 与 `DIRECT`，
/// 忽略空白与未知记号。
pub fn parse(result: &str) -> Vec<Directive> {
    let mut out = Vec::new();
    for token in result.split(';') {
        // 与 Swift 的 `split(separator: " ")` 一致：丢弃空片段，
        // 否则 `"; DIRECT"` 会被拆成 `["", "DIRECT"]` 而把 DIRECT 误判成未知记号。
        let parts: Vec<&str> = token
            .split(' ')
            .map(str::trim)
            .filter(|p| !p.is_empty())
            .collect();
        let Some(kind) = parts.first() else { continue };
        let kind = kind.to_ascii_uppercase();
        let endpoint = parts.get(1).and_then(|s| split_host_port(s));
        match (kind.as_str(), endpoint) {
            ("DIRECT", _) => out.push(Directive::Direct),
            ("PROXY", Some((h, p))) => out.push(Directive::Proxy { host: h, port: p }),
            ("HTTP", Some((h, p))) => out.push(Directive::Http { host: h, port: p }),
            ("HTTPS", Some((h, p))) => out.push(Directive::Https { host: h, port: p }),
            ("SOCKS" | "SOCKS4" | "SOCKS5", Some((h, p))) => out.push(Directive::Socks {
                host: h,
                port: p,
                version: if kind == "SOCKS4" { 4 } else { 5 },
            }),
            // 未知记号或缺少合法 host:port —— 跳过。
            _ => {}
        }
    }
    out
}

/// 拆分 `host:port`（host 本身可以是 IPv6 字面量 `[::1]:8080`）。
fn split_host_port(s: &str) -> Option<(String, u16)> {
    if let Some(rest) = s.strip_prefix('[') {
        let close = rest.find(']')?;
        let host = &rest[..close];
        let tail = &rest[close + 1..];
        let port = tail.strip_prefix(':')?.parse().ok()?;
        return Some((host.to_string(), port));
    }
    let colon = s.rfind(':')?;
    let port: u16 = s[colon + 1..].parse().ok()?;
    Some((s[..colon].to_string(), port))
}

/// 用求值后端解析一个 URL 的代理决策。
pub fn resolve(evaluator: &dyn PacEvaluator, url: &str, host: &str) -> Vec<Directive> {
    match evaluator.find_proxy_for_url(url, host) {
        Some(raw) => parse(&raw),
        None => Vec::new(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_proxy_chain() {
        assert_eq!(
            parse("PROXY proxy.example:8080; DIRECT"),
            vec![
                Directive::Proxy {
                    host: "proxy.example".into(),
                    port: 8080
                },
                Directive::Direct
            ]
        );
    }

    #[test]
    fn parses_every_kind() {
        assert_eq!(
            parse("PROXY a:1; HTTP b:2; HTTPS c:3; SOCKS d:4; SOCKS4 e:5; SOCKS5 f:6; DIRECT"),
            vec![
                Directive::Proxy {
                    host: "a".into(),
                    port: 1
                },
                Directive::Http {
                    host: "b".into(),
                    port: 2
                },
                Directive::Https {
                    host: "c".into(),
                    port: 3
                },
                Directive::Socks {
                    host: "d".into(),
                    port: 4,
                    version: 5
                },
                Directive::Socks {
                    host: "e".into(),
                    port: 5,
                    version: 4
                },
                Directive::Socks {
                    host: "f".into(),
                    port: 6,
                    version: 5
                },
                Directive::Direct,
            ]
        );
    }

    #[test]
    fn kind_is_case_insensitive_and_whitespace_tolerated() {
        assert_eq!(
            parse("  proxy   a:1 ;direct  "),
            vec![
                Directive::Proxy {
                    host: "a".into(),
                    port: 1
                },
                Directive::Direct
            ]
        );
    }

    #[test]
    fn skips_unknown_and_malformed_tokens() {
        assert_eq!(
            parse("FOO bar; PROXY; PROXY a; PROXY a:notaport; SOCKS5 [::1]:1080"),
            vec![Directive::Socks {
                host: "::1".into(),
                port: 1080,
                version: 5
            }]
        );
        assert!(parse("").is_empty());
        assert!(parse(";;;").is_empty());
    }

    #[test]
    fn ipv6_literals() {
        assert_eq!(
            parse("PROXY [2001:db8::1]:3128"),
            vec![Directive::Proxy {
                host: "2001:db8::1".into(),
                port: 3128
            }]
        );
        // 缺端口的 IPv6 字面量被跳过。
        assert!(parse("PROXY [::1]").is_empty());
    }

    #[test]
    fn direct_only_result() {
        let d = parse("DIRECT");
        assert_eq!(d.len(), 1);
        assert!(d[0].is_direct());
        assert_eq!(d[0].endpoint(), None);
    }

    #[test]
    fn resolve_uses_the_evaluator() {
        struct Fixed(&'static str);
        impl PacEvaluator for Fixed {
            fn find_proxy_for_url(&self, _url: &str, _host: &str) -> Option<String> {
                Some(self.0.to_string())
            }
        }
        struct Broken;
        impl PacEvaluator for Broken {
            fn find_proxy_for_url(&self, _url: &str, _host: &str) -> Option<String> {
                None
            }
        }
        assert_eq!(
            resolve(&Fixed("PROXY p:1; DIRECT"), "https://x/y", "x"),
            vec![
                Directive::Proxy {
                    host: "p".into(),
                    port: 1
                },
                Directive::Direct
            ]
        );
        assert!(resolve(&Broken, "https://x/y", "x").is_empty());
    }
}
