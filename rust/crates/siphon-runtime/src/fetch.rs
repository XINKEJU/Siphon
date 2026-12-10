//! 真实 HTTP 抓取：给预解析阶段（站点适配器 / 播放列表 / Metalink）用的 [`Fetcher`]。
//!
//! 为什么放在组合根而不是 `siphon-protocols`：协议层刻意「零 I/O」
//! （见 `siphon-protocols` 的 crate 文档），这样归一化规则可以完全离线、
//! 确定性地测试。真实网络访问只能在组合根出现。
//!
//! 与下载引擎的区别：这里抓的是**页面/文档**（几百 KB 的 HTML、JSON），不是
//! 文件本体。所以有两条硬约束：
//!
//! 1. **大小上限**：超过 [`MAX_BODY`] 直接报错，而不是把几百 MB 读进内存
//!    —— 用户误把直链交给适配器时，这就是最后一道闸。
//! 2. **不跟随无限重定向**：ureq 默认最多 5 跳，超过即错误。

use std::io::Read;
use std::sync::Arc;

use siphon_protocols::{FetchError, Fetcher, Uri};

use crate::proxy::{ProxyRouter, SharedProxy};

/// 单个页面/文档的读取上限（16 MiB）。
///
/// archive.org 的条目元数据在「几千个文件」的量级上会到几 MB，16 MiB 留有余量；
/// 真正的文件下载不该走这条路。
pub const MAX_BODY: u64 = 16 * 1024 * 1024;

/// 桌面浏览器 UA。站点适配器面对的是**网页**，默认 UA 被反爬挡掉的概率很高。
pub(crate) const DESKTOP_UA: &str = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) \
                          AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Safari/605.1.15";

/// 基于 `ureq` 的 [`Fetcher`] 实现。
///
/// 代理由 [`crate::ProxyRouter`] 按 URL 决定（回环与 `NO_PROXY` 直连），
/// 因此同一个抓取器可以同时服务「走公司代理的远端页面」与「本机测试服务器」。
#[derive(Clone)]
pub struct HttpFetcher {
    proxy: SharedProxy,
}

impl Default for HttpFetcher {
    fn default() -> Self {
        Self::new()
    }
}

impl HttpFetcher {
    /// 直连（不读任何代理配置）。
    pub fn new() -> Self {
        Self::with_proxy(Arc::new(ProxyRouter::disabled()))
    }

    /// 用给定代理路由器。`HttpFetcher::new()` 等价于传 `ProxyRouter::disabled()`。
    pub fn with_proxy(proxy: SharedProxy) -> Self {
        Self { proxy }
    }

    fn get(&self, url: &Uri, headers: &[(String, String)]) -> Result<Vec<u8>, FetchError> {
        let agent = self.proxy.agent_for(&url.to_string());
        let mut req = agent.get(&url.to_string());
        let mut has_ua = false;
        for (k, v) in headers {
            if k.eq_ignore_ascii_case("user-agent") {
                has_ua = true;
            }
            req = req.set(k, v);
        }
        if !has_ua {
            req = req.set("User-Agent", DESKTOP_UA);
        }
        match req.call() {
            Ok(resp) => {
                let mut body = Vec::new();
                // 多读一个字节即可判定「超限」，不必把整个大文件读进来。
                resp.into_reader()
                    .take(MAX_BODY + 1)
                    .read_to_end(&mut body)
                    .map_err(|e| FetchError::Transport(e.to_string()))?;
                if body.len() as u64 > MAX_BODY {
                    return Err(FetchError::Transport(format!(
                        "响应超过 {MAX_BODY} 字节上限：{url}"
                    )));
                }
                Ok(body)
            }
            // 非 2xx/3xx：站点适配器要求这种情况必须是错误（`Upstream`），
            // 而不是拿错误页的 HTML 去解析。
            Err(ureq::Error::Status(code, _)) => Err(FetchError::Status(code)),
            Err(ureq::Error::Transport(t)) => Err(FetchError::Transport(t.to_string())),
        }
    }
}

impl Fetcher for HttpFetcher {
    fn fetch_text(&self, url: &Uri, headers: &[(String, String)]) -> Result<String, FetchError> {
        // 页面编码由站点决定；HTML 里的 charset 声明不在这里转换（适配器按
        // UTF-8 处理，非 UTF-8 字节走有损替换），这与 Swift 版 `String(data:encoding:)`
        // 失败后回退的行为一致。
        let body = self.fetch_bytes(url, headers)?;
        Ok(String::from_utf8_lossy(&body).into_owned())
    }

