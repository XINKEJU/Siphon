//! 命令 → 控制面调用 → 终端输出。
//!
//! 全部逻辑写在这里而不是 `main.rs`，是为了让每个命令都能用假 [`Transport`]
//! 跑一遍：断言「打了哪个路径」「发了什么体」「打印了什么」。
//!
//! # 两处对齐说明
//!
//! - **`list` 的过滤在客户端做**。服务端的 `/tasks` 不解析查询参数，把
//!   `--state active` 发过去等于静默失效；这里拉全量再自己筛。
//! - **`stop` / `delete` 是 `pause` / `remove` 的同义词**。命令表里既有
//!   `stop` 也有 `pause`，落到同一个路径，不是两套语义。

use serde_json::{Map, Value, json};

use crate::args::{Command, ConfigPatch, Filters};
use crate::client::{CliError, Transport};
use crate::{args, format};

/// 终端要打印的内容。
#[derive(Debug)]
pub enum Body {
    Text(String),
    Json(Value),
}

/// 一次命令的输出。`notes` 走 stderr：它们不是结果，而是「你要求的某项没照做」。
#[derive(Debug)]
pub struct Output {
    pub body: Body,
    pub notes: Vec<String>,
}

impl Output {
    pub(crate) fn text(text: impl Into<String>) -> Self {
        Self {
            body: Body::Text(text.into()),
            notes: Vec::new(),
        }
    }

    pub(crate) fn json(value: Value) -> Self {
        Self {
            body: Body::Json(value),
            notes: Vec::new(),
        }
    }
}

/// 执行一条命令。`Usage` 与 `Version` 也在这里处理（它们不发请求）。
pub fn execute(command: &Command, transport: &dyn Transport) -> Result<Output, CliError> {
    match command {
        Command::Usage => Ok(Output::text(args::USAGE)),
        Command::Version => Ok(Output::text(format!(
            "Siphon CLI {}",
            env!("CARGO_PKG_VERSION")
        ))),
        Command::Add {
            url,
            name,
            dir,
            category,
            queue,
            later,
        } => {
            let mut payload = Map::new();
            payload.insert("url".into(), json!(url));
            for (key, value) in [
                ("name", name),
                ("dir", dir),
                ("category", category),
                ("queue", queue),
            ] {
                if let Some(value) = value {
                    payload.insert(key.into(), json!(value));
                }
            }
            if *later {
                payload.insert("later".into(), json!(true));
            }
            let reply = transport.post("/add", &Value::Object(payload))?;
            // 拿得到 id 就报出来：脚本会立刻用它 `get`。
            match reply.get("id").and_then(Value::as_str) {
                Some(id) => Ok(Output::text(format!("ok: added {id}"))),
                None => Ok(Output::text("ok: added")),
            }
        }
        Command::List(filters) => list(filters, transport),
        Command::Status => {
            let reply = transport.get("/tasks")?;
            let tasks = tasks_of(&reply);
            // `/ping` 拿不到就不报应用名 —— 但它不该让 `status` 整体失败：
            // 任务表才是这个命令的目的。
            let app = transport
                .get("/ping")
                .ok()
                .and_then(|reply| reply.get("app").and_then(Value::as_str).map(str::to_string))
                .unwrap_or_else(|| "Siphon".to_string());
            Ok(Output::text(format::status_report(&app, &tasks)))
        }
        Command::ShowTask { id } => Ok(Output::json(transport.get(&format!("/tasks/{id}"))?)),
        Command::Act { path, id } => {
            transport.post(path, &json!({"id": id}))?;
            Ok(Output::text("ok"))
        }
        Command::Priority { id, priority } => {
            transport.post("/priority", &json!({"id": id, "priority": priority}))?;
            Ok(Output::text("ok"))
        }
        Command::Simple { path } => {
            transport.post(path, &json!({}))?;
            Ok(Output::text("ok"))
        }
        Command::ConfigSet(patch) => {
            let reply = transport.post("/config", &config_payload(patch))?;
            let mut output = Output::json(reply);
            // 服务端把「没照做的项」放在 `notes`：它们必须打到 stderr，
            // 否则 `config-set --conflict-policy skip` 看起来成功了。
            if let Some(notes) = output.body_json()["notes"].as_array() {
                output.notes = notes
                    .iter()
                    .filter_map(Value::as_str)
                    .map(str::to_string)
                    .collect();
            }
            Ok(output)
        }
        Command::Queue { action, name } => {
            let mut payload = Map::new();
            payload.insert("action".into(), json!(action));
            if let Some(name) = name {
                payload.insert("name".into(), json!(name));
            }
            transport.post("/queue", &Value::Object(payload))?;
            Ok(Output::text("ok"))
        }
        Command::PrintJson { path } => Ok(Output::json(transport.get(path)?)),
        Command::TorrentInfo { id } => Ok(Output::json(transport.get(&format!("/torrents/{id}"))?)),
        Command::TorrentSelect { id, indexes } => {
            transport.post("/torrent/select", &json!({"id": id, "indexes": indexes}))?;
            Ok(Output::text("ok"))
        }
        Command::TorrentRename {
            id,
            index,
            new_path,
        } => {
            transport.post(
                "/torrent/rename",
                &json!({"id": id, "index": index, "newPath": new_path}),
            )?;
            Ok(Output::text("ok"))
        }
        Command::TorrentRecheck { id } => {
            transport.post("/torrent/recheck", &json!({"id": id}))?;
            Ok(Output::text("ok"))
        }
        Command::VideoInfo { url, quality } => {
            let mut payload = Map::new();
            payload.insert("url".into(), json!(url));
            if let Some(quality) = quality {
                payload.insert("quality".into(), json!(quality));
            }
            Ok(Output::json(
                transport.post("/video/info", &Value::Object(payload))?,
            ))
        }
        Command::Update { action, json, yes } => {
            // 应用在跑就不允许替换 bundle：`/ping` 能连通即视为在跑。
            crate::update::run(*action, *json, *yes, || transport.get("/ping").is_ok())
        }
        Command::Schema => {
            // 应答是 `{"ok":true,"schema":…,"version":…}`；只打印 schema 本体，
            // 否则管道的另一端得先 `.schema` 才能读。
            let reply = transport.get("/schema")?;
            let body = reply.get("schema").cloned().unwrap_or(reply);
            Ok(Output::json(body))
        }
    }
}

