//! Siphon 协议层。
//!
//! 移植自 `macos/Sources/Siphon/Protocols/`（URI 归一化、专用链、播放列表、
//! Metalink、S3 SigV4、NetRC、Content-Disposition）与 `Models/Protocols.swift`
//! （协议探测与 scheme 表）。
//!
//! 本 crate **全部是纯逻辑**：不发起网络请求、不读系统时钟（时间由调用方传入）。
//! 唯一的 I/O 抽象是 [`normalizer::Fetcher`]，由上层实现。这让协议判定 ——
//! 本项目最容易出错、也最需要回归保护的部分 —— 可以完全离线、确定性地测试。
//!
//! # 依赖策略：零「方便」依赖
//!
//! 下列功能都手写而非引入 crate，理由是体积（`docs/DEVELOPMENT.md` §4）：
//!
//! | 功能 | 手写模块 | 被排除的 crate |
//! |---|---|---|
//! | URI 解析 / 相对解析 | [`uri`] | `url`（拖进 idna + ICU） |
//! | base64 | [`base64`] | `base64` |
//! | 百分号编解码 | [`percent`] | `percent-encoding` |
//! | XML 扫描（Metalink） | [`metalink`] | `quick-xml` / `roxmltree` |
//! | HMAC-SHA256 | [`s3`] | `hmac` |
//! | 日期换算 | [`s3::timestamps`] | `chrono` / `time` |
//! | 属性扫描（播放列表） | [`playlist`] | `regex` |
//!
//! 每处手写都配了对照官方向量或 Swift 版向量的测试，替代「依赖可信」这一前提。
//!
//! # 与 Swift 版的实质差异
//!
//! 1. **I/O 抽象化**（[`normalizer::Fetcher`]）—— 使 `normalize` 从 `async` 变为同步可测。
//! 2. **目录展开不在本层** —— WebDAV PROPFIND / FTP MLSD 是引擎能力，
//!    目录 URL 返回 [`normalizer::NormalizeError::DirectoryListingUnavailable`]。
//! 3. **站点适配器已移植并接入归一化** —— 见 [`site_adapters`]；`http`/`https`
//!    输入若被适配器认领，会被解析成直链 + 头部 + 元数据，再进入
//!    [`normalizer::normalize`] 的产出。
//! 4. **自有 scheme 改为 `siphon-rust`** —— 见 [`detect::REGISTERED`]。

pub mod aes;
pub mod base64;
pub mod cn_l;
pub mod content_disposition;
pub mod credential_scope;
pub mod debrid;
pub mod detect;
pub mod github_mirror;
pub mod inflate;
pub mod listing;
pub mod metalink;
pub mod netrc;
pub mod normalizer;
pub mod pac;
pub mod per_host;
pub mod percent;
pub mod playlist;
pub mod proxy;
pub mod remote_filename;
pub mod remote_zip;
pub mod s3;
pub mod site_adapters;
pub mod site_rules;
pub mod special_links;
pub mod uri;

pub use detect::{REGISTERED, detect, is_known_scheme};
pub use github_mirror::{Mirror, MirrorKind, candidates as github_mirror_candidates};
pub use listing::{ListingEntry, child_url, looks_like_directory};
pub use metalink::MetalinkFile;
pub use normalizer::{
    FetchError, Fetcher, NoFetcher, NormalizeError, NormalizedRequest, Settings, expand_braces,
    normalize,
};
pub use playlist::Entry;
pub use proxy::{
    ManualProxy, ProxyKind, ProxyRoute, ProxySettings, bypassed, is_loopback,
    process_environment as proxy_environment,
};
pub use special_links::SpecialLinkError;
pub use uri::{Uri, UriError};

/// 本 crate 覆盖的 scheme 总数（不含自有 scheme）。
pub const KNOWN_SCHEME_COUNT: usize = 36;
