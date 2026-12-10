//! MCP（Model Context Protocol）工具面：让 AI 客户端管理下载。
//!
//! 对应 Swift 的 `BrowserExtension/MCPServer.swift`。传输是回环 HTTP +
//! JSON-RPC 2.0，端口同样错位 +1000（Swift `17802` → Rust [`MCP_PORT`]）。
//! 与浏览器控制面分开监听，因为两者的开关是独立的：关掉浏览器接管不该把
//! AI 接口一起关掉，反之亦然。
//!
//! # 只做协议，不碰业务
//!
//! 工具实现全部落在 [`ControlBackend`] 上（`recent` / `add` / `act`），所以本模块
//! 可以完全离线测试：给一个假后端就能断言「`tools/call` 的 `isError` 怎么填」
//! 「未知工具回什么错误码」。真正的暂停、删除、加任务由管理器负责。
//!
//! # 与 Swift 版的两处**刻意不同**
//!
//! 1. **通知不回应答**。Swift 对 `notifications/initialized` 回了一个
//!    `{"jsonrpc":"2.0","id":null,"result":{}}`。JSON-RPC 2.0 §4.1 规定没有 `id`
//!    的消息是通知、**不得**应答；MCP 客户端按规范解析，多出来的应答会被当成
//!    一次无主的响应。这里返回 [`Reply::NoContent`]（HTTP 204）。
//! 2. **`tools/call` 的 `isError` 用真值**。Swift 永远写 `false`，工具内部
//!    报错只体现在文本前缀 `error:` 里。MCP 规范要求 `isError` 反映失败，
//!    否则客户端无法区分「工具正常返回了一句话」与「工具失败了」。

use serde_json::{Map, Value, json};

use crate::control::{AddRequest, ControlBackend};

/// Rust 版的 MCP 端口（Swift 17802 + 1000 错位，与 REST 的 +1000 规则一致）。
pub const MCP_PORT: u16 = 18802;

/// 协议版本。与 Swift 一致，锁在同一天发布的那个修订。
pub const MCP_PROTOCOL_VERSION: &str = "2024-11-05";

/// 工具名与实现的一一对应表（顺序即 `tools/list` 的顺序）。
pub const TOOL_NAMES: [&str; 7] = [
    "add_download",
    "list_tasks",
    "pause_task",
    "resume_task",
    "remove_task",
    "start_queue",
    "stop_queue",
];

/// 一次 MCP 请求的应答。`NoContent` 对应「这是通知，不该有应答」。
#[derive(Debug, Clone, PartialEq)]
pub enum Reply {
    Json(Value),
    NoContent,
}

impl Reply {
    /// HTTP 状态码与体。通知按规范回 204 且无体。
    pub fn encode(&self) -> (u16, Vec<u8>) {
        match self {
            Self::NoContent => (204, Vec::new()),
            Self::Json(value) => {
                let body = serde_json::to_vec(value).unwrap_or_else(|_| b"{}".to_vec());
                (200, body)
            }
        }
    }
}

/// 工具清单（`tools/list` 的 `result.tools`）。
pub fn tool_list() -> Value {
    Value::Array(vec![
        tool(
            "add_download",
            "Add a new download task from a URL.",
            json!({
                "type": "object",
                "properties": {
                    "url": {"type": "string", "description": "The URL to download"},
                    "name": {"type": "string", "description": "Explicit output file name"},
                    "mirrors": {"type": "array", "items": {"type": "string"},
                                "description": "Additional mirror URLs (http/https only)"}
                },
                "required": ["url"]
            }),
        ),
        tool(
            "list_tasks",
            "List download tasks with optional state/queue/category/query filters. \
             Returns one line per task: `<id> [<state>] <name> (<downloaded>/<total>)`.",
            json!({
                "type": "object",
                "properties": {
                    "state": {"type": "string",
                              "enum": ["queued", "downloading", "stopped", "complete", "error"]},
                    "queue": {"type": "string"},
                    "category": {"type": "string"},
                    "query": {"type": "string",
                              "description": "Case-insensitive match on name or URL"}
                }
            }),
        ),
        tool(
            "pause_task",
            "Pause a download task by id.",
            json!({"type": "object", "properties": {"id": {"type": "string"}}, "required": ["id"]}),
        ),
        tool(
            "resume_task",
            "Resume a paused download task by id.",
            json!({"type": "object", "properties": {"id": {"type": "string"}}, "required": ["id"]}),
        ),
        tool(
            "remove_task",
            "Remove a download task by id.",
            json!({"type": "object", "properties": {"id": {"type": "string"}}, "required": ["id"]}),
        ),
        tool(
            "start_queue",
            "Start or resume every paused download in the queue.",
            json!({"type": "object", "properties": {}}),
        ),
        tool(
            "stop_queue",
            "Pause every active download in the queue.",
            json!({"type": "object", "properties": {}}),
        ),
    ])
}