impl Output {
    /// 供测试断言文本型输出。
    #[cfg(test)]
    pub(crate) fn body_text(&self) -> Option<String> {
        match &self.body {
            Body::Text(text) => Some(text.clone()),
            Body::Json(_) => None,
        }
    }

    /// 供 `ConfigSet` 读取刚拿到的应答。
    fn body_json(&self) -> Value {
        match &self.body {
            Body::Json(value) => value.clone(),
            Body::Text(_) => Value::Null,
        }
    }
}

fn tasks_of(reply: &Value) -> Vec<Value> {
    reply
        .get("tasks")
        .and_then(Value::as_array)
        .cloned()
        .unwrap_or_default()
}

fn list(filters: &Filters, transport: &dyn Transport) -> Result<Output, CliError> {
    let reply = transport.get("/tasks")?;
    let all = tasks_of(&reply);
    if filters.json {
        // `--json` 打印服务端原样应答：脚本已按 `{"ok":…,"tasks":[…]}` 解析，
        // 这里筛过再打印会让形状变两次。
        return Ok(Output::json(reply));
    }
    let mut notes = Vec::new();
    let tasks = filtered(all, filters, &mut notes);
    if tasks.is_empty() {
        return Ok(Output {
            body: Body::Text("no tasks".to_string()),
            notes,
        });
    }
    let lines: Vec<String> = tasks.iter().map(format::task_line).collect();
    Ok(Output {
        body: Body::Text(lines.join("\n")),
        notes,
    })
}

/// 客户端侧过滤。
///
/// `category` 有个坑：`/tasks` 的应答里没有 `category` 字段（Swift 与 Rust 都
/// 没有）。直接按它筛会把**全部**任务筛掉，让用户以为任务丢了；所以只在
/// 应答真的带这个字段时才筛，否则说明「这个条件没生效」。
fn filtered(tasks: Vec<Value>, filters: &Filters, notes: &mut Vec<String>) -> Vec<Value> {
    let has_category = tasks
        .iter()
        .any(|task| task.get("category").is_some_and(|value| !value.is_null()));
    if filters.category.is_some() && !has_category {
        notes.push("服务端不返回 category 字段，--category 未生效".to_string());
    }
    tasks
        .into_iter()
        .filter(|task| {
            if let Some(state) = &filters.state
                && task["state"].as_str() != Some(state.as_str())
            {
                return false;
            }
            if let Some(queue) = &filters.queue
                && task["queue"].as_str() != Some(queue.as_str())
            {
                return false;
            }
            if has_category
                && let Some(category) = &filters.category
                && task["category"].as_str() != Some(category.as_str())
            {
                return false;
            }
            if let Some(query) = &filters.query
                && !format::text_matches(task, query)
            {
                return false;
            }
            true
        })
        .collect()
}

