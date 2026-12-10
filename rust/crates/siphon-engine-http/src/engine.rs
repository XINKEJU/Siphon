//! 原生分段 HTTP 传输引擎。
//!
//! 移植自 `macos/Sources/Siphon/Engines/NativeHTTP/` 的
//! `HTTPDownloadEngine+CoreFlow.swift` / `+Transfer.swift` / `+Workers.swift` /
//! `+ChecksumProbe.swift`。
//!
//! # 流程
//!
//! ```text
//! probe → 续传校验 → 预分配 .part → N 个 worker 并发拉取
//!      → 完成尺寸守卫 → 校验和 → 原子改名 .part → final → 清 sidecar
//! ```
//!
//! # 未完成的字节放哪
//!
//! `<dest>.part`（ABD 的 AppendExtensionToIncomplete 模式）：用户不会双击到
//! 半截文件，而完成时的原子改名就是「发布」时刻。
//!
//! # 与 Swift 版的差异
//!
//! - **两级镜像策略均已实现**：[`DownloadEngine::download_with_failover`] 做整条
//!   候选链的故障转移；单次传输内还会 HEAD 探测 `DownloadRequest::mirrors`
//!   （同尺寸/同 ETag 且凭据按 origin 重定界），分段 worker 按加权最小连接
//!   `score/(1+usage)` 把不同区间分散到各源（Swift `pickEndpoint` +
//!   `probeMirrors`）。速度知识由引擎实例跨任务持有，不跨进程。
//! - **坏分片定向修复已实现**（[`crate::piece_repair`]）：整文件下载完成后按
//!   Metalink `<pieces>` 逐块 SHA-1 校验，只重下坏块（最多 2 轮）；仍失败才上报
//!   [`EngineError::ChecksumMismatch`]，交给 failover 走整文件重试。
//! - worker 用阻塞线程 + `ureq`，而非 Swift 的 async/await。分段并发度低（≤32），
//!   线程模型足够，且省掉 async 运行时的体积。

use crate::piece_repair::MAX_REPAIR_ROUNDS;
use std::collections::{BTreeMap, HashMap};
use std::fs::{self, File, OpenOptions};
use std::io::{self, Read, Seek, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicI64, Ordering};
use std::sync::{Arc, Mutex, PoisonError};
use std::time::Instant;

use crate::advisor::SegmentAdvisor;
use crate::checksum::ChecksumSpec;
use crate::completion;
use crate::segment::{Part, SegmentCoordinator, SegmentFailure, UNKNOWN_END};
use crate::sidecar::{Sidecar, SidecarSaver};
use crate::size_plan::SizePlan;
use crate::throttle::TokenBucket;

