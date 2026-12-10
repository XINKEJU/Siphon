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
use siphon_api::control::{ActOutcome, AddRequest, ControlBackend, TaskView};
use siphon_core::mdm_contract::AddAnswer;
use siphon_core::mdm_contract::DownloadInfo as Info;
use siphon_core::model::DownloadProtocol;
use siphon_core::product::CategorySet;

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

/// 控制面门面：把 `Arc<DownloadManager>` 包一层再实现 [`ControlBackend`]。
///
/// 不能直接给 `Arc<DownloadManager>` 写 impl —— `Arc` 是外部类型，孤儿规则
/// 不允许；而 `add_url` / `resume` 需要 `&Arc<Self>`，只实现给
/// `DownloadManager` 又叫不动它们。这一层是两者之间最小的桥。
pub struct ControlFace(pub Arc<DownloadManager>);

impl ControlFace {
    pub fn new(manager: Arc<DownloadManager>) -> Arc<Self> {
        Arc::new(Self(manager))
    }
}

impl ControlBackend for ControlFace {
    fn app_label(&self) -> String {
        siphon_core::product::identity::NAME.to_string()
    }

    fn recent(&self, limit: usize) -> Vec<Info> {
        let created = self.0.creation_times();
        let categories = CategorySet::with_builtins();
        let now = now_ms();
        let mut rows: Vec<Info> = self
            .0
            .tasks()
            .iter()
            .filter_map(|record| {
                let added = created.get(&record.id);
                Info::from_record(record, &categories, added, None, now)
            })
            .collect();
        // 新→旧：没有创建时间的按 0 排最后。
        rows.sort_by_key(|row| std::cmp::Reverse(row.added));
        rows.truncate(limit.min(60));
        rows
    }

    fn tasks(&self) -> Vec<TaskView> {
        self.0
            .tasks()
            .iter()
            .map(|record| view_of(record, false))
            .collect()
    }

    fn task(&self, id: &str) -> Option<TaskView> {
        self.0.get(id).map(|record| view_of(&record, true))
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
                "pause" => self.0.pause(id),
                "resume" | "start" => self.0.resume(id),
                "remove" | "delete" => self.0.remove(id, true),
                // 队列级动作对整队生效（`/act` 不带队列名，与 Swift 一致）。
                "start_queue" => {
                    self.0.start_queue(None);
                    continue;
                }
                "stop_queue" => {
                    self.0.stop_queue(None);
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
        let result = self.0.add_url(&request.url, &request.options());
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
        match self
            .0
            .add_video(&request.url, request.name.as_deref(), &request.options())
        {
            Ok(id) => AddAnswer::ok(id),
            Err(error) => AddAnswer::failed(message_of(&error)),
        }
    }

    fn rules(&self) -> Value {
        let registry = self.0.registry();
        let mut engines = Vec::new();
        for engine in registry.all() {
            engines.push(json!({
                "name": engine.name(),
                "capabilities": engine.capabilities().bits(),
            }));
        }
        json!({
            // 扩展发送前要查：没有 yt-dlp 就不该显示浮钮的「下载视频」。
            "videoIntent": registry.by_name("yt-dlp").is_some(),
            "galleryIntent": registry.by_name("gallery-dl").is_some(),
            "engines": engines,
            "downloadDirectory": self.0.download_dir().to_string_lossy(),
            "proxy": self.0.proxy_summary(),
        })
    }
}

fn message_of(error: &ManagerError) -> String {
    match error {
        ManagerError::NoEngine(proto) => format!("没有引擎能处理该协议：{proto}"),
        ManagerError::Normalize(error) => error.to_string(),
        other => other.to_string(),
    }
}

fn view_of(record: &siphon_core::model::TaskRecord, with_destination: bool) -> TaskView {
    let speed = 0; // 速度由上层按两次进度差算，记录里不存。
    TaskView {
        id: record.id.clone(),
        name: record.name.clone(),
        url: record.source.clone(),
        state: record.state.clone(),
        queue: record.queue_name.clone(),
        priority: record.priority.unwrap_or(0),
        downloaded: record.downloaded,
        total: record.total,
        speed,
        peers: 0,
        destination: with_destination.then(|| record.destination.clone()),
        error: record.error.clone(),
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
    record.origin = Some(url.to_string());
    if !options.is_empty() {
        record.options = Some(options.clone());
    }
    Ok(record)
}
