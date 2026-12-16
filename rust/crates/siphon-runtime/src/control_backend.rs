//! 把 [`DownloadManager`] 接成回环控制面的后端。
//!
//! 对应 Swift `RESTRouter` 直接持有 `DownloadStore` 的关系：控制面只调管理器
//! 的公开方法，不碰 `TaskStore` / 调度器内部。
//!
//! # 两条与 Swift 一致的约束
//!
//! 1. **`/recent` 不含本地路径**（`mdm_contract::RecentAnswer` 的注释写得很
//!    清楚：远程页面不得获知本地目录）。落点只在 `/tasks/<id>` 单条查询里给。
//! 2. **`/browser/add` 等真实结果**：浏览器看到 `ok:true` 就取消自己的下载，
//!    所以这里同步跑完预解析与入队，失败必须回 `ok:false`。
//!
//! # 一处已知的近似
//!
//! `tasks.json` 里没有「创建时间」字段（与 Swift `TaskRecord` 一致，
//! 那一份时间只在内存的 `DownloadTask` 上）。因此 `/recent` 的 `added`
//! 对**本次会话新建**的任务是准确的（管理器记了时间戳），对**重启后恢复**
//! 的任务是 `0`。宁可用 0 也不编一个假时间。

use std::collections::BTreeMap;
use std::sync::{Arc, Mutex};

use serde_json::{Value, json};
use siphon_api::control::{
    ActOutcome, AddRequest, ConfigOutcome, ConfigView, ControlBackend, MediaView, ProxyView,
    QueueOutcome, QueuePatch, QueueView, S3View, TaskView, TorrentDetail, TorrentFileView,
    TorrentPeerView, TorrentTrackerView, TorrentView,
};
use siphon_core::browser_capture::{CaptureRules, SeenStore, browser_name};
use siphon_core::mdm_contract::AddAnswer;
use siphon_core::mdm_contract::DownloadInfo as Info;
use siphon_core::model::DownloadProtocol;
use siphon_core::product::CategorySet;

use crate::bt::BtDriver;
use crate::manager::{DownloadManager, ManagerError};

/// 管理器侧的「创建时间」备忘（见模块文档）。
#[derive(Default)]
pub struct CreationTimes {
    times: Mutex<BTreeMap<String, i64>>,
}

impl CreationTimes {
    pub fn note(&self, id: &str, ms: i64) {
        self.times
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .insert(id.to_string(), ms);
    }

    pub fn get(&self, id: &str) -> i64 {
        self.times
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .get(id)
            .copied()
            .unwrap_or(0)
    }

    pub fn forget(&self, id: &str) {
        self.times
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .remove(id);
    }
}

fn now_ms() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0)
}

/// `POST /config` 里 `s3` 段解析出的增量（`None` = 该键没出现，保持原值）。
#[derive(Debug, Default)]
struct S3Update {
    endpoint: Option<String>,
    region: Option<String>,
    access_key: Option<String>,
    use_https: Option<bool>,
}

/// 控制面门面：把 `Arc<DownloadManager>` 包一层再实现 [`ControlBackend`]。
///
/// 不能直接给 `Arc<DownloadManager>` 写 impl —— `Arc` 是外部类型，孤儿规则
/// 不允许；而 `add_url` / `resume` 需要 `&Arc<Self>`，只实现给
/// `DownloadManager` 又叫不动它们。这一层是两者之间最小的桥。
///
/// `bt` 是可选的：BT 的详细快照与文件选择需要活着的 librqbit 会话，而会话
/// 句柄只有构造引擎的那一层拿得到（[`crate::adapters::default_registry`] 的
/// 调用方）。没传就如实报「做不到」，而不是回一份没有文件列表的假快照。
pub struct ControlFace {
    manager: Arc<DownloadManager>,
    bt: Option<Arc<BtDriver>>,
    capture: Mutex<CaptureState>,
    /// 速度表：`TaskRecord` 不存速度，只能靠两次快照的进度差算。
    speeds: SpeedMeter,
}

/// 按「上次看到的字节数 + 时刻」算瞬时速度。
///
/// 每 500 ms 被 GUI 拉一次、也可能被 CLI 连续调用；两次调用间隔过短时差值会
/// 被放大成一个天文数字，所以低于 50 ms 的采样直接回 0 并且不覆盖基准。
#[derive(Default)]
struct SpeedMeter {
    samples: Mutex<std::collections::HashMap<String, (i64, std::time::Instant)>>,
}

impl SpeedMeter {
    fn sample(&self, id: &str, bytes: i64, active: bool) -> i64 {
        self.sample_at(id, bytes, active, std::time::Instant::now())
    }

    fn sample_at(&self, id: &str, bytes: i64, active: bool, now: std::time::Instant) -> i64 {
        let mut samples = self
            .samples
            .lock()
            .unwrap_or_else(|error| error.into_inner());
        let previous = samples.insert(id.to_string(), (bytes, now));
        if !active {
            return 0;
        }
        let Some((previous_bytes, previous_at)) = previous else {
            return 0;
        };
        let elapsed = now.saturating_duration_since(previous_at).as_secs_f64();
        if elapsed < 0.05 {
            return 0;
        }
        let delta = bytes - previous_bytes;
        if delta <= 0 {
            return 0;
        }
        (delta as f64 / elapsed).round() as i64
    }

    /// 丢掉已经不在列表里的任务，避免长时间运行后表无限增长。
    fn retain(&self, alive: &std::collections::HashSet<String>) {
        let mut samples = self
            .samples
            .lock()
            .unwrap_or_else(|error| error.into_inner());
        samples.retain(|id, _| alive.contains(id));
    }
}

/// 浏览器接管状态：规则只在启动时读一次，连接记录每次 hello 落盘。
struct CaptureState {
    rules: CaptureRules,
    seen: SeenStore,
}

impl CaptureState {
    fn load(dir: &std::path::Path) -> Self {
        Self {
            rules: CaptureRules::load(dir),
            seen: SeenStore::load(dir),
        }
    }
}

impl ControlFace {
    pub fn new(manager: Arc<DownloadManager>) -> Arc<Self> {
        let capture = CaptureState::load(&manager.directory());
        Arc::new(Self {
            manager,
            bt: None,
            capture: Mutex::new(capture),
            speeds: SpeedMeter::default(),
        })
    }

    /// 带上 BT 引擎：`/torrents/<id>` 的文件列表、`/torrent/select` 才真的可用。
    pub fn with_bt(manager: Arc<DownloadManager>, bt: Arc<BtDriver>) -> Arc<Self> {
        let capture = CaptureState::load(&manager.directory());
        Arc::new(Self {
            manager,
            bt: Some(bt),
            capture: Mutex::new(capture),
            speeds: SpeedMeter::default(),
        })
    }

    /// 记一次扩展连接。落盘失败不影响应答（下一次 hello 会再试）。
    fn note_seen(&self, browser: &str, version: &str, dir: &std::path::Path) {
        let mut state = self
            .capture
            .lock()
            .unwrap_or_else(|error| error.into_inner());
        state.seen.note(browser, version, now_ms());
        let _ = state.seen.save(dir);
    }

    /// 从 `hello` 里取浏览器名与版本。
    fn hello_identity(hello: &Value) -> (String, String) {
        let brands: Vec<String> = hello
            .get("brands")
            .and_then(Value::as_array)
            .map(|rows| {
                rows.iter()
                    .filter_map(Value::as_str)
                    .map(str::to_string)
                    .collect()
            })
            .unwrap_or_default();
        let browser = hello
            .get("browser")
            .and_then(Value::as_str)
            .map(str::trim)
            .filter(|name| !name.is_empty())
            .map(str::to_string)
            .unwrap_or_else(|| {
                browser_name(hello.get("userAgent").and_then(Value::as_str), &brands)
            });
        let version = hello
            .get("version")
            .or_else(|| hello.get("v"))
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string();
        (browser, version)
    }
}

impl ControlBackend for ControlFace {
    fn app_label(&self) -> String {
        siphon_core::product::identity::NAME.to_string()
    }

    fn recent(&self, limit: usize) -> Vec<Info> {
        let created = self.manager.creation_times();
        let categories = CategorySet::with_builtins();
        let now = now_ms();
        let mut rows: Vec<(Info, i64)> = self
            .manager
            .tasks()
            .iter()
            .filter_map(|record| {
                let added = record
                    .created_at
                    .as_deref()
                    .and_then(crate::manager::parse_iso_epoch)
                    .map(|seconds| seconds * 1000)
                    // 落盘的创建时间优先：内存映射重启即空，只靠它会让
                    // 「最近下载」在重启后全部退化成 0。
                    .unwrap_or_else(|| created.get(&record.id));
                let mut info = Info::from_record(record, &categories, added, None, now)?;
                // 真实完成时刻：`from_record` 只在完成时用「查询时刻」兜底，
                // 那会让今天查到的昨天完成的任务都显示成"刚刚完成"。有落盘的
                // completedAt 就换成真值，Recent 也按它排序（macOS 同口径）。
                let finished_ms = record
                    .completed_at
                    .as_deref()
                    .and_then(crate::manager::parse_iso_epoch)
                    .map(|seconds| seconds * 1000);
                if siphon_core::state::DownloadState::parse(&record.state)
                    == Some(siphon_core::state::DownloadState::Completed)
                    && let Some(finished) = finished_ms
                {
                    info.finished = Some(finished);
                }
                // 排序键：完成时间优先（最近下载的本意），没完成的按加入时间。
                let order = finished_ms.unwrap_or(added);
                Some((info, order))
            })
            .collect();
        // 新→旧：完成时间（或加入时间）越大越靠前，未知按 0 排最后。
        rows.sort_by_key(|(_, order)| std::cmp::Reverse(*order));
        rows.truncate(limit.min(60));
        rows.into_iter().map(|(info, _)| info).collect()
    }

