//! Native Messaging 消息分发：浏览器消息 → 回环控制面 → 帧应答。
//!
//! 与 Swift `SiphonNM/main.swift` 等价：显式 `type` 与 MDM 扁平消息两族、
//! 401 单次刷新、下载类消息可触发启动、视频类消息在读循环外处理。

use std::env;
use std::io::{self, Stdout, Write};
use std::process::Command;
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::Duration;

use serde_json::{Map, Value, json};

use crate::framing::write_message;
use crate::token::TokenCache;
use crate::transport::{ControlClient, ControlResponse};

/// Rust 版本地控制面默认端口（与 Swift 17801 错位 1000）。
pub const DEFAULT_CONTROL_PORT: u16 = 18801;
/// 关闭下载类消息的自动启动。
pub const NO_AUTOSTART_ENV: &str = "SIPHON_NM_NO_AUTOSTART";
/// 覆盖控制面端口。
pub const CONTROL_PORT_ENV: &str = "SIPHON_LOCAL_API_PORT";
/// 启动命令；未设置时不自动启动（Rust 应用尚未提供可启动 bundle）。
pub const LAUNCH_COMMAND_ENV: &str = "SIPHON_NM_LAUNCH_COMMAND";

#[derive(Debug, Clone)]
pub struct GatewayConfig {
    pub control_port: u16,
    pub autostart: bool,
    pub request_timeout: Duration,
    pub video_timeout: Duration,
    pub app_label: String,
    pub ready_attempts: u32,
    pub ready_interval: Duration,
}

impl Default for GatewayConfig {
    fn default() -> Self {
        Self {
            control_port: DEFAULT_CONTROL_PORT,
            autostart: true,
            request_timeout: Duration::from_secs(6),
            video_timeout: Duration::from_secs(60),
            app_label: "Siphon".to_string(),
            ready_attempts: 50,
            ready_interval: Duration::from_millis(200),
        }
    }
}

impl GatewayConfig {
    pub fn from_env() -> Self {
        let mut config = Self::default();
        if let Some(port) = env::var(CONTROL_PORT_ENV)
            .ok()
            .and_then(|raw| raw.parse::<u16>().ok())
        {
            config.control_port = port;
        }
        if env::var(NO_AUTOSTART_ENV).as_deref() == Ok("1") {
            config.autostart = false;
        }
        config
    }
}

/// 应用启动器。Rust 版尚未提供已安装的 bundle，默认 Noop；显式设置
/// `SIPHON_NM_LAUNCH_COMMAND` 后才允许下载类消息触发启动。
pub trait AppLauncher: Send + Sync {
    /// 返回是否真的发起了启动；false 时网关不会等待端口就绪。
    fn launch(&self) -> bool;
}

#[derive(Debug, Default)]
pub struct NoopLauncher;

impl AppLauncher for NoopLauncher {
    fn launch(&self) -> bool {
        false
    }
}

#[derive(Debug, Clone)]
pub struct CommandLauncher {
    program: String,
    args: Vec<String>,
}

impl CommandLauncher {
    pub fn new(program: impl Into<String>, args: Vec<String>) -> Self {
        Self {
            program: program.into(),
            args,
        }
    }

    pub fn from_env() -> Option<Self> {
        let raw = env::var(LAUNCH_COMMAND_ENV).ok()?;
        let mut parts = raw.split_whitespace();
        let program = parts.next()?;
        Some(Self::new(program, parts.map(str::to_owned).collect()))
    }
}

impl AppLauncher for CommandLauncher {
    fn launch(&self) -> bool {
        Command::new(&self.program)
            .args(&self.args)
            .status()
            .map(|s| s.success())
            .unwrap_or(false)
    }
}

/// 网关主体。`W` 是 stdout（或测试里的缓冲区），由 `Mutex` 串行化写入。
pub struct Gateway<W: Write + Send> {
    writer: Mutex<W>,
    client: Arc<dyn ControlClient>,
    tokens: Arc<TokenCache>,
    launcher: Arc<dyn AppLauncher>,
    config: GatewayConfig,
}

impl<W: Write + Send> Gateway<W> {
    pub fn new(
        writer: W,
        client: Arc<dyn ControlClient>,
        tokens: Arc<TokenCache>,
        launcher: Arc<dyn AppLauncher>,
        config: GatewayConfig,
    ) -> Self {
        Self {
            writer: Mutex::new(writer),
            client,
            tokens,
            launcher,
            config,
        }
    }

    pub fn with_stdout(
        client: Arc<dyn ControlClient>,
        tokens: Arc<TokenCache>,
        launcher: Arc<dyn AppLauncher>,
        config: GatewayConfig,
    ) -> Gateway<Stdout> {
        Gateway::new(io::stdout(), client, tokens, launcher, config)
    }

