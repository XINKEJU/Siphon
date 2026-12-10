//! 本地导入引擎：`file://` 拷贝与 `data:` URI 落盘。
//!
//! 移植自 `macos/Sources/Siphon/Engines/Local/LocalEngine.swift`。
//!
//! **为什么要独立引擎**：aria2 的 `addUri` 不接受本地文件为源（`file://` 只在
//! torrent/metalink 的专用 RPC 里），`data:` 则是纯载荷、没有网络栈可走。
//! 这两类在 Swift 版由本地引擎直接做，Rust 版同理。
//!
//! # 三条必须记住的行为
//!
//! 1. **不续传**：与 Swift 版一致，先删目标再从头拷。本地拷贝的「续传」没有
//!    收益（源就在盘上），而判断「已拷的前缀是否与源一致」要真的读一遍源，
//!    不快也不安全。
//! 2. **不信任目标的长度**：完成判定用「本次实际写入的字节数」跟源大小对账，
//!    而不是 `metadata(destination).len()` —— 那会把「上次残留的同名文件」
//!    当成已完成的证据。
//! 3. **取消是错误不是完成**：返回 [`LocalError::Cancelled`]，上层据此标
//!    `Paused`。返回 `Ok` 会被当成下完了。
//!
//! 限速走 `siphon-core` 的令牌桶（与 HTTP 引擎同一实现）：本地拷贝通常远快于
//! 网络，但用户设了全局限速时，磁盘间搬运同样该受约束，否则「限速 100 KB/s」
//! 的承诺在本地导入上破功。

use std::fs::{self, File};
use std::io::{Read, Write};
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::Instant;

use siphon_core::throttle::TokenBucket;
use siphon_protocols::percent;

use crate::data_uri::{self, DataUriError};

/// 进度回调，形状与 `siphon-engine-http::ProgressFn` 一致。
pub type ProgressFn = Arc<dyn Fn(i64, i64) + Send + Sync>;

/// 拷贝块大小。256 KiB 是 Swift 版的取值：足够摊开系统调用，又不至于让
/// 取消的响应延迟变大。
pub const CHUNK: usize = 256 * 1024;

/// 一次本地导入请求。
#[derive(Clone)]
pub struct LocalRequest {
    /// `file://…` 或 `data:…`。
    pub source: String,
    pub destination: PathBuf,
    /// 字节/秒；`None` 或 `<= 0` 表示不限速。
    ///
    /// 只作用于本次调用；要运行中改速率，用 [`LocalRequest::limiter`]。
    pub speed_limit: Option<i64>,
    /// 调用方持有、可就地改速率的令牌桶。传了就优先用它。
    pub limiter: Option<Arc<siphon_core::throttle::TokenBucket>>,
    pub cancel: Option<Arc<AtomicBool>>,
    pub progress: Option<ProgressFn>,
}

impl LocalRequest {
    pub fn new(source: impl Into<String>, destination: impl Into<PathBuf>) -> Self {
        Self {
            source: source.into(),
            destination: destination.into(),
            speed_limit: None,
            limiter: None,
            cancel: None,
            progress: None,
        }
    }
}

/// 结果。`total` 与 `downloaded` 相等 —— 本地导入没有「部分完成也算完」的路径。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Outcome {
    pub total: i64,
    pub downloaded: i64,
}