    fn tasks(&self) -> Vec<TaskView> {
        let records = self.manager.tasks();
        let alive: std::collections::HashSet<String> =
            records.iter().map(|record| record.id.clone()).collect();
        self.speeds.retain(&alive);
        records
            .iter()
            .map(|record| {
                let active = record.state == "active";
                let speed = self.speeds.sample(&record.id, record.downloaded, active);
                view_of(record, false, speed)
            })
            .collect()
    }

    fn task(&self, id: &str) -> Option<TaskView> {
        self.manager.get(id).map(|record| {
            let active = record.state == "active";
            let speed = self.speeds.sample(&record.id, record.downloaded, active);
            let mut view = view_of(&record, true, speed);
            // 事件只在单条详情里带（与 macOS `MDMProgressPanel` 的事件 tab 同源），
            // 列表不填以免每行的 payload 都膨胀 30 条事件。
            view.events = Some(self.manager.task_events(id, 30));
            view
        })
    }

    fn act(&self, act: &str, ids: &[String]) -> ActOutcome {
        let targets: Vec<String> = if ids.is_empty() {
            // 没有 id 的动作（`pause-all` 之类）由路由层先展开成 id 列表；
            // 真为空时按「什么也没做」回，不报错。
            Vec::new()
        } else {
            ids.to_vec()
        };
        if targets.is_empty() {
            return ActOutcome::done();
        }
        let mut failures = Vec::new();
        for id in &targets {
            let result = match act {
                "pause" => self.manager.pause(id),
                "resume" | "start" => self.manager.resume(id),
                "remove" | "delete" => self.manager.remove(id, true),
                // 队列级动作对整队生效（`/act` 不带队列名，与 Swift 一致）。
                "start_queue" => {
                    self.manager.start_queue(None);
                    continue;
                }
                "stop_queue" => {
                    self.manager.stop_queue(None);
                    continue;
                }
                _ => return ActOutcome::unsupported(),
            };
            if let Err(error) = result {
                failures.push(format!("{id}: {error}"));
            }
        }
        if failures.is_empty() {
            ActOutcome::done()
        } else {
            ActOutcome::failed(failures.join("; "))
        }
    }

    fn add(&self, request: &AddRequest) -> AddAnswer {
        let result = self.manager.add_url(&request.url, &request.options());
        match result {
            Ok(ids) => match ids.first() {
                Some(id) => {
                    // 播放列表/Metalink 会产出多条：报第一条，其余用 note 说明。
                    if ids.len() > 1 {
                        let mut answer = AddAnswer::ok(id.clone());
                        answer.note = Some(format!("共 {} 条任务", ids.len()));
                        answer
                    } else {
                        AddAnswer::ok(id.clone())
                    }
                }
                None => AddAnswer::failed("没有可下载的条目"),
            },
            Err(error) => AddAnswer::failed(message_of(&error)),
        }
    }

    fn video(&self, request: &AddRequest) -> AddAnswer {
        let mut options = request.options();
        // 浮钮的画质选择要变成 yt-dlp 的 `-f` 表达式，否则「720p」只是个
        // 没人读的 JSON 字段，实际仍下最佳画质。
        if let Some(quality) = request.raw.get("quality").and_then(Value::as_str) {
            options.insert("quality".to_string(), quality.to_string());
        }
        match self
            .manager
            .add_video(&request.url, request.name.as_deref(), &options)
        {
            Ok(id) => AddAnswer::ok(id),
            Err(error) => AddAnswer::failed(message_of(&error)),
        }
    }

    fn rules(&self) -> Value {
        self.rules_with(&json!({}))
    }

    fn rules_with(&self, hello: &Value) -> Value {
        let registry = self.manager.registry();
        let mut engines = Vec::new();
        for engine in registry.all() {
            engines.push(json!({
                "name": engine.name(),
                "capabilities": engine.capabilities().bits(),
            }));
        }
        let (browser, version) = ControlFace::hello_identity(hello);
        // 与 Swift 一致：只有扩展明确发 `hello:true` / `rules:true` 才算「连接过」。
        // 普通 GET /rules 也可能带着 UA，但不能把每个脚本探测都记成一次扩展安装。
        let announced = hello.get("hello").and_then(Value::as_bool).unwrap_or(false)
            || hello.get("rules").and_then(Value::as_bool).unwrap_or(false);
        if announced && !browser.is_empty() {
            self.note_seen(&browser, &version, &self.manager.directory());
        }
        let video_intent = registry.by_name("yt-dlp").is_some();
        let mut answer = {
            let state = self
                .capture
                .lock()
                .unwrap_or_else(|error| error.into_inner());
            state.rules.answer(
                &browser,
                siphon_core::product::identity::VERSION,
                video_intent,
            )
        };
        // 能力位与运行信息不属于接管规则，但老客户端（与 MCP 排错）会读。
        if let Some(object) = answer.as_object_mut() {
            object.insert("engines".into(), json!(engines));
            object.insert(
                "galleryIntent".into(),
                json!(registry.by_name("gallery-dl").is_some()),
            );
            object.insert(
                "downloadDirectory".into(),
                json!(self.manager.download_dir().to_string_lossy()),
            );
            object.insert("proxy".into(), json!(self.manager.proxy_summary()));
        }
        answer
    }

    fn extension_seen(&self, body: &Value) -> String {
        let (browser, version) = ControlFace::hello_identity(body);
        if !browser.is_empty() {
            self.note_seen(&browser, &version, &self.manager.directory());
        }
        let state = self
            .capture
            .lock()
            .unwrap_or_else(|error| error.into_inner());
        state.seen.summary()
    }

    fn aria2(&self, body: &[u8]) -> Option<Vec<u8>> {
        let store = crate::task_store::ManagerStore::new(Arc::clone(&self.manager));
        let reply = siphon_api::aria2::handle_request(body, &store);
        Some(siphon_api::aria2::encode_response(&reply))
    }

    // ------------------------------------------------ 配置 / 队列 / 优先级

    fn config(&self) -> ConfigView {
        let (global, _) = self.manager.queues();
        let protocol = self.manager.protocol_settings();
        let credentials =
            crate::credentials::load(&crate::credentials::path_in(&self.manager.directory()));
        let proxy = self.manager.proxy_settings().unwrap_or_default();
        // 手动（含环境变量 `HTTPS_PROXY` 发现的那一份）优先，其次系统代理，
        // 否则直连 —— 与 [`siphon_protocols::proxy::ProxySettings::route`] 同一顺序。
        let (mode, kind, host, port, username) = match proxy.manual.as_ref() {
            Some(manual) if manual.is_valid() => (
                "manual",
                manual.kind.scheme(),
                manual.host.clone(),
                manual.port,
                manual.username.clone(),
            ),
            _ if proxy.use_system => ("system", "http", String::new(), 0, String::new()),
            _ => ("off", "http", String::new(), 0, String::new()),
        };
        ConfigView {
            download_directory: self.manager.download_dir().to_string_lossy().into_owned(),
            global_concurrent: global,
            speed_limit: siphon_core::format_limit_text(self.manager.global_limit()),
            conflict_policy: RENAME_ONLY.to_string(),
            turtle_limit: siphon_core::format_limit_text(self.manager.turtle_limit()),
            only_when_active: self.manager.only_when_active(),
            user_active: self.manager.user_active(),
            // 合成值与手动值分开给：开乌龟模式后两者不同，客户端要能看出
            // 「我设的是手动上限，此刻跑的却是乌龟速率」。
            effective_speed_limit: siphon_core::format_limit_text(
                self.manager.effective_global_limit(),
            ),
            auto_categorize: self.manager.auto_categorize(),
            // 回生效表（内置目录名 + 用户覆盖）：客户端看到的就是真实落点，
            // 不必自己再合并一次默认值。
            category_folders: siphon_core::product::category_folders(
                &self.manager.category_folders(),
            ),
            ipfs_gateway: protocol.ipfs_gateway.clone(),
            s3: S3View {
                endpoint: protocol.s3.endpoint.clone(),
                region: protocol.s3.region.clone(),
                access_key: protocol.s3.access_key.clone(),
                use_https: protocol.s3.use_https,
                // 只报「有没有」，不回显密钥。
                secret_set: !protocol.s3.secret_key.trim().is_empty(),
            },
            proxy: ProxyView {
                mode: mode.to_string(),
                kind: kind.to_string(),
                host,
                port,
                username,
                no_proxy: proxy.no_proxy.clone(),
                secret_set: !credentials.proxy_password.is_empty(),
                pac_unevaluated: proxy.pac_unevaluated(),
            },
            site_rules: self.manager.site_rules(),
            site_logins: credentials
                .site_logins
                .iter()
                .map(|login| siphon_api::control::SiteLoginView {
                    host: login.host.clone(),
                    username: login.username.clone(),
                    secret_set: !login.password.is_empty(),
                })
                .collect(),
            cookie_hosts: self.manager.cookie_host_count(),
            // 只报「哪几家配了 token」，绝不回显 token 本身：回环控制面同时
            // 服务浏览器扩展，GET /config 不该把长期凭据带走。
            debrid_tokens: siphon_protocols::debrid::DebridProvider::ALL
                .into_iter()
                .filter(|provider| {
                    credentials
                        .debrid_tokens
                        .get(provider.id())
                        .is_some_and(|token| !token.trim().is_empty())
                })
                .map(|provider| siphon_api::control::DebridTokenView {
                    provider_id: provider.id().to_string(),
                    secret_set: true,
                })
                .collect(),
        }
    }

