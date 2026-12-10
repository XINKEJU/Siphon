//! `RangeProbe` 的真实实现：为「路径点不出文件名」的链接问一次
//! `Content-Disposition`。
//!
//! 策略按协议层的 [`PROBE_PLAN`](siphon_protocols::remote_filename::PROBE_PLAN)：
//! 先 HEAD；HEAD 被拒（405/403）或没给头，再发一个只取 1 字节的
//! `GET` + `Range: bytes=0-0`。顺序与请求头白名单在协议层，这里只负责真实网络。
//!
//! 三条工程约束：
//!
//! 1. **不读正文**。探测要的是响应头；GET 兜底靠 `Range` 限定为 1 字节，
//!    拿到响应就丢弃，不会把文件读进内存。
//! 2. **超时短于抓取器**。探测在「加任务」的同步路径上，10 秒连不上就放弃
//!    —— 文件名拿不到退化成 `download-<id>` 也能下，不值得让用户干等 20 秒。
//! 3. **状态码也是答复**。404 不是「网络不可用」，上层要能区分并在两种探测
//!    之间继续；只有传输层错误才返回 `None`。

use std::collections::HashMap;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use siphon_protocols::remote_filename::{ProbeResponse, RangeProbe};

use crate::fetch::DESKTOP_UA;
use crate::proxy::{ProxyRouter, SharedProxy, build_agent_with};

/// 探测连接/读取超时。
const PROBE_CONNECT_TIMEOUT: Duration = Duration::from_secs(10);
const PROBE_READ_TIMEOUT: Duration = Duration::from_secs(10);

/// 基于 `ureq` 的探测后端。
///
/// 与 [`crate::HttpFetcher`] 共用 [`ProxyRouter`]：探测与抓取必须走同一条网络
/// 路径，否则「能抓页面但探测拿到 403」会被误判成站点不给文件名。
///
/// Agent 自己缓存（键是代理串）：探测要 10 秒超时，与抓取器的 20 秒不同，
/// 不能直接借 [`ProxyRouter::agent_for`]。
#[derive(Clone)]
pub struct HttpProbe {
    proxy: SharedProxy,
    agents: Arc<Mutex<HashMap<String, ureq::Agent>>>,
}

impl Default for HttpProbe {
    fn default() -> Self {
        Self::new()
    }
}

impl HttpProbe {
    /// 直连。
    pub fn new() -> Self {
        Self::with_proxy(Arc::new(ProxyRouter::disabled()))
    }

    pub fn with_proxy(proxy: SharedProxy) -> Self {
        Self {
            proxy,
            agents: Arc::new(Mutex::new(HashMap::new())),
        }
    }

    fn agent(&self, url: &str) -> ureq::Agent {
        let proxy = self.proxy.proxy_url_for(url);
        let key = proxy.clone().unwrap_or_default();
        if let Ok(cache) = self.agents.lock()
            && let Some(agent) = cache.get(&key)
        {
            return agent.clone();
        }
        let agent = build_agent_with(
            proxy.as_deref(),
            PROBE_CONNECT_TIMEOUT,
            PROBE_READ_TIMEOUT,
            PROBE_READ_TIMEOUT,
        );
        if let Ok(mut cache) = self.agents.lock() {
            cache.insert(key, agent.clone());
        }
        agent
    }

    fn call(
        &self,
        url: &str,
        method: &str,
        range: Option<&str>,
        headers: &[(String, String)],
    ) -> Option<ProbeResponse> {
        let agent = self.agent(url);
        let mut req = if method.eq_ignore_ascii_case("HEAD") {
            agent.head(url)
        } else {
            agent.get(url)
        };
        if let Some(range) = range {
            req = req.set("Range", range);
        }
        let mut has_ua = false;
        for (k, v) in headers {
            if k.eq_ignore_ascii_case("user-agent") {
                has_ua = true;
            }
            // `dir` / `out` 之类内部键已被协议层过滤，这里可以照直转发。
            req = req.set(k, v);
        }
        if !has_ua {
            req = req.set("User-Agent", DESKTOP_UA);
        }
        let read_cd = |resp: &ureq::Response| ProbeResponse {
            status: resp.status(),
            content_disposition: resp.header("content-disposition").map(str::to_string),
        };
        match req.call() {
            Ok(resp) => Some(read_cd(&resp)),
            Err(ureq::Error::Status(code, resp)) => Some(ProbeResponse {
                status: code,
                content_disposition: resp.header("content-disposition").map(str::to_string),
            }),
            Err(ureq::Error::Transport(_)) => None,
        }
    }
}

