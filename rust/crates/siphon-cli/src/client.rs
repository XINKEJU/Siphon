//! 与回环控制面通信的最薄一层。
//!
//! 两个实现：[`HttpTransport`] 真的发请求，测试用假实现记录调用。命令逻辑只
//! 依赖 [`Transport`] trait，因此「哪个命令打哪个路径、发什么体、怎么读应答」
//! 全部可以离线断言 —— 不需要起一个 Siphon。

use std::path::Path;

use serde_json::Value;
use siphon_core::local_auth;
use siphon_core::product::identity;

/// 默认端点。Swift 版是 `17801`，Rust 版错位到 `18801`（见 DEVELOPMENT.md §4.4）。
pub const DEFAULT_ENDPOINT: &str = "http://127.0.0.1:18801";

/// 端点环境变量（测试与隧道用；Swift 版硬编码，这里多一条逃生口）。
pub const ENDPOINT_ENV: &str = "SIPHON_API_ENDPOINT";

/// 令牌环境变量（与 Swift 同名，脚本可以直用）。
pub const TOKEN_ENV: &str = "SIPHON_TOKEN";

/// 三种失败，对应三个退出码。
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum CliError {
    /// 连不上（应用没启动、端口不对）。
    Connection,
    /// 401（令牌缺失或错）。
    Auth,
    /// 服务端答复了，但表示失败（非法参数、不支持、任务不存在）。
    Api(String),
}

impl CliError {
    /// 稳定退出码：0 成功 / 1 用法 / 2 连接 / 3 API / 4 鉴权。
    pub fn exit_code(&self) -> i32 {
        match self {
            Self::Connection => 2,
            Self::Auth => 4,
            Self::Api(_) => 3,
        }
    }

    /// 给 stderr 的文案（不含 `error: ` 前缀）。
    pub fn message(&self) -> String {
        match self {
            Self::Connection => "cannot connect to Siphon. Is the app running?".to_string(),
            Self::Auth => {
                "unauthorized. Set SIPHON_TOKEN or check Settings → Integration.".to_string()
            }
            Self::Api(message) => message.clone(),
        }
    }
}

/// 控制面的两种调用。
pub trait Transport {
    fn get(&self, path: &str) -> Result<Value, CliError>;
    fn post(&self, path: &str, body: &Value) -> Result<Value, CliError>;
}

/// 真实 HTTP 实现。
pub struct HttpTransport {
    endpoint: String,
    token: String,
    agent: ureq::Agent,
}

impl HttpTransport {
    pub fn new(endpoint: impl Into<String>, token: impl Into<String>) -> Self {
        // 连接 10 秒、读 120 秒：`/video/info` 要等 yt-dlp 解析完页面，
        // 10 秒不够；其余路径都在毫秒级返回。
        let agent = ureq::AgentBuilder::new()
            .timeout_connect(std::time::Duration::from_secs(10))
            .timeout_read(std::time::Duration::from_secs(120))
            .build();
        Self {
            endpoint: endpoint.into().trim_end_matches('/').to_string(),
            token: token.into(),
            agent,
        }
    }

    /// 从环境变量取端点与令牌。
    ///
    /// 令牌优先级：显式 `SIPHON_TOKEN`（空串也是明确的「不带令牌」）
    /// → 数据目录的 0600 bootstrap 文件（与 Native Messaging 网关同源）
    /// → 空串。后者让 CLI 在宿主没启动时给出「连不上」而不是「鉴权失败」。
    pub fn from_env() -> Self {
        let endpoint = std::env::var(ENDPOINT_ENV)
            .ok()
            .filter(|value| !value.trim().is_empty())
            .unwrap_or_else(|| DEFAULT_ENDPOINT.to_string());
        let token = std::env::var(TOKEN_ENV)
            .ok()
            .or_else(|| token_from_data_dir(&identity::data_dir()))
            .unwrap_or_default();
        Self::new(endpoint, token)
    }

    fn url(&self, path: &str) -> String {
        format!("{}{}", self.endpoint, path)
    }

    fn authorize(&self, request: ureq::Request) -> ureq::Request {
        if self.token.is_empty() {
            request
        } else {
            request.set("Authorization", &format!("Bearer {}", self.token))
        }
    }