    /// 处理一条消息并写出恰好一帧应答。
    pub fn handle(&self, message: &Value) {
        let reply = self.dispatch(message);
        self.respond(&reply);
    }

    fn respond(&self, reply: &Value) {
        if let Ok(mut writer) = self.writer.lock() {
            let _ = write_message(&mut *writer, reply);
        }
    }

    fn dispatch(&self, message: &Value) -> Value {
        match message.get("type").and_then(Value::as_str).unwrap_or("") {
            "ping" => self.handle_ping(),
            "recent" => self.handle_recent(),
            "video" => self.handle_video(message),
            "add" => self.handle_legacy_add(message),
            _ => self.handle_flat(message),
        }
    }

    /// 视频类消息必须在读循环之外调用，避免数秒的 yt-dlp 解析阻塞后续消息。
    pub fn is_video_handoff(message: &Value) -> bool {
        is_true(message.get("video"))
            || message.get("type").and_then(Value::as_str) == Some("video")
    }

    fn handle_ping(&self) -> Value {
        let response = self
            .client
            .request("GET", "/ping", None, None, self.config.request_timeout);
        if response.status != 200 {
            return failure(response.status, &response.body);
        }
        if self.tokens.current().is_none() {
            return json!({
                "ok": false,
                "why": "not-running",
                "error": "未找到本地令牌文件，请在 Siphon 设置 → 集成 中开启本地控制接口并重新生成令牌"
            });
        }
        json!({"ok": true, "app": self.config.app_label})
    }

    fn handle_recent(&self) -> Value {
        let response = self.authed("GET", "/recent", None, self.config.request_timeout);
        let Some(object) = success_object(&response) else {
            return failure(response.status, &response.body);
        };
        json!({
            "ok": true,
            "recent": object.get("recent").cloned().unwrap_or_else(|| json!([]))
        })
    }

    fn handle_rules(&self, message: &Value) -> Value {
        let response = self.authed("POST", "/rules", Some(message), self.config.request_timeout);
        match success_object(&response) {
            Some(object) => object,
            None => failure(response.status, &response.body),
        }
    }

    fn handle_act(&self, act: &Value) -> Value {
        let response = self.authed("POST", "/act", Some(act), self.config.request_timeout);
        match success_object(&response) {
            Some(object) => object,
            None => failure(response.status, &response.body),
        }
    }

    fn handle_video(&self, message: &Value) -> Value {
        let response = self.handoff_call(
            "POST",
            "/browser/video",
            Some(message),
            self.config.video_timeout,
        );
        match success_object(&response) {
            Some(object) => object,
            None => failure(response.status, &response.body),
        }
    }

    fn handle_handoff(&self, message: &Value) -> Value {
        if non_empty_str(message.get("url")).is_none() {
            return json!({"ok": false, "why": "refused", "error": "missing url"});
        }
        // 非空检查即全部前置条件；请求体原样转发。
        let response = self.handoff_call(
            "POST",
            "/browser/add",
            Some(message),
            self.config.request_timeout,
        );
        if success_object(&response).and_then(|object| object.get("ok").and_then(Value::as_bool))
            == Some(true)
        {
            json!({"ok": true})
        } else {
            failure(response.status, &response.body)
        }
    }

    fn handle_legacy_add(&self, message: &Value) -> Value {
        let mut payload = Map::new();
        for key in ["url", "name", "checksum"] {
            if let Some(value) = message.get(key).and_then(Value::as_str) {
                payload.insert(key.to_string(), json!(value));
            }
        }
        if let Some(headers) = string_map(message.get("headers")) {
            payload.insert("headers".to_string(), headers);
        }
        if let Some(mirrors) = message
            .get("mirrors")
            .and_then(Value::as_array)
            .filter(|mirrors| !mirrors.is_empty())
        {
            let all_strings: Option<Vec<&str>> = mirrors.iter().map(Value::as_str).collect();
            if let Some(mirrors) = all_strings {
                payload.insert("mirrors".to_string(), json!(mirrors));
            }
        }
        let body = Value::Object(payload);
        let response = self.handoff_call("POST", "/add", Some(&body), self.config.request_timeout);
        if response.status == 200 {
            json!({"ok": true})
        } else {
            failure(response.status, &response.body)
        }
    }

    fn handle_flat(&self, message: &Value) -> Value {
        if is_true(message.get("hello")) || is_true(message.get("rules")) {
            self.handle_rules(message)
        } else if is_true(message.get("video")) {
            self.handle_video(message)
        } else if message.get("recent").is_some() {
            self.handle_recent()
        } else if let Some(act) = message.get("downloadAct").filter(|value| value.is_object()) {
            self.handle_act(act)
        } else if message.get("url").is_some_and(Value::is_string) {
            self.handle_handoff(message)
        } else if message.get("action").and_then(Value::as_str) == Some("recent") {
            self.handle_recent()
        } else {
            json!({"ok": false, "error": "unknown message"})
        }
    }