/// 传输引擎错误。
#[derive(Debug, thiserror::Error)]
pub enum EngineError {
    #[error("I/O error: {0}")]
    Io(#[from] io::Error),
    #[error("HTTP error: {0}")]
    Http(String),
    #[error("HTTP status {0}")]
    Status(u16),
    #[error("transfer stalled: {0}")]
    Stalled(String),
    #[error("checksum mismatch")]
    ChecksumMismatch,
    #[error("transfer incomplete: {0}")]
    Incomplete(String),
    #[error("sidecar error: {0}")]
    Sidecar(#[from] crate::sidecar::SidecarError),
    #[error("unsupported: {0}")]
    Unsupported(String),
    /// 调用方通过 [`DownloadRequest::cancel`] 主动中止。
    ///
    /// 与失败严格区分：取消不是错误，不能触发换源重试，也不能计入主机健康度
    /// （否则一次用户暂停会把该源的 EWMA 与失败次数带偏）。已落盘的分段与
    /// sidecar 保留，下次按下继续即可续传。
    #[error("cancelled")]
    Cancelled,
    /// 所有候选源（官方源 + 镜像）都失败了。`attempts` 是 `(url, 错误描述)`。
    #[error("all {} source(s) failed", attempts.len())]
    AllSourcesFailed { attempts: Vec<(String, String)> },
}

impl EngineError {
    /// 换一个源重试是否有意义。
    ///
    /// 与 [`crate::net_failure::NetFailure::should_try_next_mirror`] 对齐：
    /// 校验和不匹配、本地 I/O、sidecar 损坏与不支持的能力换源也救不回来。
    pub const fn should_try_next_source(&self) -> bool {
        match self {
            Self::Http(_) | Self::Status(_) | Self::Stalled(_) | Self::Incomplete(_) => true,
            Self::Io(_)
            | Self::ChecksumMismatch
            | Self::Sidecar(_)
            | Self::Unsupported(_)
            | Self::Cancelled
            | Self::AllSourcesFailed { .. } => false,
        }
    }

    /// 映射到类型化失败，供上层统一做重试时序与用户文案。
    pub fn to_net_failure(&self) -> crate::net_failure::NetFailure {
        use crate::net_failure::NetFailure;
        match self {
            Self::Io(e) => NetFailure::from_io(e),
            Self::Http(_) => NetFailure::ConnectFailed,
            Self::Status(code) => NetFailure::HttpStatus(*code),
            Self::Stalled(_) => NetFailure::LowSpeed,
            Self::ChecksumMismatch => NetFailure::ChecksumMismatch,
            Self::Incomplete(_) => NetFailure::IncompleteBody,
            Self::Sidecar(_) => NetFailure::Unknown(self.to_string()),
            Self::Unsupported(what) => NetFailure::UnsupportedChecksum(what.clone()),
            Self::Cancelled => NetFailure::Unknown("已取消".to_owned()),
            Self::AllSourcesFailed { .. } => NetFailure::ConnectFailed,
        }
    }
}

/// 一次下载请求。
#[derive(Clone, Debug)]
pub struct DownloadRequest {
    pub url: String,
    pub destination: PathBuf,
    /// 附加请求头（`dir` / `out` 这类 aria2 内部键会被忽略）。
    pub headers: Vec<(String, String)>,
    /// 用户请求的连接数上限；实际值由 [`SegmentAdvisor`] 决定。
    pub max_connections: usize,
    /// `"algorithm:hex"` 或裸 hex（默认 sha256）。
    pub checksum: Option<String>,
    /// 独立已知的期望尺寸（浏览器提供的 `Siphon.ExpectedSize`）。
    pub expected_size: Option<i64>,
    /// 单任务限速（字节/秒）；`None` / `<= 0` 表示不限速。
    ///
    /// 只作用于**本次调用**：引擎会在开跑时按它新建令牌桶。要在运行中改，见
    /// [`DownloadRequest::limiter`]。
    pub speed_limit: Option<i64>,
    /// 由调用方持有、可**就地改速率**的令牌桶。
    ///
    /// 传了就优先用它（引擎不再自己建桶），上层因此可以在下载进行中直接
    /// `set_limit` 生效 —— 这与 [`DownloadRequest::speed_limit`] 的区别只在
    /// 所有权，桶的语义完全一致。`None` 时引擎按 `speed_limit` 新建一个。
    pub limiter: Option<Arc<TokenBucket>>,
    /// 单分段无进展重试上限。
    pub max_retries_per_part: u32,
    /// 切分后两侧各自的最小字节数。
    pub min_split: i64,
    /// 剩余量至少为 `2 × steal_threshold` 才可被偷。
    pub steal_threshold: i64,
    /// 校验和不匹配时，整文件重下的额外次数（默认 1）。
    ///
    /// 多源下载里坏字节可能来自任何一个源；只换源而不丢弃已下的 `.part`
    /// 会把坏数据带进下一次尝试，因此重试前必须先删除 `.part` 与 sidecar。
    pub max_checksum_retries: u32,
    /// Metalink `<pieces type="sha-1">` 的逐块哈希（小写 hex）。
    /// 非空且 `piece_length > 0` 时，整文件下载完成后先做逐块校验并定向修复坏块，
    /// 避免为单个坏块重下整个文件（aria2 ChunkChecksum / Swift `badPieceRanges`）。
    pub piece_hashes: Vec<String>,
    /// 单个 piece 的字节数；`piece_hashes` 非空时必须 > 0。
    pub piece_length: i64,
    /// 额外镜像 URL（官方源之外的并发源）。只有 primary 支持 Range 且总量
    /// 达到探测阈值（16 MiB）时才参与；经 HEAD 探测确认是同一文件后，分段
    /// worker 会按观测速度分散到各源（aria2 混合多源 / Swift `task.mirrors`）。
    /// 凭据头按各镜像 origin 自动重定界。
    pub mirrors: Vec<String>,
    /// 取消标志。`Some` 且被置为 `true` 时 worker 迅速收手并返回
    /// [`EngineError::Cancelled`]；已落盘分段与 sidecar 保留，供续传使用。
    ///
    /// 做成字段而不是参数，是为了不改动 [`DownloadEngine::download`] 的签名 ——
    /// 现有调用点（含集成测试）无需改动即可继续忽略取消。
    pub cancel: Option<Arc<AtomicBool>>,
    /// 本请求的代理串（`scheme://[user:pass@]host:port`）；`None` = 直连。
    ///
    /// 由上层按 URL 解析后填入（回环与 `NO_PROXY` 直连）：引擎不读系统设置，
    /// 只按这个字段选连接池。
    pub proxy: Option<String>,
}

impl DownloadRequest {
    pub fn new(url: impl Into<String>, destination: impl Into<PathBuf>) -> Self {
        Self {
            url: url.into(),
            destination: destination.into(),
            headers: Vec::new(),
            max_connections: 8,
            checksum: None,
            expected_size: None,
            speed_limit: None,
            limiter: None,
            max_retries_per_part: 3,
            min_split: 1 << 20,
            steal_threshold: 1 << 20,
            max_checksum_retries: 1,
            piece_hashes: Vec::new(),
            piece_length: 0,
            mirrors: Vec::new(),
            cancel: None,
            proxy: None,
        }
    }

    /// 设置代理（链式，便于调用点一行写完）。
    pub fn with_proxy(mut self, proxy: Option<String>) -> Self {
        self.proxy = proxy;
        self
    }
}

/// 成功完成的结果。
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct DownloadOutcome {
    pub total: i64,
    pub downloaded: i64,
    /// 本次是否走了续传（磁盘上已有 sidecar 且通过校验）。
    pub resumed: bool,
    pub peak_connections: usize,
    /// 原地扩容次数（服务器中途报告更大的总量）。
    pub expansions: u32,
}

/// 探测结果。
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct ProbeInfo {
    pub total: i64,
    pub can_range: bool,
    pub etag: Option<String>,
    pub last_modified: Option<String>,
    /// 服务器**明确**报告了尺寸（`Content-Length` 或 `Content-Range` 总量）。
    /// `total == 0` 单独看与「未知」无法区分。
    pub known_total: bool,
}

/// 进度回调：`(已落盘字节, 总量)`。
pub type ProgressFn = Arc<dyn Fn(i64, i64) + Send + Sync>;

/// 连接/读超时。分段下载比页面抓取更需要耐心（一个分段可能长时间才有数据）。
const CONNECT_TIMEOUT: std::time::Duration = std::time::Duration::from_secs(20);
const READ_TIMEOUT: std::time::Duration = std::time::Duration::from_secs(60);

/// 建一个 Agent；代理串无效时退回直连（配置校验已在上层做过）。
fn build_agent(proxy: Option<&str>) -> ureq::Agent {
    let mut builder = ureq::AgentBuilder::new()
        .timeout_connect(CONNECT_TIMEOUT)
        .timeout_read(READ_TIMEOUT);
    if let Some(text) = proxy.filter(|t| !t.trim().is_empty())
        && let Ok(parsed) = ureq::Proxy::new(text)
    {
        builder = builder.proxy(parsed);
    }
    builder.build()
}

/// 从共享缓存里取（或建）Agent。
///
/// 独立函数而不是方法：镜像探测要在**线程闭包**里取 Agent，那里拿不到 `&self`，
/// 但可以持有 `Arc` 缓存。
fn cached_agent(
    cache: &Arc<Mutex<HashMap<String, ureq::Agent>>>,
    proxy: Option<&str>,
) -> ureq::Agent {
    let key = proxy.unwrap_or("").to_string();
    if let Ok(map) = cache.lock()
        && let Some(agent) = map.get(&key)
    {
        return agent.clone();
    }
    let agent = build_agent(proxy);
    if let Ok(mut map) = cache.lock() {
        map.insert(key, agent.clone());
    }
    agent
}

/// 引擎入口。
pub struct DownloadEngine {
    /// 代理串（`""` = 直连）→ Agent。代理由上层按任务解析后放在
    /// [`DownloadRequest::proxy`] 上，引擎只负责「同代理复用同一个连接池」。
    agents: Arc<Mutex<HashMap<String, ureq::Agent>>>,
    /// 跨任务存活的分段速度知识（Swift `MirrorSelector.shared`）。
    /// 每个端点 URL 的分段吞吐 EWMA 与失败次数；会话内复用，不跨进程。
    mirror: Arc<Mutex<crate::mirror::MirrorSelector>>,
    /// 跨任务存活的主机健康度（Swift `HostHealthStore.shared`），提供主机级先验。
    health: Arc<Mutex<crate::host_health::HostHealthStore>>,
}

impl Default for DownloadEngine {
    fn default() -> Self {
        Self::new()
    }
}

impl DownloadEngine {
    pub fn new() -> Self {
        Self {
            agents: Arc::new(Mutex::new(HashMap::new())),
            mirror: Arc::new(Mutex::new(crate::mirror::MirrorSelector::new())),
            health: Arc::new(Mutex::new(crate::host_health::HostHealthStore::new())),
        }
    }

    /// 按代理串取 Agent（含连接池）。`None` / 空串 = 直连。
    pub fn agent_for(&self, proxy: Option<&str>) -> ureq::Agent {
        cached_agent(&self.agents, proxy)
    }

    /// 供上层/测试注入会话级速度知识（例如从持久化偏好恢复的镜像先验）。
    pub fn mirror_selector(&self) -> Arc<Mutex<crate::mirror::MirrorSelector>> {
        Arc::clone(&self.mirror)
    }

    /// 供上层/测试注入会话级主机健康度。
    pub fn host_health(&self) -> Arc<Mutex<crate::host_health::HostHealthStore>> {
        Arc::clone(&self.health)
    }

    /// `<dest>.part` —— 未完成数据的落点。
    pub fn writing_path(destination: &Path) -> PathBuf {
        let mut s = destination.as_os_str().to_os_string();
        s.push(".part");
        PathBuf::from(s)
    }

    /// 探测：HEAD 优先；拿不到尺寸或 Range 支持时用 `Range: bytes=0-0` 的 GET 兜底。
    ///
    /// 纯连接错误（代理没开、DNS 失败、连接被拒）立即抛出 —— 再试必然还是失败，
    /// 只会让任务永远卡在 active 0 B。拿到过 HTTP 响应才继续宽容。
    pub fn probe(
        &self,
        url: &str,
        headers: &[(String, String)],
        proxy: Option<&str>,
    ) -> Result<ProbeInfo, EngineError> {
        let mut result = ProbeInfo::default();
        let agent = self.agent_for(proxy);

        let mut head = agent.head(url);
        for (k, v) in headers.iter().filter(|(k, _)| !is_internal_option(k)) {
            head = head.set(k, v);
        }
        match head.call() {
            Ok(resp) => {
                let status = resp.status();
                if (200..300).contains(&status) {
                    if let Some(len) = resp.header("Content-Length") {
                        result.known_total = true;
                        result.total = len.parse().unwrap_or(0);
                    }
                    result.can_range = resp
                        .header("Accept-Ranges")
                        .is_some_and(|v| v.to_lowercase().contains("bytes"));
                    result.etag = resp.header("ETag").map(str::to_string);
                    result.last_modified = resp.header("Last-Modified").map(str::to_string);
                    if result.total > 0 || result.can_range {
                        return Ok(result);
                    }
                }
            }
            Err(ureq::Error::Status(code, _resp)) => {
                // 拿到了 HTTP 响应（4xx/5xx）：仍然算「有响应」，继续走 GET 兜底。
                let _ = code;
            }
            Err(e) => {
                // 传输层失败：立即抛出，不做无意义的重试。
                return Err(EngineError::Http(format!("probe HEAD failed: {e}")));
            }
        }

        // GET + Range 兜底：有些服务器 HEAD 不给 Content-Length。
        let mut get = agent.get(url).set("Range", "bytes=0-0");
        for (k, v) in headers.iter().filter(|(k, _)| !is_internal_option(k)) {
            get = get.set(k, v);
        }
        match get.call() {
            Ok(resp) => {
                let status = resp.status();
                if status == 206 {
                    result.can_range = true;
                    if let Some(cr) = resp.header("Content-Range")
                        && let Some(total) = parse_content_range_total(cr)
                    {
                        result.total = total;
                        result.known_total = true;
                    }
                } else if (200..300).contains(&status)
                    && let Some(len) = resp.header("Content-Length")
                {
                    result.known_total = true;
                    result.total = len.parse().unwrap_or(0);
                }
                result.etag = resp.header("ETag").map(str::to_string);
                result.last_modified = resp.header("Last-Modified").map(str::to_string);
                Ok(result)
            }
            Err(ureq::Error::Status(code, _)) => Err(EngineError::Status(code)),
            Err(e) => Err(EngineError::Http(format!("probe GET failed: {e}"))),
        }
    }

    /// HEAD 探测候选镜像，返回与主源「同一文件」且可并发分段的端点。
    ///
    /// 判定（对齐 Swift `HTTPDownloadEngine.probeMirrors`）：
    /// - 跳过空 URL 与 primary 自身（去重）；
    /// - HTTP 状态必须是 2xx；
    /// - 镜像声明了非零 `Content-Length` 且主源尺寸已知时，两者必须相等；
    /// - 双方都有非空 ETag 时必须相等。
    ///
    /// 请求头按各镜像的 origin 重定界：跨域镜像不会收到 primary 的
    /// `Authorization` / `Cookie`。探测并发进行；不可达/不一致的镜像被静默丢弃，
    /// 不影响主源下载。返回列表保持输入顺序（primary 由调用方放在最前）。
    pub fn probe_mirrors(
        &self,
        mirrors: &[String],
        primary: &str,
        primary_etag: Option<&str>,
        total: i64,
        base_headers: &[(String, String)],
        proxy: Option<&str>,
    ) -> Vec<crate::mirror::MirrorEndpoint> {
        if mirrors.is_empty() {
            return Vec::new();
        }
        let primary_owned = primary.to_string();
        let etag_owned = primary_etag.map(str::to_string);
        let headers_owned = base_headers.to_vec();
        let agent = self.agent_for(proxy);

        // 并发 HEAD：一端点一线程，结果按输入索引回填以保持顺序。
        let handles: Vec<_> = mirrors
            .iter()
            .enumerate()
            .filter(|(_, m)| !m.is_empty() && m.as_str() != primary)
            .map(|(idx, mirror)| {
                let agent = agent.clone();
                let primary = primary_owned.clone();
                let etag = etag_owned.clone();
                let headers = headers_owned.clone();
                let mirror = mirror.clone();
                std::thread::spawn(move || {
                    let scoped = scope_headers(&headers, &primary, &mirror);
                    let mut head = agent.head(&mirror);
                    for (k, v) in scoped.iter().filter(|(k, _)| !is_internal_option(k)) {
                        head = head.set(k, v);
                    }
                    let Ok(resp) = head.call() else { return None };
                    if !(200..300).contains(&resp.status()) {
                        return None;
                    }
                    if let Some(len) = resp.header("Content-Length")
                        && let Ok(t) = len.parse::<i64>()
                        && t > 0
                        && total > 0
                        && t != total
                    {
                        return None;
                    }
                    let mirror_etag = resp.header("ETag").map(str::to_string);
                    if let (Some(a), Some(b)) = (&mirror_etag, &etag)
                        && !a.is_empty()
                        && !b.is_empty()
                        && a != b
                    {
                        return None;
                    }
                    Some((idx, crate::mirror::MirrorEndpoint::new(mirror, scoped)))
                })
            })
            .collect();

        let mut found: Vec<(usize, crate::mirror::MirrorEndpoint)> = Vec::new();
        for h in handles {
            if let Ok(Some(item)) = h.join() {
                found.push(item);
            }
        }
        found.sort_by_key(|(idx, _)| *idx);
        found.into_iter().map(|(_, ep)| ep).collect()
    }

    /// 按候选源顺序做故障转移：官方源在前，镜像按 [`crate::mirror::MirrorSelector`]
    /// 排好序在后。
    ///
    /// 语义：
    /// - 只有 [`EngineError::should_try_next_source`] 为真的失败才换下一个源；
    ///   校验和不匹配、本地 I/O、sidecar 损坏立即上报（换源救不回来）。
    /// - 重复的候选只试一次。
    /// - 换源时**不清空**已落盘的 `.part` / sidecar：下一个源若给出相同的
    ///   `etag`/`lastModified` 与总量，就能直接续传；否则引擎自己的续传校验会
    ///   判定不可信并重新开始。
    /// - 全部失败时返回 [`EngineError::AllSourcesFailed`]，带上每个源的错误，
    ///   便于 UI 展示「官方源 + N 个镜像都失败」。
    /// - **校验和不匹配**：先删掉 `.part` 与 sidecar，再对同一源整文件重下一次
    ///   （次数由 [`DownloadRequest::max_checksum_retries`] 控制）。坏字节可能来自
    ///   任何一个源，保留已下数据只会把损坏带进重试。
    pub fn download_with_failover(
        &self,
        req: &DownloadRequest,
        candidates: &[String],
        progress: Option<ProgressFn>,
    ) -> Result<DownloadOutcome, EngineError> {
        let mut tried: Vec<&str> = Vec::new();
        let mut attempts: Vec<(String, String)> = Vec::new();
        let mut last_error: Option<EngineError> = None;
        let mut checksum_retries = req.max_checksum_retries;

        'sources: for url in std::iter::once(&req.url).chain(candidates.iter()) {
            // 取消后不再换源：用户按的是「停」，不是「换个源再试」。
            if req
                .cancel
                .as_ref()
                .is_some_and(|c| c.load(Ordering::Relaxed))
            {
                return Err(EngineError::Cancelled);
            }
            if tried.contains(&url.as_str()) {
                continue;
            }
            tried.push(url.as_str());

            loop {
                let mut attempt = req.clone();
                attempt.url = url.clone();
                match self.download(&attempt, progress.clone()) {
                    Ok(outcome) => return Ok(outcome),
                    Err(EngineError::ChecksumMismatch) if checksum_retries > 0 => {
                        checksum_retries -= 1;
                        let _ = fs::remove_file(Self::writing_path(&req.destination));
                        let _ = fs::remove_file(Sidecar::path_for(&req.destination));
                        attempts.push((url.clone(), "checksum mismatch, retrying".into()));
                        continue;
                    }
                    Err(e) => {
                        let retryable = e.should_try_next_source();
                        attempts.push((url.clone(), e.to_string()));
                        if !retryable {
                            return Err(e);
                        }
                        last_error = Some(e);
                        continue 'sources;
                    }
                }
            }
        }

        match last_error {
            Some(_) => Err(EngineError::AllSourcesFailed { attempts }),
            // 没有任何候选（连官方源都没有）——不可能发生，但不留 panic。
            None => Err(EngineError::Unsupported("no source candidates".into())),
        }
    }

    /// 执行一次完整下载。
    pub fn download(
        &self,
        req: &DownloadRequest,
        progress: Option<ProgressFn>,
    ) -> Result<DownloadOutcome, EngineError> {
        let out = &req.destination;
        if let Some(parent) = out.parent()
            && !parent.as_os_str().is_empty()
        {
            fs::create_dir_all(parent)?;
        }

        // 已改名完成的文件短路：必须是普通文件，且尺寸必须匹配一个**已知**期望。
        // 完全没有期望时不信任 —— 重新下载比把同名陈旧文件当成品便宜
        // （后者会误触发完成动作）。
        if let Some(size) = short_circuit_size(req)
            && Sidecar::load(&Self::writing_path(out))?.is_none()
            && Sidecar::load(out)?.is_none()
            && let Ok(meta) = fs::symlink_metadata(out)
            && meta.is_file()
            && meta.len() as i64 == size
        {
            if let Some(p) = &progress {
                p(size, size);
            }
            return Ok(DownloadOutcome {
                total: size,
                downloaded: size,
                resumed: true,
                peak_connections: 0,
                expansions: 0,
            });
        }

        let info = self.probe(&req.url, &req.headers, req.proxy.as_deref())?;
        let writing = Self::writing_path(out);

        // 分段级镜像分配：primary 恒为 endpoints[0]；只有主源支持 Range 且文件
        // 足够大时才探测镜像（小文件不值得并发 HEAD，对齐 Swift 的阈值）。
        // 探测失败/不一致的镜像被丢弃，退化为单源，不改变既有故障转移语义。
        let mut endpoints = vec![crate::mirror::MirrorEndpoint::new(
            req.url.clone(),
            req.headers.clone(),
        )];
        if info.can_range && info.total >= MIRROR_PROBE_MIN_SIZE && !req.mirrors.is_empty() {
            endpoints.extend(self.probe_mirrors(
                &req.mirrors,
                &req.url,
                info.etag.as_deref(),
                info.total,
                &req.headers,
                req.proxy.as_deref(),
            ));
        }
        let endpoints = Arc::new(endpoints);

        // 续传校验：sidecar 的 etag/lastModified 必须与本次探测一致，
        // 且 .part 必须存在且不小于已记账的字节数。
        let mut resumed = false;
        let mut parts = Vec::new();
        if let Some(loaded) = Sidecar::load(&writing)?
            && loaded.dropped_rows == 0
            && loaded.sidecar.total == info.total
            && validator_matches(&loaded.sidecar, &info)
            && let Ok(meta) = fs::symlink_metadata(&writing)
            && meta.is_file()
            && meta.len() as i64 >= loaded.sidecar.already_written()
        {
            parts = loaded.sidecar.resumable_parts()?;
            resumed = !parts.is_empty();
        }
        if parts.is_empty() {
            // 全新下载（或续传不可信）：清掉陈旧 sidecar。
            let _ = Sidecar::clear(&writing);
            parts = initial_parts(info.total, info.can_range);
        }

        let unknown_size = info.total <= 0;
        let initial_total = if unknown_size {
            UNKNOWN_END
        } else {
            info.total
        };

        let file = OpenOptions::new()
            .create(true)
            .read(true)
            .write(true)
            .truncate(false)
            .open(&writing)?;
        if !unknown_size {
            // 预分配：稀疏文件，不实际写盘。
            file.set_len(info.total as u64)?;
        }

        let now = Instant::now();
        let advice = SegmentAdvisor::recommend(
            info.total,
            info.can_range,
            req.max_connections,
            std::thread::available_parallelism().map_or(4, |n| n.get()),
        );
        let coordinator = Arc::new(SegmentCoordinator::new(
            parts,
            advice.connections,
            req.min_split,
            req.steal_threshold,
            req.max_retries_per_part,
            now,
        ));
        let size_plan = Arc::new(SizePlan::with_default_budget(initial_total));
        // 上层给了可热改的桶就用它（限速值也以它为准），否则按本次请求新建。
        let throttle = match req.limiter.clone() {
            Some(limiter) => {
                limiter.set_limit(req.speed_limit);
                limiter
            }
            None => Arc::new(TokenBucket::new(req.speed_limit, now)),
        };
        let downloaded = Arc::new(AtomicI64::new(0));
        let saver = if unknown_size {
            None
        } else {
            Some(Arc::new(SidecarSaver::new(
                &writing,
                Arc::clone(&coordinator),
                info.etag.clone(),
                info.last_modified.clone(),
                info.total,
            )))
        };

        let shared = Shared {
            agent: self.agent_for(req.proxy.as_deref()),
            endpoints,
            usage: Arc::new(Mutex::new(BTreeMap::new())),
            mirror: Arc::clone(&self.mirror),
            health: Arc::clone(&self.health),
            file: Arc::new(file),
            coordinator: Arc::clone(&coordinator),
            size_plan: Arc::clone(&size_plan),
            throttle: Arc::clone(&throttle),
            saver: saver.clone(),
            downloaded: Arc::clone(&downloaded),
            progress: progress.clone(),
            unknown_size,
            cancel: req.cancel.clone(),
        };

        let worker_count = advice.connections.max(1);
        let mut handles = Vec::with_capacity(worker_count);
        for _ in 0..worker_count {
            let s = shared.clone();
            handles.push(std::thread::spawn(move || worker_loop(&s)));
        }
        for h in handles {
            // worker 内部已把错误写进 coordinator；这里只等线程收尾。
            let _ = h.join();
        }

        // 取消优先于一切：用户要的是「停」，不能把暂停报成网络错误，
        // 也不能继续往下做校验与改名（那会把半成品当成完成品）。
        if shared.is_cancelled() {
            return Err(EngineError::Cancelled);
        }

        if let Some(f) = coordinator.fatal() {
            return Err(match f {
                SegmentFailure::NoProgressRetries { limit } => {
                    EngineError::Stalled(format!("同一分段连续 {limit} 次无进展重试失败"))
                }
                SegmentFailure::Other(m) => EngineError::Http(m),
            });
        }
        if !coordinator.is_drained() {
            return Err(EngineError::Incomplete(format!(
                "仍有 {} 字节未取完",
                coordinator.remaining_bytes()
            )));
        }

        // 完成尺寸守卫：零字节或截断不算成功。
        //
        // `allows_empty` 只在服务器**明确**报告总量为 0 时才成立（`Content-Length: 0`
        // 就是资源本身为空）。尺寸未知却收到 0 字节不能豁免 —— 那正是被截断的典型症状。
        let final_total = if unknown_size {
            fs::symlink_metadata(&writing)?.len() as i64
        } else {
            size_plan.planned_total()
        };
        let actual = fs::symlink_metadata(&writing)?.len() as i64;
        let server_declared_empty = info.known_total && info.total == 0;
        if let Some(reason) = completion::failure(&completion::Evidence {
            exists: true,
            is_regular_file: fs::symlink_metadata(&writing)?.is_file(),
            actual_bytes: actual,
            reported_bytes: Some(downloaded.load(Ordering::Relaxed)),
            expected_bytes: if unknown_size {
                None
            } else {
                Some(final_total)
            },
            allows_empty: server_declared_empty,
        }) {
            return Err(EngineError::Incomplete(reason));
        }

        // 逐块校验 + 定向修复（在整文件校验之前）：只有零星坏块时不必重下整文件。
        // 修不动时返回 ChecksumMismatch，由上面的 failover 逻辑决定整文件重试。
        if !req.piece_hashes.is_empty() && req.piece_length > 0 {
            let fixed = self.repair_bad_pieces(req, &writing, progress.clone())?;
            if !fixed {
                return Err(EngineError::ChecksumMismatch);
            }
        }

        // 校验和（在改名之前 —— 失败时 .part 还在，用户可以重试）。
        if let Some(spec) = &req.checksum {
            let spec = ChecksumSpec::normalize(spec)
                .map_err(|e| EngineError::Unsupported(e.to_string()))?;
            if !spec.verify(&writing)? {
                return Err(EngineError::ChecksumMismatch);
            }
        }

        // 发布：原子改名，然后才清 sidecar（契约的 publish-order）。
        if let Some(s) = &saver {
            s.mark_completed()?;
        }
        fs::rename(&writing, out)?;
        let _ = Sidecar::clear(out);
        let _ = Sidecar::clear(&writing);

        if let Some(p) = &progress {
            p(final_total, final_total);
        }
        Ok(DownloadOutcome {
            total: final_total,
            downloaded: actual,
            resumed,
            peak_connections: coordinator.peak_connections(),
            expansions: size_plan.expansions(),
        })
    }

    /// 逐块校验并在最多 [`MAX_REPAIR_ROUNDS`] 轮内定向重下坏块。
    ///
    /// 返回 `true` 表示全部 piece 校验通过；`false` 表示达到轮次上限仍有坏块
    /// （调用方按 `ChecksumMismatch` 处理）。重下只用 Range 请求覆盖坏字节区间，
    /// 已落盘的好字节不动。
    fn repair_bad_pieces(
        &self,
        req: &DownloadRequest,
        writing: &Path,
        progress: Option<ProgressFn>,
    ) -> Result<bool, EngineError> {
        for _ in 0..MAX_REPAIR_ROUNDS {
            let bad = crate::piece_repair::bad_piece_ranges(
                writing,
                req.piece_length,
                &req.piece_hashes,
            )?;
            if bad.is_empty() {
                return Ok(true);
            }
            for range in bad {
                self.refetch_range(req, range, writing)?;
            }
            if let Some(p) = &progress {
                p(1, 1);
            }
        }
        Ok(
            crate::piece_repair::bad_piece_ranges(writing, req.piece_length, &req.piece_hashes)?
                .is_empty(),
        )
    }

    /// 重下单个半开区间 `[start, end)` 并覆写到 `.part` 的对应偏移。
    fn refetch_range(
        &self,
        req: &DownloadRequest,
        range: crate::piece_repair::ByteRange,
        writing: &Path,
    ) -> Result<(), EngineError> {
        let mut request = self.agent_for(req.proxy.as_deref()).get(&req.url);
        for (k, v) in req.headers.iter().filter(|(k, _)| !is_internal_option(k)) {
            request = request.set(k, v);
        }
        let resp = request
            .set("Range", &format!("bytes={}-{}", range.start, range.end - 1))
            .call()
            .map_err(|e| EngineError::Http(format!("piece repair GET failed: {e}")))?;
        if resp.status() != 206 {
            return Err(EngineError::Status(resp.status()));
        }
        let mut body = resp.into_reader();
        let mut file = OpenOptions::new().write(true).open(writing)?;
        file.seek(io::SeekFrom::Start(range.start as u64))?;
        let mut buf = [0u8; 64 * 1024];
        let mut written = 0i64;
        loop {
            let n = body.read(&mut buf)?;
            if n == 0 {
                break;
            }
            file.write_all(&buf[..n])?;
            written += n as i64;
        }
        if written != range.end - range.start {
            return Err(EngineError::Incomplete(format!(
                "piece repair got {written} bytes, expected {}",
                range.end - range.start
            )));
        }
        Ok(())
    }
}

/// 镜像探测的最小文件尺寸（16 MiB）。小于此值不值得并发 HEAD 探测，
/// 对齐 Swift `HTTPDownloadEngine.mirrorProbeMinSize`。
pub const MIRROR_PROBE_MIN_SIZE: i64 = 16 << 20;

/// 把一个源的请求头按目标 URL 的 origin 重定界：跨域时不把 primary 的
/// `Authorization` / `Cookie` 发给镜像（Swift `CredentialScope.headers`）。
/// URI 解析失败时保守地退回原样（本地测试 URL 都是合法绝对 URI）。
fn scope_headers(
    headers: &[(String, String)],
    origin: &str,
    target: &str,
) -> Vec<(String, String)> {
    match (
        siphon_protocols::uri::Uri::parse_opt(origin),
        siphon_protocols::uri::Uri::parse_opt(target),
    ) {
        (Some(o), Some(t)) => siphon_protocols::credential_scope::headers(headers, &o, &t),
        _ => headers.to_vec(),
    }
}

/// 当前 Unix 秒，供速度知识 / 健康度的 TTL 记账。
fn unix_now() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0)
}