    fn clear_cookies(&self) -> Result<ConfigOutcome, String> {
        self.manager.clear_cookies();
        Ok(ConfigOutcome::only(self.config()))
    }

    fn set_config(&self, patch: &Value) -> Result<ConfigOutcome, String> {
        let mut notes = Vec::new();
        // 动作键（非持久配置）：清空 Cookie 罐。清空是幂等的，且罐子自己落盘，
        // 这里不把它写进 config.json；末尾照常保存其它配置，不受影响。
        // UI 通过 `ControlBackend::clear_cookies` 直接调用；HTTP/CLI 走这个键。
        if patch.get("clearCookies").and_then(Value::as_bool) == Some(true) {
            self.manager.clear_cookies();
            notes.push("已清空 Cookie 缓存".to_string());
        }
        if let Some(raw) = patch
            .get("downloadDirectory")
            .and_then(Value::as_str)
            .filter(|dir| !dir.trim().is_empty())
        {
            self.manager
                .set_download_dir(expand_tilde(raw))
                .map_err(|error| error.to_string())?;
        }
        if let Some(value) = patch.get("globalConcurrent") {
            let Some(n) = value.as_u64() else {
                return Err(format!("globalConcurrent 必须是正整数：{value}"));
            };
            if n == 0 {
                return Err("globalConcurrent 必须 >= 1".to_string());
            }
            let applied = self.manager.set_global_concurrent(n as usize);
            // 队列自己的上限不会跟着抬（见 `set_global_concurrent`）。用户从
            // CLI 只看到 `globalConcurrent: 10` 而实际只跑 3 个，会以为是 bug
            // —— 这里必须说明白。
            if let Some(capped) = self
                .manager
                .queues()
                .1
                .into_iter()
                .find(|spec| spec.limit() < applied)
            {
                notes.push(format!(
                    "队列 {} 自身上限 {}，全局并发 {} 不会让它多跑",
                    capped.name,
                    capped.limit(),
                    applied
                ));
            }
        }
        if let Some(text) = patch.get("speedLimit").and_then(Value::as_str) {
            let limit = siphon_core::check_limit_text(text).map_err(|error| error.to_string())?;
            let change = self.manager.set_global_limit(limit);
            if !change.deferred.is_empty() {
                // 子进程引擎的限速是启动参数：这类任务要重启才按新值跑，而
                // scp 之类重启会从头再来。替用户擅自重启是不可接受的，所以
                // 只能如实汇报。
                notes.push(format!(
                    "{} 个运行中的任务要等下次启动才按新限速跑（子进程引擎的限速是启动参数）",
                    change.deferred.len()
                ));
            }
        }
        if let Some(text) = patch.get("turtleLimit").and_then(Value::as_str) {
            let limit = siphon_core::check_limit_text(text).map_err(|error| error.to_string())?;
            let change = self.manager.set_turtle_limit(limit);
            if !change.deferred.is_empty() {
                notes.push(format!(
                    "{} 个运行中的任务要等下次启动才按新乌龟限速跑（子进程引擎的限速是启动参数）",
                    change.deferred.len()
                ));
            }
        }
        if let Some(value) = patch.get("userActive") {
            let Some(active) = value.as_bool() else {
                return Err(format!("userActive 必须是布尔值：{value}"));
            };
            self.manager.set_user_active(active);
        }
        if let Some(value) = patch.get("onlyWhenActive") {
            let Some(only) = value.as_bool() else {
                return Err(format!("onlyWhenActive 必须是布尔值：{value}"));
            };
            self.manager.set_only_when_active(only);
        }
        if let Some(policy) = patch
            .get("conflictPolicy")
            .and_then(Value::as_str)
            .filter(|policy| *policy != RENAME_ONLY)
        {
            // Rust 侧落点冲突固定走 `a (1).zip`，没有「跳过/覆盖」分支。
            // 接受请求但明说没照做，比静默忽略好，比直接 400 也好 ——
            // 后者会让同一条命令里的 `--dir` 一起失败。
            notes.push(format!(
                "conflictPolicy={policy} 未生效：目前固定自动重命名（{RENAME_ONLY}）"
            ));
        }
        if let Some(value) = patch.get("autoCategorize") {
            let Some(on) = value.as_bool() else {
                return Err(format!("autoCategorize 必须是布尔值：{value}"));
            };
            self.manager.set_auto_categorize(on);
        }
        if let Some(value) = patch.get("categoryFolders") {
            let Some(object) = value.as_object() else {
                return Err("categoryFolders 必须是对象（分类 key → 子目录名）".to_string());
            };
            let mut folders = BTreeMap::new();
            for (key, folder) in object {
                let Some(folder) = folder.as_str() else {
                    return Err(format!("categoryFolders.{key} 必须是字符串"));
                };
                folders.insert(key.clone(), folder.trim().to_string());
            }
            // 整表替换：设置页保存的就是整张表，局部合并会让「清空某个目录」
            // 表达不出来（空串和「没带这个 key」会变成同一件事）。
            self.manager.set_category_folders(folders);
        }
        if let Some(value) = patch.get("siteRules") {
            let Some(rows) = value.as_array() else {
                return Err(
                    "siteRules 必须是数组（每条含 host / referer / extraHeaders 等）".to_string(),
                );
            };
            let rules: Vec<siphon_protocols::site_rules::SiteRule> = rows
                .iter()
                .map(|row| {
                    serde_json::from_value::<siphon_protocols::site_rules::SiteRule>(row.clone())
                        .map_err(|error| format!("siteRules 条目不合法：{error}"))
                })
                .collect::<Result<Vec<_>, _>>()?;
            // 主机名是匹配键，空的规则永远命中不了；静默丢弃会让用户以为配好了。
            if let Some(bad) = rules.iter().find(|rule| rule.host.trim().is_empty()) {
                return Err(format!(
                    "siteRules 有一条没填主机（id={}）：主机是匹配键，不能为空",
                    bad.id
                ));
            }
            self.manager.replace_site_rules(rules);
        }
        // 秘密放在 `credentials.json`（0600）里，`config.json` 只留非秘密字段。
        // 先把现有的秘密读出来：`password` / `secretKey` 不给 = 保持原值，
        // 给空串 = 清除 —— 两种意图都必须能表达。
        //
        // 三段新键都**先解析、再写入**：任何一段有问题时，前面已经解析过的段也不许
        // 先生效。否则用户看到 400，内存里却改了一半，重启后又悄悄回退，最难排查。
        let credentials_path = crate::credentials::path_in(&self.manager.directory());
        let mut credentials = crate::credentials::load(&credentials_path);
        let mut secrets_changed = false;

        // ---- debrid token（按服务商整表替换）----
        // 对象是 {providerId: token}：不给的服务商保持原值，给空串 = 清除该服务商。
        // token 只进 0600 的 credentials.json，绝不回显、也不下发到 manager 内存表
        // （解析请求发生时再按需读取，避免长期密钥常驻任务路径）。
        if let Some(value) = patch.get("debridTokens") {
            let Some(object) = value.as_object() else {
                return Err("debridTokens 必须是对象（providerId: token）".to_string());
            };
            for (id, token) in object {
                let provider = siphon_protocols::debrid::DebridProvider::from_id(id)
                    .ok_or_else(|| format!("未知的 debrid 服务商：{id}"))?;
                let text = match token {
                    Value::String(text) => text.trim().to_string(),
                    Value::Null => String::new(),
                    _ => return Err(format!("debridTokens.{id} 必须是字符串或 null")),
                };
                if text.is_empty() {
                    credentials.debrid_tokens.remove(provider.id());
                } else {
                    credentials
                        .debrid_tokens
                        .insert(provider.id().to_string(), text);
                }
            }
            secrets_changed = true;
        }

        // ---- 站点登录（整表替换）----
        // 每条 {host, username, password?}：password 不给 = 保留同 host 旧条目的密码，
        // 给空串 = 清除。用户名与主机明文，密码只进 0600 凭据文件、永不回显。
        if let Some(value) = patch.get("siteLogins") {
            let Some(rows) = value.as_array() else {
                return Err(
                    "siteLogins 必须是数组（每条含 host / username / password）".to_string()
                );
            };
            let mut next_logins: Vec<crate::credentials::SiteLogin> =
                Vec::with_capacity(rows.len());
            for row in rows {
                let Some(object) = row.as_object() else {
                    return Err("siteLogins 每条必须是对象".to_string());
                };
                let host = object
                    .get("host")
                    .and_then(Value::as_str)
                    .ok_or_else(|| "siteLogins.host 必须是字符串".to_string())?
                    .trim()
                    .to_string();
                if host.is_empty() {
                    return Err("siteLogins 有一条没填主机：主机是匹配键，不能为空".to_string());
                }
                let username = object
                    .get("username")
                    .and_then(Value::as_str)
                    .unwrap_or("")
                    .trim()
                    .to_string();
                let password = match object.get("password") {
                    Some(Value::String(text)) => text.clone(),
                    Some(_) => return Err("siteLogins.password 必须是字符串".to_string()),
                    // 不给密码：保留同 host 旧条目的密码（「只改用户名」不能丢密码）。
                    None => credentials
                        .site_logins
                        .iter()
                        .find(|old| old.host.eq_ignore_ascii_case(&host))
                        .map(|old| old.password.clone())
                        .unwrap_or_default(),
                };
                next_logins.push(crate::credentials::SiteLogin {
                    host,
                    username,
                    password,
                });
            }
            // 同 host 去重（后写的胜出），与 netrc 的「后出现者胜」一致。
            let mut seen = std::collections::BTreeSet::new();
            next_logins.retain(|login| seen.insert(login.host.to_ascii_lowercase()));
            credentials.site_logins = next_logins.clone();
            self.manager.replace_site_logins(next_logins);
            secrets_changed = true;
        }

        // ---- 解析：IPFS 网关 ----
        let mut next_ipfs: Option<String> = None;
        if let Some(value) = patch.get("ipfsGateway") {
            let Some(raw) = value.as_str() else {
                return Err("ipfsGateway 必须是字符串".to_string());
            };
            let gateway = raw.trim();
            if gateway.is_empty() {
                // 空串 = 回到内置默认，而不是让 `ipfs://` 变成「网关为空」的错误。
                next_ipfs = Some(siphon_protocols::Settings::default().ipfs_gateway);
            } else {
                let trimmed = gateway.trim_end_matches('/');
                let parsed = siphon_protocols::Uri::parse(trimmed)
                    .map_err(|_| format!("ipfsGateway 不是合法 URL：{raw}"))?;
                if !matches!(parsed.scheme(), "http" | "https") {
                    return Err(format!(
                        "ipfsGateway 只接受 http(s) 网关（收到 {}）：ipfs:// 要被改写成真实可下载的 URL",
                        parsed.scheme()
                    ));
                }
                if parsed.host().is_empty() {
                    return Err(format!("ipfsGateway 缺少主机名：{raw}"));
                }
                next_ipfs = Some(trimmed.to_string());
            }
        }

        // ---- 解析：S3 ----
        let mut next_s3: Option<S3Update> = None;
        if let Some(value) = patch.get("s3") {
            let Some(object) = value.as_object() else {
                return Err(
                    "s3 必须是对象（endpoint / region / accessKey / secretKey / useHttps）"
                        .to_string(),
                );
            };
            let mut update = S3Update::default();
            if let Some(value) = object.get("endpoint") {
                let Some(text) = value.as_str() else {
                    return Err("s3.endpoint 必须是字符串".to_string());
                };
                let host = text
                    .trim()
                    .trim_start_matches("https://")
                    .trim_start_matches("http://")
                    .trim_matches('/')
                    .to_string();
                if host.is_empty() {
                    return Err(
                        "s3.endpoint 不能为空（例如 s3.amazonaws.com 或 127.0.0.1:9000）".into(),
                    );
                }
                update.endpoint = Some(host);
            }
            if let Some(value) = object.get("region") {
                let Some(text) = value.as_str() else {
                    return Err("s3.region 必须是字符串".to_string());
                };
                let text = text.trim();
                if text.is_empty() {
                    return Err("s3.region 不能为空（例如 us-east-1）".to_string());
                }
                update.region = Some(text.to_string());
            }
            if let Some(value) = object.get("accessKey") {
                let Some(text) = value.as_str() else {
                    return Err("s3.accessKey 必须是字符串".to_string());
                };
                update.access_key = Some(text.trim().to_string());
            }
            if let Some(value) = object.get("useHttps") {
                let Some(flag) = value.as_bool() else {
                    return Err("s3.useHttps 必须是布尔值".to_string());
                };
                update.use_https = Some(flag);
            }
            if let Some(value) = object.get("secretKey") {
                let Some(text) = value.as_str() else {
                    return Err("s3.secretKey 必须是字符串".to_string());
                };
                credentials.s3_secret_key = text.trim().to_string();
                secrets_changed = true;
            }
            next_s3 = Some(update);
        }

        // ---- 解析：代理 ----
        let mut next_proxy: Option<siphon_protocols::proxy::ProxySettings> = None;
        let mut proxy_pac_note = false;
        if let Some(value) = patch.get("proxy") {
            let Some(object) = value.as_object() else {
                return Err(
                    "proxy 必须是对象（mode / type / host / port / username / password / noProxy）"
                        .to_string(),
                );
            };
            let mode = match object.get("mode") {
                None => None,
                Some(value) => {
                    let Some(text) = value.as_str() else {
                        return Err("proxy.mode 必须是字符串".to_string());
                    };
                    let text = text.trim();
                    if !matches!(text, "off" | "manual" | "system") {
                        return Err(format!(
                            "proxy.mode 只接受 off / manual / system（收到 {text}）"
                        ));
                    }
                    Some(text.to_string())
                }
            };
            let kind = match object.get("type") {
                None => None,
                Some(value) => {
                    let Some(text) = value.as_str() else {
                        return Err("proxy.type 必须是字符串".to_string());
                    };
                    let parsed = siphon_protocols::proxy::ProxyKind::parse(text)
                        .ok_or_else(|| format!("proxy.type 只接受 http / socks5（收到 {text}）"))?;
                    Some(parsed)
                }
            };
            let host = match object.get("host") {
                None => None,
                Some(value) => Some(
                    value
                        .as_str()
                        .ok_or_else(|| "proxy.host 必须是字符串".to_string())?
                        .trim()
                        .to_string(),
                ),
            };
            let port = match object.get("port") {
                None => None,
                Some(value) => {
                    let Some(port) = value.as_u64() else {
                        return Err("proxy.port 必须是整数".to_string());
                    };
                    let port = u16::try_from(port)
                        .ok()
                        .filter(|port| *port > 0)
                        .ok_or_else(|| "proxy.port 必须在 1–65535 之间".to_string())?;
                    Some(port)
                }
            };
            let username = match object.get("username") {
                None => None,
                Some(value) => Some(
                    value
                        .as_str()
                        .ok_or_else(|| "proxy.username 必须是字符串".to_string())?
                        .trim()
                        .to_string(),
                ),
            };
            let no_proxy = match object.get("noProxy") {
                None => None,
                Some(value) => Some(
                    value
                        .as_str()
                        .ok_or_else(|| "proxy.noProxy 必须是字符串".to_string())?
                        .trim()
                        .to_string(),
                ),
            };
            if let Some(value) = object.get("password") {
                let Some(text) = value.as_str() else {
                    return Err("proxy.password 必须是字符串".to_string());
                };
                // 密码不去空白：中间与首尾的空格都可能是密码的一部分。
                credentials.proxy_password = text.to_string();
                secrets_changed = true;
            }

            use siphon_protocols::proxy::{ManualProxy, ProxyKind, ProxySettings};
            let current = self.manager.proxy_settings().unwrap_or_default();
            let manual = current.manual.clone();
            let mode = mode.unwrap_or_else(|| {
                if manual.as_ref().is_some_and(|p| p.is_valid()) {
                    "manual".into()
                } else if current.use_system {
                    "system".into()
                } else {
                    "off".into()
                }
            });
            let mut settings = ProxySettings {
                no_proxy: no_proxy.unwrap_or_else(|| current.no_proxy.clone()),
                ..ProxySettings::default()
            };
            match mode.as_str() {
                "manual" => {
                    let host = host.unwrap_or_else(|| {
                        manual.as_ref().map(|p| p.host.clone()).unwrap_or_default()
                    });
                    let port = port
                        .or_else(|| manual.as_ref().map(|p| p.port))
                        .unwrap_or(0);
                    let kind = kind.unwrap_or_else(|| {
                        manual.as_ref().map(|p| p.kind).unwrap_or(ProxyKind::Http)
                    });
                    let username = username.unwrap_or_else(|| {
                        manual
                            .as_ref()
                            .map(|p| p.username.clone())
                            .unwrap_or_default()
                    });
                    let proxy = ManualProxy::new(kind, host, port)
                        .with_auth(username, &credentials.proxy_password);
                    if !proxy.is_valid() {
                        return Err(format!(
                            "手动代理需要主机名与 1–65535 的端口（收到 {}:{}）",
                            proxy.host, proxy.port
                        ));
                    }
                    settings.manual = Some(proxy);
                }
                "system" => {
                    // 只有用户显式选了这个模式才去读系统设置（可能起子进程）。
                    let discovered = crate::proxy::ProxyRouter::discover(true).settings();
                    settings.use_system = true;
                    settings.system_proxy = discovered.system_proxy;
                    settings.pac_url = discovered.pac_url;
                    proxy_pac_note = settings.pac_unevaluated();
                }
                _ => {}
            }
            next_proxy = Some(settings);
        }

        // ---- 写入（到这里三段都已确认合法）----
        if let Some(gateway) = next_ipfs {
            self.manager
                .update_protocol_settings(|settings| settings.ipfs_gateway = gateway);
        }
        if let Some(update) = next_s3 {
            self.manager.update_protocol_settings(|settings| {
                if let Some(endpoint) = &update.endpoint {
                    settings.s3.endpoint = endpoint.clone();
                }
                if let Some(region) = &update.region {
                    settings.s3.region = region.clone();
                }
                if let Some(access_key) = &update.access_key {
                    settings.s3.access_key = access_key.clone();
                }
                if let Some(use_https) = update.use_https {
                    settings.s3.use_https = use_https;
                }
                settings.s3.secret_key = credentials.s3_secret_key.trim().to_string();
            });
            let s3 = self.manager.protocol_settings().s3;
            if !s3.access_key.is_empty() && s3.secret_key.is_empty() {
                notes.push(
                    "S3 有 Access Key 但缺 Secret Key，s3:// 链接仍会报「凭据未配置」".into(),
                );
            }
            if s3.access_key.is_empty() && !s3.secret_key.is_empty() {
                notes.push(
                    "S3 有 Secret Key 但缺 Access Key，s3:// 链接仍会报「凭据未配置」".into(),
                );
            }
        }
        if let Some(settings) = next_proxy {
            self.manager.set_proxy_settings(settings);
            if proxy_pac_note {
                notes.push("系统只配置了 PAC 脚本，本实现不求值 JS，代理不会生效".to_string());
            }
        }
        if secrets_changed
            && let Err(error) = crate::credentials::save(&credentials_path, &credentials)
        {
            notes.push(format!(
                "凭据已生效但没能写进 credentials.json，重启后会丢失：{error}"
            ));
        }
        // 设置只在内存里的话重启就退回默认值，所以改完必须落一份快照。
        // 落盘失败不能把已经生效的修改退回去 —— 只能如实说「重启会丢」。
        if let Err(error) = crate::settings::save(
            &crate::settings::path_in(&self.manager.directory()),
            &crate::settings::PersistedSettings::snapshot(&self.manager),
        ) {
            notes.push(format!("设置已生效但没能落盘，重启后会丢失：{error}"));
        }
        Ok(ConfigOutcome {
            config: self.config(),
            notes,
        })
    }