fn tool(name: &str, description: &str, input_schema: Value) -> Value {
    json!({"name": name, "description": description, "inputSchema": input_schema})
}

/// 服务卡片（`GET /.well-known/mcp/server-card.json`）。
///
/// 这个端点**不鉴权**（客户端要靠它发现服务），所以只放静态元数据：
/// 绝不出现令牌、任务或路径。
pub fn server_card(app_name: &str, version: &str) -> Value {
    json!({
        "name": app_name,
        "version": version,
        "protocolVersion": MCP_PROTOCOL_VERSION,
        "transport": {"type": "http", "url": format!("http://127.0.0.1:{MCP_PORT}/mcp")},
        "authentication": {"type": "bearer", "tokenEndpoint": "settings://integration/token"},
        "capabilities": {"tools": {"listChanged": false}},
        "tools": TOOL_NAMES,
    })
}

/// 分发一条 MCP 请求体。坏 JSON 也算一条应答（`-32700`），不 panic。
pub fn handle_request(body: &[u8], backend: &dyn ControlBackend) -> Reply {
    let Ok(request) = serde_json::from_slice::<Value>(body) else {
        return Reply::Json(rpc_error(Value::Null, -32700, "Parse error"));
    };
    let id = request.get("id").cloned();
    let method = request
        .get("method")
        .and_then(Value::as_str)
        .unwrap_or_default();
    let params = request.get("params").cloned().unwrap_or(Value::Null);

    // 通知（没有 id）一律不回应答，但仍要执行 —— `notifications/initialized`
    // 是客户端宣告握手完成的信号，丢掉它不影响后续请求，可静默接受。
    if id.is_none() {
        return Reply::NoContent;
    }
    let id = id.unwrap_or(Value::Null);

    match method {
        "initialize" => Reply::Json(rpc_result(
            id,
            json!({
                "protocolVersion": MCP_PROTOCOL_VERSION,
                "capabilities": {"tools": {"listChanged": false}},
                "serverInfo": {
                    "name": siphon_core::product::identity::NAME,
                    "version": siphon_core::product::identity::VERSION,
                },
            }),
        )),
        "ping" => Reply::Json(rpc_result(id, json!({}))),
        "tools/list" => Reply::Json(rpc_result(id, json!({"tools": tool_list()}))),
        "tools/call" => {
            let name = params
                .get("name")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .to_string();
            if !TOOL_NAMES.contains(&name.as_str()) {
                return Reply::Json(rpc_error(id, -32602, &format!("Unknown tool: {name}")));
            }
            let arguments = params.get("arguments").cloned().unwrap_or(Value::Null);
            let outcome = call_tool(&name, &arguments, backend);
            Reply::Json(rpc_result(
                id,
                json!({
                    "content": [{"type": "text", "text": outcome.text}],
                    "isError": outcome.is_error,
                }),
            ))
        }
        other => Reply::Json(rpc_error(id, -32601, &format!("Method not found: {other}"))),
    }
}

/// 工具执行结果。`is_error` 让客户端能区分「正常返回」与「失败了」。
struct Outcome {
    text: String,
    is_error: bool,
}

impl Outcome {
    fn ok(text: impl Into<String>) -> Self {
        Self {
            text: text.into(),
            is_error: false,
        }
    }