impl RangeProbe for HttpProbe {
    fn probe(
        &self,
        url: &str,
        method: &str,
        range: Option<&str>,
        headers: &[(String, String)],
    ) -> Option<ProbeResponse> {
        self.call(url, method, range, headers)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use siphon_protocols::remote_filename::suggested_name;
    use std::io::{BufRead, BufReader, Write};
    use std::net::TcpListener;
    use std::sync::mpsc;

    /// 起一个按顺序应答 `script` 的本地服务器；每项是 (状态行, 额外头)。
    /// 返回 (地址, 收到的请求行)。
    fn serve(
        script: Vec<(&'static str, Option<&'static str>)>,
    ) -> (String, mpsc::Receiver<String>) {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let addr = format!("http://{}", listener.local_addr().unwrap());
        let (tx, rx) = mpsc::channel();
        std::thread::spawn(move || {
            for (status, cd) in script {
                let Ok((stream, _)) = listener.accept() else {
                    return;
                };
                let mut reader = BufReader::new(stream.try_clone().unwrap());
                let mut request_line = String::new();
                loop {
                    let mut line = String::new();
                    if reader.read_line(&mut line).unwrap_or(0) == 0 {
                        break;
                    }
                    if line.trim_end().is_empty() {
                        break;
                    }
                    if request_line.is_empty() {
                        request_line = line.trim_end().to_string();
                    }
                }
                let extra = cd
                    .map(|cd| format!("Content-Disposition: {cd}\r\n"))
                    .unwrap_or_default();
                let mut stream = stream;
                let resp = format!(
                    "HTTP/1.1 {status}\r\n{extra}Content-Length: 1\r\nConnection: close\r\n\r\nx"
                );
                let _ = stream.write_all(resp.as_bytes());
                let _ = tx.send(request_line);
            }
        });
        (addr, rx)
    }

    #[test]
    fn head_is_enough_when_the_server_answers_it() {
        let (addr, seen) = serve(vec![(
            "200 OK",
            Some("attachment; filename=\"report.pdf\""),
        )]);
        let probe = HttpProbe::new();
        let name = suggested_name(&probe, &format!("{addr}/download?id=9"), &[]);
        assert_eq!(name.as_deref(), Some("report.pdf"));
        assert!(seen.recv().unwrap().starts_with("HEAD "));
    }

    #[test]
    fn rejected_head_falls_back_to_a_one_byte_range_get() {
        // 405 且不带头 → 协议层会再发一次 GET。
        let (addr, seen) = serve(vec![
            ("405 Method Not Allowed", None),
            (
                "206 Partial Content",
                Some("attachment; filename=\"a.bin\""),
            ),
        ]);
        let probe = HttpProbe::new();
        let name = suggested_name(&probe, &format!("{addr}/file/"), &[]);
        assert_eq!(name.as_deref(), Some("a.bin"));
        assert!(seen.recv().unwrap().starts_with("HEAD "));
        assert!(seen.recv().unwrap().starts_with("GET "));
    }

    #[test]
    fn transport_failure_is_reported_as_no_answer() {
        // 端口上没有东西：连接失败 → None（不是 0 状态码）。
        let addr = {
            let listener = TcpListener::bind("127.0.0.1:0").unwrap();
            let a = listener.local_addr().unwrap();
            drop(listener);
            format!("http://{a}")
        };
        assert!(suggested_name(&HttpProbe::new(), &format!("{addr}/download"), &[]).is_none());
    }
}
