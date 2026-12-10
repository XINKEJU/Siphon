//! 五个引擎的具体适配：把各自的请求/结果类型翻译成统一抽象层。
//!
//! 每个 adapter 只做三件事：**挑选字段**、**注入取消标志**、**转换结果**。
//! 不在这里做重试、排队或限速折叠 —— 那些属于 [`siphon_core::scheduler`]
//! 与 [`crate::manager`]，放在引擎适配层会让两处逻辑打架。
//!
//! # 能力位只声明引擎**自己**能做到的
//!
//! 例如 eD2K 的限速至今是空实现，就**不**声明 `PerTaskLimit`；全局限速靠上层
//! 把 `min(全局, 单任务)` 折叠进任务的 `speed_limit`，所以任何引擎都不声明
//! `GlobalLimit`。这样设置页拿到的承诺与真实行为一致。

use std::sync::Arc;

use siphon_core::engine::{Capabilities, Capability, EngineError, EngineOutcome, EngineTask};
use siphon_core::model::DownloadProtocol;

use crate::blocking::{BlockingDriver, ProgressFn, remove_sidecars};

/// HTTP 引擎：原生分段 + sidecar 续传 + 镜像分配 + 坏分片定向修复。
pub fn http_driver() -> BlockingDriver {
    let engine = Arc::new(siphon_engine_http::DownloadEngine::new());
    let capabilities = Capabilities::none()
        .with(Capability::PerTaskLimit)
        .with(Capability::LowSpeedCutoff);
    BlockingDriver::new(
        "http",
        vec![DownloadProtocol::Http, DownloadProtocol::Https],
        capabilities,
        move |task: &EngineTask, cancel, progress: &ProgressFn| {
            let mut req = siphon_engine_http::DownloadRequest::new(&task.source, &task.destination);
            req.headers = task.headers.clone();
            req.max_connections = task.connections;
            req.checksum = task.checksum.clone();
            req.speed_limit = task.speed_limit;
            req.piece_hashes = task.piece_hashes.clone();
            req.piece_length = task.piece_length;
            req.mirrors = task.mirrors.clone();
            // 取消标志是请求字段（不改 download 签名），这里注入共享标志。
            req.cancel = Some(Arc::clone(cancel));
            let outcome = engine
                .download(&req, Some(Arc::clone(progress)))
                .map_err(map_http_error)?;
            Ok(EngineOutcome {
                total: outcome.total,
                downloaded: outcome.downloaded,
                resumed: outcome.resumed,
                peak_connections: outcome.peak_connections,
            })
        },
    )
    // 删除任务时连 `.part` 与 sidecar 一起清掉：否则下次同名下载会命中陈旧进度。
    .with_cleanup(|task| remove_sidecars(&task.destination))
}

/// HLS / DASH 引擎：分片级续传，直播按轮询续录。
pub fn stream_driver() -> BlockingDriver {
    let engine = Arc::new(siphon_engine_stream::StreamEngine::new());
    let capabilities = Capabilities::none().with(Capability::PerTaskLimit);
    BlockingDriver::new(
        "stream",
        vec![DownloadProtocol::Hls, DownloadProtocol::Dash],
        capabilities,
        move |task: &EngineTask, cancel, progress: &ProgressFn| {
            let uri = siphon_protocols::uri::Uri::parse(&task.source)
                .map_err(|error| EngineError::Failed(format!("URL 无法解析：{error}")))?;
            let mut req = siphon_engine_stream::StreamRequest::new(uri, &task.destination);
            req.headers = task.headers.clone();
            req.bandwidth = task.hls_bandwidth;
            req.speed_limit = task.speed_limit;
            let kind = match task.protocol {
                DownloadProtocol::Hls => siphon_engine_stream::StreamKind::Hls,
                DownloadProtocol::Dash => siphon_engine_stream::StreamKind::Dash,
                other => {
                    return Err(EngineError::Failed(format!(
                        "stream 引擎不处理该协议：{other:?}"
                    )));
                }
            };
            let token = siphon_engine_stream::Cancel::from_flag(Arc::clone(cancel));
            // 引擎要 `&mut dyn FnMut`；进度源是 `&dyn Fn`，包一层零成本闭包即可。
            let mut callback = |p: siphon_engine_stream::Progress| {
                progress(p.downloaded, p.total.unwrap_or(0));
            };
            let outcome = engine
                .download(kind, &req, &token, &mut callback)
                .map_err(map_stream_error)?;
            Ok(EngineOutcome {
                total: outcome.bytes,
                downloaded: outcome.bytes,
                resumed: outcome.resumed_from > 0,
                peak_connections: 0,
            })
        },
    )
    .with_cleanup(|task| remove_sidecars(&task.destination))
}