    fn fetch_bytes(&self, url: &Uri, headers: &[(String, String)]) -> Result<Vec<u8>, FetchError> {
        self.get(url, headers)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::{BufRead, BufReader, Write};
    use std::net::TcpListener;
    use std::sync::mpsc;

    /// 起一个只应答一次的本地 HTTP 服务器，返回 (地址, 收到的请求行+头)。
    fn serve_once(status: &str, body: &'static str) -> (String, mpsc::Receiver<Vec<String>>) {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let addr = format!("http://{}", listener.local_addr().unwrap());
        let status = status.to_string();
        let (tx, rx) = mpsc::channel();
        std::thread::spawn(move || {
            let (stream, _) = listener.accept().unwrap();
            let mut reader = BufReader::new(stream.try_clone().unwrap());
            let mut lines = Vec::new();
            loop {
                let mut line = String::new();
                if reader.read_line(&mut line).unwrap_or(0) == 0 {
                    break;
                }
                let trimmed = line.trim_end().to_string();
                if trimmed.is_empty() {
                    break;
                }
                lines.push(trimmed);
            }
            let mut stream = stream;
            let resp = format!(
                "HTTP/1.1 {status}\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                body.len()
            );
            let _ = stream.write_all(resp.as_bytes());
            let _ = tx.send(lines);
        });
        (addr, rx)
    }

    fn uri(s: &str) -> Uri {
        Uri::parse(s).unwrap()
    }

    #[test]
    fn fetches_body_and_sends_desktop_ua_by_default() {
        let (addr, seen) = serve_once("200 OK", "<html>ok</html>");
        let fetcher = HttpFetcher::new();
        let body = fetcher
            .fetch_text(&uri(&format!("{addr}/page")), &[])
            .unwrap();
        assert_eq!(body, "<html>ok</html>");
        let lines = seen.recv().unwrap();
        assert!(lines[0].starts_with("GET /page "));
        assert!(
            lines
                .iter()
                .any(|l| l.eq_ignore_ascii_case("user-agent: Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Safari/605.1.15")
                    || l.to_ascii_lowercase().starts_with("user-agent: mozilla/5.0")),
            "{lines:?}"
        );
    }

    #[test]
    fn caller_user_agent_wins() {
        let (addr, seen) = serve_once("200 OK", "x");
        let fetcher = HttpFetcher::new();
        fetcher
            .fetch_bytes(
                &uri(&format!("{addr}/p")),
                &[("User-Agent".to_string(), "Siphon/1.0".to_string())],
            )
            .unwrap();
        let lines = seen.recv().unwrap();
        let ua: Vec<_> = lines
            .iter()
            .filter(|l| l.to_ascii_lowercase().starts_with("user-agent:"))
            .collect();
        assert_eq!(ua.len(), 1, "{lines:?}");
        assert!(ua[0].ends_with("Siphon/1.0"), "{lines:?}");
    }

    #[test]
    fn non_2xx_is_a_status_error_not_a_body() {
        let (addr, _seen) = serve_once("404 Not Found", "missing");
        let err = HttpFetcher::new()
            .fetch_text(&uri(&format!("{addr}/nope")), &[])
            .unwrap_err();
        assert_eq!(err, FetchError::Status(404));
    }

    /// 起一个「假代理」：收到的是**绝对 URL** 的请求行，应答固定正文。
    ///
    /// 用它就能在不解析任何真实主机名的前提下证明「流量确实走了代理」——
    /// 目标主机 `proxied.invalid` 是故意不可解析的。
    fn serve_proxy(body: &'static str) -> (u16, mpsc::Receiver<String>) {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        let (tx, rx) = mpsc::channel();
        std::thread::spawn(move || {
            let (stream, _) = listener.accept().unwrap();
            let mut reader = BufReader::new(stream.try_clone().unwrap());
            let mut line = String::new();
            let _ = reader.read_line(&mut line);
            let mut stream = stream;
            let resp = format!(
                "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                body.len()
            );
            let _ = stream.write_all(resp.as_bytes());
            let _ = tx.send(line.trim_end().to_string());
        });
        (port, rx)
    }

    fn router_with_proxy(port: u16) -> SharedProxy {
        Arc::new(ProxyRouter::new(
            siphon_protocols::ProxySettings::with_manual(siphon_protocols::ManualProxy::new(
                siphon_protocols::ProxyKind::Http,
                "127.0.0.1",
                port,
            )),
        ))
    }

    #[test]
    fn fetch_goes_through_the_configured_proxy() {
        let (port, seen) = serve_proxy("<html>via proxy</html>");
        let fetcher = HttpFetcher::with_proxy(router_with_proxy(port));
        // `proxied.invalid` 不存在也不该被解析：走代理时 URL 原样交给代理。
        let body = fetcher
            .fetch_text(&uri("http://proxied.invalid/page"), &[])
            .unwrap();
        assert_eq!(body, "<html>via proxy</html>");
        let line = seen.recv().unwrap();
        assert_eq!(line, "GET http://proxied.invalid/page HTTP/1.1", "{line}");
    }

    #[test]
    fn loopback_bypasses_the_proxy() {
        // 代理端口填一个**没人监听**的地址：一旦走了代理就必然失败。
        let (addr, _seen) = serve_once("200 OK", "direct");
        let fetcher = HttpFetcher::with_proxy(router_with_proxy(9));
        let body = fetcher
            .fetch_text(&uri(&format!("{addr}/local")), &[])
            .unwrap();
        assert_eq!(body, "direct");
    }
}