#[derive(Debug, Clone, PartialEq, Eq, thiserror::Error)]
pub enum LocalError {
    #[error("不是本地源：{0}")]
    NotLocal(String),
    #[error("本地文件不存在：{0}")]
    Missing(String),
    #[error("源不是普通文件：{0}")]
    NotAFile(String),
    #[error("已取消")]
    Cancelled,
    #[error("拷贝过程中源文件被改动：期望 {expected} 字节，实得 {actual} 字节")]
    SourceChanged { expected: i64, actual: i64 },
    #[error("{0}")]
    DataUri(#[from] DataUriError),
    #[error("{0}")]
    Io(String),
}

impl LocalError {
    /// 是否属于「用户主动停」的范畴（上层据此决定回 `Paused` 还是 `Error`）。
    pub fn is_cancelled(&self) -> bool {
        matches!(self, Self::Cancelled)
    }
}

impl From<std::io::Error> for LocalError {
    fn from(error: std::io::Error) -> Self {
        Self::Io(error.to_string())
    }
}

/// 该源是不是本引擎的活。
pub fn handles(source: &str) -> bool {
    is_data_uri(source) || source.starts_with("file:")
}

fn is_data_uri(source: &str) -> bool {
    source.len() >= 5 && source[..5].eq_ignore_ascii_case("data:")
}

/// 跑一次本地导入。阻塞到结束（调用方是引擎自己的线程）。
pub fn run(req: &LocalRequest) -> Result<Outcome, LocalError> {
    if is_data_uri(&req.source) {
        run_data(req)
    } else {
        let path = file_path_from_url(&req.source)
            .ok_or_else(|| LocalError::NotLocal(req.source.clone()))?;
        copy_stream(req, &path)
    }
}

fn is_cancelled(flag: &Option<Arc<AtomicBool>>) -> bool {
    flag.as_ref().is_some_and(|f| f.load(Ordering::Relaxed))
}

/// 取本次要用的令牌桶：调用方给了可热改的那个就用它，否则按 `speed_limit` 新建。
fn throttle_of(req: &LocalRequest) -> Arc<TokenBucket> {
    match req.limiter.clone() {
        Some(limiter) => {
            limiter.set_limit(req.speed_limit);
            limiter
        }
        None => Arc::new(TokenBucket::new(req.speed_limit, Instant::now())),
    }
}

fn run_data(req: &LocalRequest) -> Result<Outcome, LocalError> {
    let (payload, _media) = data_uri::decode(&req.source)?;
    let total = payload.len() as i64;
    prepare_destination(&req.destination)?;
    let mut output = File::create(&req.destination)?;
    let bucket = throttle_of(req);
    let mut written = 0i64;
    for chunk in payload.chunks(CHUNK) {
        if is_cancelled(&req.cancel) {
            return Err(LocalError::Cancelled);
        }
        bucket.consume(chunk.len() as u64);
        output.write_all(chunk)?;
        written += chunk.len() as i64;
        report(&req.progress, written, total);
    }
    output.flush()?;
    Ok(Outcome {
        total,
        downloaded: written,
    })
}

/// 流式拷贝：读一块、写一块，不把文件读进内存。
fn copy_stream(req: &LocalRequest, source: &Path) -> Result<Outcome, LocalError> {
    let meta = fs::metadata(source).map_err(|error| {
        if error.kind() == std::io::ErrorKind::NotFound {
            LocalError::Missing(source.to_string_lossy().into_owned())
        } else {
            LocalError::Io(error.to_string())
        }
    })?;
    if !meta.is_file() {
        return Err(LocalError::NotAFile(source.to_string_lossy().into_owned()));
    }
    let total = meta.len() as i64;
    prepare_destination(&req.destination)?;
    let mut input = File::open(source)?;
    let mut output = File::create(&req.destination)?;
    let bucket = throttle_of(req);
    let mut buffer = vec![0u8; CHUNK];
    let mut written = 0i64;
    loop {
        if is_cancelled(&req.cancel) {
            return Err(LocalError::Cancelled);
        }
        let read = input.read(&mut buffer)?;
        if read == 0 {
            break;
        }
        bucket.consume(read as u64);
        output.write_all(&buffer[..read])?;
        written += read as i64;
        report(&req.progress, written, total);
    }
    output.flush()?;
    // 源在拷贝期间被追加/截断：长度对不上就是坏结果，不能当成功。
    if written != total {
        return Err(LocalError::SourceChanged {
            expected: total,
            actual: written,
        });
    }
    Ok(Outcome {
        total,
        downloaded: written,
    })
}

fn report(progress: &Option<ProgressFn>, downloaded: i64, total: i64) {
    if let Some(cb) = progress {
        cb(downloaded, total);
    }
}

fn prepare_destination(destination: &Path) -> Result<(), LocalError> {
    if let Some(parent) = destination.parent() {
        fs::create_dir_all(parent)?;
    }
    // 先删再建：本地拷贝不续传，残留的同名文件必须清掉（否则长度对账会
    // 把旧内容算成本次写入）。
    match fs::remove_file(destination) {
        Ok(()) => {}
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
        Err(error) => return Err(error.into()),
    }
    Ok(())
}

/// `file://…` → 本地路径。非 `file:` 返回 `None`。
///
/// 处理三种写法：`file:///abs`、`file://localhost/abs`、`file:/abs`（无授权段）。
/// Windows 盘符形如 `file:///C:/x`，去掉盘符前的斜杠。
pub fn file_path_from_url(source: &str) -> Option<PathBuf> {
    let rest = source.strip_prefix("file://").or_else(|| {
        source
            .strip_prefix("file:")
            .filter(|r| !r.starts_with("//"))
    })?;
    let encoded = rest.strip_prefix("localhost").unwrap_or(rest);
    if encoded.is_empty() {
        return None;
    }
    let decoded = percent::decode_lossy(encoded);
    // `file:///C:/x` → `C:/x`：盘符前多出的斜杠要去掉，否则 Windows 上会
    // 变成「当前盘的 \C:\x」。
    let trimmed = {
        let bytes = decoded.as_bytes();
        if bytes.len() >= 3
            && bytes[0] == b'/'
            && bytes[1].is_ascii_alphabetic()
            && bytes[2] == b':'
        {
            &decoded[1..]
        } else {
            decoded.as_str()
        }
    };
    if trimmed.is_empty() {
        return None;
    }
    Some(PathBuf::from(trimmed))
}