    fn queues(&self) -> (usize, Vec<QueueView>) {
        let (global, specs) = self.manager.queues();
        (global, specs.iter().map(QueueView::of).collect())
    }

    fn update_queue(&self, name: &str, patch: &QueuePatch) -> Result<QueueOutcome, String> {
        self.manager
            .update_queue(name, patch)
            .map_err(|error| error.to_string())?;
        let (global, specs) = self.manager.queues();
        let mut outcome = QueueOutcome::only(global, specs.iter().map(QueueView::of).collect());
        // 与 `/config` 同一条纪律：先让修改生效，再落盘；落盘失败只提示，
        // 不回滚 —— 用户已经看到队列变了，再悄悄改回去更难解释。
        if let Err(error) = crate::settings::save(
            &crate::settings::path_in(&self.manager.directory()),
            &crate::settings::PersistedSettings::snapshot(&self.manager),
        ) {
            outcome
                .notes
                .push(format!("队列修改已生效，但没能落盘（重启会丢）：{error}"));
        }
        Ok(outcome)
    }

    fn queue_action(&self, action: &str, name: Option<&str>) -> ActOutcome {
        // 未知队列名必须报错：静默 no-op 会让 `siphon start-queue typo` 回
        // 「ok」，用户再等半小时也等不到任何任务开始。
        if let Some(name) = name {
            let (_, specs) = self.manager.queues();
            if !specs.iter().any(|spec| spec.name == name) {
                return ActOutcome::failed(format!("没有这个队列：{name}"));
            }
        }
        match action {
            "start_queue" => {
                self.manager.start_queue(name);
                ActOutcome::done()
            }
            "stop_queue" => {
                self.manager.stop_queue(name);
                ActOutcome::done()
            }
            _ => ActOutcome::unsupported(),
        }
    }