/// eD2K：TCP 客户端 + MD4 分块哈希。**不声明限速能力**（至今空实现）。
pub fn ed2k_driver(config: siphon_engine_ed2k::ClientConfig) -> BlockingDriver {
    let engine = Arc::new(siphon_engine_ed2k::Ed2kClient::with_config(config));
    BlockingDriver::new(
        "ed2k",
        vec![DownloadProtocol::Ed2k],
        Capabilities::none(),
        move |task: &EngineTask, cancel, progress: &ProgressFn| {
            let link = siphon_engine_ed2k::link::parse(&task.source)
                .map_err(|error| EngineError::Failed(format!("eD2K 链接无效：{error}")))?;
            let token = siphon_engine_ed2k::Cancel::from_flag(Arc::clone(cancel));
            let mut callback = |p: siphon_engine_ed2k::Progress| progress(p.downloaded, p.total);
            let outcome = engine
                .download(&link, &task.destination, &token, &mut callback)
                .map_err(map_ed2k_error)?;
            Ok(EngineOutcome {
                total: outcome.bytes,
                downloaded: outcome.bytes,
                resumed: false,
                peak_connections: 0,
            })
        },
    )
    .with_cleanup(|task| remove_sidecars(&task.destination))
}

/// 外部 curl：FTP / FTPS / WebDAV / S3 / libcurl 其余 scheme 的兜底通道。
pub fn curl_driver() -> BlockingDriver {
    let engine = Arc::new(siphon_engine_external::CurlEngine::new());
    let capabilities = Capabilities::none().with(Capability::PerTaskLimit);
    BlockingDriver::new(
        "curl",
        vec![
            DownloadProtocol::Ftp,
            DownloadProtocol::Ftps,
            DownloadProtocol::Webdav,
            DownloadProtocol::Webdavs,
            DownloadProtocol::S3,
            DownloadProtocol::Ipfs,
            DownloadProtocol::Ipns,
            DownloadProtocol::Curl,
        ],
        capabilities,
        move |task: &EngineTask, cancel, progress: &ProgressFn| {
            let mut req = siphon_engine_external::CurlRequest::new(&task.source, &task.destination);
            req.headers = task.headers.clone();
            req.speed_limit = task.speed_limit;
            // 目标已存在就接着下（与 Swift 版一致）。
            req.resume = task.destination.exists();
            let token = siphon_engine_external::Cancel::from_flag(Arc::clone(cancel));
            let mut callback = |p: siphon_engine_external::Progress| {
                progress(p.downloaded, p.total.unwrap_or(0));
            };
            let outcome = engine
                .download(&req, &token, &mut callback)
                .map_err(map_curl_error)?;
            Ok(EngineOutcome {
                total: outcome.bytes + outcome.resumed_from.max(0),
                downloaded: outcome.bytes,
                resumed: outcome.resumed_from > 0,
                peak_connections: 1,
            })
        },
    )
    .with_cleanup(|task| remove_sidecars(&task.destination))
}

// ---------------------------------------------------------------- 错误映射
//
// 只保留一条信息：取消要能被上层识别（否则暂停会被记成失败）。

fn map_http_error(error: siphon_engine_http::EngineError) -> EngineError {
    use siphon_engine_http::EngineError as Source;
    match error {
        Source::Cancelled => EngineError::Cancelled,
        other => EngineError::Failed(other.to_string()),
    }
}

fn map_stream_error(error: siphon_engine_stream::StreamError) -> EngineError {
    EngineError::Failed(error.to_string())
}

fn map_ed2k_error(error: siphon_engine_ed2k::Ed2kError) -> EngineError {
    match error {
        siphon_engine_ed2k::Ed2kError::Cancelled => EngineError::Cancelled,
        other => EngineError::Failed(other.to_string()),
    }
}

fn map_curl_error(error: siphon_engine_external::CurlError) -> EngineError {
    EngineError::Failed(error.to_string())
}

/// 五件套按**路由优先级**注册：先注册者胜出。
///
/// 顺序是有意的：`http` 最具体，`curl` 兜底放最后 —— 否则 curl 会抢走
/// 本该由原生分段引擎处理的 HTTP 任务（curl 没有分段、没有镜像分配）。
pub fn default_registry(
    bt: Option<Arc<dyn siphon_core::engine::DownloadEngine>>,
) -> siphon_core::engine::EngineRegistry {
    let mut engines: Vec<Arc<dyn siphon_core::engine::DownloadEngine>> =
        vec![Arc::new(http_driver()), Arc::new(stream_driver())];
    if let Some(bt) = bt {
        engines.push(bt);
    }
    engines.push(Arc::new(ed2k_driver(
        siphon_engine_ed2k::ClientConfig::default(),
    )));
    engines.push(Arc::new(curl_driver()));
    siphon_core::engine::EngineRegistry::new(engines)
}
