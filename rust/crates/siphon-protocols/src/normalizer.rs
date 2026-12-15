//! 把用户粘贴的链接变成一个或多个具体下载请求。
//!
//! 移植自 `macos/Sources/Siphon/Protocols/URINormalizer.swift`。
//!
//! 设计目标：让**传输层保持小**。厂商包装、网关、批量播放列表都在这里被降解为
//! 朴素 URL + 头部，因此各引擎只需要处理它们本来就认识的东西。
//!
//! # 与 Swift 版的关键差异：I/O 被抽象成 [`Fetcher`]
//!
//! Swift 版直接调 `URLSession` / `Data(contentsOf:)`，因此整个 `normalize` 是 `async`
//! 且无法离线测试。这里把「取文本」与「列目录」抽成 trait：
//!
//! - 纯逻辑（专用链、IPFS、scheme 改写、括号展开、播放列表、Metalink 解析）可以
//!   完全离线、确定性地测试 —— 这正是本项目最需要回归保护的部分；
//! - 真实网络访问由上层实现 [`Fetcher`]，与协议判定解耦。
//!
//! 目录**枚举**（真的发 `PROPFIND` / 跑 `curl --list-only`）不在本 crate：那需要
//! 子进程与网络。因此 `webdav` / `ftp` 的目录 URL 在这里返回
//! [`NormalizeError::DirectoryListingUnavailable`]，由调用方先展开再交回来。
//!
//! 但目录的**判定与解析**在本 crate 的 [`crate::listing`]：`looks_like_directory`
//! 判断是不是目录、`webdav::parse_multistatus` / `ftp::parse_listing` 把响应变成
//! 条目。真实 I/O 在 `siphon-engine-external::lister`，编排在
//! `siphon_runtime::DownloadManager::add_url`（目录 → 每个文件一条任务）。

use crate::metalink;
use crate::playlist::{self, Entry};
use crate::s3;
use crate::site_adapters;
use crate::special_links;
use crate::uri::Uri;
use siphon_core::DownloadProtocol;
use std::collections::BTreeMap;

/// 归一化产出的一条下载请求。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct NormalizedRequest {
    pub url: Uri,
    /// 原始协议。URL 被改写后仍保留，供 UI 徽标显示。
    pub proto: DownloadProtocol,
    /// 用户粘贴的原文（详情页显示与重试用）。
    pub origin: String,
    pub suggested_name: Option<String>,
    /// 传给引擎的 option（`User-Agent`、`Referer` 等）。
    pub options: BTreeMap<String, String>,
    /// 期望的完整性哈希 `"algorithm:hex"`。
    pub checksum: Option<String>,
    /// 逐块 SHA-1 + 块长，用于分块校验与坏块定点重下。
    pub piece_hashes: Vec<String>,
    pub piece_length: i64,
    /// 同一文件的其他来源（Metalink 镜像）。
    pub mirrors: Vec<Uri>,
    /// 已知大小时填入；`None` 让引擎从响应里发现。
    pub expected_size: Option<i64>,
}

impl NormalizedRequest {
    fn new(url: Uri, proto: DownloadProtocol, origin: &str) -> Self {
        Self {
            url,
            proto,
            origin: origin.to_string(),
            suggested_name: None,
            options: BTreeMap::new(),
            checksum: None,
            piece_hashes: Vec::new(),
            piece_length: 0,
            mirrors: Vec::new(),
            expected_size: None,
        }
    }
}

/// 归一化失败的原因。
#[derive(Debug, Clone, PartialEq, Eq, thiserror::Error)]
pub enum NormalizeError {
    #[error("链接为空")]
    EmptyInput,
    #[error("无法解析链接：{0}")]
    MalformedUrl(String),
    #[error("不支持的协议：{0}://")]
    UnsupportedScheme(String),
    #[error("列表中没有可用链接：{0}")]
    PlaylistEmpty(String),
    #[error("无法读取列表：{0}")]
    FetchFailed(String),
    #[error("目录展开不可用：{0}")]
    DirectoryListingUnavailable(String),
    /// 目录展开**尝试过但失败**（服务器拒绝、凭据不对、工具缺失）。
    ///
    /// 与 `DirectoryListingUnavailable` 的区别很重要：前者是「没有实现/没有工具」，
    /// 后者是「真的列不出来」，错误文案要能直接给用户看。
    #[error("列出目录失败（{0}）：{1}")]
    DirectoryListingFailed(String, String),
    #[error("S3 签名失败：{0}")]
    S3(String),
    /// 站点适配器认领了该主机，但解析失败。
    ///
    /// 刻意**不**降级成原样透传：认领意味着「这是个网页」而不是文件，透传只会
    /// 排一个注定下回 HTML 的任务。错误文案来自适配器（「文件已删除」「需要登录」），
    /// 直接呈现给用户比静默失败有用。
    #[error("{0}")]
    SiteAdapter(#[from] site_adapters::AdapterError),
}

/// 抓取失败的原因。
///
/// 刻意区分「状态码」与「传输失败」：站点适配器对前者要报 `Upstream`（站点明确
/// 说没有），对后者要报 `Network`（网络不通），用户看到的处理建议不同。
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum FetchError {
    /// 非 2xx/3xx 响应。
    Status(u16),
    /// 传输层失败：DNS、连接、TLS、超时、响应超限。
    Transport(String),
}

impl std::fmt::Display for FetchError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::Status(code) => write!(f, "HTTP {code}"),
            Self::Transport(msg) => write!(f, "{msg}"),
        }
    }
}

impl std::error::Error for FetchError {}

/// 取文本的抽象。真实实现走 HTTP；测试用内存实现。
pub trait Fetcher {
    /// 取 `url` 的文本内容。`headers` 已剔除非 HTTP option（`dir` / `out`）。
    fn fetch_text(&self, url: &Uri, headers: &[(String, String)]) -> Result<String, FetchError>;

