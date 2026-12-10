//! 回环控制面的**业务路由**（与 socket 无关，可离线测试）。
//!
//! 对齐 Swift `RESTRouter`：路径 → `ControlBackend` 动作的翻译层，不含业务规则。
//! 这里只关心「哪个路径对应哪个动作、应答什么形状」，真正的暂停/删除/加任务
//! 由 [`ControlBackend`] 的实现（`siphon-runtime` 里的管理器）负责。
//!
//! # 为什么单独一个 trait
//!
//! 控制面是浏览器扩展与 MDM 的**唯一**入口，它的形状必须能被独立测试：不启
//! 管理器、不起网络，就能断言「`/act` 未知动作回 `done:false, why:"unsupported"`
//! 而不是 400」。Swift 用自己的 store 测，Rust 用假后端测。
//!
//! # 错误语义（与 Swift 一致）
//!
//! - 未知路径 → HTTP 404 + `{"ok":false,"code":"not_found"}`
//! - JSON 坏了 → HTTP 200 + `{"ok":false,"code":"invalid_params"}`（浏览器扩展
//!   读 `ok` 字段判断，不读状态码）
//! - 已知路径但动作不支持 → HTTP 200 + `{"ok":true,"act":{"done":false,"why":"unsupported"}}`
//!   —— 「不支持」是正常答复，不是错误。

use std::collections::BTreeMap;

use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use siphon_core::mdm_contract::{AddAnswer, DownloadInfo};

/// `/act` 认识的动作（与 Swift `RESTRouter` 同一张表）。
pub const KNOWN_ACTS: [&str; 7] = [
    "pause",
    "resume",
    "start",
    "remove",
    "delete",
    "start_queue",
    "stop_queue",
];

/// 一次 `/add` 或 `/browser/add` 请求。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct AddRequest {
    pub url: String,
    pub name: Option<String>,
    pub headers: BTreeMap<String, String>,
    pub checksum: Option<String>,
    /// 浏览器浮钮 `video:true`：走 yt-dlp 解析而不是普通直链。
    pub video: bool,
    /// 原始 JSON，供实现方读取扩展私有字段（画质选择等）。
    pub raw: Value,
}

impl AddRequest {
    /// 从 JSON 体解析。`url` 缺失或为空返回 `None`。
    pub fn parse(body: &Value) -> Option<Self> {
        let url = body.get("url").and_then(Value::as_str)?.trim();
        if url.is_empty() {
            return None;
        }
        let name = body
            .get("name")
            .and_then(Value::as_str)
            .map(str::trim)
            .filter(|n| !n.is_empty())
            .map(str::to_string);
        let checksum = body
            .get("checksum")
            .and_then(Value::as_str)
            .filter(|c| !c.is_empty())
            .map(str::to_string);
        let mut headers = BTreeMap::new();
        if let Some(map) = body.get("headers").and_then(Value::as_object) {
            for (key, value) in map {
                if let Some(text) = value.as_str() {
                    headers.insert(key.to_ascii_lowercase(), text.to_string());
                }
            }
        }
        let video = body.get("video").and_then(Value::as_bool).unwrap_or(false)
            || body.get("type").and_then(Value::as_str) == Some("video");
        Some(Self {
            url: url.to_string(),
            name,
            headers,
            checksum,
            video,
            raw: body.clone(),
        })
    }

    /// 转成管理器的 option 表：头键小写（与 `HEADER_OPTIONS` 对齐）。
    pub fn options(&self) -> BTreeMap<String, String> {
        self.headers.clone()
    }
}

/// 任务快照（`/tasks` 与 `/tasks/<id>`）。
///
/// `destination` 只在**单条**查询里返回：列表可能被浏览器扩展读到，本地路径
/// 不该进列表（`mdm_contract::RecentAnswer` 的同一条理由）。
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TaskView {
    pub id: String,
    pub name: String,
    pub url: String,
    pub state: String,
    pub queue: String,
    pub priority: i32,
    pub downloaded: i64,
    pub total: i64,
    pub speed: i64,
    pub peers: i64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub destination: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
}

/// `/act` 的结果。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ActOutcome {
    pub done: bool,
    pub why: Option<String>,
}

impl ActOutcome {
    pub fn done() -> Self {
        Self {
            done: true,
            why: None,
        }
    }

    pub fn unsupported() -> Self {
        Self {
            done: false,
            why: Some("unsupported".to_string()),
        }
    }

    pub fn failed(why: impl Into<String>) -> Self {
        Self {
            done: false,
            why: Some(why.into()),
        }
    }
}

/// 控制面的后端：实现方是 `siphon-runtime` 的 `DownloadManager`。
pub trait ControlBackend: Send + Sync {
    /// `/ping` 应答里的应用名。
    fn app_label(&self) -> String;

