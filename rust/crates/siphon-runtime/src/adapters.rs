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

use crate::blocking::{BlockingDriver, Limiter, ProgressFn, remove_sidecars};

/// HTTP 引擎：原生分段 + sidecar 续传 + 镜像分配 + 坏分片定向修复。
pub fn http_driver() -> BlockingDriver {
    let engine = Arc::new(siphon_engine_http::DownloadEngine::new());
    // 手动代理：任务上带 `proxy` 就套到 Agent 上（见 `DownloadRequest::proxy`）。
    let capabilities = Capabilities::none()
        .with(Capability::PerTaskLimit)
        .with(Capability::LowSpeedCutoff)
        .with(Capability::ManualProxy);
    BlockingDriver::new(
        "http",
        vec![DownloadProtocol::Http, DownloadProtocol::Https],
        capabilities,
        move |task: &EngineTask, cancel, progress: &ProgressFn, limiter: &Limiter| {
            let mut req = siphon_engine_http::DownloadRequest::new(&task.source, &task.destination);
            req.headers = task.headers.clone();
            req.max_connections = task.connections;
            req.checksum = task.checksum.clone();
            req.speed_limit = task.speed_limit;
            // 驱动持有的桶：运行中改限速直接改它，无需重启传输。
            req.limiter = Some(Arc::clone(limiter));
            req.piece_hashes = task.piece_hashes.clone();
            req.piece_length = task.piece_length;
            req.mirrors = task.mirrors.clone();
            // 代理是任务级决策（回环与 `NO_PROXY` 已在上层解析为 `None`）。
            req.proxy = task.proxy.clone();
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
    .with_live_limit()
}

/// HLS / DASH 引擎：分片级续传，直播按轮询续录。
pub fn stream_driver() -> BlockingDriver {
    let engine = Arc::new(siphon_engine_stream::StreamEngine::new());
    let capabilities = Capabilities::none()
        .with(Capability::PerTaskLimit)
        .with(Capability::ManualProxy);
    BlockingDriver::new(
        "stream",
        vec![DownloadProtocol::Hls, DownloadProtocol::Dash],
        capabilities,
        move |task: &EngineTask, cancel, progress: &ProgressFn, limiter: &Limiter| {
            let uri = siphon_protocols::uri::Uri::parse(&task.source)
                .map_err(|error| EngineError::Failed(format!("URL 无法解析：{error}")))?;
            let mut req = siphon_engine_stream::StreamRequest::new(uri, &task.destination);
            req.headers = task.headers.clone();
            req.bandwidth = task.hls_bandwidth;
            req.speed_limit = task.speed_limit;
            req.limiter = Some(Arc::clone(limiter));
            req.proxy = task.proxy.clone();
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
    .with_live_limit()
}

/// eD2K：TCP 客户端 + MD4 分块哈希 + 按块消费的令牌桶限速。
pub fn ed2k_driver(config: siphon_engine_ed2k::ClientConfig) -> BlockingDriver {
    let engine = Arc::new(siphon_engine_ed2k::Ed2kClient::with_config(config));
    // 限速是**按块**消费的：eD2K 的块是 180 KiB，所以真正生效的精度是「一块」。
    let capabilities = Capabilities::none().with(Capability::PerTaskLimit);
    BlockingDriver::new(
        "ed2k",
        vec![DownloadProtocol::Ed2k],
        capabilities,
        move |task: &EngineTask, cancel, progress: &ProgressFn, limiter: &Limiter| {
            let link = siphon_engine_ed2k::link::parse(&task.source)
                .map_err(|error| EngineError::Failed(format!("eD2K 链接无效：{error}")))?;
            let token = siphon_engine_ed2k::Cancel::from_flag(Arc::clone(cancel));
            let mut callback = |p: siphon_engine_ed2k::Progress| progress(p.downloaded, p.total);
            let outcome = engine
                .download(
                    &link,
                    &task.destination,
                    &token,
                    task.speed_limit,
                    Some(Arc::clone(limiter)),
                    &mut callback,
                )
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
    .with_live_limit()
}

/// 外部 curl：FTP / FTPS / WebDAV / S3 / libcurl 其余 scheme 的兜底通道。
pub fn curl_driver() -> BlockingDriver {
    let engine = Arc::new(siphon_engine_external::CurlEngine::new());
    // curl 认 `HTTP_PROXY` / `ALL_PROXY`：代理按任务注进子进程环境。
    let capabilities = Capabilities::none()
        .with(Capability::PerTaskLimit)
        .with(Capability::ManualProxy);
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
        move |task: &EngineTask, cancel, progress: &ProgressFn, _limiter: &Limiter| {
            let mut req = siphon_engine_external::CurlRequest::new(&task.source, &task.destination);
            req.headers = task.headers.clone();
            req.speed_limit = task.speed_limit;
            // 目标已存在就接着下（与 Swift 版一致）。
            req.resume = task.destination.exists();
            req.env = siphon_protocols::proxy_environment(task.proxy.as_deref(), "");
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

/// 本地导入引擎：`file://` 拷贝与 `data:` URI 落盘。
///
/// 必须排在 `curl` 之前：curl 也认 `file://`，但它是「起个子进程」的实现，
/// 既没有进度回调也没法中途取消（只能杀进程），本地拷贝用原生实现更好。
pub fn local_driver() -> BlockingDriver {
    let capabilities = Capabilities::none().with(Capability::PerTaskLimit);
    BlockingDriver::new(
        "local",
        vec![DownloadProtocol::File, DownloadProtocol::Data],
        capabilities,
        move |task: &EngineTask, cancel, progress: &ProgressFn, limiter: &Limiter| {
            let mut req = siphon_engine_local::LocalRequest::new(&task.source, &task.destination);
            req.speed_limit = task.speed_limit;
            req.limiter = Some(Arc::clone(limiter));
            req.cancel = Some(Arc::clone(cancel));
            req.progress = Some(Arc::clone(progress));
            let outcome = siphon_engine_local::run(&req).map_err(|error| match error {
                siphon_engine_local::LocalError::Cancelled => EngineError::Cancelled,
                other => EngineError::Failed(other.to_string()),
            })?;
            Ok(EngineOutcome {
                total: outcome.total,
                downloaded: outcome.downloaded,
                resumed: false,
                peak_connections: 1,
            })
        },
    )
    // 删除任务时把落点删掉：本地导入的「半成品」是完整的旧文件，留着无意义。
    .with_cleanup(|task| remove_sidecars(&task.destination))
    .with_live_limit()
}

/// SSH 族与 NFS：`scp` / `rsync` / `sftp` 与 `mount_nfs`（系统工具桥）。
///
/// 承接的协议**按本机实际装了什么决定**：没装 `sftp` 时 `can_accept(sftp)`
/// 就是 `false`，浏览器接管前能拿到诚实的答案，而不是先答应再失败。
///
/// 能力位刻意**不声明 `PerTaskLimit`**：scp/rsync 的限速是启动参数（生效），
/// 但 sftp 没有限速参数。引擎级能力位是「整个引擎」的承诺，不能因为 3/4 个
/// 协议支持就替 sftp 答应下来。
pub fn system_driver() -> BlockingDriver {
    system_driver_with(None::<String>, None::<String>, None::<String>)
}

pub fn system_driver_with(
    scp: Option<String>,
    rsync: Option<String>,
    sftp: Option<String>,
) -> BlockingDriver {
    system_driver_with_tools(scp, rsync, sftp, None::<String>, None::<String>)
}

/// 同上，额外可指定 `mount_nfs` / `umount`（NFS 是挂载+拷贝，与 SSH 族两套参数）。
pub fn system_driver_with_tools(
    scp: Option<String>,
    rsync: Option<String>,
    sftp: Option<String>,
    mount_nfs: Option<String>,
    umount: Option<String>,
) -> BlockingDriver {
    let engine = Arc::new(
        siphon_engine_external::SystemTransferEngine::new()
            .with_tools(scp, rsync, sftp)
            .with_mount_tools(mount_nfs, umount),
    );
    let mut protocols = Vec::new();
    for protocol in [
        siphon_engine_external::SystemProtocol::Scp,
        siphon_engine_external::SystemProtocol::Rsync,
        siphon_engine_external::SystemProtocol::Sftp,
        siphon_engine_external::SystemProtocol::Nfs,
    ] {
        if engine.available(protocol) {
            protocols.push(match protocol {
                siphon_engine_external::SystemProtocol::Scp => DownloadProtocol::Scp,
                siphon_engine_external::SystemProtocol::Rsync => DownloadProtocol::Rsync,
                siphon_engine_external::SystemProtocol::Sftp => DownloadProtocol::Sftp,
                _ => DownloadProtocol::Nfs,
            });
        }
    }
    BlockingDriver::new(
        "system",
        protocols,
        Capabilities::none(),
        move |task: &EngineTask, cancel, progress: &ProgressFn, _limiter: &Limiter| {
            let protocol = siphon_engine_external::SystemProtocol::parse(task.protocol.as_str())
                .ok_or_else(|| {
                    EngineError::Failed(format!(
                        "system 引擎不处理该协议：{}",
                        task.protocol.as_str()
                    ))
                })?;
            let mut req = siphon_engine_external::SystemRequest::new(
                &task.source,
                &task.destination,
                protocol,
            );
            req.speed_limit = task.speed_limit;
            req.cancel = Some(Arc::clone(cancel));
            // **不设代理环境变量**：`scp` / `rsync` / `sftp` 走 SSH 连接，HTTP
            // 代理对它们没有意义（要跳板得用 `-o ProxyCommand`，那是另一件事）。
            // 静默塞 `HTTP_PROXY` 只会让用户以为 SSH 也走了代理。
            let token = siphon_engine_external::Cancel::from_flag(Arc::clone(cancel));
            let mut callback = |p: siphon_engine_external::Progress| {
                progress(p.downloaded, p.total.unwrap_or(0));
            };
            let outcome =
                engine
                    .transfer(&req, &token, &mut callback)
                    .map_err(|error| match error {
                        siphon_engine_external::CurlError::ToolMissing { .. } => {
                            EngineError::Unavailable {
                                engine: "system".to_string(),
                                reason: error.to_string(),
                            }
                        }
                        other => EngineError::Failed(other.to_string()),
                    })?;
            Ok(EngineOutcome {
                total: outcome.bytes + outcome.resumed_from.max(0),
                downloaded: outcome.bytes,
                resumed: outcome.resumed_from > 0,
                peak_connections: 1,
            })
        },
    )
}

/// yt-dlp：视频页面 → 媒体文件。
///
/// `protocols` 是**空的**：同一段 https 地址可能是网页也可能是视频页，
/// 协议路由分辨不出来，只有任务上的 `ytdlp` 标记能。见
/// [`siphon_core::engine::EngineRegistry::engine_for_task`]。
pub fn ytdlp_driver() -> BlockingDriver {
    ytdlp_driver_with(None, None)
}

/// 同上，可指定可执行文件与伪装目标（设置页「自定义路径」与测试用）。
pub fn ytdlp_driver_with(binary: Option<String>, impersonate: Option<String>) -> BlockingDriver {
    let engine = Arc::new(
        siphon_engine_external::YtDlpEngine::new()
            .with_binary(binary)
            .with_impersonation(impersonate),
    );
    BlockingDriver::new(
        "yt-dlp",
        Vec::new(),
        // 代理按任务注进子进程环境（`HTTP_PROXY` 等），yt-dlp 与它起的 ffmpeg 都认。
        Capabilities::none().with(Capability::ManualProxy),
        move |task: &EngineTask, cancel, progress: &ProgressFn, _limiter: &Limiter| {
            let mut req =
                siphon_engine_external::YtDlpRequest::new(&task.source, &task.destination);
            req.headers = task.headers.clone();
            req.speed_limit = task.speed_limit;
            req.format = task.ytdlp_format.clone();
            // 续传：目标已存在时自动加 `--continue`（与 Swift 版一致）。
            req.resume = true;
            // 代理走环境变量：yt-dlp 自己起 ffmpeg，环境变量能一并覆盖到它。
            req.env = siphon_protocols::proxy_environment(task.proxy.as_deref(), "");
            let token = siphon_engine_external::Cancel::from_flag(Arc::clone(cancel));
            let mut callback = |p: siphon_engine_external::Progress| {
                progress(p.downloaded, p.total.unwrap_or(0));
            };
            let outcome =
                engine
                    .download(&req, &token, &mut callback)
                    .map_err(|error| match error {
                        siphon_engine_external::CurlError::ToolMissing { .. } => {
                            EngineError::Unavailable {
                                engine: "yt-dlp".to_string(),
                                reason: error.to_string(),
                            }
                        }
                        other => EngineError::Failed(other.to_string()),
                    })?;
            Ok(EngineOutcome {
                total: outcome.bytes + outcome.resumed_from.max(0),
                downloaded: outcome.bytes,
                resumed: outcome.resumed_from > 0,
                peak_connections: 1,
            })
        },
    )
}

/// gallery-dl：相册页 → 一个目录。落点是**目录**，进度按张数。
pub fn gallerydl_driver() -> BlockingDriver {
    gallerydl_driver_with(None)
}

pub fn gallerydl_driver_with(binary: Option<String>) -> BlockingDriver {
    let engine = Arc::new(siphon_engine_external::GalleryDlEngine::new().with_binary(binary));
    BlockingDriver::new(
        "gallery-dl",
        Vec::new(),
        Capabilities::none().with(Capability::ManualProxy),
        move |task: &EngineTask, cancel, progress: &ProgressFn, _limiter: &Limiter| {
            let mut req =
                siphon_engine_external::GalleryDlRequest::new(&task.source, &task.destination);
            req.user_agent = task
                .headers
                .iter()
                .find(|(name, _)| name.eq_ignore_ascii_case("user-agent"))
                .map(|(_, value)| value.clone());
            req.speed_limit = task.speed_limit;
            req.env = siphon_protocols::proxy_environment(task.proxy.as_deref(), "");
            let token = siphon_engine_external::Cancel::from_flag(Arc::clone(cancel));
            let mut callback = |p: siphon_engine_external::Progress| {
                progress(p.downloaded, p.total.unwrap_or(0));
            };
            let outcome =
                engine
                    .download(&req, &token, &mut callback)
                    .map_err(|error| match error {
                        siphon_engine_external::CurlError::ToolMissing { .. } => {
                            EngineError::Unavailable {
                                engine: "gallery-dl".to_string(),
                                reason: error.to_string(),
                            }
                        }
                        other => EngineError::Failed(other.to_string()),
                    })?;
            Ok(EngineOutcome {
                total: outcome.bytes,
                downloaded: outcome.bytes,
                resumed: false,
                peak_connections: 1,
            })
        },
    )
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

/// 六件套按**路由优先级**注册：先注册者胜出。
///
/// 顺序是有意的：`http` 最具体，`local` 在 `curl` 之前（curl 也认 `file://`，
/// 但它是子进程实现，没有进度回调、只能靠杀进程取消），`curl` 兜底放最后
/// —— 否则 curl 会抢走本该由原生分段引擎处理的 HTTP 任务（没有分段、没有镜像分配）。
pub fn default_registry(
    bt: Option<Arc<dyn siphon_core::engine::DownloadEngine>>,
) -> siphon_core::engine::EngineRegistry {
    let mut engines: Vec<Arc<dyn siphon_core::engine::DownloadEngine>> = vec![
        Arc::new(http_driver()),
        Arc::new(stream_driver()),
        Arc::new(local_driver()),
    ];
    if let Some(bt) = bt {
        engines.push(bt);
    }
    engines.push(Arc::new(ed2k_driver(
        siphon_engine_ed2k::ClientConfig::default(),
    )));
    engines.push(Arc::new(system_driver()));
    engines.push(Arc::new(curl_driver()));
    // 这两个不参与协议路由（`supports()` 恒为 false），注册只是为了能被
    // `engine_for_task` 按名字找到。
    engines.push(Arc::new(ytdlp_driver()));
    engines.push(Arc::new(gallerydl_driver()));
    siphon_core::engine::EngineRegistry::new(engines)
}