    fn set_priority(&self, id: &str, priority: i32) -> ActOutcome {
        match self.manager.set_task_priority(id, priority) {
            Ok(()) => ActOutcome::done(),
            Err(error) => ActOutcome::failed(error.to_string()),
        }
    }

    // ------------------------------------------------------------ 种子

    fn torrents(&self) -> Vec<TorrentView> {
        self.manager
            .tasks()
            .iter()
            .filter(|record| is_torrent(record))
            .map(|record| {
                let live = self.live_snapshot(&record.id);
                TorrentView {
                    id: record.id.clone(),
                    name: record.name.clone(),
                    state: record.state.clone(),
                    downloaded: live
                        .as_ref()
                        .map(|snap| snap.downloaded as i64)
                        .unwrap_or(record.downloaded),
                    total: record.total,
                    speed: live
                        .as_ref()
                        .map(|snap| snap.download_speed as i64)
                        .unwrap_or(0),
                    peers: live
                        .as_ref()
                        .map(|snap| snap.peers.len() as i64)
                        .unwrap_or(0),
                }
            })
            .collect()
    }

    fn torrent(&self, id: &str) -> Option<TorrentDetail> {
        let record = self.manager.get(id)?;
        if !is_torrent(&record) {
            return None;
        }
        let Some(snapshot) = self.live_snapshot(id) else {
            // 拿不到活快照：只报 `tasks.json` 里的事实，`live:false` + 空文件列表，
            // 让客户端知道「改不了文件选择」的原因。**原因按任务状态分**——
            // 完成与出错的任务是管理器主动回收了句柄，进程里的 BT 会话其实还在，
            // 一律说「会话不在线」是在给客户端一个假的解释。
            return Some(TorrentDetail {
                id: record.id.clone(),
                name: record.name.clone(),
                total_size: record.total,
                downloaded: record.downloaded,
                live: false,
                notes: offline_notes(&record.state, record.error.as_deref()),
                ..Default::default()
            });
        };
        Some(TorrentDetail {
            id: record.id.clone(),
            name: snapshot.name.clone(),
            info_hash: snapshot.info_hash.clone(),
            total_size: snapshot.total_size as i64,
            downloaded: snapshot.downloaded as i64,
            uploaded: snapshot.uploaded as i64,
            download_speed: snapshot.download_speed as i64,
            upload_speed: snapshot.upload_speed as i64,
            // librqbit 不报 seeder/leecher 分类数，只有对端列表；这里回 0 而
            // 不是把 peers.len() 拆成两半（拆出来的是编造的数据）。
            seeders: 0,
            leechers: 0,
            share_ratio: snapshot.share_ratio,
            // librqbit 没有顺序下载开关。
            is_sequential: false,
            files: snapshot
                .files
                .iter()
                .map(|file| TorrentFileView {
                    index: file.index,
                    path: file.path.clone(),
                    length: file.length as i64,
                    completed: file.completed as i64,
                    selected: file.selected,
                    // 单文件优先级在 librqbit 里没有（只有 selected 布尔）。
                    priority: 0,
                })
                .collect(),
            // 对端与 tracker 直接来自引擎快照：控制面之前把它们丢掉了，
            // 详情窗口的「连接 / 追踪器」两页因此没有数据可显示。
            peers: peer_views(&snapshot.peers),
            trackers: tracker_views(&snapshot.trackers),
            live: true,
            notes: torrent_notes(
                true,
                snapshot.error.as_deref(),
                snapshot.peers.len(),
                snapshot.finished,
            ),
        })
    }

    fn torrent_select(&self, id: &str, indexes: &[usize]) -> ActOutcome {
        let Some(handle) = self.manager.handle(id) else {
            return ActOutcome::failed(
                "该种子当前没有活动的会话（重启后需要重新添加才会开始传输）",
            );
        };
        let Some(bt) = self.bt.clone() else {
            return ActOutcome::never("该服务端没有接入 BT 引擎，无法改文件选择");
        };
        match bt.select_files(&handle, indexes) {
            Ok(()) => ActOutcome::done(),
            Err(error) => ActOutcome::failed(error.to_string()),
        }
    }