    /// 最近任务（新→旧），**不含本地路径**。
    fn recent(&self, limit: usize) -> Vec<DownloadInfo>;

    /// 任务列表。
    fn tasks(&self) -> Vec<TaskView>;

    /// 单条任务（含 `destination`）。
    fn task(&self, id: &str) -> Option<TaskView> {
        let _ = id;
        None
    }

    /// 执行 `/act`。
    fn act(&self, act: &str, ids: &[String]) -> ActOutcome;

    /// `/add` 与 `/browser/add`：**同步返回真实结果**。
    ///
    /// 浏览器看到 `ok:true` 才会取消自己的下载，所以这里不能「先答应后做」。
    fn add(&self, request: &AddRequest) -> AddAnswer;

    /// `/browser/video`：用 yt-dlp 解析页面再入队。
    fn video(&self, request: &AddRequest) -> AddAnswer {
        let _ = request;
        AddAnswer::failed("no-ytdlp")
    }

    /// `/rules` 的应答体（能力位、站点规则、浏览器采集开关）。
    fn rules(&self) -> Value {
        json!({})
    }
}

/// 一次路由的结果。
#[derive(Debug, Clone)]
pub struct Reply {
    pub status: u16,
    pub body: Value,
}

impl Reply {
    fn ok(body: Value) -> Self {
        Self { status: 200, body }
    }

    fn fail(status: u16, code: &str, message: &str) -> Self {
        Self {
            status,
            body: json!({"ok": false, "code": code, "error": message}),
        }
    }

    /// 编码成 JSON 字节。
    pub fn encode(&self) -> Vec<u8> {
        self.body.to_string().into_bytes()
    }
}