fn config_payload(patch: &ConfigPatch) -> Value {
    let mut payload = Map::new();
    if let Some(n) = patch.global_concurrent {
        payload.insert("globalConcurrent".into(), json!(n));
    }
    if let Some(limit) = &patch.speed_limit {
        payload.insert("speedLimit".into(), json!(limit));
    }
    if let Some(dir) = &patch.dir {
        payload.insert("downloadDirectory".into(), json!(dir));
    }
    if let Some(policy) = &patch.conflict_policy {
        payload.insert("conflictPolicy".into(), json!(policy));
    }
    if let Some(limit) = &patch.turtle_limit {
        payload.insert("turtleLimit".into(), json!(limit));
    }
    if let Some(only) = patch.only_when_active {
        payload.insert("onlyWhenActive".into(), json!(only));
    }
    if let Some(active) = patch.user_active {
        payload.insert("userActive".into(), json!(active));
    }
    Value::Object(payload)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::RefCell;

    /// 记录调用、按路径回放应答的假传输。
    struct Fake {
        gets: RefCell<Vec<String>>,
        posts: RefCell<Vec<(String, Value)>>,
        answers: RefCell<Vec<(String, Result<Value, CliError>)>>,
    }

    impl Fake {
        fn new() -> Self {
            Self {
                gets: RefCell::new(Vec::new()),
                posts: RefCell::new(Vec::new()),
                answers: RefCell::new(Vec::new()),
            }
        }

        fn answer(self, path: &str, value: Value) -> Self {
            self.answers
                .borrow_mut()
                .push((path.to_string(), Ok(value)));
            self
        }

        fn fail(self, path: &str, error: CliError) -> Self {
            self.answers
                .borrow_mut()
                .push((path.to_string(), Err(error)));
            self
        }

        fn reply(&self, path: &str) -> Result<Value, CliError> {
            let answers = self.answers.borrow();
            match answers.iter().find(|(key, _)| key == path) {
                Some((_, Ok(value))) => Ok(value.clone()),
                Some((_, Err(error))) => Err(error.clone()),
                None => Ok(json!({"ok": true})),
            }
        }
    }

    impl Transport for Fake {
        fn get(&self, path: &str) -> Result<Value, CliError> {
            self.gets.borrow_mut().push(path.to_string());
            self.reply(path)
        }

        fn post(&self, path: &str, body: &Value) -> Result<Value, CliError> {
            self.posts
                .borrow_mut()
                .push((path.to_string(), body.clone()));
            self.reply(path)
        }
    }

    /// 把一行命令解析成 `Command`（测试里写命令行原文，比构造枚举更接近用法）。
    fn parse_cmd(argv: &[&str]) -> Command {
        let owned: Vec<String> = argv.iter().map(|value| value.to_string()).collect();
        args::parse(&owned).expect("命令行应当解析成功")
    }

    fn text(output: &Output) -> String {
        match &output.body {
            Body::Text(text) => text.clone(),
            Body::Json(value) => panic!("期望文本，得到 JSON：{value}"),
        }
    }

    #[test]
    fn add_reports_the_id_it_was_given() {
        let fake = Fake::new().answer("/add", json!({"ok": true, "id": "abc"}));
        let command = parse_cmd(&["add", "https://x/a.zip", "--name", "a.zip"]);
        let output = execute(&command, &fake).unwrap();
        assert_eq!(text(&output), "ok: added abc");
        let posts = fake.posts.borrow();
        assert_eq!(posts[0].0, "/add");
        assert_eq!(posts[0].1["url"], json!("https://x/a.zip"));
        assert_eq!(posts[0].1["name"], json!("a.zip"));
        // 没给的键不进请求体。
        assert!(posts[0].1.get("dir").is_none());
    }

    #[test]
    fn list_filters_client_side_and_formats_each_line() {
        let fake = Fake::new().answer(
            "/tasks",
            json!({"ok": true, "tasks": [
                {"id": "a", "name": "Ubuntu.iso", "state": "active",
                 "downloaded": 1024, "total": 2048, "queue": "main"},
                {"id": "b", "name": "debian.iso", "state": "completed",
                 "downloaded": 5, "total": 5, "queue": "slow"},
            ]}),
        );
        let command = parse_cmd(&["list", "--state", "active"]);
        let output = execute(&command, &fake).unwrap();
        assert_eq!(text(&output), "a [active] Ubuntu.iso (1.0 KB/2.0 KB)");

        // 查询串大小写不敏感。
        let command = parse_cmd(&["list", "--query", "DEBIAN"]);
        assert_eq!(
            text(&execute(&command, &fake).unwrap()),
            "b [completed] debian.iso (5.0 B/5.0 B)"
        );

        // 过滤到空表也要有话说。
        let command = parse_cmd(&["list", "--queue", "nope"]);
        assert_eq!(text(&execute(&command, &fake).unwrap()), "no tasks");
    }

    #[test]
    fn category_filter_is_reported_when_the_server_has_no_categories() {
        let fake = Fake::new().answer(
            "/tasks",
            json!({"ok": true, "tasks": [
                {"id": "a", "name": "a.zip", "state": "active"}
            ]}),
        );
        let command = parse_cmd(&["list", "--category", "视频"]);
        let output = execute(&command, &fake).unwrap();
        // 不筛掉任务（否则用户会以为任务丢了），但要说清楚为什么没生效。
        assert_eq!(text(&output), "a [active] a.zip (0 B/0 B)");
        assert_eq!(output.notes.len(), 1);
        assert!(output.notes[0].contains("--category"), "{:?}", output.notes);
    }

    #[test]
    fn list_json_is_the_untouched_envelope() {
        let payload = json!({"ok": true, "tasks": [{"id": "a", "state": "paused"}]});
        let fake = Fake::new().answer("/tasks", payload.clone());
        let command = parse_cmd(&["list", "--json", "--state", "active"]);
        let output = execute(&command, &fake).unwrap();
        match output.body {
            Body::Json(value) => assert_eq!(value, payload),
            Body::Text(text) => panic!("期望 JSON，得到文本：{text}"),
        }
    }

    #[test]
    fn status_survives_a_missing_ping() {
        let fake = Fake::new()
            .answer("/tasks", json!({"ok": true, "tasks": []}))
            .answer("/ping", json!({"ok": true, "app": "Siphon"}));
        assert_eq!(
            text(&execute(&parse_cmd(&["status"]), &fake).unwrap()),
            "app: Siphon\ntasks: 0  total: 0 B"
        );

        let broken = Fake::new()
            .answer("/tasks", json!({"ok": true, "tasks": []}))
            .fail("/ping", CliError::Api("boom".into()));
        assert_eq!(
            text(&execute(&parse_cmd(&["status"]), &broken).unwrap()),
            "app: Siphon\ntasks: 0  total: 0 B"
        );
    }

    #[test]
    fn simple_actions_hit_their_own_paths() {
        let fake = Fake::new();
        for (line, path) in [
            ("pause-all", "/pause-all"),
            ("resume-all", "/resume-all"),
            ("remove-completed", "/remove-completed"),
        ] {
            let command = parse_cmd(&[line]);
            assert_eq!(text(&execute(&command, &fake).unwrap()), "ok");
            assert_eq!(fake.posts.borrow().last().unwrap().0, path);
        }
    }

    #[test]
    fn act_and_priority_send_only_what_the_route_needs() {
        let fake = Fake::new();
        let pause = parse_cmd(&["stop", "a"]);
        execute(&pause, &fake).unwrap();
        assert_eq!(fake.posts.borrow()[0].0, "/pause");
        assert_eq!(fake.posts.borrow()[0].1, json!({"id": "a"}));

        let priority = parse_cmd(&["priority", "a", "7"]);
        execute(&priority, &fake).unwrap();
        assert_eq!(fake.posts.borrow()[1].0, "/priority");
        assert_eq!(fake.posts.borrow()[1].1, json!({"id": "a", "priority": 7}));
    }

    #[test]
    fn config_set_posts_the_wire_keys_and_surfaces_notes() {
        let fake = Fake::new().answer(
            "/config",
            json!({
                "ok": true,
                "config": {"conflictPolicy": "rename"},
                "notes": ["conflictPolicy=skip 未生效：目前固定自动重命名（rename）"]
            }),
        );
        let command = parse_cmd(&["config-set", "--dir", "/tmp", "--conflict-policy", "skip"]);
        let output = execute(&command, &fake).unwrap();
        let posts = fake.posts.borrow();
        // 线上键名是 camelCase，不是命令行里的 `--dir`。
        assert_eq!(
            posts[0].1,
            json!({"downloadDirectory": "/tmp", "conflictPolicy": "skip"})
        );
        assert_eq!(output.notes.len(), 1);
        assert!(output.notes[0].contains("skip"), "{:?}", output.notes);
    }

    #[test]
    fn config_set_sends_the_limit_folding_keys() {
        let fake = Fake::new().answer("/config", json!({"ok": true, "config": {}}));
        let command = parse_cmd(&[
            "config-set",
            "--turtle-limit",
            "512",
            "--only-when-active",
            "true",
            "--user-active",
            "false",
        ]);
        execute(&command, &fake).unwrap();
        assert_eq!(
            fake.posts.borrow()[0].1,
            json!({"turtleLimit": "512", "onlyWhenActive": true, "userActive": false})
        );
    }

    #[test]
    fn queue_action_sends_the_action_and_optional_name() {
        let fake = Fake::new();
        let without = parse_cmd(&["start-queue"]);
        execute(&without, &fake).unwrap();
        assert_eq!(fake.posts.borrow()[0].1, json!({"action": "start_queue"}));

        let with = parse_cmd(&["stop-queue", "main"]);
        execute(&with, &fake).unwrap();
        assert_eq!(
            fake.posts.borrow()[1].1,
            json!({"action": "stop_queue", "name": "main"})
        );
    }

    #[test]
    fn torrent_commands_use_the_plural_detail_route() {
        let fake = Fake::new().answer("/torrents/abc", json!({"ok": true, "torrent": {}}));
        let command = parse_cmd(&["torrent-info", "abc"]);
        execute(&command, &fake).unwrap();
        assert_eq!(fake.gets.borrow()[0], "/torrents/abc");

        let select = parse_cmd(&["torrent-select", "abc", "1", "2"]);
        execute(&select, &fake).unwrap();
        assert_eq!(
            fake.posts.borrow()[0].1,
            json!({"id": "abc", "indexes": [1, 2]})
        );
    }

    #[test]
    fn schema_prints_only_the_schema_body() {
        let fake = Fake::new().answer(
            "/schema",
            json!({"ok": true, "version": "1.0.0", "schema": {"title": "t"}}),
        );
        let command = parse_cmd(&["schema"]);
        match execute(&command, &fake).unwrap().body {
            Body::Json(value) => assert_eq!(value, json!({"title": "t"})),
            Body::Text(text) => panic!("期望 JSON，得到文本：{text}"),
        }
    }

    #[test]
    fn video_info_forwards_the_quality_choice() {
        let fake = Fake::new().answer("/video/info", json!({"ok": true, "media": []}));
        let command = parse_cmd(&["video-info", "https://x/v", "--quality", "720p"]);
        execute(&command, &fake).unwrap();
        assert_eq!(
            fake.posts.borrow()[0].1,
            json!({"url": "https://x/v", "quality": "720p"})
        );
    }

    #[test]
    fn usage_and_version_never_touch_the_network() {
        let fake = Fake::new();
        assert!(text(&execute(&Command::Usage, &fake).unwrap()).contains("Usage: siphon-cli"));
        assert!(text(&execute(&Command::Version, &fake).unwrap()).starts_with("Siphon CLI "));
        assert!(fake.gets.borrow().is_empty());
        assert!(fake.posts.borrow().is_empty());
    }

    #[test]
    fn api_errors_propagate_to_the_caller() {
        let fake = Fake::new().fail("/torrent/rename", CliError::Api("unsupported: no".into()));
        let command = parse_cmd(&["torrent-rename", "a", "1", "x"]);
        let error = execute(&command, &fake).unwrap_err();
        assert_eq!(error.exit_code(), 3);
        assert!(error.message().contains("unsupported"), "{error:?}");
    }
}