    /// 取 `url` 的原始字节。
    ///
    /// 默认实现经由 [`Self::fetch_text`] 转字节，够用于「页面/JSON」类抓取；
    /// 需要保留原始编码（站点页面的 charset 声明、API 响应的 BOM）的实现应当
    /// 覆盖它 —— 站点适配器走这条路。
    fn fetch_bytes(&self, url: &Uri, headers: &[(String, String)]) -> Result<Vec<u8>, FetchError> {
        self.fetch_text(url, headers).map(String::into_bytes)
    }
}

/// 恒失败的 fetcher：让纯逻辑路径可以在无网络环境下测试。
pub struct NoFetcher;

impl Fetcher for NoFetcher {
    fn fetch_text(&self, url: &Uri, _headers: &[(String, String)]) -> Result<String, FetchError> {
        Err(FetchError::Transport(format!(
            "no fetcher configured for {url}"
        )))
    }
}

/// 协议网关配置。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Settings {
    pub ipfs_gateway: String,
    pub s3: s3::Config,
}

impl Default for Settings {
    fn default() -> Self {
        Self {
            ipfs_gateway: "https://ipfs.io".into(),
            s3: s3::Config::default(),
        }
    }
}

/// 嵌套展开的最大层数（防止播放列表套播放列表无限递归）。
const MAX_DEPTH: u32 = 3;
/// 单个列表最多展开的条目数。
const MAX_ENTRIES: usize = 500;
/// 括号展开的上限（与 Swift 版一致）。
const BRACE_LIMIT: usize = 1000;

/// 把一份用户输入解析成一个或多个请求。
pub fn normalize(
    raw: &str,
    options: &BTreeMap<String, String>,
    settings: &Settings,
    fetcher: &dyn Fetcher,
) -> Result<Vec<NormalizedRequest>, NormalizeError> {
    normalize_at(raw, options, settings, fetcher, 0)
}

/// 把 Windows 的 `file://C:\Users\x` 归一成 `file:///C:/Users/x`。
///
/// 反斜杠路径里没有 `/`，`Uri::parse` 会把 `//` 之后的**整段**当成 authority，
/// 接着按 `:` 切端口时失败 —— 于是 Windows 上的本地导入一律 `MalformedUrl`
/// （真机 CI 抓到）。引擎侧 `file_path_from_url` 已经会去掉盘符前多出的斜杠，
/// 所以这里只需要把分隔符换成 `/` 并补齐三斜杠。
///
/// 只改写**盘符开头**的路径：UNC（`\\server\share`）等形态不在这里猜，
/// 保持原样交给上层如实报错 —— 猜错会把文件写到别处。
fn windows_file_url(input: &str) -> Option<String> {
    if !input
        .get(..5)
        .is_some_and(|head| head.eq_ignore_ascii_case("file:"))
        || !input.contains('\\')
    {
        return None;
    }
    let rest = input[5..].trim_start_matches(['/', '\\']);
    let bytes = rest.as_bytes();
    if !(bytes.len() >= 2 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':') {
        return None;
    }
    Some(format!("file:///{rest}").replace('\\', "/"))
}