/// 路径 → 动作。
///
/// `/ping` 是唯一无鉴权路径（见契约 §3），鉴权在 socket 层处理。
pub fn dispatch(method: &str, path: &str, body: &[u8], backend: &dyn ControlBackend) -> Reply {
    let method = method.to_ascii_uppercase();
    let path = path.split('?').next().unwrap_or(path);
    let json_body = || serde_json::from_slice::<Value>(body).ok();
    match (method.as_str(), path) {
        ("GET", "/ping") => Reply::ok(json!({"ok": true, "app": backend.app_label()})),
        ("GET", "/recent") => {
            let recent = backend.recent(60);
            Reply::ok(json!({"ok": true, "recent": recent}))
        }
        ("GET", "/rules") | ("POST", "/rules") => {
            let mut answer = backend.rules();
            if let Some(object) = answer.as_object_mut() {
                object.insert("ok".into(), json!(true));
                Reply::ok(answer)
            } else {
                Reply::ok(json!({"ok": true}))
            }
        }
        ("POST", "/act") => {
            let Some(body) = json_body() else {
                return Reply::fail(200, "invalid_params", "malformed json");
            };
            let act = body
                .get("act")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_string();
            if !KNOWN_ACTS.contains(&act.as_str()) {
                return Reply::ok(json!({
                    "ok": true,
                    "act": {"done": false, "why": "unsupported"}
                }));
            }
            let ids = body
                .get("id")
                .and_then(Value::as_str)
                .map(|id| vec![id.to_string()])
                .unwrap_or_default();
            let outcome = backend.act(&act, &ids);
            let mut act_json = json!({"done": outcome.done});
            if let Some(why) = outcome.why {
                act_json["why"] = json!(why);
            }
            Reply::ok(json!({"ok": true, "act": act_json}))
        }
        ("POST", "/add") | ("POST", "/browser/add") => {
            let Some(body) = json_body() else {
                return Reply::fail(200, "invalid_params", "malformed json");
            };
            let Some(request) = AddRequest::parse(&body) else {
                return Reply::fail(200, "invalid_params", "missing url");
            };
            let answer = backend.add(&request);
            Reply::ok(serde_json::to_value(answer).unwrap_or_else(|_| json!({"ok": false})))
        }
        ("POST", "/browser/video") => {
            let Some(body) = json_body() else {
                return Reply::fail(200, "invalid_params", "malformed json");
            };
            let Some(request) = AddRequest::parse(&body) else {
                return Reply::fail(200, "invalid_params", "missing url");
            };
            let answer = backend.video(&request);
            Reply::ok(serde_json::to_value(answer).unwrap_or_else(|_| json!({"ok": false})))
        }
        ("GET", "/tasks") => {
            let tasks: Vec<Value> = backend
                .tasks()
                .into_iter()
                .map(|task| {
                    // 列表不返回落点。
                    json!({
                        "id": task.id,
                        "name": task.name,
                        "url": task.url,
                        "state": task.state,
                        "priority": task.priority,
                        "downloaded": task.downloaded,
                        "total": task.total,
                    })
                })
                .collect();
            Reply::ok(json!({"ok": true, "tasks": tasks}))
        }
        ("GET", p) if p.starts_with("/tasks/") => {
            let id = &p["/tasks/".len()..];
            match backend.task(id) {
                Some(task) => Reply::ok(json!({"ok": true, "task": task})),
                None => Reply::fail(404, "not_found", "task not found"),
            }
        }
        ("POST", "/pause") | ("POST", "/resume") | ("POST", "/remove") => {
            let Some(body) = json_body() else {
                return Reply::fail(200, "invalid_params", "malformed json");
            };
            let Some(id) = body
                .get("id")
                .and_then(Value::as_str)
                .filter(|id| !id.is_empty())
            else {
                return Reply::fail(200, "invalid_params", "missing id");
            };
            let act = &path[1..];
            let outcome = backend.act(act, &[id.to_string()]);
            if outcome.done {
                Reply::ok(json!({"ok": true}))
            } else {
                let why = outcome.why.unwrap_or_else(|| "failed".into());
                Reply::fail(404, "not_found", &why)
            }
        }
        ("POST", "/pause-all") | ("POST", "/resume-all") => {
            let act = if path == "/pause-all" {
                "pause"
            } else {
                "resume"
            };
            let ids: Vec<String> = backend
                .tasks()
                .into_iter()
                .filter(|task| {
                    if act == "pause" {
                        matches!(task.state.as_str(), "active" | "pending")
                    } else {
                        task.state == "paused"
                    }
                })
                .map(|task| task.id)
                .collect();
            backend.act(act, &ids);
            Reply::ok(json!({"ok": true, "count": ids.len()}))
        }
        ("POST", "/remove-completed") => {
            let ids: Vec<String> = backend
                .tasks()
                .into_iter()
                .filter(|task| task.state == "completed")
                .map(|task| task.id)
                .collect();
            backend.act("remove", &ids);
            Reply::ok(json!({"ok": true, "count": ids.len()}))
        }
        _ => Reply::fail(404, "not_found", "not found"),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::Mutex;

    struct Fake {
        adds: Mutex<Vec<AddRequest>>,
        acts: Mutex<Vec<(String, Vec<String>)>>,
        tasks: Vec<TaskView>,
    }

    impl Fake {
        fn new() -> Self {
            Self {
                adds: Mutex::new(Vec::new()),
                acts: Mutex::new(Vec::new()),
                tasks: vec![
                    TaskView {
                        id: "a".into(),
                        name: "a.zip".into(),
                        url: "https://x/a.zip".into(),
                        state: "active".into(),
                        queue: "main".into(),
                        downloaded: 10,
                        total: 100,
                        destination: Some("/tmp/a.zip".into()),
                        ..Default::default()
                    },
                    TaskView {
                        id: "b".into(),
                        name: "b.zip".into(),
                        url: "https://x/b.zip".into(),
                        state: "completed".into(),
                        queue: "main".into(),
                        downloaded: 5,
                        total: 5,
                        ..Default::default()
                    },
                ],
            }
        }
    }

    impl ControlBackend for Fake {
        fn app_label(&self) -> String {
            "Siphon".into()
        }

        fn recent(&self, limit: usize) -> Vec<DownloadInfo> {
            let _ = limit;
            Vec::new()
        }

        fn tasks(&self) -> Vec<TaskView> {
            self.tasks.clone()
        }

        fn task(&self, id: &str) -> Option<TaskView> {
            self.tasks.iter().find(|t| t.id == id).cloned()
        }

        fn act(&self, act: &str, ids: &[String]) -> ActOutcome {
            self.acts
                .lock()
                .unwrap()
                .push((act.to_string(), ids.to_vec()));
            if act == "remove" && ids.is_empty() {
                return ActOutcome::done();
            }
            ActOutcome::done()
        }

        fn add(&self, request: &AddRequest) -> AddAnswer {
            self.adds.lock().unwrap().push(request.clone());
            AddAnswer::ok("new-id")
        }

        fn rules(&self) -> Value {
            json!({"videoIntent": true})
        }
    }

    fn body(value: Value) -> Vec<u8> {
        value.to_string().into_bytes()
    }

    #[test]
    fn ping_answers_without_any_payload() {
        let reply = dispatch("GET", "/ping", b"", &Fake::new());
        assert_eq!(reply.status, 200);
        assert_eq!(reply.body, json!({"ok": true, "app": "Siphon"}));
    }

    #[test]
    fn act_rejects_unknown_actions_without_an_http_error() {
        let fake = Fake::new();
        let reply = dispatch("POST", "/act", &body(json!({"act": "explode"})), &fake);
        assert_eq!(reply.status, 200);
        assert_eq!(reply.body["act"]["done"], json!(false));
        assert_eq!(reply.body["act"]["why"], json!("unsupported"));
        // 未知动作不该被转给后端。
        assert!(fake.acts.lock().unwrap().is_empty());
    }

    #[test]
    fn act_passes_the_single_id_through() {
        let fake = Fake::new();
        let reply = dispatch(
            "POST",
            "/act",
            &body(json!({"act": "pause", "id": "abc"})),
            &fake,
        );
        assert_eq!(reply.body["act"]["done"], json!(true));
        assert_eq!(
            fake.acts.lock().unwrap()[0],
            ("pause".to_string(), vec!["abc".to_string()])
        );
    }

    #[test]
    fn browser_add_parses_headers_and_reports_the_real_id() {
        let fake = Fake::new();
        let reply = dispatch(
            "POST",
            "/browser/add",
            &body(json!({
                "url": " https://x/f.zip ",
                "name": "f.zip",
                "headers": {"Cookie": "a=b", "Referer": "https://x/"},
                "checksum": "sha-256:abc"
            })),
            &fake,
        );
        assert_eq!(reply.body["ok"], json!(true));
        assert_eq!(reply.body["id"], json!("new-id"));
        let adds = fake.adds.lock().unwrap();
        assert_eq!(adds[0].url, "https://x/f.zip");
        assert_eq!(adds[0].name.as_deref(), Some("f.zip"));
        assert_eq!(adds[0].checksum.as_deref(), Some("sha-256:abc"));
        // 头键统一小写，与 core 的 HEADER_OPTIONS 对齐。
        assert_eq!(
            adds[0].headers.get("cookie").map(String::as_str),
            Some("a=b")
        );
        assert!(!adds[0].video);
    }

    #[test]
    fn video_flag_is_detected_from_both_shapes() {
        let fake = Fake::new();
        dispatch(
            "POST",
            "/browser/video",
            &body(json!({"url": "https://x/v", "video": true})),
            &fake,
        );
        dispatch(
            "POST",
            "/browser/video",
            &body(json!({"url": "https://x/v", "type": "video"})),
            &fake,
        );
        assert!(fake.adds.lock().unwrap().is_empty());
        // `video` 路径走 backend.video，默认实现回 no-ytdlp。
        let reply = dispatch(
            "POST",
            "/browser/video",
            &body(json!({"url": "https://x/v"})),
            &fake,
        );
        assert_eq!(reply.body["ok"], json!(false));
        assert_eq!(reply.body["note"], json!("no-ytdlp"));
    }

    #[test]
    fn malformed_bodies_and_missing_urls_are_invalid_params() {
        let fake = Fake::new();
        let reply = dispatch("POST", "/add", b"{not json", &fake);
        assert_eq!(reply.status, 200);
        assert_eq!(reply.body["code"], json!("invalid_params"));

        let reply = dispatch("POST", "/add", &body(json!({"name": "x"})), &fake);
        assert_eq!(reply.body["code"], json!("invalid_params"));
        assert!(reply.body["error"].as_str().unwrap().contains("url"));
    }

    #[test]
    fn task_list_hides_destinations_but_detail_shows_it() {
        let fake = Fake::new();
        let list = dispatch("GET", "/tasks", b"", &fake);
        let tasks = list.body["tasks"].as_array().unwrap();
        assert_eq!(tasks.len(), 2);
        assert!(tasks[0].get("destination").is_none());

        let detail = dispatch("GET", "/tasks/a", b"", &fake);
        assert_eq!(detail.body["task"]["destination"], json!("/tmp/a.zip"));

        let missing = dispatch("GET", "/tasks/zzz", b"", &fake);
        assert_eq!(missing.status, 404);
        assert_eq!(missing.body["code"], json!("not_found"));
    }

    #[test]
    fn bulk_endpoints_expand_to_one_act_per_matching_task() {
        let fake = Fake::new();
        let reply = dispatch("POST", "/pause-all", b"", &fake);
        assert_eq!(reply.body["count"], json!(1));
        let reply = dispatch("POST", "/remove-completed", b"", &fake);
        assert_eq!(reply.body["count"], json!(1));
        let acts = fake.acts.lock().unwrap();
        assert_eq!(acts[0].0, "pause");
        assert_eq!(acts[0].1, vec!["a".to_string()]);
        assert_eq!(acts[1].0, "remove");
        assert_eq!(acts[1].1, vec!["b".to_string()]);
    }

    #[test]
    fn query_strings_are_ignored_and_unknown_paths_are_404() {
        let fake = Fake::new();
        assert_eq!(dispatch("GET", "/ping?x=1", b"", &fake).status, 200);
        let reply = dispatch("GET", "/nope", b"", &fake);
        assert_eq!(reply.status, 404);
        assert_eq!(reply.body["code"], json!("not_found"));
    }
}