    fn torrent_rename(&self, id: &str, index: usize, new_path: &str) -> ActOutcome {
        let _ = (id, index, new_path);
        ActOutcome::never("librqbit 没有「改种子内文件路径」的入口，改名做不到")
    }

    fn torrent_recheck(&self, id: &str) -> ActOutcome {
        let _ = id;
        ActOutcome::never("librqbit 没有「强制重校验」的入口，只能删掉重下")
    }

    fn video_info(&self, url: &str, quality: Option<&str>) -> Result<Vec<MediaView>, String> {
        // 先看能力位：没注册 yt-dlp 引擎时，机器上就算装了二进制也不能在
        // 浮钮上假装能解析（引擎表是产品能力的唯一事实源）。
        if self.manager.registry().by_name("yt-dlp").is_none() {
            return Err("该服务端没有视频解析能力（需要 yt-dlp）".to_string());
        }
        let resolver = siphon_engine_external::YtDlpResolver::available().ok_or_else(|| {
            "未找到 yt-dlp（brew install yt-dlp 或设置 SIPHON_YTDLP_PATH）".to_string()
        })?;
        let selected = siphon_engine_external::VideoQuality::parse(quality);
        Ok(resolver
            .resolve_for_download(url, selected)?
            .into_iter()
            .map(|media| MediaView {
                url: media.url,
                title: media.title,
                ext: media.ext,
                page_url: media.page_url,
                selector: media.selector,
            })
            .collect())
    }
}

impl ControlFace {
    /// 活会话的快照；有 `bt` 没句柄、或句柄已失效时 `None`。
    fn live_snapshot(&self, id: &str) -> Option<siphon_engine_bt::TorrentSnapshot> {
        let handle = self.manager.handle(id)?;
        self.bt.as_ref()?.snapshot(&handle)
    }
}

/// Rust 侧落点冲突只有一个策略：自动重命名（`a (1).zip`）。
const RENAME_ONLY: &str = "rename";

/// 引擎对端 → 控制面视图。抽成函数是为了能在没有 BT 会话的测试里验证映射。
fn peer_views(peers: &[siphon_engine_bt::TorrentPeer]) -> Vec<TorrentPeerView> {
    peers
        .iter()
        .map(|peer| TorrentPeerView {
            address: peer.address.clone(),
            client: peer.client.clone(),
            downloaded: peer.downloaded as i64,
            uploaded: peer.uploaded as i64,
            state: peer.state.clone(),
        })
        .collect()
}

/// 引擎 tracker → 控制面视图（只有 URL 与固定 `unknown` 状态）。
fn tracker_views(trackers: &[siphon_engine_bt::TorrentTracker]) -> Vec<TorrentTrackerView> {
    trackers
        .iter()
        .map(|tracker| TorrentTrackerView {
            url: tracker.url.clone(),
            status: tracker.status.clone(),
        })
        .collect()
}

fn is_torrent(record: &siphon_core::model::TaskRecord) -> bool {
    matches!(record.proto.as_str(), "bittorrent" | "magnet")
}

/// 详情里必须说明的已知限制。
///
/// 抽成纯函数是为了能单测：这些文案决定客户端「下一步该怎么办」，写错了不会崩，
/// 只会让用户对着一个改不了的文件列表发呆。
/// 拿不到活快照时的说明，按**任务状态**分。
///
/// 完成与出错的任务是管理器主动回收了引擎句柄（`finish` / `failed` 都会摘掉
/// `handles`），进程里的 BT 会话其实还活着 —— 对它们说「会话不在线」是假解释。
/// 只有重启后被恢复成 paused 的任务才真的是「句柄不过夜」。
fn offline_notes(state: &str, error: Option<&str>) -> Vec<String> {
    const RECOVER: &str = "文件列表与文件选择要重新开始任务后才可用。";
    let mut notes = Vec::new();
    match state {
        "completed" => notes.push(format!("任务已完成，引擎句柄已回收；{RECOVER}")),
        "error" => {
            notes.push(format!("任务已出错停止，引擎句柄已回收；{RECOVER}"));
            if let Some(error) = error.filter(|text| !text.trim().is_empty()) {
                notes.push(format!("失败原因：{error}"));
            }
        }
        _ => notes.push(format!(
            "BT 会话不在线：引擎句柄不过夜，重启后只剩 tasks.json 里的那一行。{RECOVER}"
        )),
    }
    notes
}

fn torrent_notes(live: bool, error: Option<&str>, peers: usize, finished: bool) -> Vec<String> {
    let mut notes = Vec::new();
    if !live {
        notes.push(
            "BT 会话不在线：引擎句柄不过夜，重启后只剩 tasks.json 里的那一行。\
             文件列表与文件选择要重新开始任务后才可用。"
                .to_string(),
        );
        return notes;
    }
    if let Some(error) = error.filter(|text| !text.trim().is_empty()) {
        notes.push(format!("引擎报告：{error}"));
    }
    if !finished && peers == 0 {
        notes.push(
            "当前没有连上任何对端。若这个 swarm 要求协议加密（MSE），librqbit 尚不支持，\
             可能一直连不上 —— 这是已知边界，不是任务卡死。"
                .to_string(),
        );
    }
    notes
}

/// 用户主目录：`HOME` 优先，退回 `USERPROFILE`。
///
/// Windows 上常常只有后者 —— 只认 `HOME` 的话，命令行里的 `~/Downloads` 在
/// Windows 上会原样留下一个名字叫 `~` 的目录（真机 CI 抓到过）。
/// 与 `manager::default_download_dir`、`siphon_core::product` 的取法一致。
fn home_dir() -> Option<std::path::PathBuf> {
    std::env::var_os("HOME")
        .or_else(|| std::env::var_os("USERPROFILE"))
        .map(std::path::PathBuf::from)
}

/// `~/x` 展开成 `<主目录>/x`。
///
/// 不做 `~user` 展开：那需要查 passwd，而 CLI 传进来的几乎没有这种写法；
/// 猜错的代价是把文件写到 `./~someone/x`。
fn expand_tilde(raw: &str) -> std::path::PathBuf {
    let trimmed = raw.trim();
    if (trimmed == "~" || trimmed.starts_with("~/"))
        && let Some(home) = home_dir()
    {
        let rest = trimmed.strip_prefix("~/").unwrap_or("");
        return home.join(rest);
    }
    std::path::PathBuf::from(trimmed)
}

fn message_of(error: &ManagerError) -> String {
    match error {
        ManagerError::NoEngine(proto) => format!("没有引擎能处理该协议：{proto}"),
        ManagerError::Normalize(error) => error.to_string(),
        other => other.to_string(),
    }
}

fn view_of(
    record: &siphon_core::model::TaskRecord,
    with_destination: bool,
    speed: i64,
) -> TaskView {
    // 分类：显式设置优先，否则按文件名扩展名归类（与 `Info::from_record`
    // 同一条规则）。记录里没有分类不等于「无分类」，界面要的是这个推导值。
    let category = record
        .category
        .clone()
        .filter(|category| !category.is_empty())
        .unwrap_or_else(|| {
            siphon_core::product::Category::categorize(&record.name)
                .as_str()
                .to_string()
        });
    TaskView {
        id: record.id.clone(),
        name: record.name.clone(),
        url: record.source.clone(),
        state: record.state.clone(),
        queue: record.queue_name.clone(),
        category,
        priority: record.priority.unwrap_or(0),
        downloaded: record.downloaded,
        total: record.total,
        speed,
        peers: 0, // peer 数只有 BT 快照里才有，见 `torrent()`。
        destination: with_destination.then(|| record.destination.clone()),
        error: record.error.clone(),
        protocol: Some(record.proto.clone()),
        origin: record.origin.clone(),
        speed_limit: record.speed_limit,
        note: record.note.clone(),
        completed_at: record.completed_at.clone(),
        added_at: record.created_at.clone(),
        events: None, // 列表/基础视图不带事件；只有 `task(id)` 单条详情填。
    }
}