/// aria2 内部选项键，不应作为 HTTP 头发送。
fn is_internal_option(key: &str) -> bool {
    matches!(key.to_lowercase().as_str(), "dir" | "out")
}

/// 短路判定用的期望尺寸：优先任务自身的 total，其次浏览器给的 ExpectedSize。
fn short_circuit_size(req: &DownloadRequest) -> Option<i64> {
    req.expected_size.filter(|n| *n > 0)
}

/// sidecar 的远端指纹必须与本次探测一致，否则文件在两次运行之间变了。
fn validator_matches(sc: &Sidecar, info: &ProbeInfo) -> bool {
    if let (Some(a), Some(b)) = (&sc.etag, &info.etag) {
        return a == b;
    }
    if let (Some(a), Some(b)) = (&sc.last_modified, &info.last_modified) {
        return a == b;
    }
    // 双方都没有指纹：只能靠 total 判定（已在调用处检查）。
    sc.etag.is_none() && sc.last_modified.is_none()
}

/// 初始分段。未知大小或不支持 Range 时是单个哨兵分段。
fn initial_parts(total: i64, can_range: bool) -> Vec<Part> {
    if total <= 0 || !can_range {
        return vec![Part {
            start: 0,
            cursor: 0,
            end: UNKNOWN_END,
        }];
    }
    vec![Part {
        start: 0,
        cursor: 0,
        end: total - 1,
    }]
}

