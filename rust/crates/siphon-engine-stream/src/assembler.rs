//! 「播放列表 → N 个分片 → 顺序拼接」的共用下载器。
//!
//! 移植自 `macos/Sources/Siphon/Engines/Shared/SegmentAssembler.swift`，保留其
//! 四条保证：
//!
//! 1. **有界并发** —— 默认 6 个在途请求；
//! 2. **严格顺序落盘** —— 完成顺序可以乱，写入顺序必须是列表顺序；
//! 3. **分片级续传** —— `<dest>.siphon-resume.json` 记录已写分片数与字节数，
//!    并附带分片序列指纹；播放列表一变（指纹不同）就从头下；
//! 4. **每段解密封装** —— HLS AES-128 用这个钩子，解密失败即失败，不会把
//!    密文写进成品。
//!
//! 与 Swift 版的两处差异：
//! - 并发用 `std::thread` 分块（每块 N 个线程），而不是 async task group ——
//!   本 crate 不引入异步运行时，块内并发度与 Swift 相同。
//! - 取消用 [`Cancel`] 令牌检查，不依赖 `Task.cancel`。

use std::collections::BTreeSet;
use std::fs::{self, File, OpenOptions};
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, mpsc};
use std::thread;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use siphon_engine_http::{TokenBucket, ensure_capacity};

/// 取本次要用的令牌桶：调用方给了可热改的那个就用它，否则按 `speed_limit` 新建。
fn throttle_of(cfg: &AssemblyConfig) -> Arc<TokenBucket> {
    match cfg.limiter.clone() {
        Some(limiter) => {
            limiter.set_limit(cfg.speed_limit);
            limiter
        }
        None => Arc::new(TokenBucket::new(cfg.speed_limit, Instant::now())),
    }
}
use siphon_protocols::credential_scope;
use siphon_protocols::uri::Uri;

use crate::error::StreamError;
use crate::hls::ByteRange;

/// 单个分片请求。
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct SegmentRequest {
    pub uri: Uri,
    pub byte_range: Option<ByteRange>,
    /// 该分片在 HLS 媒体序列中的序号，用于推导 AES-128 默认 IV。
    pub media_sequence: Option<i64>,
}

impl SegmentRequest {
    pub fn new(uri: Uri) -> Self {
        Self {
            uri,
            byte_range: None,
            media_sequence: None,
        }
    }
}

/// 取消令牌：任意线程置位后，后续分片不再抓取。
#[derive(Clone, Default)]
pub struct Cancel(Arc<AtomicBool>);

impl Cancel {
    /// 复用外部标志。上层（统一引擎抽象层）用它把自己的取消令牌接进来，
    /// 不必再起一个转接线程轮询。
    pub fn from_flag(flag: Arc<AtomicBool>) -> Self {
        Self(flag)
    }

    /// 取出内部标志，便于与其它需要同一标志的组件共享。
    pub fn flag(&self) -> Arc<AtomicBool> {
        Arc::clone(&self.0)
    }

    pub fn cancel(&self) {
        self.0.store(true, Ordering::SeqCst);
    }

    pub fn is_cancelled(&self) -> bool {
        self.0.load(Ordering::SeqCst)
    }
}

/// 进度快照。分片总大小未知，`total` 是按已写分片均值估计的。
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Progress {
    pub downloaded: i64,
    pub total: Option<i64>,
    pub speed: i64,
    pub segments_done: usize,
    pub segments_total: usize,
}

/// 分片级续传的标识。`kind` 为 `hls` / `dash`，`source` 是播放列表/清单 URL。
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ResumeContext {
    pub kind: String,
    pub source: String,
}

/// 一次组装下载的配置。
#[derive(Clone, Debug)]
pub struct AssemblyConfig {
    pub dest: PathBuf,
    pub headers: Vec<(String, String)>,
    /// 请求头的签发站点（播放列表 URL）。
    pub origin: Uri,
    pub concurrency: usize,
    pub speed_limit: Option<i64>,
    /// 调用方持有、可就地改速率的令牌桶；`None` 时按 [`Self::speed_limit`] 新建。
    pub limiter: Option<Arc<TokenBucket>>,
    pub timeout: Duration,
    pub max_retries: u32,
    pub resume: Option<ResumeContext>,
}

impl AssemblyConfig {
    pub fn new(dest: impl Into<PathBuf>, origin: Uri) -> Self {
        Self {
            dest: dest.into(),
            headers: Vec::new(),
            origin,
            concurrency: 6,
            speed_limit: None,
            limiter: None,
            timeout: Duration::from_secs(60),
            max_retries: 2,
            resume: None,
        }
    }
}