    /// 把一次 ureq 往返翻译成 `Value` 或 [`CliError`]。
    ///
    /// 三条判定顺序不能换：
    /// 1. **401 先判**。它也是「HTTP 错误」，但退出码是 4 而不是 3 ——
    ///    脚本靠它决定「该去设置里拿令牌」还是「该改链接」。
    /// 2. **`ok:false` 也是失败**。本服务端的错误约定是 HTTP 200 + `ok:false`
    ///    （浏览器扩展读 `ok` 不读状态码），只看状态码会让
    ///    `torrent-rename` 打印 `ok` 而实际什么也没做。
    /// 3. 最后才是状态码。
    fn finish(&self, result: Result<ureq::Response, ureq::Error>) -> Result<Value, CliError> {
        let (status, text) = match result {
            Ok(response) => (
                response.status(),
                response.into_string().unwrap_or_default(),
            ),
            Err(ureq::Error::Status(code, response)) => {
                (code, response.into_string().unwrap_or_default())
            }
            // 传输层失败：DNS、连接被拒、超时。这就是「应用没启动」。
            Err(ureq::Error::Transport(_)) => return Err(CliError::Connection),
        };
        if status == 401 {
            return Err(CliError::Auth);
        }
        let value: Value = match serde_json::from_str(&text) {
            Ok(value) => value,
            Err(_) => {
                return Err(CliError::Api(if status >= 400 {
                    format!("HTTP {status}")
                } else {
                    "invalid response".to_string()
                }));
            }
        };
        if status >= 400 {
            return Err(CliError::Api(message_of(&value, status)));
        }
        if value.get("ok").and_then(Value::as_bool) == Some(false) {
            return Err(CliError::Api(message_of(&value, status)));
        }
        Ok(value)
    }
}

impl Transport for HttpTransport {
    fn get(&self, path: &str) -> Result<Value, CliError> {
        let request = self.authorize(self.agent.get(&self.url(path)));
        self.finish(request.call())
    }

    fn post(&self, path: &str, body: &Value) -> Result<Value, CliError> {
        let request = self
            .authorize(self.agent.post(&self.url(path)))
            .set("Content-Type", "application/json");
        self.finish(request.send_string(&body.to_string()))
    }
}

/// 从数据目录读宿主写的 0600 令牌文件。规则与网关共用，不另写一份。
pub fn token_from_data_dir(dir: &Path) -> Option<String> {
    local_auth::read_token_file(&dir.join(local_auth::DEFAULT_FILE_NAME))
}

/// 从应答里取最有用的一句话。
///
/// `code` 与 `error` 都有时拼成 `code: message`：`unsupported: librqbit 没有…`
/// 比单独一句 `不要试了` 有用，比单独一个 `unsupported` 也更有用。
fn message_of(value: &Value, status: u16) -> String {
    let message = value
        .get("error")
        .and_then(Value::as_str)
        .or_else(|| value.get("note").and_then(Value::as_str));
    let code = value.get("code").and_then(Value::as_str);
    match (code, message) {
        (Some(code), Some(message)) => format!("{code}: {message}"),
        (None, Some(message)) => message.to_string(),
        (Some(code), None) => code.to_string(),
        (None, None) => format!("HTTP {status}"),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn messages_prefer_code_and_text_together() {
        assert_eq!(
            message_of(&json!({"code": "unsupported", "error": "no entry"}), 200),
            "unsupported: no entry"
        );
        assert_eq!(message_of(&json!({"error": "boom"}), 400), "boom");
        assert_eq!(message_of(&json!({"code": "not_found"}), 404), "not_found");
        // 什么都没说：至少报状态码，而不是空串。
        assert_eq!(message_of(&json!({"ok": false}), 500), "HTTP 500");
    }

    #[test]
    fn exit_codes_are_the_documented_ones() {
        assert_eq!(CliError::Connection.exit_code(), 2);
        assert_eq!(CliError::Auth.exit_code(), 4);
        assert_eq!(CliError::Api("x".into()).exit_code(), 3);
    }

    #[test]
    fn bootstrap_token_is_read_with_the_gateway_rules() {
        let dir = tempfile::tempdir().unwrap();
        assert_eq!(token_from_data_dir(dir.path()), None);
        let path = dir.path().join(local_auth::DEFAULT_FILE_NAME);
        local_auth::write_token_file(&path, "cli-token").unwrap();
        assert_eq!(
            token_from_data_dir(dir.path()).as_deref(),
            Some("cli-token")
        );

        // 权限宽松的文件不算数：本地其他用户可能塞了一个假令牌。
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            std::fs::set_permissions(&path, std::fs::Permissions::from_mode(0o644)).unwrap();
            assert_eq!(token_from_data_dir(dir.path()), None);
        }
    }

    #[test]
    fn endpoint_trailing_slash_is_normalised() {
        let client = HttpTransport::new("http://127.0.0.1:9999/", "");
        assert_eq!(client.url("/ping"), "http://127.0.0.1:9999/ping");
    }
}