    fn failed(text: impl Into<String>) -> Self {
        Self {
            text: text.into(),
            is_error: true,
        }
    }
}

fn call_tool(name: &str, arguments: &Value, backend: &dyn ControlBackend) -> Outcome {
    match name {
        "add_download" => add_download(arguments, backend),
        "list_tasks" => list_tasks(arguments, backend),
        "pause_task" => by_id(arguments, "pause", backend),
        "resume_task" => by_id(arguments, "resume", backend),
        "remove_task" => by_id(arguments, "remove", backend),
        "start_queue" => queue_action("start_queue", backend),
        "stop_queue" => queue_action("stop_queue", backend),
        other => Outcome::failed(format!("error: unknown tool {other}")),
    }
}

fn add_download(arguments: &Value, backend: &dyn ControlBackend) -> Outcome {
    let Some(url) = arguments.get("url").and_then(Value::as_str) else {
        return Outcome::failed("error: missing url");
    };
    if url.trim().is_empty() {
        return Outcome::failed("error: missing url");
    }
    // 复用控制面的 `AddRequest` 解析：名称 / 头 / 校验和 / 视频意图的规则
    // 只应该有一处，MCP 不该另写一份。
    let mut body = arguments.clone();
    if let Some(object) = body.as_object_mut() {
        // `mirrors` 由管理器当选项读，不进 `AddRequest.headers`。
        if let Some(list) = arguments.get("mirrors").and_then(Value::as_array) {
            let joined: Vec<String> = list
                .iter()
                .filter_map(Value::as_str)
                .map(str::trim)
                .filter(|url| !url.is_empty())
                .map(str::to_string)
                .collect();
            if !joined.is_empty() {
                object.insert("mirrors".into(), Value::String(joined.join(",")));
            }
        }
    }
    let Some(request) = AddRequest::parse(&body) else {
        return Outcome::failed("error: missing url");
    };
    let answer = backend.add(&request);
    if answer.ok {
        Outcome::ok(format!("ok: enqueued {url}"))
    } else {
        Outcome::failed(format!(
            "error: {}",
            answer.note.unwrap_or_else(|| "add failed".into())
        ))
    }
}

fn list_tasks(arguments: &Value, backend: &dyn ControlBackend) -> Outcome {
    let state = text_arg(arguments, "state");
    let queue = text_arg(arguments, "queue");
    let category = text_arg(arguments, "category");
    let query = text_arg(arguments, "query").map(|q| q.to_lowercase());

    // `recent` 自带「新→旧」排序，正是界面与 AI 都想要的顺序。
    // 上限给足：`recent` 内部本来就有 60 条硬上限，这里不重复限制。
    let rows = backend.recent(usize::MAX);
    let matched: Vec<_> = rows
        .iter()
        .filter(|row| state.as_deref().is_none_or(|want| row.status == want))
        .filter(|row| queue.as_deref().is_none_or(|want| row.queue == want))
        .filter(|row| category.as_deref().is_none_or(|want| row.category == want))
        .filter(|row| {
            query.as_deref().is_none_or(|needle| {
                row.file_name.to_lowercase().contains(needle)
                    || row.url.to_lowercase().contains(needle)
            })
        })
        .collect();

    if matched.is_empty() {
        return Outcome::ok("no tasks");
    }
    let lines: Vec<String> = matched
        .iter()
        .map(|row| {
            format!(
                "{} [{}] {} ({}/{})",
                row.id, row.status, row.file_name, row.downloaded, row.size
            )
        })
        .collect();
    Outcome::ok(lines.join("\n"))
}

fn by_id(arguments: &Value, act: &str, backend: &dyn ControlBackend) -> Outcome {
    let Some(id) = arguments.get("id").and_then(Value::as_str) else {
        return Outcome::failed("error: missing id");
    };
    if id.trim().is_empty() {
        return Outcome::failed("error: missing id");
    }
    let outcome = backend.act(act, &[id.to_string()]);
    if outcome.done {
        Outcome::ok("ok")
    } else {
        Outcome::failed(format!(
            "error: {}",
            outcome.why.unwrap_or_else(|| act.to_string())
        ))
    }
}