/// 组装结果。
#[derive(Clone, Copy, Debug, Default)]
pub struct Outcome {
    pub bytes: i64,
    pub segments: usize,
    /// 从第几个分片开始（续传命中时 > 0）。
    pub resumed_from: usize,
    /// 被取消（暂停）而不是跑完。
    pub cancelled: bool,
}

/// 每段解密封装。返回 `Err` 会终止整次下载。
pub type Transform =
    Arc<dyn Fn(&[u8], &SegmentRequest) -> Result<Vec<u8>, StreamError> + Send + Sync>;

const MAX_SEGMENT_BYTES: u64 = 512 * 1024 * 1024;

/// 下载并顺序拼接全部分片。
pub fn assemble(
    requests: &[SegmentRequest],
    cfg: &AssemblyConfig,
    agent: &ureq::Agent,
    transform: Option<&Transform>,
    cancel: &Cancel,
    progress: &mut dyn FnMut(Progress),
) -> Result<Outcome, StreamError> {
    if requests.is_empty() {
        return Ok(Outcome::default());
    }
    if let Some(parent) = cfg.dest.parent() {
        fs::create_dir_all(parent)?;
    }

    let fingerprint = fingerprint(requests);
    let sidecar_path = sidecar_path(&cfg.dest);

    let mut resume_from = 0usize;
    let mut resume_bytes = 0i64;
    if let Some(ctx) = &cfg.resume
        && let Some(saved) = load_sidecar(&sidecar_path)
    {
        let size = fs::metadata(&cfg.dest)
            .map(|m| m.len() as i64)
            .unwrap_or(-1);
        if saved.kind == ctx.kind
            && saved.source == ctx.source
            && saved.fingerprint == fingerprint
            && saved.written_count > 0
            && saved.written_count <= requests.len()
            && size == saved.written_bytes
        {
            resume_from = saved.written_count;
            resume_bytes = size;
        }
    }

    let mut file = OpenOptions::new()
        .create(true)
        .write(true)
        .truncate(resume_from == 0)
        .open(&cfg.dest)?;
    if resume_from > 0 {
        file.seek(SeekFrom::End(0))?;
    } else {
        let _ = fs::remove_file(&sidecar_path);
    }

    let throttle = throttle_of(cfg);
    let mut state = RunState {
        requests,
        cfg,
        agent,
        transform,
        cancel,
        throttle: &throttle,
        written_count: resume_from,
        written_bytes: resume_bytes,
        next_to_write: resume_from,
        fingerprint,
        sidecar_path: cfg.resume.is_some().then_some(sidecar_path.clone()),
        last_sidecar: Instant::now() - Duration::from_secs(10),
        last_report_bytes: resume_bytes,
        last_report_time: Instant::now(),
    };

    let result = run_chunks(&mut state, &mut file, progress);
    match result {
        Ok(()) => {
            file.flush()?;
            drop(file);
            if state.sidecar_path.is_some() {
                let _ = fs::remove_file(sidecar_path);
            }
            Ok(Outcome {
                bytes: state.written_bytes,
                segments: state.written_count,
                resumed_from: resume_from,
                cancelled: false,
            })
        }
        Err(e) => {
            file.flush().ok();
            drop(file);
            state.persist_sidecar(true);
            if matches!(e, StreamError::Cancelled) {
                Ok(Outcome {
                    bytes: state.written_bytes,
                    segments: state.written_count,
                    resumed_from: resume_from,
                    cancelled: true,
                })
            } else {
                Err(e)
            }
        }
    }
}

/// 直播录制：把新出现的分片追加到已存在的输出文件。
///
/// `already_bytes` / `done` / `total_hint` 仅用于进度显示；追加本身不写续传
/// sidecar —— 直播的滑动窗口让「第几个分片」失去意义（与 Swift 版一致）。
#[allow(clippy::too_many_arguments)]
pub fn append_segments(
    requests: &[SegmentRequest],
    cfg: &AssemblyConfig,
    agent: &ureq::Agent,
    transform: Option<&Transform>,
    cancel: &Cancel,
    already_bytes: i64,
    done: usize,
    total_hint: usize,
    progress: &mut dyn FnMut(Progress),
) -> Result<i64, StreamError> {
    if requests.is_empty() {
        return Ok(0);
    }
    let mut file = OpenOptions::new().append(true).open(&cfg.dest)?;
    let throttle = throttle_of(cfg);
    let mut state = RunState {
        requests,
        cfg,
        agent,
        transform,
        cancel,
        throttle: &throttle,
        written_count: done,
        written_bytes: already_bytes,
        next_to_write: 0,
        fingerprint: String::new(),
        sidecar_path: None,
        last_sidecar: Instant::now(),
        last_report_bytes: already_bytes,
        last_report_time: Instant::now(),
    };
    // 直播没有续传计数，总片数用调用方的估计值，避免进度条按 0 估算。
    let before = state.written_bytes;
    run_chunks_with_total(&mut state, &mut file, Some(total_hint), progress)?;
    file.flush()?;
    Ok(state.written_bytes - before)
}