/// 供管理器调用的「按页面加视频任务」实现。
///
/// 不在这里解析真实媒体地址：yt-dlp 引擎自己会解析（它带 `--no-playlist`、
/// 画质选择器与合并逻辑）。这里只负责命名、落点与 `ytdlp` 标记。
pub(crate) fn video_record(
    url: &str,
    name: Option<&str>,
    options: &BTreeMap<String, String>,
    id: String,
    download_dir: &std::path::Path,
    taken: &mut std::collections::BTreeSet<String>,
) -> Result<siphon_core::model::TaskRecord, ManagerError> {
    let parsed = siphon_protocols::uri::Uri::parse(url).map_err(|error| {
        ManagerError::Normalize(siphon_protocols::NormalizeError::MalformedUrl(format!(
            "{url}：{error}"
        )))
    })?;
    let scheme = parsed.scheme().to_ascii_lowercase();
    if scheme != "http" && scheme != "https" {
        return Err(ManagerError::NoEngine(scheme));
    }
    let base = name
        .map(str::to_string)
        .or_else(|| {
            let last = parsed.last_path_component();
            (!last.is_empty()).then_some(last)
        })
        .unwrap_or_else(|| "video".to_string());
    let clean = crate::naming::sanitize_file_name(&base).unwrap_or_else(|| "video".to_string());
    // yt-dlp 从 `-o` 的扩展名决定合并容器；没有扩展名时补 `.mkv`
    // （能装几乎所有编码组合，与引擎的默认一致）。
    let name = if clean
        .rsplit_once('.')
        .is_some_and(|(_, ext)| !ext.is_empty())
    {
        clean
    } else {
        format!("{clean}.mkv")
    };
    let destination = crate::naming::unique_destination(download_dir, &name, taken);
    let mut record = siphon_core::model::TaskRecord::new(
        id,
        name,
        url,
        destination.to_string_lossy(),
        DownloadProtocol::Https,
    );
    record.ytdlp = Some(true);
    // 画质选择变成引擎的 `-f` 表达式（与 Swift 的 `Quality.selector` 同表）。
    if let Some(quality) = options.get("quality") {
        record.ytdlp_format = Some(
            siphon_engine_external::VideoQuality::parse(Some(quality))
                .selector()
                .to_string(),
        );
    }
    record.origin = Some(url.to_string());
    if !options.is_empty() {
        record.options = Some(options.clone());
    }
    Ok(record)
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Cookie 罐计数经 `GET /config` 暴露，清空（trait 方法与动作键）真的把罐子清空。
    /// 覆盖第 15 轮「控制面 + UI 最后一公里」的后半段（前半段是 UI 显示，见 siphon-ui）。
    #[test]
    fn cookie_host_count_is_exposed_and_clear_empties_the_jar() {
        let dir = tempfile::tempdir().unwrap();
        let config = crate::ManagerConfig::new(dir.path().to_path_buf());
        let (manager, _report) =
            DownloadManager::open(config, crate::adapters::default_registry(None)).unwrap();
        let manager = Arc::new(manager);
        let face = ControlFace::new(Arc::clone(&manager));

        // 初始为空。
        assert_eq!(face.config().cookie_hosts, 0);

        // 按两台主机 ingest，计数反映到 /config。
        let jar = manager.cookie_jar();
        jar.ingest("a=1", "one.example");
        jar.ingest("b=2", "two.example");
        assert_eq!(face.config().cookie_hosts, 2);

        // trait 方法清空，返回的配置立刻反映为 0（UI 据此直接刷新，不必再拉一次）。
        let outcome = face.clear_cookies().unwrap();
        assert_eq!(outcome.config.cookie_hosts, 0);
        assert_eq!(face.config().cookie_hosts, 0);
        assert_eq!(jar.host_count(), 0);

        // HTTP/CLI 路径：POST /config 的 clearCookies 动作键同样清空。
        jar.ingest("c=3", "three.example");
        assert_eq!(face.config().cookie_hosts, 1);
        let outcome = face
            .set_config(&serde_json::json!({"clearCookies": true}))
            .unwrap();
        assert_eq!(outcome.config.cookie_hosts, 0);
        assert!(
            outcome
                .notes
                .iter()
                .any(|note| note.contains("清空 Cookie"))
        );
        assert_eq!(face.config().cookie_hosts, 0);
    }

    /// 最近下载按**完成时间**倒序，而不是加入时间；finished 用真实的
    /// `completedAt` 而不是「查询时刻」（macOS 同口径）。
    #[test]
    fn recent_sorts_by_completion_time_and_reports_real_finished() {
        let dir = tempfile::tempdir().unwrap().keep();
        let config = crate::ManagerConfig::new(dir.clone());
        let (manager, _) =
            DownloadManager::open(config, crate::adapters::default_registry(None)).unwrap();
        let manager = Arc::new(manager);

        // B 先加入但完成得晚；A 后加入但完成得早。
        let mut early = siphon_core::model::TaskRecord::new(
            "early",
            "early.bin",
            "https://example.com/early.bin",
            "/tmp/early.bin",
            siphon_core::model::DownloadProtocol::Https,
        );
        early.state = "completed".to_string();
        early.completed_at = Some("2026-01-01T00:00:00Z".to_string());
        manager.add(early).unwrap();

        let mut late = siphon_core::model::TaskRecord::new(
            "late",
            "late.bin",
            "https://example.com/late.bin",
            "/tmp/late.bin",
            siphon_core::model::DownloadProtocol::Https,
        );
        late.state = "completed".to_string();
        late.completed_at = Some("2026-06-01T00:00:00Z".to_string());
        manager.add(late).unwrap();

        let face = ControlFace::new(Arc::clone(&manager));
        let rows = face.recent(10);
        assert_eq!(rows.len(), 2);
        assert_eq!(rows[0].id, "late", "完成时间晚的应排前面");
        assert_eq!(rows[1].id, "early");
        // finished 必须是真实的完成时刻，不能是「现在」。
        let late_finished = rows[0].finished.expect("已完成要有完成时间");
        assert_eq!(
            late_finished,
            crate::manager::parse_iso_epoch("2026-06-01T00:00:00Z").unwrap() * 1000
        );
    }

    /// 协议层的 provider 名单与契约层 DEBRID_PROVIDERS 必须同 id 同序 —— 设置页
    /// 下拉、凭据校验、网络调用共用这份名单，漂移会让用户配的 token 对不上号。
    #[test]
    fn debrid_provider_lists_match_between_protocol_and_contract() {
        let protocol: Vec<&str> = siphon_protocols::debrid::DebridProvider::ALL
            .into_iter()
            .map(|p| p.id())
            .collect();
        let contract: Vec<&str> = siphon_api::control::DEBRID_PROVIDERS
            .iter()
            .map(|(id, _, _)| *id)
            .collect();
        assert_eq!(
            protocol, contract,
            "protocol 与 contract 的 debrid 名单漂移了"
        );
    }

    /// debrid token 经 POST /config 写进 0600 凭据，GET /config 只报 secretSet 不回显。
    #[test]
    fn debrid_tokens_are_persisted_and_never_echoed() {
        let dir = tempfile::tempdir().unwrap().keep();
        let config = crate::ManagerConfig::new(dir.clone());
        let (manager, _) =
            DownloadManager::open(config, crate::adapters::default_registry(None)).unwrap();
        let manager = Arc::new(manager);
        let face = ControlFace::new(Arc::clone(&manager));

        // 初始：没有任何 debrid token。
        assert!(face.config().debrid_tokens.is_empty());

        // 写入两家 token。
        let outcome = face
            .set_config(&serde_json::json!({
                "debridTokens": {"real-debrid": "  tok-rd  ", "torbox": "tok-tb"}
            }))
            .unwrap();
        let tokens = &outcome.config.debrid_tokens;
        assert_eq!(tokens.len(), 2, "两家都应报 secretSet");
        assert!(tokens.iter().all(|view| view.secret_set));
        assert!(
            tokens
                .iter()
                .all(|view| !format!("{view:?}").contains("tok-rd")
                    && !format!("{view:?}").contains("tok-tb")),
            "视图绝不能回显 token"
        );

        // 0600 凭据文件里有真 token（去首尾空白）。
        let path = crate::credentials::path_in(&dir);
        let saved = crate::credentials::load(&path);
        assert_eq!(saved.debrid_tokens.get("real-debrid").unwrap(), "tok-rd");
        assert_eq!(saved.debrid_tokens.get("torbox").unwrap(), "tok-tb");

        // 空串清除一家，另一家保留。
        face.set_config(&serde_json::json!({
            "debridTokens": {"torbox": ""}
        }))
        .unwrap();
        let after = crate::credentials::load(&path);
        assert!(!after.debrid_tokens.contains_key("torbox"));
        assert_eq!(after.debrid_tokens.get("real-debrid").unwrap(), "tok-rd");
    }

    /// 生命周期事件只在单条详情带出，列表不带（避免 payload 膨胀）。
    #[test]
    fn lifecycle_events_are_carried_only_in_single_task_detail() {
        let dir = tempfile::tempdir().unwrap().keep();
        let config = crate::ManagerConfig::new(dir.clone());
        let (manager, _) =
            DownloadManager::open(config, crate::adapters::default_registry(None)).unwrap();
        let manager = Arc::new(manager);
        let face = ControlFace::new(Arc::clone(&manager));

        let ids = manager
            .add_url("https://example.com/a.bin", &BTreeMap::new())
            .unwrap();
        let id = &ids[0];

        // 单条详情：有「已加入队列」等事件。
        let detail = face.task(id).expect("detail");
        let events = detail.events.expect("detail 应带事件");
        assert!(events.iter().any(|event| event.text.contains("已加入队列")));
        assert!(!events.is_empty());

        // 列表：events 为 None。
        let listed = face.tasks();
        assert_eq!(listed.len(), 1);
        assert!(listed[0].events.is_none(), "列表不应带事件数组");
    }

    #[test]
    fn torrent_notes_explain_why_file_selection_is_unavailable() {
        let notes = torrent_notes(false, None, 0, false);
        assert_eq!(notes.len(), 1);
        assert!(notes[0].contains("会话不在线"), "{notes:?}");
        // 会话不在时不该再补「没有对端」：那属于会话在线时的症状。
        assert!(!notes[0].contains("对端"), "{notes:?}");
    }

    #[test]
    fn offline_notes_tell_apart_a_finished_task_from_a_dead_session() {
        // 完成的任务是句柄被回收，进程里的会话还活着 —— 不能说成「会话不在线」。
        let notes = offline_notes("completed", None);
        assert_eq!(notes.len(), 1);
        assert!(notes[0].contains("已完成"), "{notes:?}");
        assert!(!notes[0].contains("会话不在线"), "{notes:?}");

        // 出错的任务要把失败原因一并给出来，否则用户只看到「不可用」。
        let notes = offline_notes("error", Some("tracker unreachable"));
        assert_eq!(notes.len(), 2);
        assert!(notes[0].contains("出错"), "{notes:?}");
        assert!(notes[1].contains("tracker unreachable"), "{notes:?}");

        // 空白错误不当成一条说明。
        assert_eq!(offline_notes("error", Some("  ")).len(), 1);

        // 重启后恢复出来的任务才真的是会话不在。
        let notes = offline_notes("paused", None);
        assert_eq!(notes.len(), 1);
        assert!(notes[0].contains("会话不在线"), "{notes:?}");
    }

    #[test]
    fn torrent_notes_flag_an_encrypted_swarm_only_when_there_is_a_symptom() {
        // 症状：没下完、且一个对端都没连上。
        let notes = torrent_notes(true, None, 0, false);
        assert_eq!(notes.len(), 1);
        assert!(notes[0].contains("协议加密"), "{notes:?}");

        // 有对端时不提这条 —— 无差别地警告等于制造噪音。
        assert!(torrent_notes(true, None, 3, false).is_empty());
        // 已下完（做种中）也不提：没连上对端是做种的常态。
        assert!(torrent_notes(true, None, 0, true).is_empty());
    }

    #[test]
    fn torrent_notes_surface_engine_errors_verbatim() {
        let notes = torrent_notes(true, Some("tracker unreachable"), 2, false);
        assert_eq!(notes.len(), 1);
        assert!(notes[0].contains("tracker unreachable"), "{notes:?}");
        // 空白错误不当成一条说明。
        assert!(torrent_notes(true, Some("   "), 2, false).is_empty());
    }

    /// TaskView 的五个新字段必须来自 TaskRecord 的真实持久化值，且列表视图
    /// 仍不带本地路径（destination 只在单条查询里给）。
    #[test]
    fn view_of_exposes_persisted_fields_and_hides_destination_in_list() {
        let record: siphon_core::model::TaskRecord = serde_json::from_value(serde_json::json!({
            "id": "t1",
            "name": "a.iso",
            "source": "magnet:?xt=urn:btih:abc",
            "destination": "/private/tmp/secret",
            "proto": "magnet",
            "state": "completed",
            "queueName": "main",
            "downloaded": 100,
            "total": 100,
            "origin": "browser",
            "speedLimit": 2048,
            "note": "留着",
            "completedAt": "2026-12-13T09:00:00Z"
        }))
        .unwrap();

        let list = view_of(&record, false, 0);
        assert!(list.destination.is_none(), "列表视图不得泄漏本地落点");
        assert_eq!(list.protocol.as_deref(), Some("magnet"));
        assert_eq!(list.origin.as_deref(), Some("browser"));
        assert_eq!(list.speed_limit, Some(2048));
        assert_eq!(list.note.as_deref(), Some("留着"));
        assert_eq!(list.completed_at.as_deref(), Some("2026-12-13T09:00:00Z"));

        let single = view_of(&record, true, 0);
        assert_eq!(single.destination.as_deref(), Some("/private/tmp/secret"));
    }

    #[test]
    fn speed_meter_uses_the_delta_between_samples() {
        let meter = SpeedMeter::default();
        let start = std::time::Instant::now();
        // 第一次采样只建立基准。
        assert_eq!(meter.sample_at("a", 1_000, true, start), 0);
        // 1 秒后多下 2 MB → 2 MB/s。
        let later = start + std::time::Duration::from_secs(1);
        assert_eq!(
            meter.sample_at("a", 1_000 + 2 * 1024 * 1024, true, later),
            2 * 1024 * 1024
        );
        // 非活动任务一律 0，哪怕字节数在变（恢复瞬间的脏数据不该当成速度）。
        assert_eq!(meter.sample_at("a", 9_000_000, false, later), 0);
        // 两次调用间隔过短：不把毫秒级抖动放大成天文数字。
        let burst = later + std::time::Duration::from_millis(5);
        assert_eq!(meter.sample_at("a", 99_000_000, true, burst), 0);
        // 进度回退（重试/重校验）不能算出负速度。
        let back = later + std::time::Duration::from_secs(1);
        assert_eq!(meter.sample_at("a", 0, true, back), 0);
    }

    #[test]
    fn speed_meter_forgets_finished_tasks() {
        let meter = SpeedMeter::default();
        let start = std::time::Instant::now();
        meter.sample_at("a", 1, true, start);
        meter.sample_at("b", 1, true, start);
        meter.retain(&std::collections::HashSet::from(["a".to_string()]));
        let samples = meter.samples.lock().unwrap();
        assert!(samples.contains_key("a"));
        assert!(!samples.contains_key("b"));
    }

    #[test]
    fn tilde_expands_only_for_the_home_shorthand() {
        // `~user/...` 不展开：猜错会写到 `./~someone/x`，比不展开更糟。
        assert_eq!(
            expand_tilde("~other/x"),
            std::path::PathBuf::from("~other/x")
        );
        assert_eq!(expand_tilde("/abs/x"), std::path::PathBuf::from("/abs/x"));
        // 用与实现同一个来源取主目录：Windows 上只有 `USERPROFILE`，
        // 断言里写死 `HOME` 会在那边必然失败。
        let Some(home) = home_dir() else {
            return; // 两个环境变量都没有时无从断言展开结果
        };
        assert_eq!(expand_tilde("~/Downloads"), home.join("Downloads"));
        assert_eq!(expand_tilde("~"), home);
    }

    #[test]
    fn video_quality_becomes_the_ytdlp_format_recipe() {
        let mut taken = std::collections::BTreeSet::new();
        let options = BTreeMap::from([("quality".to_string(), "720p".to_string())]);
        let record = video_record(
            "https://v.example/watch",
            Some("demo"),
            &options,
            "id".to_string(),
            std::path::Path::new("/tmp"),
            &mut taken,
        )
        .unwrap();
        assert_eq!(
            record.ytdlp_format.as_deref(),
            Some("bv*[height<=720]+ba/b[height<=720]")
        );
        assert!(record.ytdlp == Some(true));
        // 没有扩展名时补 .mkv：yt-dlp 用它决定合并容器。
        assert_eq!(record.name, "demo.mkv");
    }

    #[test]
    fn peers_and_trackers_map_without_inventing_fields() {
        let peers = [siphon_engine_bt::TorrentPeer {
            id: "p1".into(),
            address: "1.2.3.4:6881".into(),
            client: "qBittorrent 4.6".into(),
            downloaded: 1_024,
            uploaded: 2_048,
            state: "live".into(),
        }];
        let views = peer_views(&peers);
        assert_eq!(views.len(), 1);
        assert_eq!(views[0].address, "1.2.3.4:6881");
        assert_eq!(views[0].downloaded, 1_024);
        assert_eq!(views[0].uploaded, 2_048);
        assert_eq!(views[0].state, "live");
        // 引擎不知道客户端名时保留空串，由客户端决定是否显示。
        assert!(peer_views(&[]).is_empty());

        let trackers = [siphon_engine_bt::TorrentTracker {
            url: "udp://tracker.example:80/announce".into(),
            status: "unknown".into(),
        }];
        let views = tracker_views(&trackers);
        assert_eq!(views[0].url, "udp://tracker.example:80/announce");
        // 不把「有 URL」当成「工作中」：状态照抄引擎的 unknown。
        assert_eq!(views[0].status, "unknown");
        assert!(tracker_views(&[]).is_empty());
    }

    #[test]
    fn only_torrent_protocols_count_as_torrents() {
        let mut record = siphon_core::model::TaskRecord::new(
            "id",
            "x",
            "magnet:?xt=urn:btih:00",
            "/tmp/x",
            siphon_core::model::DownloadProtocol::Magnet,
        );
        assert!(is_torrent(&record));
        record.proto = "https".into();
        assert!(!is_torrent(&record));
        // metalink 不是种子：它的条目展开成普通任务。
        record.proto = "metalink".into();
        assert!(!is_torrent(&record));
    }
}
