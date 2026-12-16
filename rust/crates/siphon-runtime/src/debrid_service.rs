//! Debrid 网络调用层：把协议层的请求描述真发出去。
//!
//! 协议层 `siphon_protocols::debrid` 只做「构造请求 + 解析应答」的纯逻辑，
//! 这里负责 HTTP 传输。用 workspace 已有的 ureq（与 HTTP 引擎同版本，不新增
//! TLS 栈）。`target_url` 参数用于测试时把端点指向本地 mock server；生产传
//! `None`，走协议层写死的官方端点。
//!
//! **安全纪律**：token 只在内存中作为参数传入请求头，绝不落进任务选项 /
//! `tasks.json`（0644）。持久化交给 `credentials.rs`（0600）。

use siphon_protocols::debrid::{
    DebridAccount, DebridError, DebridLink, DebridProvider, DebridRequest, map_status,
};

/// 发一条 debrid 请求，返回应答体。
///
/// `target_url` 非空时整体替换请求 URL（测试用）；`request.form` 按 query_style
/// 决定拼 query 还是当 form body（ureq 的 `send_form` 会做正确编码，所以协议层
/// 已经编码过的值这里要传原始值——见下方 `send` 的说明）。
fn send(
    request: &DebridRequest,
    token: &str,
    target_url: Option<&str>,
) -> Result<String, DebridError> {
    if token.trim().is_empty() {
        return Err(DebridError::MissingToken);
    }
    let url = target_url.unwrap_or(&request.url);

    // 用 ureq 的 Agent 构造请求，显式设置 method / header。
    // form 值在协议层已按 RFC3986 编码成单个字符串，这里用 `set` 直接拼接
    // query 或 body，避免 ureq 的 send_form 二次编码。
    let call = match request.method {
        "POST" => ureq::post(url),
        _ => ureq::get(url),
    };
    let mut call = call;
    if let Some(auth) = &request.authorization {
        call = call.set("Authorization", auth);
    }
    if request.query_style && !request.form.is_empty() {
        let query = request
            .form
            .iter()
            .map(|(k, v)| format!("{k}={v}"))
            .collect::<Vec<_>>()
            .join("&");
        let joined = if url.contains('?') {
            format!("{url}&{query}")
        } else {
            format!("{url}?{query}")
        };
        // query_style 的请求重建 URL，重新发起。
        return send_raw(ureq::get(&joined));
    }
    if !request.form.is_empty() {
        let body = request
            .form
            .iter()
            .map(|(k, v)| format!("{k}={v}"))
            .collect::<Vec<_>>()
            .join("&");
        call = call.set("Content-Type", "application/x-www-form-urlencoded");
        let result = call.send_string(&body);
        return finish(result);
    }
    send_raw(call)
}

fn send_raw(call: ureq::Request) -> Result<String, DebridError> {
    finish(call.call())
}

fn finish(result: Result<ureq::Response, ureq::Error>) -> Result<String, DebridError> {
    match result {
        Ok(response) => response
            .into_string()
            .map_err(|e| DebridError::Upstream(e.to_string())),
        Err(ureq::Error::Status(code, response)) => {
            // 读一次应答体，错误 JSON 里常有更具体的说明（如 quota）。
            let body = response.into_string().unwrap_or_default();
            Err(map_status(code)
                .unwrap_or_else(|| DebridError::Upstream(format!("HTTP {code}: {body}"))))
        }
        Err(ureq::Error::Transport(t)) => Err(DebridError::Upstream(t.to_string())),
    }
}

/// 把付费链接解成直链。`target_url` 仅测试用。
pub fn unrestrict(
    provider: DebridProvider,
    link: &str,
    token: &str,
    target_url: Option<&str>,
) -> Result<DebridLink, DebridError> {
    let request = provider.unrestrict_request(link, token);
    let body = send(&request, token, target_url)?;
    provider.parse_unrestrict(&body)
}

/// 查询账户状态（设置页「测试连接」用）。`target_url` 仅测试用。
pub fn account(
    provider: DebridProvider,
    token: &str,
    target_url: Option<&str>,
) -> Result<DebridAccount, DebridError> {
    let request = provider.account_request(token);
    let body = send(&request, token, target_url)?;
    provider.parse_account(&body)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::{Read, Write};
    use std::net::TcpListener;

    /// 起一个只应答一次的真 HTTP 服务，返回其 base URL 与线程句柄（产出收到的原始请求）。
    fn serve_once(status: u16, body: &'static str) -> (String, std::thread::JoinHandle<String>) {
        let listener = TcpListener::bind("127.0.0.1:0").expect("bind");
        let addr = listener.local_addr().unwrap();
        let handle = std::thread::spawn(move || {
            let (mut stream, _) = listener.accept().expect("accept");
            stream
                .set_read_timeout(Some(std::time::Duration::from_secs(5)))
                .unwrap();
            let mut raw = Vec::new();
            let mut chunk = [0u8; 4096];
            loop {
                let read = match stream.read(&mut chunk) {
                    Ok(0) | Err(_) => break,
                    Ok(n) => n,
                };
                raw.extend_from_slice(&chunk[..read]);
                let text = String::from_utf8_lossy(&raw);
                if !text.contains("\r\n\r\n") {
                    continue;
                }
                // 简单应答：无 Content-Length 也能靠 Connection: close 结束。
                let head = format!(
                    "HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
                    body.len()
                );
                let _ = stream.write_all(head.as_bytes());
                let _ = stream.write_all(body.as_bytes());
                let _ = stream.flush();
                break;
            }
            String::from_utf8_lossy(&raw).to_string()
        });
        (format!("http://{addr}"), handle)
    }

    #[test]
    fn unrestrict_sends_bearer_and_parses_over_real_socket() {
        let (base, handle) = serve_once(200, r#"{"download":"https://cdn/x.bin","filesize":9}"#);
        let link = unrestrict(
            DebridProvider::RealDebrid,
            "https://h/f.bin",
            "secret-token",
            Some(&base),
        )
        .unwrap();
        assert_eq!(link.url, "https://cdn/x.bin");
        assert_eq!(link.size, Some(9));
        let request = handle.join().unwrap();
        assert!(
            request.contains("Authorization: Bearer secret-token"),
            "请求头带了 token"
        );
        assert!(
            request.contains("link=https%3A%2F%2Fh%2Ff.bin"),
            "表单体编码正确"
        );
    }

    #[test]
    fn http_errors_are_classified() {
        let (base, handle) = serve_once(401, r#"{"error":"bad"}"#);
        let err = unrestrict(
            DebridProvider::RealDebrid,
            "https://h/f.bin",
            "tok",
            Some(&base),
        )
        .unwrap_err();
        assert_eq!(err, DebridError::Unauthorized);
        let _ = handle.join();
    }

    #[test]
    fn empty_token_is_rejected_before_network() {
        let err = unrestrict(
            DebridProvider::RealDebrid,
            "https://h/f.bin",
            "",
            Some("http://127.0.0.1:1"),
        )
        .unwrap_err();
        assert_eq!(err, DebridError::MissingToken);
    }
}