struct RunState<'a> {
    requests: &'a [SegmentRequest],
    cfg: &'a AssemblyConfig,
    agent: &'a ureq::Agent,
    transform: Option<&'a Transform>,
    cancel: &'a Cancel,
    throttle: &'a TokenBucket,
    written_count: usize,
    written_bytes: i64,
    next_to_write: usize,
    fingerprint: String,
    sidecar_path: Option<PathBuf>,
    last_sidecar: Instant,
    last_report_bytes: i64,
    last_report_time: Instant,
}

impl RunState<'_> {
    fn persist_sidecar(&mut self, force: bool) {
        let (Some(path), Some(ctx)) = (&self.sidecar_path, &self.cfg.resume) else {
            return;
        };
        let now = Instant::now();
        if !force && now.duration_since(self.last_sidecar) < Duration::from_secs(1) {
            return;
        }
        self.last_sidecar = now;
        let record = ResumeSidecar {
            kind: ctx.kind.clone(),
            source: ctx.source.clone(),
            total_segments: self.requests.len(),
            written_count: self.written_count,
            written_bytes: self.written_bytes,
            fingerprint: self.fingerprint.clone(),
            updated_at: unix_now(),
        };
        if let Ok(data) = serde_json::to_vec(&record) {
            let tmp = path.with_extension("json.tmp");
            if fs::write(&tmp, &data).is_ok() {
                let _ = fs::rename(&tmp, path);
            }
        }
    }
}

fn run_chunks(
    state: &mut RunState<'_>,
    file: &mut File,
    progress: &mut dyn FnMut(Progress),
) -> Result<(), StreamError> {
    run_chunks_with_total(state, file, None, progress)
}

fn run_chunks_with_total(
    state: &mut RunState<'_>,
    file: &mut File,
    total_hint: Option<usize>,
    progress: &mut dyn FnMut(Progress),
) -> Result<(), StreamError> {
    let total = total_hint.unwrap_or(state.requests.len());
    // 先把共享引用拷出来：它们都带 `'a` 生命周期，不借用 `state` 本体，
    // 这样分片线程运行期间仍可原地更新 `state` 的计数。
    let requests: &[SegmentRequest] = state.requests;
    let cfg = state.cfg;
    let agent = state.agent;
    let transform = state.transform;
    let cancel = state.cancel.clone();
    let throttle = state.throttle;

    while state.next_to_write < requests.len() {
        if cancel.is_cancelled() {
            return Err(StreamError::Cancelled);
        }
        let start = state.next_to_write;
        let end = (start + cfg.concurrency.max(1)).min(requests.len());

        let (tx, rx) = mpsc::channel();
        thread::scope(|scope| {
            for (idx, req) in requests.iter().enumerate().take(end).skip(start) {
                let tx = tx.clone();
                let cancel = cancel.clone();
                scope.spawn(move || {
                    let result = if cancel.is_cancelled() {
                        Err(StreamError::Cancelled)
                    } else {
                        fetch(
                            agent,
                            req,
                            &cfg.headers,
                            &cfg.origin,
                            cfg.timeout,
                            cfg.max_retries,
                        )
                        .and_then(|data| match transform {
                            Some(f) => f(&data, req),
                            None => Ok(data),
                        })
                    };
                    let _ = tx.send((idx, result));
                });
            }
            drop(tx);
            let mut received = Vec::with_capacity(end - start);
            for _ in start..end {
                match rx.recv() {
                    Ok(item) => received.push(item),
                    Err(_) => break,
                }
            }
            received.sort_by_key(|(idx, _)| *idx);
            for (idx, result) in received {
                let data = result?;
                if idx != state.next_to_write {
                    return Err(StreamError::Internal("segment order mismatch".into()));
                }
                ensure_capacity(data.len() as i64, 0, None, 1)
                    .map_err(|e| StreamError::Disk(e.to_string()))?;
                let wait = throttle.reserve(data.len() as u64, Instant::now());
                if !wait.is_zero() {
                    thread::sleep(wait);
                }
                file.write_all(&data)?;
                state.next_to_write += 1;
                state.written_count = state.next_to_write;
                state.written_bytes += data.len() as i64;
                state.persist_sidecar(false);
                report(state, total, progress);
            }
            Ok::<(), StreamError>(())
        })?;
    }
    Ok(())
}