fn queue_action(act: &str, backend: &dyn ControlBackend) -> Outcome {
    // 队列级动作不需要 id：`/act` 的实现对这两条会自行展开到整队。
    let outcome = backend.act(act, &[]);
    if outcome.done {
        Outcome::ok("ok")
    } else {
        Outcome::failed(format!(
            "error: {}",
            outcome.why.unwrap_or_else(|| act.to_string())
        ))
    }
}

fn text_arg(arguments: &Value, key: &str) -> Option<String> {
    arguments
        .get(key)
        .and_then(Value::as_str)
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .map(str::to_string)
}

fn rpc_result(id: Value, result: Value) -> Value {
    let mut object = Map::new();
    object.insert("jsonrpc".into(), json!("2.0"));
    object.insert("result".into(), result);
    object.insert("id".into(), id);
    Value::Object(object)
}

fn rpc_error(id: Value, code: i64, message: &str) -> Value {
    let mut object = Map::new();
    object.insert("jsonrpc".into(), json!("2.0"));
    object.insert("error".into(), json!({"code": code, "message": message}));
    object.insert("id".into(), id);
    Value::Object(object)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::control::ActOutcome;
    use siphon_core::mdm_contract::AddAnswer;
    use siphon_core::mdm_contract::DownloadInfo;
    use std::sync::Mutex;

    /// 假后端：记下被调用过什么，并给出可编排的 recent 列表。
    struct Fake {
        rows: Vec<DownloadInfo>,
        acts: Mutex<Vec<(String, Vec<String>)>>,
        added: Mutex<Vec<String>>,
        add_ok: bool,
        video_intent: bool,
    }

    impl Fake {
        fn new(rows: Vec<DownloadInfo>) -> Self {
            Self {
                rows,
                acts: Mutex::new(Vec::new()),
                added: Mutex::new(Vec::new()),
                add_ok: true,
                video_intent: false,
            }
        }

        fn failing() -> Self {
            let mut fake = Self::new(Vec::new());
            fake.add_ok = false;
            fake
        }
    }

    impl ControlBackend for Fake {
        fn app_label(&self) -> String {
            "Siphon".into()
        }
        fn recent(&self, _limit: usize) -> Vec<DownloadInfo> {
            self.rows.clone()
        }
        fn tasks(&self) -> Vec<crate::control::TaskView> {
            Vec::new()
        }
        fn act(&self, act: &str, ids: &[String]) -> ActOutcome {
            self.acts
                .lock()
                .unwrap()
                .push((act.to_string(), ids.to_vec()));
            ActOutcome::done()
        }
        fn add(&self, request: &AddRequest) -> AddAnswer {
            self.added.lock().unwrap().push(request.url.clone());
            if self.add_ok {
                AddAnswer::ok("task-1")
            } else {
                AddAnswer::failed("没有可下载的条目")
            }
        }
        fn video(&self, request: &AddRequest) -> AddAnswer {
            self.add(request)
        }
        fn rules(&self) -> Value {
            json!({"videoIntent": self.video_intent})
        }
    }

    fn row(id: &str, name: &str, status: &str, category: &str, queue: &str) -> DownloadInfo {
        DownloadInfo {
            id: id.into(),
            url: format!("https://example.com/{name}"),
            file_name: name.into(),
            status: status.into(),
            size: 100,
            downloaded: 40,
            speed: 0,
            category: category.into(),
            queue: queue.into(),
            added: 0,
            finished: None,
            last_try: None,
            error: None,
        }
    }

    fn call(method: &str, params: Value, backend: &dyn ControlBackend) -> Value {
        let body = json!({"jsonrpc": "2.0", "id": 1, "method": method, "params": params});
        match handle_request(body.to_string().as_bytes(), backend) {
            Reply::Json(value) => value,
            Reply::NoContent => panic!("有 id 的请求不该回 204"),
        }
    }

    fn tool_text(value: &Value) -> (&str, bool) {
        let text = value["result"]["content"][0]["text"]
            .as_str()
            .expect("content[0].text");
        let is_error = value["result"]["isError"].as_bool().expect("isError");
        (text, is_error)
    }

    #[test]
    fn initialize_advertises_the_same_protocol_version_as_swift() {
        let backend = Fake::new(Vec::new());
        let reply = call("initialize", json!({}), &backend);
        assert_eq!(reply["result"]["protocolVersion"], MCP_PROTOCOL_VERSION);
        assert_eq!(MCP_PROTOCOL_VERSION, "2024-11-05");
        assert_eq!(
            reply["result"]["capabilities"]["tools"]["listChanged"],
            false
        );
        assert!(reply["result"]["serverInfo"]["name"].is_string());
    }

    #[test]
    fn notifications_get_no_reply_but_are_accepted() {
        let backend = Fake::new(Vec::new());
        let body = json!({"jsonrpc": "2.0", "method": "notifications/initialized"});
        assert_eq!(
            handle_request(body.to_string().as_bytes(), &backend),
            Reply::NoContent,
            "JSON-RPC 2.0 §4.1：没有 id 的消息不得应答"
        );
        // 204 且无体。
        let (status, body) = Reply::NoContent.encode();
        assert_eq!(status, 204);
        assert!(body.is_empty());
    }

    #[test]
    fn tools_list_matches_the_swift_tool_set() {
        let backend = Fake::new(Vec::new());
        let reply = call("tools/list", json!({}), &backend);
        let tools = reply["result"]["tools"].as_array().expect("tools 数组");
        let names: Vec<&str> = tools
            .iter()
            .map(|tool| tool["name"].as_str().unwrap())
            .collect();
        assert_eq!(names, TOOL_NAMES.to_vec());
        // 每个工具都必须有可用的 inputSchema，客户端靠它生成参数。
        for tool in tools {
            assert_eq!(tool["inputSchema"]["type"], "object");
        }
    }

    #[test]
    fn unknown_tool_and_method_are_json_rpc_errors() {
        let backend = Fake::new(Vec::new());
        let unknown_tool = call("tools/call", json!({"name": "format_disk"}), &backend);
        assert_eq!(unknown_tool["error"]["code"], -32602);

        let unknown_method = call("resources/list", json!({}), &backend);
        assert_eq!(unknown_method["error"]["code"], -32601);

        let broken = handle_request(b"{not json", &backend);
        match broken {
            Reply::Json(value) => assert_eq!(value["error"]["code"], -32700),
            Reply::NoContent => panic!("坏 JSON 也要回应答"),
        }
    }

    #[test]
    fn add_download_enqueues_through_the_control_backend() {
        let backend = Fake::new(Vec::new());
        let reply = call(
            "tools/call",
            json!({"name": "add_download", "arguments": {
                "url": "https://example.com/a.bin",
                "mirrors": ["https://m.example.com/a.bin", "  "]
            }}),
            &backend,
        );
        let (text, is_error) = tool_text(&reply);
        assert!(!is_error, "{text}");
        assert!(text.contains("https://example.com/a.bin"));
        assert_eq!(
            backend.added.lock().unwrap().as_slice(),
            ["https://example.com/a.bin"],
            "URL 必须真的进了后端"
        );

        // 缺 url 是工具级失败，走 isError 而不是 JSON-RPC error。
        let missing = call(
            "tools/call",
            json!({"name": "add_download", "arguments": {}}),
            &backend,
        );
        let (text, is_error) = tool_text(&missing);
        assert!(is_error);
        assert!(text.starts_with("error:"), "{text}");
    }

    #[test]
    fn a_failing_backend_sets_is_error() {
        let backend = Fake::failing();
        let reply = call(
            "tools/call",
            json!({"name": "add_download", "arguments": {"url": "https://example.com/a.bin"}}),
            &backend,
        );
        let (text, is_error) = tool_text(&reply);
        assert!(is_error, "Swift 永远写 isError:false，这里按规范写真值");
        assert!(text.contains("没有可下载的条目"), "{text}");
    }

    #[test]
    fn list_tasks_filters_and_formats() {
        let backend = Fake::new(vec![
            row("a", "Movie.mkv", "downloading", "video", "main"),
            row("b", "song.mp3", "complete", "audio", "main"),
            row("c", "Movie.iso", "error", "other", "bulk"),
        ]);

        // 无过滤：三行，且格式固定。
        let all = call(
            "tools/call",
            json!({"name": "list_tasks", "arguments": {}}),
            &backend,
        );
        let (text, is_error) = tool_text(&all);
        assert!(!is_error);
        assert_eq!(text.lines().count(), 3);
        assert_eq!(
            text.lines().next().unwrap(),
            "a [downloading] Movie.mkv (40/100)"
        );

        // 状态过滤。
        let filtered = call(
            "tools/call",
            json!({"name": "list_tasks", "arguments": {"state": "error"}}),
            &backend,
        );
        let (text, _) = tool_text(&filtered);
        assert_eq!(text, "c [error] Movie.iso (40/100)");

        // 队列 + 类别叠加。
        let filtered = call(
            "tools/call",
            json!({"name": "list_tasks", "arguments": {"queue": "main", "category": "audio"}}),
            &backend,
        );
        let (text, _) = tool_text(&filtered);
        assert_eq!(text, "b [complete] song.mp3 (40/100)");

        // 查询串对名字与 URL 都生效，且大小写无关。
        let filtered = call(
            "tools/call",
            json!({"name": "list_tasks", "arguments": {"query": "MOVIE"}}),
            &backend,
        );
        let (text, _) = tool_text(&filtered);
        assert_eq!(text.lines().count(), 2);

        // 没有命中时给一句人话，而不是空字符串。
        let filtered = call(
            "tools/call",
            json!({"name": "list_tasks", "arguments": {"query": "nothing"}}),
            &backend,
        );
        let (text, _) = tool_text(&filtered);
        assert_eq!(text, "no tasks");
    }

    #[test]
    fn task_actions_pass_the_id_and_queue_actions_do_not() {
        let backend = Fake::new(Vec::new());
        for tool in ["pause_task", "resume_task", "remove_task"] {
            let reply = call(
                "tools/call",
                json!({"name": tool, "arguments": {"id": "task-9"}}),
                &backend,
            );
            let (text, is_error) = tool_text(&reply);
            assert!(!is_error, "{text}");
        }
        let recorded = backend.acts.lock().unwrap().clone();
        assert_eq!(
            recorded,
            vec![
                ("pause".to_string(), vec!["task-9".to_string()]),
                ("resume".to_string(), vec!["task-9".to_string()]),
                ("remove".to_string(), vec!["task-9".to_string()]),
            ]
        );

        for (tool, act) in [("start_queue", "start_queue"), ("stop_queue", "stop_queue")] {
            call(
                "tools/call",
                json!({"name": tool, "arguments": {}}),
                &backend,
            );
            let recorded = backend.acts.lock().unwrap();
            let (name, ids) = recorded.last().unwrap();
            assert_eq!(name, act);
            assert!(ids.is_empty(), "队列动作不该带 id");
        }

        // 缺 id 是工具级失败。
        let reply = call(
            "tools/call",
            json!({"name": "pause_task", "arguments": {}}),
            &backend,
        );
        let (text, is_error) = tool_text(&reply);
        assert!(is_error);
        assert_eq!(text, "error: missing id");
    }

    #[test]
    fn server_card_is_static_and_leaks_nothing() {
        let card = server_card("Siphon", "0.5.1");
        assert_eq!(card["protocolVersion"], MCP_PROTOCOL_VERSION);
        assert_eq!(card["transport"]["url"], "http://127.0.0.1:18802/mcp");
        let text = card.to_string();
        // 不鉴权的端点绝不放令牌、路径或任务数据。
        assert!(!text.contains("token="), "{text}");
        assert!(!text.contains("/Users"), "{text}");
        assert!(!text.contains("id"), "{text}");
    }

    #[test]
    fn port_is_the_plus_one_thousand_offset_of_swift() {
        // Swift 的 MCPServer.port = 17802。
        assert_eq!(MCP_PORT, 17802 + 1000);
    }
}