    /// 带令牌的请求。401 时丢弃缓存并重读一次（令牌旋转无需重启浏览器）。
    fn authed(
        &self,
        method: &str,
        path: &str,
        body: Option<&Value>,
        timeout: Duration,
    ) -> ControlResponse {
        let token = self.tokens.current();
        let mut response = self
            .client
            .request(method, path, body, token.as_deref(), timeout);
        if response.status == 401 {
            self.tokens.invalidate();
            let token = self.tokens.current();
            response = self
                .client
                .request(method, path, body, token.as_deref(), timeout);
        }
        response
    }

    /// 下载类专用：连接失败时可启动应用并重试一次。
    fn handoff_call(
        &self,
        method: &str,
        path: &str,
        body: Option<&Value>,
        timeout: Duration,
    ) -> ControlResponse {
        let response = self.authed(method, path, body, timeout);
        if response.status != 0 || !self.config.autostart || !self.launcher.launch() {
            return response;
        }
        for _ in 0..self.config.ready_attempts {
            let ping = self
                .client
                .request("GET", "/ping", None, None, self.config.request_timeout);
            if ping.status == 200 {
                break;
            }
            thread::sleep(self.config.ready_interval);
        }
        self.tokens.invalidate();
        self.authed(method, path, body, timeout)
    }
}

/// 控制面失败映射，逐字对齐 Swift `failure(_:_:)`。
pub fn failure(status: u16, body: &[u8]) -> Value {
    if status == 0 {
        return json!({
            "ok": false,
            "why": "not-running",
            "error": "Siphon 未运行或本地控制接口未开启"
        });
    }
    if status == 401 || status == 403 {
        return json!({
            "ok": false,
            "why": "not-running",
            "error": "本地令牌无效。请在 Siphon 设置 → 集成 中确认本地控制接口已开启"
        });
    }
    let reason = response_error(body);
    let error = if reason.is_empty() {
        format!("Siphon 返回 HTTP {status}")
    } else {
        reason
    };
    json!({
        "ok": false,
        "why": if status >= 500 { "not-running" } else { "refused" },
        "error": error
    })
}

fn response_error(body: &[u8]) -> String {
    if let Some(error) = serde_json::from_slice::<Value>(body)
        .ok()
        .and_then(|value| {
            value
                .get("error")
                .and_then(Value::as_str)
                .map(str::to_owned)
        })
    {
        return error;
    }
    String::from_utf8_lossy(body).trim().to_owned()
}

fn success_object(response: &ControlResponse) -> Option<Value> {
    if response.status == 200 {
        response.json_object()
    } else {
        None
    }
}

fn is_true(value: Option<&Value>) -> bool {
    match value {
        Some(Value::Bool(true)) => true,
        Some(Value::Number(n)) => n.as_f64().is_some_and(|n| n != 0.0),
        _ => false,
    }
}

fn non_empty_str(value: Option<&Value>) -> Option<&str> {
    value.and_then(Value::as_str).filter(|s| !s.is_empty())
}

fn string_map(value: Option<&Value>) -> Option<Value> {
    let object = value?.as_object()?;
    let mut result = Map::new();
    for (key, value) in object {
        result.insert(key.clone(), json!(value.as_str()?));
    }
    Some(Value::Object(result))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn failure_mapping_matches_swift() {
        assert_eq!(failure(0, b"")["why"], "not-running");
        assert_eq!(
            failure(401, b"")["error"],
            "本地令牌无效。请在 Siphon 设置 → 集成 中确认本地控制接口已开启"
        );
        assert_eq!(failure(403, b"")["why"], "not-running");
        assert_eq!(failure(500, br#"{"error":"boom"}"#)["why"], "not-running");
        assert_eq!(failure(500, br#"{"error":"boom"}"#)["error"], "boom");
        assert_eq!(failure(400, b"raw text")["why"], "refused");
        assert_eq!(failure(400, b"")["error"], "Siphon 返回 HTTP 400");
    }

    #[test]
    fn truthy_flat_flags_accept_booleans_and_numbers() {
        assert!(is_true(Some(&json!(true))));
        assert!(is_true(Some(&json!(1))));
        assert!(!is_true(Some(&json!(0))));
        assert!(!is_true(Some(&json!("true"))));
        assert!(!is_true(None));
    }

    #[test]
    fn video_detection_covers_both_message_families() {
        assert!(Gateway::<Vec<u8>>::is_video_handoff(
            &json!({"video": true})
        ));
        assert!(Gateway::<Vec<u8>>::is_video_handoff(
            &json!({"type": "video"})
        ));
        assert!(!Gateway::<Vec<u8>>::is_video_handoff(
            &json!({"type": "ping"})
        ));
    }
}