fn report(state: &mut RunState<'_>, total: usize, progress: &mut dyn FnMut(Progress)) {
    let now = Instant::now();
    let dt = now.duration_since(state.last_report_time).as_secs_f64();
    let speed = if dt > 0.0 {
        ((state.written_bytes - state.last_report_bytes) as f64 / dt) as i64
    } else {
        0
    };
    state.last_report_bytes = state.written_bytes;
    state.last_report_time = now;
    let estimated = if state.written_count > 0 {
        let mean = state.written_bytes / state.written_count as i64;
        Some((mean * total as i64).max(state.written_bytes))
    } else {
        None
    };
    progress(Progress {
        downloaded: state.written_bytes,
        total: estimated,
        speed,
        segments_done: state.written_count,
        segments_total: total,
    });
}

fn fetch(
    agent: &ureq::Agent,
    req: &SegmentRequest,
    headers: &[(String, String)],
    origin: &Uri,
    timeout: Duration,
    max_retries: u32,
) -> Result<Vec<u8>, StreamError> {
    let scoped = credential_scope::headers(headers, origin, &req.uri);
    let mut attempt = 0u32;
    loop {
        let mut request = agent.get(&req.uri.to_string()).timeout(timeout);
        for (k, v) in &scoped {
            if !is_internal_option(k) {
                request = request.set(k, v);
            }
        }
        if let Some(range) = req.byte_range {
            let end = range.offset + range.length.saturating_sub(1);
            request = request.set("Range", &format!("bytes={}-{}", range.offset, end));
        }
        match request.call() {
            Ok(resp) => {
                let mut data = Vec::new();
                resp.into_reader()
                    .take(MAX_SEGMENT_BYTES)
                    .read_to_end(&mut data)?;
                return Ok(data);
            }
            Err(ureq::Error::Status(code, _)) => {
                if code >= 500 && attempt < max_retries {
                    attempt += 1;
                    thread::sleep(Duration::from_millis(200 * u64::from(attempt)));
                    continue;
                }
                return Err(StreamError::Status(code));
            }
            Err(ureq::Error::Transport(t)) => {
                if attempt < max_retries {
                    attempt += 1;
                    thread::sleep(Duration::from_millis(200 * u64::from(attempt)));
                    continue;
                }
                return Err(StreamError::Network(t.to_string()));
            }
        }
    }
}

fn is_internal_option(key: &str) -> bool {
    matches!(key.to_ascii_lowercase().as_str(), "dir" | "out")
}

/// 分片序列指纹：任意 URL / 字节区间变化都会让续传失效。
pub fn fingerprint(requests: &[SegmentRequest]) -> String {
    let mut material = String::new();
    for r in requests {
        material.push_str(&r.uri.to_string());
        if let Some(range) = r.byte_range {
            material.push_str(&format!("#{}+{}", range.offset, range.length));
        }
        material.push('\n');
    }
    let digest = Sha256::digest(material.as_bytes());
    let mut out = String::with_capacity(64);
    for b in digest {
        out.push_str(&format!("{b:02x}"));
    }
    out
}

pub fn sidecar_path(dest: &Path) -> PathBuf {
    let mut s = dest.as_os_str().to_os_string();
    s.push(".siphon-resume.json");
    PathBuf::from(s)
}

/// `SegmentAssembler.swift` 的 `ResumeSidecar` 同形状，供两端互相读懂。
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct ResumeSidecar {
    kind: String,
    source: String,
    total_segments: usize,
    written_count: usize,
    written_bytes: i64,
    fingerprint: String,
    updated_at: f64,
}

fn load_sidecar(path: &Path) -> Option<ResumeSidecar> {
    let data = fs::read(path).ok()?;
    serde_json::from_slice(&data).ok()
}

fn unix_now() -> f64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs_f64())
        .unwrap_or(0.0)
}

/// 测试与引擎共用：播放列表里的分片 URI 集合，用于直播去重。
pub fn uri_set(requests: &[SegmentRequest]) -> BTreeSet<String> {
    requests.iter().map(|r| r.uri.to_string()).collect()
}