fn normalize_at(
    raw: &str,
    options: &BTreeMap<String, String>,
    settings: &Settings,
    fetcher: &dyn Fetcher,
    depth: u32,
) -> Result<Vec<NormalizedRequest>, NormalizeError> {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return Err(NormalizeError::EmptyInput);
    }
    // Windows 本地路径先归一成 `file:///C:/…` 再解析（见 `windows_file_url`）。
    let rewritten = windows_file_url(trimmed);
    let input: &str = rewritten.as_deref().unwrap_or(trimmed);
    if depth >= MAX_DEPTH {
        return Err(NormalizeError::PlaylistEmpty("嵌套层数过多".into()));
    }

    let is_data = input.to_ascii_lowercase().starts_with("data:");

    // 多行粘贴 = 批量（M3U / URL 列表），data: URI 例外。
    if input.contains('\n') && !is_data {
        let entries = playlist::parse(input, None);
        if entries.is_empty() {
            return Err(NormalizeError::PlaylistEmpty("多行文本".into()));
        }
        return expand(&entries, input, options, settings, fetcher, depth);
    }

    // 参数化 URI（aria2/curl 风格）：`img_{001..100}.jpg`、`{a,b,c}.zip`。
    // 展开成每个变体一个请求。上限防止手滑把队列灌爆；
    // 只产出一个变体的 `{...}` 组原样透传。
    if input.contains('{') && !is_data {
        let expanded = expand_braces(input, BRACE_LIMIT);
        if expanded.len() > 1 {
            let entries: Vec<Entry> = expanded
                .iter()
                .filter_map(|s| Uri::parse_opt(s))
                .map(|u| Entry::new(u, None))
                .collect();
            if entries.is_empty() {
                return Err(NormalizeError::MalformedUrl(input.to_string()));
            }
            return expand(&entries, input, options, settings, fetcher, depth);
        }
    }

    let url = Uri::parse(input).map_err(|_| NormalizeError::MalformedUrl(input.to_string()))?;
    let proto = crate::detect::detect(&url);

    match proto {
        DownloadProtocol::Thunder | DownloadProtocol::Flashget | DownloadProtocol::Qqdl => {
            let inner = special_links::decode(input)
                .map_err(|e| NormalizeError::MalformedUrl(e.to_string()))?;
            let mut reqs = normalize_at(&inner.to_string(), options, settings, fetcher, depth + 1)?;
            for r in &mut reqs {
                r.proto = proto;
                r.origin = input.to_string();
            }
            Ok(reqs)
        }

        DownloadProtocol::Ipfs | DownloadProtocol::Ipns => {
            let gateway = settings.ipfs_gateway.trim_matches(|c| c == '/' || c == ' ');
            let kind = if proto == DownloadProtocol::Ipfs {
                "ipfs"
            } else {
                "ipns"
            };
            let cid = url.host();
            // `ipfs://CID` 没有路径（或只有 "/"）。补 "/" 会产出 `<gateway>/ipfs/CID/`，
            // 公共网关对它是 404。只有真实的子路径才转发。
            let path = url.path();
            let sub = if path.is_empty() || path == "/" {
                ""
            } else if path.starts_with('/') {
                path
            } else {
                // 理论上不会发生（authority 之后的路径必以 `/` 开头），保险起见补上。
                "/"
            };
            if gateway.is_empty() || cid.is_empty() {
                return Err(NormalizeError::MalformedUrl(input.to_string()));
            }
            let target = Uri::parse(&format!("{gateway}/{kind}/{cid}{sub}"))
                .map_err(|_| NormalizeError::MalformedUrl(input.to_string()))?;
            let mut req = NormalizedRequest::new(target, proto, input);
            let last = url.last_path_component();
            if !last.is_empty() {
                req.suggested_name = Some(last);
            }
            req.options = options.clone();
            Ok(vec![req])
        }

        DownloadProtocol::Webdav | DownloadProtocol::Webdavs => {
            // 原生 HTTP 引擎直接处理内嵌在 URL 里的 Basic/Digest 凭据。
            let scheme = if proto == DownloadProtocol::Webdavs {
                "https"
            } else {
                "http"
            };
            let target = url.with_scheme(scheme);
            if target.looks_like_directory() {
                // 目录展开需要 PROPFIND Depth:1，属于引擎能力。
                return Err(NormalizeError::DirectoryListingUnavailable(
                    input.to_string(),
                ));
            }
            let mut req = NormalizedRequest::new(target, proto, input);
            req.options = options.clone();
            Ok(vec![req])
        }

        DownloadProtocol::Afp => {
            // Apple 在现代 macOS 上移除了 AFP 客户端（mount_afp / NetFS afp.bundle），
            // `NetFSMountURLSync(afp://)` 现在返回 ENOTSUP。AFP 服务端几乎总同时提供
            // SMB，而系统 curl 原生支持 SMB，因此改写而不是丢掉这个协议。
            // 原始链接保留在 `origin` 里供重试。
            let target = url.with_scheme("smb");
            let mut req = NormalizedRequest::new(target, DownloadProtocol::Smb, input);
            req.options = options.clone();
            Ok(vec![req])
        }

        DownloadProtocol::S3 => {
            let signed = s3::presign_now(&url, &settings.s3, 3600)
                .map_err(|e| NormalizeError::S3(e.to_string()))?;
            let target =
                Uri::parse(&signed).map_err(|_| NormalizeError::MalformedUrl(signed.clone()))?;
            let mut req = NormalizedRequest::new(target, proto, input);
            let last = url.last_path_component();
            if !last.is_empty() {
                req.suggested_name = Some(last);
            }
            req.options = options.clone();
            Ok(vec![req])
        }

        DownloadProtocol::Playlist => {
            let text = if url.scheme() == "file" {
                std::fs::read_to_string(url.path())
                    .map_err(|_| NormalizeError::FetchFailed(url.path().to_string()))?
            } else {
                fetcher
                    .fetch_text(&url, &http_headers(options))
                    .map_err(|e| NormalizeError::FetchFailed(e.to_string()))?
            };
            let base = if url.scheme() == "file" {
                None
            } else {
                Some(&url)
            };
            let entries = playlist::parse(&text, base);
            if entries.is_empty() {
                return Err(NormalizeError::PlaylistEmpty(input.to_string()));
            }
            expand(&entries, input, options, settings, fetcher, depth)
        }

        DownloadProtocol::Metalink => {
            // 原生展开 Metalink v3/v4：每个 `<file>` 一个任务，带优先级镜像 + 校验和，
            // 于是原生 HTTP 引擎得到多 CDN 故障转移与完整性校验（RFC 5854）。
            // 文档取不到或解析不出来（HTML 错误页、重定向到普通文件）时回退到直链透传。
            if let Some(reqs) = expand_metalink(&url, input, options, fetcher) {
                return Ok(reqs);
            }
            let mut req = NormalizedRequest::new(url, proto, input);
            req.options = options.clone();
            Ok(vec![req])
        }

        DownloadProtocol::Ftp => {
            if url.looks_like_directory() {
                return Err(NormalizeError::DirectoryListingUnavailable(
                    input.to_string(),
                ));
            }
            let mut req = NormalizedRequest::new(url, proto, input);
            req.options = options.clone();
            Ok(vec![req])
        }

        DownloadProtocol::Http | DownloadProtocol::Https => {
            // 站点适配器：把 Google Drive / MediaFire 这类「主机页面」解析成
            // 真实文件 URL + 头部 + 元数据。只对 HTTP(S) 生效（页面就是网页）；
            // 未认领的 host 原样透传，认领但解析失败则**报错**而不是排个死任务。
            if let Some(reqs) = resolve_site(&url, proto, input, options, fetcher)? {
                return Ok(reqs);
            }
            let mut req = NormalizedRequest::new(url, proto, input);
            req.options = options.clone();
            Ok(vec![req])
        }

        DownloadProtocol::Magnet => {
            // magnet 的 `dn`（display name）就是种子名。BT 引擎要等元数据解析完
            // 才知道真名，但 `dn` 通常已经在链接里 —— 先拿它当任务名，界面才
            // 不会在解析完成前一直显示 `download-<id>` 这种无意义的名字。
            let display_name = url
                .query_pairs()
                .into_iter()
                .find(|(key, _)| key.eq_ignore_ascii_case("dn"))
                .map(|(_, value)| value)
                .filter(|value| !value.trim().is_empty());
            let mut req = NormalizedRequest::new(url, proto, input);
            req.suggested_name = display_name;
            req.options = options.clone();
            Ok(vec![req])
        }

        _ => {
            // http/https 之外的 sftp/bittorrent/ed2k/hls/dash/ftps/smb/smbs/
            // nfs/scp/rsync/file/data/curl：直接透传（这些 scheme 没有「主机页面」
            // 这一说，站点适配器不适用）。
            let mut req = NormalizedRequest::new(url, proto, input);
            req.options = options.clone();
            Ok(vec![req])
        }
    }
}

