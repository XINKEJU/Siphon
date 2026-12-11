//! 极薄的 HTTP 层：只发 GET、只收有限大小的响应。
//!
//! 复用 workspace 的 `ureq`（rustls + gzip），不引入第二套 TLS 栈。这一层
//! 不判断信任 —— 地址必须先过 [`crate::source::trusted_url`]。

use std::fs::File;
use std::io::{self, Read, Write};
use std::path::Path;
use std::time::Duration;

use sha2::{Digest, Sha256};

use crate::source::TrustedUrl;

/// 单个响应的上限。更新包是几十 MB 量级，512 MiB 已足够宽松；没有上限时
/// 一个被改写的更新源可以把磁盘写满。
pub const MAX_BODY: u64 = 512 * 1024 * 1024;

#[derive(Debug, thiserror::Error)]
pub enum HttpError {
    #[error("服务器返回 HTTP {0}")]
    Status(u16),
    #[error("网络错误：{0}")]
    Transport(String),
    #[error("响应体超过 {limit} 字节上限，已中止")]
    TooLarge { limit: u64 },
    #[error("读写失败：{0}")]
    Io(#[from] io::Error),
}

/// 一次下载的结果。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Downloaded {
    pub bytes: u64,
    /// 实际落盘字节的 SHA-256（小写 hex）。
    pub sha256: String,
}

pub struct Http {
    agent: ureq::Agent,
    user_agent: String,
}

impl Http {
    pub fn new(user_agent: impl Into<String>) -> Self {
        let user_agent = user_agent.into();
        let agent = ureq::AgentBuilder::new()
            .user_agent(&user_agent)
            .timeout_connect(Duration::from_secs(10))
            // 单次 read 的超时：慢速连接只要还在流动就不会被打断。
            .timeout_read(Duration::from_secs(30))
            .redirects(5)
            .build();
        Self { agent, user_agent }
    }

    pub fn user_agent(&self) -> &str {
        &self.user_agent
    }

    /// 取文本（JSON / Atom / 资产片段 HTML）。
    pub fn get_text(&self, url: &TrustedUrl, accept: &str) -> Result<(u16, String), HttpError> {
        let (status, _, body) = self.get_with(url, accept, &[])?;
        Ok((status, body))
    }

    /// 取文本并保留 `ETag`，用于 GitHub 的条件请求（304 不计入小时配额）。
    pub fn get_with(
        &self,
        url: &TrustedUrl,
        accept: &str,
        extra: &[(&str, &str)],
    ) -> Result<(u16, Option<String>, String), HttpError> {
        let mut request = self.agent.get(&url.raw).set("Accept", accept);
        for (name, value) in extra {
            request = request.set(name, value);
        }
        let response = request.call().map_err(status_or_transport)?;
        let status = response.status();
        let etag = response.header("ETag").map(str::to_string);
        let mut body = String::new();
        response
            .into_reader()
            .take(MAX_BODY)
            .read_to_string(&mut body)?;
        Ok((status, etag, body))
    }

    /// 下载到 `dest`，边写边算摘要。
    ///
    /// 摘要算的是**落盘字节**，而不是解压后的流：两者在服务端做了
    /// `Content-Encoding` 时并不相同，校验必须对文件本身成立。
    /// `progress(已写, 总长)` 的第二个参数来自 `Content-Length`，仅作进度参考。
    pub fn download(
        &self,
        url: &TrustedUrl,
        dest: &Path,
        mut progress: impl FnMut(u64, Option<u64>),
    ) -> Result<Downloaded, HttpError> {
        let response = self
            .agent
            .get(&url.raw)
            .call()
            .map_err(status_or_transport)?;
        let total = response
            .header("Content-Length")
            .and_then(|value| value.parse::<u64>().ok());
        let mut reader = response.into_reader();
        let mut file = File::create(dest)?;
        let mut hasher = Sha256::new();
        let mut buffer = vec![0u8; 256 * 1024];
        let mut written: u64 = 0;
        loop {
            let read = reader.read(&mut buffer)?;
            if read == 0 {
                break;
            }
            written += read as u64;
            if written > MAX_BODY {
                return Err(HttpError::TooLarge { limit: MAX_BODY });
            }
            file.write_all(&buffer[..read])?;
            hasher.update(&buffer[..read]);
            progress(written, total);
        }
        file.flush()?;
        Ok(Downloaded {
            bytes: written,
            sha256: to_hex(&hasher.finalize()),
        })
    }
}

fn status_or_transport(error: ureq::Error) -> HttpError {
    match error {
        ureq::Error::Status(code, _) => HttpError::Status(code),
        ureq::Error::Transport(transport) => HttpError::Transport(transport.to_string()),
    }
}

fn to_hex(bytes: &[u8]) -> String {
    let mut out = String::with_capacity(bytes.len() * 2);
    for byte in bytes {
        out.push_str(&format!("{byte:02x}"));
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn user_agent_is_reported_back() {
        let http = Http::new("Siphon/0.1.0");
        assert_eq!(http.user_agent(), "Siphon/0.1.0");
    }

    #[test]
    fn transport_errors_are_wrapped_not_panicked() {
        let http = Http::new("Siphon/test");
        // 绕过策略层单独测传输层：策略会拒绝 127.0.0.1，这里手工构造一个
        // 「已通过策略」的地址，验证连接失败被包装成 Transport 而不是 panic。
        let direct = TrustedUrl {
            raw: "https://127.0.0.1:9/never".to_string(),
            host: "127.0.0.1".to_string(),
        };
        let outcome = http.get_text(&direct, "application/json");
        assert!(matches!(outcome, Err(HttpError::Transport(_))));
    }
}