/// 解析 `Content-Range: bytes 0-99/1234` 的总量。
fn parse_content_range_total(v: &str) -> Option<i64> {
    let total = v.rsplit('/').next()?.trim();
    if total == "*" {
        return None;
    }
    total.parse().ok()
}

/// 解析 `Content-Range` 的 `(start, end)`。
///
/// 供后续的分片校验（Metalink pieces）使用；当前传输路径只取分母总量。
#[allow(dead_code)]
fn parse_content_range_bounds(v: &str) -> Option<(i64, i64)> {
    let body = v.strip_prefix("bytes ")?;
    let range = body.split('/').next()?;
    let (a, b) = range.split_once('-')?;
    Some((a.trim().parse().ok()?, b.trim().parse().ok()?))
}

/// worker 共享状态。
struct Shared {
    agent: ureq::Agent,
    /// 可用源列表，primary 恒在索引 0；每个端点的 headers 已按其 origin 重定界。
    endpoints: Arc<Vec<crate::mirror::MirrorEndpoint>>,
    /// 每个端点当前的活跃分段数（加权最小连接的“连接”项）。
    usage: Arc<Mutex<BTreeMap<String, usize>>>,
    /// 会话级分段速度知识（成功 record / 失败 recordFailure）。
    mirror: Arc<Mutex<crate::mirror::MirrorSelector>>,
    /// 会话级主机健康度先验。
    health: Arc<Mutex<crate::host_health::HostHealthStore>>,
    file: Arc<File>,
    coordinator: Arc<SegmentCoordinator>,
    size_plan: Arc<SizePlan>,
    throttle: Arc<TokenBucket>,
    saver: Option<Arc<SidecarSaver>>,
    downloaded: Arc<AtomicI64>,
    progress: Option<ProgressFn>,
    unknown_size: bool,
    /// 调用方给的取消标志；`None` 表示不可取消（旧调用点与测试）。
    cancel: Option<Arc<AtomicBool>>,
}