/// 用站点适配器解析；没有适配器认领时返回 `Ok(None)`。
///
/// 解析结果是**短命**的（签名 / 会过期的直链），所以 `origin` 始终保留用户
/// 粘贴的原文 —— 直链失效后可以重新解析，这也是 Swift 版的做法。
fn resolve_site(
    url: &Uri,
    proto: DownloadProtocol,
    input: &str,
    options: &BTreeMap<String, String>,
    fetcher: &dyn Fetcher,
) -> Result<Option<Vec<NormalizedRequest>>, NormalizeError> {
    let headers = http_headers(options);
    let target = url.to_string();
    let Some(resolutions) = site_adapters::resolve(&SitePage(fetcher), &target, &headers)? else {
        return Ok(None);
    };
    if resolutions.is_empty() {
        // 认领了却一条都没解析出来：报错，不静默排空。
        return Err(NormalizeError::SiteAdapter(
            site_adapters::AdapterError::ParseFailed("适配器没有解析出可下载文件".into()),
        ));
    }
    let mut out = Vec::with_capacity(resolutions.len());
    for r in resolutions.into_iter().take(site_adapters::MAX_RESOLUTIONS) {
        let target = Uri::parse(&r.url).map_err(|_| NormalizeError::MalformedUrl(r.url.clone()))?;
        let mut req = NormalizedRequest::new(target, proto, input);
        // 适配器带来的头（Drive 的 Referer 之类）叠加在调用方 option 之上；
        // 同名键以适配器为准 —— 它知道该站点要什么，而用户给的 `referer`
        // 通常只是从浏览器复制时的残留。用户独有的头（Cookie/Authorization）
        // 适配器不产出，因此原样保留。
        req.options = options.clone();
        for (k, v) in r.headers {
            req.options.insert(k.to_ascii_lowercase(), v);
        }
        req.suggested_name = r.suggested_name;
        req.checksum = r.checksum;
        req.expected_size = r.size;
        out.push(req);
    }
    Ok(Some(out))
}

/// 把 [`Fetcher`] 桥接成站点适配器要的 [`site_adapters::PageFetcher`]。
///
/// 适配器把「站点明确说没有（4xx/5xx）」跟「网络不通」分开报，因此这里必须
/// 保留 [`FetchError`] 的区分，而不是把一切都压成一条字符串。
struct SitePage<'a>(&'a dyn Fetcher);

impl site_adapters::PageFetcher for SitePage<'_> {
    fn fetch(
        &self,
        url: &str,
        headers: &[(String, String)],
    ) -> Result<Vec<u8>, site_adapters::AdapterError> {
        let parsed = Uri::parse(url)
            .map_err(|e| site_adapters::AdapterError::Network(format!("{url}：{e}")))?;
        self.0.fetch_bytes(&parsed, headers).map_err(|e| match e {
            FetchError::Status(code) => {
                site_adapters::AdapterError::Upstream(format!("HTTP {code}：{url}"))
            }
            FetchError::Transport(msg) => site_adapters::AdapterError::Network(msg),
        })
    }
}

/// 把列表条目逐个归一化并汇总。
fn expand(
    entries: &[Entry],
    origin: &str,
    options: &BTreeMap<String, String>,
    settings: &Settings,
    fetcher: &dyn Fetcher,
    depth: u32,
) -> Result<Vec<NormalizedRequest>, NormalizeError> {
    let mut out = Vec::new();
    for e in entries.iter().take(MAX_ENTRIES) {
        let mut reqs = normalize_at(&e.url.to_string(), options, settings, fetcher, depth + 1)?;
        for r in &mut reqs {
            if r.suggested_name.is_none() {
                r.suggested_name = e.name.clone();
            }
        }
        out.append(&mut reqs);
    }
    if out.is_empty() {
        return Err(NormalizeError::PlaylistEmpty(origin.to_string()));
    }
    Ok(out)
}

/// 取（磁盘或网络上的）Metalink 文档并展开。
///
/// 输入不是可解析的 Metalink 时返回 `None`，让调用方回退到直链路径。
fn expand_metalink(
    url: &Uri,
    origin: &str,
    options: &BTreeMap<String, String>,
    fetcher: &dyn Fetcher,
) -> Option<Vec<NormalizedRequest>> {
    let text = if url.scheme() == "file" {
        std::fs::read_to_string(url.path()).ok()?
    } else {
        let t = fetcher.fetch_text(url, &http_headers(options)).ok()?;
        // 服务端可能把 404 HTML 页当成 200 返回；用内容标记挡掉。
        if !t.to_ascii_lowercase().contains("metalink") {
            return None;
        }
        t
    };
    let files = metalink::parse(&text);
    if files.is_empty() {
        return None;
    }
    let mut out = Vec::new();
    for f in files {
        let Some(primary) = f.urls.first() else {
            continue;
        };
        let mut req =
            NormalizedRequest::new(primary.clone(), crate::detect::detect(primary), origin);
        if !f.name.is_empty() {
            req.suggested_name = Some(f.name.clone());
        }
        req.options = options.clone();
        req.checksum = f.checksum.clone();
        req.mirrors = f.urls[1..].to_vec();
        req.piece_hashes = f.pieces.clone();
        req.piece_length = f.piece_length;
        if f.size > 0 {
            req.expected_size = Some(f.size);
        }
        out.push(req);
    }
    if out.is_empty() { None } else { Some(out) }
}