impl Shared {
    /// 取消标志被置位。每个读循环、每个 worker 取活前都要看它。
    fn is_cancelled(&self) -> bool {
        self.cancel
            .as_ref()
            .is_some_and(|c| c.load(Ordering::Relaxed))
    }
}

impl Clone for Shared {
    fn clone(&self) -> Self {
        Self {
            agent: self.agent.clone(),
            endpoints: Arc::clone(&self.endpoints),
            usage: Arc::clone(&self.usage),
            mirror: Arc::clone(&self.mirror),
            health: Arc::clone(&self.health),
            file: Arc::clone(&self.file),
            coordinator: Arc::clone(&self.coordinator),
            size_plan: Arc::clone(&self.size_plan),
            throttle: Arc::clone(&self.throttle),
            saver: self.saver.clone(),
            downloaded: Arc::clone(&self.downloaded),
            progress: self.progress.clone(),
            unknown_size: self.unknown_size,
            cancel: self.cancel.clone(),
        }
    }
}

/// worker 主循环。**必须在 `claim()` 之前检查 `is_stopped()`**，
/// 否则一个 fatal worker 会让其余 worker 空转。
fn worker_loop(s: &Shared) {
    loop {
        if s.coordinator.is_stopped() {
            return;
        }
        // 取消优先于取活：置位后本轮不再 claim，其余 worker 在各自下一轮退出。
        if s.is_cancelled() {
            return;
        }
        let Some(part) = s.coordinator.claim(Instant::now()) else {
            return;
        };

        // 加权最小连接选源：读会话级速度知识 + 主机先验 + 各源活跃连接数。
        // 单端点时 pick_endpoint 直接返回 0，退化为原来的单源行为。
        let chosen = {
            let mirror = s.mirror.lock().unwrap_or_else(PoisonError::into_inner);
            let health = s.health.lock().unwrap_or_else(PoisonError::into_inner);
            let usage = s.usage.lock().unwrap_or_else(PoisonError::into_inner);
            crate::mirror::pick_endpoint(&s.endpoints, &usage, &mirror, &health, unix_now())
        };
        let endpoint = &s.endpoints[chosen];
        {
            let mut usage = s.usage.lock().unwrap_or_else(PoisonError::into_inner);
            *usage.entry(endpoint.url.clone()).or_insert(0) += 1;
        }

        let started = Instant::now();
        let result = stream_part(s, part, endpoint);
        let elapsed = started.elapsed().as_secs_f64();

        // 释放活跃连接计数（无论成败）。
        {
            let mut usage = s.usage.lock().unwrap_or_else(PoisonError::into_inner);
            if let Some(n) = usage.get_mut(&endpoint.url) {
                *n = n.saturating_sub(1);
            }
        }

        // 反馈本次分段的速度/失败，供后续 worker 的加权选择使用
        // （Swift MirrorSelector.record / recordFailure + HostHealthStore）。
        match &result {
            Ok(bytes) => {
                let now = unix_now();
                {
                    let mut mirror = s.mirror.lock().unwrap_or_else(PoisonError::into_inner);
                    mirror.record(&endpoint.url, *bytes, elapsed, now);
                }
                {
                    let mut health = s.health.lock().unwrap_or_else(PoisonError::into_inner);
                    health.record(endpoint.host(), *bytes, elapsed, now);
                }
            }
            // 取消不算失败：不记源的健康度，也不要求把分段退回队列
            // （取消后整个任务不会再调度这一轮）。分部保留在 sidecar 里。
            Err(EngineError::Cancelled) => {}
            Err(_) => {
                let now = unix_now();
                {
                    let mut mirror = s.mirror.lock().unwrap_or_else(PoisonError::into_inner);
                    mirror.record_failure(&endpoint.url, now);
                }
                {
                    let mut health = s.health.lock().unwrap_or_else(PoisonError::into_inner);
                    health.record_failure(endpoint.host(), now);
                }
                s.coordinator.requeue_remainder(part);
            }
        }
    }
}