/// 把 option 转成 HTTP 头，剔除非 HTTP 的控制键。
///
/// 控制键名单在 `core::options`（唯一判定处）：`category` / `queue` / `paused`
/// 是调度参数，**不是**头 —— 此前这里只挡了 4 个键，它们会被当头发出去。
fn http_headers(options: &BTreeMap<String, String>) -> Vec<(String, String)> {
    options
        .iter()
        .filter(|(k, _)| !siphon_core::options::is_control_option(k))
        .map(|(k, v)| (k.clone(), v.clone()))
        .collect()
}

/// 从左到右展开 `{...}` 组。
///
/// 组体要么是逗号备选（`a,b,c`），要么是数字区间（`001..100`，前导零决定补零宽度）。
/// 嵌套组取笛卡尔积。结果上限 `limit`。
pub fn expand_braces(s: &str, limit: usize) -> Vec<String> {
    let Some(open) = s.find('{') else {
        return vec![s.to_string()];
    };
    let Some(close) = s[open..].find('}').map(|i| open + i) else {
        return vec![s.to_string()];
    };
    let body = &s[open + 1..close];
    let variants: Vec<String> = if let Some(range) = numeric_range(body) {
        range
    } else if body.contains(',') {
        body.split(',')
            .map(|p| p.trim().to_string())
            .filter(|p| !p.is_empty())
            .collect()
    } else {
        // 不是参数化组（例如不透明 token）—— 原样保留。
        return vec![s.to_string()];
    };

    let prefix = &s[..open];
    let suffix = &s[close + 1..];
    let mut out: Vec<String> = Vec::new();
    for v in variants {
        let candidate = format!("{prefix}{v}{suffix}");
        let remaining = limit.saturating_sub(out.len());
        if candidate.contains('{') && remaining > 0 {
            out.append(&mut expand_braces(&candidate, remaining));
        } else {
            out.push(candidate);
        }
        if out.len() >= limit {
            break;
        }
    }
    if out.is_empty() {
        vec![s.to_string()]
    } else {
        out
    }
}