/// 拉取一个分段并落盘。返回本次实际写入的字节数（供速度反馈）。
fn stream_part(
    s: &Shared,
    part: Part,
    endpoint: &crate::mirror::MirrorEndpoint,
) -> Result<i64, EngineError> {
    let mut offset = part.cursor;
    let mut request = s.agent.get(&endpoint.url);
    for (k, v) in endpoint
        .headers
        .iter()
        .filter(|(k, _)| !is_internal_option(k))
    {
        request = request.set(k, v);
    }
    let mut req = request;
    if !part.is_unknown_size() {
        req = req.set("Range", &format!("bytes={}-{}", part.cursor, part.end));
    }

    let resp = req
        .call()
        .map_err(|e| EngineError::Http(format!("GET failed: {e}")))?;
    let status = resp.status();

    // 200-to-Range 降级：服务器忽略了 Range，整个 body 归该流。
    let mut downgraded = false;
    if status == 200 && !part.is_unknown_size() {
        if part.start != 0 {
            // 中段请求拿到整文件：无法安全写入（会与已落盘的前缀冲突）。
            return Err(EngineError::Http(
                "server ignored Range for a mid-file segment".into(),
            ));
        }
        s.coordinator.flag_server_ignored_ranges();
        s.coordinator.convert_to_single_stream(UNKNOWN_END);
        offset = 0;
        downgraded = true;
    } else if status == 200 && part.is_unknown_size() {
        s.coordinator.convert_to_single_stream(UNKNOWN_END);
        downgraded = true;
    } else if status != 206 && !(200..300).contains(&status) {
        return Err(EngineError::Status(status));
    }

    // 原地扩容：206 的 Content-Range 分母可能比计划总量更大。
    if status == 206
        && let Some(cr) = resp.header("Content-Range")
        && let Some(total) = parse_content_range_total(cr)
    {
        let planned = s.size_plan.planned_total();
        if total > planned && planned != UNKNOWN_END {
            match s.size_plan.expand_to(total) {
                Some(new_total) => {
                    s.file.set_len(new_total as u64)?;
                    // 追加尾部分段（已下载的字节绝不丢弃）。
                    // 区间是 [part.end + 1, new_total - 1]：当前分段管到 part.end 为止，
                    // 多出来的部分交给新分段。
                    let tail_from = part.end + 1;
                    if tail_from < new_total {
                        s.coordinator.append_tail(tail_from, new_total - 1);
                    }
                }
                None => {
                    s.coordinator.flag_fatal(SegmentFailure::Other(format!(
                        "服务器持续膨胀总量（>{planned}），扩容预算耗尽"
                    )));
                    return Err(EngineError::Http("size expansion budget exhausted".into()));
                }
            }
        }
    }

    let mut reader = resp.into_reader();
    let chunk_cap = s.throttle.suggested_chunk();
    let mut buf = vec![0u8; chunk_cap];
    let mut written_bytes: i64 = 0;

    loop {
        // 取消：**直接返回而不是 break** —— break 会落到下面的
        // `complete_part`，把半截分段标记为已完成，下次续传就会跳过缺失的尾部。
        if s.is_cancelled() {
            return Err(EngineError::Cancelled);
        }
        let n = reader.read(&mut buf)?;
        if n == 0 {
            break;
        }
        let requested = n as i64;
        let approved = s
            .coordinator
            .approve_write(part.start, offset, requested, Instant::now());
        if approved <= 0 {
            // 该偏移已不属于我们（分段被切走）：丢弃本块，继续读。
            continue;
        }
        let take = approved as usize;
        s.throttle.consume(take as u64);
        write_at(&s.file, &buf[..take], offset as u64)?;
        offset += approved;

        written_bytes += approved;
        let done = s.downloaded.fetch_add(approved, Ordering::Relaxed) + approved;
        if let Some(p) = &s.progress {
            let total = s.size_plan.planned_total();
            p(done, if total == UNKNOWN_END { 0 } else { total });
        }
        if let Some(sv) = &s.saver {
            sv.maybe_save(Instant::now())?;
        }
    }

    if part.is_unknown_size() || downgraded {
        // 未知大小单流的 EOF 就是完成信号。
        // 降级后分段也被改成了哨兵（convert_to_single_stream），同样必须走这条路，
        // 否则 complete_part 看到 2^62 的 remaining 永远退役不掉。
        s.coordinator.complete_unknown_part();
    } else {
        s.coordinator.complete_part(offset);
    }
    if let Some(sv) = &s.saver {
        sv.force_save()?;
    }
    Ok(written_bytes)
}