/// `001..100` → `["001","002",…]`；组体不是数字区间时返回 `None`。
///
/// 方向强制升序（aria2 从低到高列区间）。
fn numeric_range(body: &str) -> Option<Vec<String>> {
    let parts: Vec<&str> = body.split("..").collect();
    if parts.len() != 2 {
        return None;
    }
    let a: i64 = parts[0].trim().parse().ok()?;
    let b: i64 = parts[1].trim().parse().ok()?;
    let width = if parts[0].starts_with('0') {
        parts[0].len()
    } else {
        0
    };
    let (lo, hi) = if a <= b { (a, b) } else { (b, a) };
    Some(
        (lo..=hi)
            .take(1000)
            .map(|n| {
                if width > 0 {
                    format!("{n:0width$}")
                } else {
                    n.to_string()
                }
            })
            .collect(),
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::RefCell;

    /// 按 URL 返回预置文本的内存 fetcher。
    struct MapFetcher(RefCell<BTreeMap<String, String>>);

    impl MapFetcher {
        fn new(pairs: &[(&str, &str)]) -> Self {
            Self(RefCell::new(
                pairs
                    .iter()
                    .map(|(k, v)| (k.to_string(), v.to_string()))
                    .collect(),
            ))
        }
    }

    impl Fetcher for MapFetcher {
        fn fetch_text(
            &self,
            url: &Uri,
            _headers: &[(String, String)],
        ) -> Result<String, FetchError> {
            self.0
                .borrow()
                .get(&url.to_string())
                .cloned()
                .ok_or(FetchError::Status(404))
        }
    }

    fn settings() -> Settings {
        Settings {
            ipfs_gateway: "https://gw.example".into(),
            s3: s3::Config {
                endpoint: "s3.amazonaws.com".into(),
                region: "us-east-1".into(),
                access_key: "AKIAIOSFODNN7EXAMPLE".into(),
                secret_key: "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY".into(),
                use_https: true,
                session_token: String::new(),
            },
        }
    }

    fn norm(raw: &str) -> Vec<NormalizedRequest> {
        normalize(raw, &BTreeMap::new(), &settings(), &NoFetcher).unwrap()
    }

    fn norm_with(raw: &str, f: &dyn Fetcher) -> Vec<NormalizedRequest> {
        normalize(raw, &BTreeMap::new(), &settings(), f).unwrap()
    }

    #[test]
    fn rejects_empty_input() {
        assert_eq!(
            normalize("   ", &BTreeMap::new(), &settings(), &NoFetcher),
            Err(NormalizeError::EmptyInput)
        );
    }

    #[test]
    fn rejects_unparseable_input() {
        assert!(matches!(
            normalize("not a url", &BTreeMap::new(), &settings(), &NoFetcher),
            Err(NormalizeError::MalformedUrl(_))
        ));
    }

    #[test]
    fn plain_http_passes_through() {
        let r = norm("https://example.com/a.zip");
        assert_eq!(r.len(), 1);
        assert_eq!(r[0].url.to_string(), "https://example.com/a.zip");
        assert_eq!(r[0].proto, DownloadProtocol::Https);
        assert_eq!(r[0].origin, "https://example.com/a.zip");
    }

    #[test]
    fn thunder_keeps_badge_and_origin() {
        let link = special_links::encode("https://example.com/movie.mp4", "thunder");
        let r = norm(&link);
        assert_eq!(r.len(), 1);
        assert_eq!(r[0].url.to_string(), "https://example.com/movie.mp4");
        assert_eq!(r[0].proto, DownloadProtocol::Thunder);
        assert_eq!(r[0].origin, link);
    }

    #[test]
    fn ipfs_and_ipns_rewrite_to_gateway() {
        assert_eq!(
            norm("ipfs://bafyCID123/path/a.bin")[0].url.to_string(),
            "https://gw.example/ipfs/bafyCID123/path/a.bin"
        );
        assert_eq!(
            norm("ipns://name.eth/a.bin")[0].url.to_string(),
            "https://gw.example/ipns/name.eth/a.bin"
        );
    }

    #[test]
    fn bare_ipfs_cid_gets_no_trailing_slash() {
        // 回归：补 "/" 会让公共网关返回 404。
        assert_eq!(
            norm("ipfs://bafyCID123")[0].url.to_string(),
            "https://gw.example/ipfs/bafyCID123"
        );
        assert_eq!(
            norm("ipfs://bafyCID123/")[0].url.to_string(),
            "https://gw.example/ipfs/bafyCID123"
        );
        assert_eq!(
            norm("ipns://name.eth")[0].url.to_string(),
            "https://gw.example/ipns/name.eth"
        );
    }

    #[test]
    fn windows_file_urls_are_normalised_before_parsing() {
        // 反斜杠路径里没有 `/`，整段会被当成 authority → 端口解析失败。
        let r = norm("file://C:\\Users\\runner\\payload.bin");
        assert_eq!(r[0].proto, DownloadProtocol::File);
        assert_eq!(r[0].url.scheme(), "file");
        assert_eq!(r[0].url.last_path_component(), "payload.bin");

        // 已经是正斜杠的形态不动。
        assert_eq!(windows_file_url("file:///C:/Users/x"), None);
        // 非 file: 不碰。
        assert_eq!(windows_file_url("https://e.com/a\\b"), None);
        // UNC 不猜：保持原样，让上层如实报错而不是把文件写到别处。
        assert_eq!(windows_file_url("file://\\\\server\\share\\x"), None);
    }

    #[test]
    fn magnet_display_name_becomes_the_task_name() {
        // BT 引擎要等元数据解析完才知道真名，但 `dn` 往往已在链接里：
        // 先拿它当任务名，界面才不会一直显示 `download-<id>`。
        let r = norm("magnet:?xt=urn:btih:ABCD&dn=debian-13.8.0-amd64-netinst.iso");
        assert_eq!(r[0].proto, DownloadProtocol::Magnet);
        assert_eq!(
            r[0].suggested_name.as_deref(),
            Some("debian-13.8.0-amd64-netinst.iso")
        );
    }

    #[test]
    fn magnet_display_name_is_percent_decoded_and_blank_is_ignored() {
        let r = norm("magnet:?xt=urn:btih:ABCD&dn=My%20Movie%20%282024%29.mkv");
        assert_eq!(r[0].suggested_name.as_deref(), Some("My Movie (2024).mkv"));

        // 空的 `dn` 不算名字：留空让上层退回占位名，而不是把任务叫成空串。
        let r = norm("magnet:?xt=urn:btih:ABCD&dn=%20%20");
        assert_eq!(r[0].suggested_name, None);

        // 完全没有 `dn` 时同样不编一个名字出来。
        let r = norm("magnet:?xt=urn:btih:ABCD");
        assert_eq!(r[0].suggested_name, None);
    }

    #[test]
    fn webdav_rewrites_scheme_and_keeps_credentials() {
        let r = norm("webdavs://alice:secret@dav.example/remote/a.zip");
        assert_eq!(r[0].url.scheme(), "https");
        assert_eq!(r[0].proto, DownloadProtocol::Webdavs);
        assert!(r[0].url.to_string().contains("alice:secret@"));
    }

    #[test]
    fn webdav_directory_reports_listing_unavailable() {
        assert!(matches!(
            normalize("webdav://h/dir/", &BTreeMap::new(), &settings(), &NoFetcher),
            Err(NormalizeError::DirectoryListingUnavailable(_))
        ));
    }

    #[test]
    fn afp_rewrites_to_smb() {
        let r = norm("afp://host/share/a.zip");
        assert_eq!(r[0].proto, DownloadProtocol::Smb);
        assert_eq!(r[0].url.to_string(), "smb://host/share/a.zip");
        assert_eq!(r[0].origin, "afp://host/share/a.zip", "原链接保留供重试");
    }

    #[test]
    fn s3_produces_signed_url() {
        let r = norm("s3://examplebucket/test.txt");
        assert_eq!(r[0].proto, DownloadProtocol::S3);
        assert!(r[0].url.to_string().contains("X-Amz-Signature="));
        assert_eq!(r[0].suggested_name.as_deref(), Some("test.txt"));
    }

    #[test]
    fn s3_without_credentials_reports_error() {
        let mut s = settings();
        s.s3 = s3::Config::default();
        assert!(matches!(
            normalize("s3://b/k", &BTreeMap::new(), &s, &NoFetcher),
            Err(NormalizeError::S3(_))
        ));
    }

    #[test]
    fn data_uri_passes_through_even_with_newlines() {
        let r = norm("data:text/plain,hello");
        assert_eq!(r[0].proto, DownloadProtocol::Data);
    }

    #[test]
    fn multiline_paste_expands() {
        let r = norm("https://a.example/1.bin\nhttps://a.example/2.bin\n");
        assert_eq!(r.len(), 2);
    }

    #[test]
    fn multiline_without_urls_is_an_error() {
        assert!(matches!(
            normalize(
                "just\nsome\ntext",
                &BTreeMap::new(),
                &settings(),
                &NoFetcher
            ),
            Err(NormalizeError::PlaylistEmpty(_))
        ));
    }

    #[test]
    fn remote_playlist_is_fetched_and_expanded() {
        let f = MapFetcher::new(&[(
            "https://a.example/list.m3u",
            "#EXTM3U\nhttps://a.example/1.bin\nhttps://a.example/2.bin\n",
        )]);
        let r = norm_with("https://a.example/list.m3u", &f);
        assert_eq!(r.len(), 2);
        assert_eq!(r[0].url.to_string(), "https://a.example/1.bin");
    }

    #[test]
    fn remote_playlist_fetch_failure_is_reported() {
        assert!(matches!(
            normalize(
                "https://a.example/list.m3u",
                &BTreeMap::new(),
                &settings(),
                &NoFetcher
            ),
            Err(NormalizeError::FetchFailed(_))
        ));
    }

    #[test]
    fn metalink_expands_into_mirrors_and_checksum() {
        let doc = r#"<metalink xmlns="urn:ietf:params:xml:ns:metalink">
  <file name="debian.iso">
    <size>100</size>
    <hash type="sha-256">0011223344556677889900aabbccddeeff0011223344556677889900aabbccdd</hash>
    <url priority="2">https://b.example/debian.iso</url>
    <url priority="1">https://a.example/debian.iso</url>
  </file>
</metalink>"#;
        let f = MapFetcher::new(&[("https://h/a.meta4", doc)]);
        let r = norm_with("https://h/a.meta4", &f);
        assert_eq!(r.len(), 1);
        assert_eq!(r[0].url.to_string(), "https://a.example/debian.iso");
        assert_eq!(r[0].mirrors.len(), 1);
        assert_eq!(r[0].mirrors[0].to_string(), "https://b.example/debian.iso");
        assert!(r[0].checksum.as_deref().unwrap().starts_with("sha256:"));
        assert_eq!(r[0].expected_size, Some(100));
        assert_eq!(r[0].suggested_name.as_deref(), Some("debian.iso"));
    }

    #[test]
    fn metalink_html_error_page_falls_back_to_passthrough() {
        let f = MapFetcher::new(&[("https://h/a.meta4", "<html>404 not found</html>")]);
        let r = norm_with("https://h/a.meta4", &f);
        assert_eq!(r.len(), 1);
        assert_eq!(r[0].url.to_string(), "https://h/a.meta4");
        assert_eq!(r[0].proto, DownloadProtocol::Metalink);
    }

    #[test]
    fn brace_expansion_vectors() {
        // 逐条取自 macos/Tests/ProtocolTests/main.swift §8b。
        assert_eq!(
            expand_braces("http://h/img_{001..004}.jpg", 1000),
            vec![
                "http://h/img_001.jpg",
                "http://h/img_002.jpg",
                "http://h/img_003.jpg",
                "http://h/img_004.jpg"
            ]
        );
        assert_eq!(
            expand_braces("http://h/{a,b,c}.zip", 1000),
            vec!["http://h/a.zip", "http://h/b.zip", "http://h/c.zip"]
        );
        assert_eq!(
            expand_braces("http://h/{7..9}.bin", 1000),
            vec!["http://h/7.bin", "http://h/8.bin", "http://h/9.bin"]
        );
        assert_eq!(
            expand_braces("http://h/{10..8}.bin", 1000),
            vec!["http://h/8.bin", "http://h/9.bin", "http://h/10.bin"]
        );
        assert_eq!(
            expand_braces("http://h/x{1..2}_y{a,b}.bin", 1000),
            vec![
                "http://h/x1_ya.bin",
                "http://h/x1_yb.bin",
                "http://h/x2_ya.bin",
                "http://h/x2_yb.bin"
            ]
        );
        assert_eq!(expand_braces("http://h/{x..y}.bin", 1000).len(), 1);
        assert_eq!(
            expand_braces("http://h/file{1..5000}.bin", 1000).len(),
            1000
        );
    }

    #[test]
    fn normalize_expands_braces() {
        let r = norm("http://a.example/img_{001..003}.jpg");
        assert_eq!(r.len(), 3);
        assert_eq!(r[1].url.to_string(), "http://a.example/img_002.jpg");
    }

    #[test]
    fn single_variant_brace_group_passes_through() {
        // 只有一个变体时不展开，直接当普通 URL 处理。
        let r = norm("http://h/{x..y}.bin");
        assert_eq!(r.len(), 1);
        assert_eq!(r[0].url.to_string(), "http://h/{x..y}.bin");
    }

    #[test]
    fn nesting_depth_is_capped() {
        // 播放列表指向播放列表，第四层必须被拒绝。
        let f = MapFetcher::new(&[
            ("https://h/l1.m3u", "https://h/l2.m3u\n"),
            ("https://h/l2.m3u", "https://h/l3.m3u\n"),
            ("https://h/l3.m3u", "https://h/l4.m3u\n"),
        ]);
        assert!(matches!(
            normalize("https://h/l1.m3u", &BTreeMap::new(), &settings(), &f),
            Err(NormalizeError::PlaylistEmpty(_))
        ));
    }

    #[test]
    fn options_are_carried_and_control_keys_never_become_headers() {
        let mut opts = BTreeMap::new();
        opts.insert("User-Agent".to_string(), "Siphon/1.0".to_string());
        opts.insert("dir".to_string(), "/tmp".to_string());
        opts.insert("out".to_string(), "a.bin".to_string());
        let r = normalize("https://h/a.bin", &opts, &settings(), &NoFetcher).unwrap();
        assert_eq!(r[0].options.get("User-Agent").unwrap(), "Siphon/1.0");
        let headers = http_headers(&opts);
        assert_eq!(headers.len(), 1);
        assert_eq!(headers[0].0, "User-Agent");
    }

    #[test]
    fn playlist_names_fill_missing_suggested_names() {
        let f = MapFetcher::new(&[(
            "https://a.example/list.m3u",
            "#EXTINF:1,Track One\nhttps://a.example/1.mp3\n",
        )]);
        let r = norm_with("https://a.example/list.m3u", &f);
        assert_eq!(r[0].suggested_name.as_deref(), Some("Track One"));
    }

    // ------------------------------------------------ 站点适配器（预解析阶段）

    const DRIVE_PAGE: &str = r#"<html><head>
        <title>quarterly-report.pdf - Google Drive</title>
        <meta property="og:title" content="quarterly-report.pdf">
        </head><body><form><input name="confirm" value="v2"></form></body></html>"#;

    fn drive() -> &'static str {
        "https://drive.google.com/file/d/1AbCdEfGh/view"
    }

    #[test]
    fn site_adapter_resolves_page_into_direct_url_with_metadata() {
        let f = MapFetcher::new(&[(drive(), DRIVE_PAGE)]);
        let r = norm_with(drive(), &f);
        assert_eq!(r.len(), 1);
        assert_eq!(
            r[0].url.to_string(),
            "https://drive.usercontent.google.com/download?id=1AbCdEfGh&export=download&confirm=v2"
        );
        assert_eq!(r[0].suggested_name.as_deref(), Some("quarterly-report.pdf"));
        // 适配器带来的 Referer 走 option 通道（小写键，与 aria2 兼容层一致）。
        assert_eq!(
            r[0].options.get("referer").map(String::as_str),
            Some("https://drive.google.com/")
        );
        // 原始链接保留在 origin：直链会过期，重试时要用它重新解析。
        assert_eq!(r[0].origin, drive());
        assert_eq!(r[0].proto, DownloadProtocol::Https);
    }

    #[test]
    fn site_adapter_headers_override_user_headers_for_the_same_key() {
        let mut opts = BTreeMap::new();
        opts.insert("referer".to_string(), "https://stale.example/".to_string());
        opts.insert("cookie".to_string(), "sid=abc".to_string());
        let f = MapFetcher::new(&[(drive(), DRIVE_PAGE)]);
        let r = normalize(drive(), &opts, &settings(), &f).unwrap();
        // 站点知道该要什么：同名键以适配器为准，其余用户 option 原样保留。
        assert_eq!(
            r[0].options.get("referer").map(String::as_str),
            Some("https://drive.google.com/")
        );
        assert_eq!(
            r[0].options.get("cookie").map(String::as_str),
            Some("sid=abc")
        );
    }

    #[test]
    fn claimed_site_failure_is_reported_instead_of_enqueued() {
        // mediafire 页面里没有任何下载链接（文件被删 / 需要登录）。
        let f = MapFetcher::new(&[(
            "https://www.mediafire.com/file/abc/report.pdf/file",
            "<html><title>report.pdf | MediaFire</title></html>",
        )]);
        let err = normalize(
            "https://www.mediafire.com/file/abc/report.pdf/file",
            &BTreeMap::new(),
            &settings(),
            &f,
        )
        .unwrap_err();
        let text = err.to_string();
        assert!(matches!(err, NormalizeError::SiteAdapter(_)), "{text}");
        assert!(text.contains("下载链接"), "{text}");
    }

    #[test]
    fn site_adapter_keeps_status_and_transport_failures_apart() {
        struct Failing(FetchError);
        impl Fetcher for Failing {
            fn fetch_text(
                &self,
                _url: &Uri,
                _headers: &[(String, String)],
            ) -> Result<String, FetchError> {
                Err(self.0.clone())
            }
        }

        // 站点明确回 404：适配器报「站点返回错误」，文案里带状态码。
        let err = normalize(
            drive(),
            &BTreeMap::new(),
            &settings(),
            &Failing(FetchError::Status(404)),
        )
        .unwrap_err();
        match err {
            NormalizeError::SiteAdapter(site_adapters::AdapterError::Upstream(msg)) => {
                assert!(msg.contains("404"), "{msg}");
            }
            other => panic!("期望 Upstream，实际 {other:?}"),
        }

        // 网络不通：报传输错误，不伪装成「文件没了」。
        let err = normalize(
            drive(),
            &BTreeMap::new(),
            &settings(),
            &Failing(FetchError::Transport("连接被重置".into())),
        )
        .unwrap_err();
        assert!(
            matches!(
                err,
                NormalizeError::SiteAdapter(site_adapters::AdapterError::Network(_))
            ),
            "{err:?}"
        );
    }

    #[test]
    fn unclaimed_host_passes_through_without_touching_the_fetcher() {
        // NoFetcher 恒失败：能跑通就说明没有为未认领的 host 发请求。
        let r = norm("https://example.com/a.zip");
        assert_eq!(r[0].url.to_string(), "https://example.com/a.zip");
        assert!(r[0].options.is_empty());
    }

    #[test]
    fn direct_site_link_passes_through_without_touching_the_fetcher() {
        // 已是直链：不再抓页面（否则等于把整个文件读进内存）。
        let r = norm("https://download1234.mediafire.com/x/y/report.pdf");
        assert_eq!(
            r[0].url.to_string(),
            "https://download1234.mediafire.com/x/y/report.pdf"
        );
    }

    #[test]
    fn site_adapters_also_apply_to_playlist_entries() {
        let f = MapFetcher::new(&[
            (
                "https://a.example/list.m3u",
                "#EXTINF:1,Track\nhttps://drive.google.com/file/d/1AbCdEfGh/view\n",
            ),
            (drive(), DRIVE_PAGE),
        ]);
        let r = norm_with("https://a.example/list.m3u", &f);
        assert_eq!(
            r[0].url.to_string(),
            "https://drive.usercontent.google.com/download?id=1AbCdEfGh&export=download&confirm=v2"
        );
        // 列表里的标题不覆盖适配器解析出的文件名。
        assert_eq!(r[0].suggested_name.as_deref(), Some("quarterly-report.pdf"));
    }
}