/// 定位写（Unix `pwrite` / Windows `seek_write`），避免共享文件句柄上的 seek 竞争。
#[cfg(unix)]
fn write_at(file: &File, buf: &[u8], offset: u64) -> io::Result<()> {
    use std::os::unix::fs::FileExt;
    file.write_all_at(buf, offset)
}

#[cfg(windows)]
fn write_at(file: &File, buf: &[u8], offset: u64) -> io::Result<()> {
    use std::os::windows::fs::FileExt;
    let mut written = 0usize;
    while written < buf.len() {
        let n = file.seek_write(&buf[written..], offset + written as u64)?;
        if n == 0 {
            return Err(io::Error::new(
                io::ErrorKind::WriteZero,
                "seek_write returned 0",
            ));
        }
        written += n;
    }
    Ok(())
}

/// 供测试与上层复用的「是否还有未完成工作」判定。
pub fn is_complete(path: &Path) -> bool {
    fs::symlink_metadata(path).is_ok_and(|m| m.is_file())
        && Sidecar::load(path).is_ok_and(|s| s.is_none())
}

/// 内部：把 `Mutex` 保护的状态用在需要跨线程累加的场景（保留给后续的镜像回退）。
#[allow(dead_code)]
fn lock_or_poison<T>(m: &Mutex<T>) -> std::sync::MutexGuard<'_, T> {
    m.lock().unwrap_or_else(PoisonError::into_inner)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn writing_path_appends_part() {
        assert_eq!(
            DownloadEngine::writing_path(Path::new("/tmp/a.bin")),
            PathBuf::from("/tmp/a.bin.part")
        );
    }

    #[test]
    fn internal_options_are_not_sent_as_headers() {
        assert!(is_internal_option("dir"));
        assert!(is_internal_option("OUT"));
        assert!(!is_internal_option("Referer"));
        assert!(!is_internal_option("Cookie"));
    }

    #[test]
    fn content_range_total_parsing() {
        assert_eq!(parse_content_range_total("bytes 0-99/1234"), Some(1234));
        assert_eq!(parse_content_range_total("bytes 0-0/*"), None);
        assert_eq!(parse_content_range_total("garbage"), None);
    }

    #[test]
    fn content_range_bounds_parsing() {
        assert_eq!(parse_content_range_bounds("bytes 0-99/1234"), Some((0, 99)));
        assert_eq!(
            parse_content_range_bounds("bytes 100-199/200"),
            Some((100, 199))
        );
        assert_eq!(parse_content_range_bounds("items 0-99/1234"), None);
        assert_eq!(parse_content_range_bounds("bytes */1234"), None);
    }

    #[test]
    fn initial_parts_for_known_size_with_range() {
        let p = initial_parts(1000, true);
        assert_eq!(p.len(), 1);
        assert_eq!((p[0].start, p[0].cursor, p[0].end), (0, 0, 999));
    }

    #[test]
    fn initial_parts_falls_back_to_sentinel() {
        // 不支持 Range：单流整文件。
        let p = initial_parts(1000, false);
        assert!(p[0].is_unknown_size());
        // 未知大小：同样是哨兵。
        let p = initial_parts(0, true);
        assert!(p[0].is_unknown_size());
    }

    #[test]
    fn validator_requires_fingerprint_match_when_present() {
        let mut sc = Sidecar::new(100, Some("\"a\"".into()), None);
        let mut info = ProbeInfo {
            total: 100,
            etag: Some("\"a\"".into()),
            ..Default::default()
        };
        assert!(validator_matches(&sc, &info));

        // etag 变了 → 文件在两次运行之间被替换，续传不可信。
        info.etag = Some("\"b\"".into());
        assert!(!validator_matches(&sc, &info));

        // 双方都没有指纹 → 只能靠 total。
        sc.etag = None;
        info.etag = None;
        assert!(validator_matches(&sc, &info));

        // 一方有指纹另一方没有 → 不信任。
        sc.etag = Some("\"a\"".into());
        info.etag = None;
        assert!(!validator_matches(&sc, &info));
    }

    #[test]
    fn short_circuit_needs_a_positive_expectation() {
        let mut r = DownloadRequest::new("http://x", "/tmp/y");
        assert_eq!(short_circuit_size(&r), None);
        r.expected_size = Some(0);
        assert_eq!(short_circuit_size(&r), None, "0 is not an expectation");
        r.expected_size = Some(-5);
        assert_eq!(short_circuit_size(&r), None);
        r.expected_size = Some(42);
        assert_eq!(short_circuit_size(&r), Some(42));
    }
}
