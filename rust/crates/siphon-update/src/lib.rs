//! Siphon 自更新。
//!
//! 与 Swift 版 `UpdateChecker` 同一套语义，拆成可独立验证的层：
//!
//! | 模块 | 职责 | 是否碰网络/磁盘 |
//! |------|------|----------------|
//! | [`version`] | 版本比较、tag 归一 | 否 |
//! | [`source`] | 源地址策略、feed/GitHub/Atom/资产解析 | 否 |
//! | [`signature`] | Ed25519 验签 | 否 |
//! | [`digest`] | SHA-256 | 只读文件 |
//! | [`bundle`] | `.app` 识别、解包、代码签名校验 | 是 |
//! | [`install`] | 暂存、替换 helper、启动清理 | 是 |
//! | [`config`] | 更新源偏好（跨 GUI/CLI 共享） | 是 |
//! | [`checker`] | 上面各层的编排 | 是 |
//!
//! # 信任链
//!
//! 1. **传输**：只接受 HTTPS 公网地址（[`source::trusted_url`]）。
//! 2. **完整性**：更新源必须给出 SHA-256，下载后按落盘字节重算比对。
//! 3. **来源**：自定义源必须带 Ed25519 签名，用内置公钥验（[`signature`]）；
//!    GitHub 来源由资产摘要 + 包校验背书。
//! 4. **替换对象**：暂存包必须仍是同一个 bundle id / 可执行名，`codesign
//!    --verify --deep --strict` 通过，且签名身份与当前应用一致。
//!
//! 任何一层不通过都**停在原地**，已安装的应用不被改动 —— 替换只发生在全部
//! 检查之后，且由外部 helper 在本进程退出后执行（见 [`install`]）。
//!
//! # 用法
//!
//! ```no_run
//! use siphon_update::{CheckOutcome, Checker, Config};
//!
//! let mut checker = Checker::new(Config::detect(std::path::PathBuf::from("/tmp/data")));
//! match checker.check() {
//!     CheckOutcome::Available(info) => println!("有新版 {}", info.version),
//!     other => println!("{}", other.message()),
//! }
//! ```

pub mod bundle;
pub mod checker;
pub mod config;
pub mod digest;
pub mod http;
pub mod install;
pub mod signature;
pub mod source;
pub mod version;

pub use bundle::{BundleError, BundleFacts, current_version, running_bundle};
pub use checker::{
    CheckOutcome, Checker, InstallError, InstallOutcome, Progress, Stage, StagedArtifact,
    package_digest, staged_identity,
};
pub use config::{Config, Preferences, SourceChoice, preferences_path};
pub use http::HttpError;
pub use install::{cleanup_stale, installer_log, staging_dir};
pub use signature::Verdict;
pub use source::{Origin, TrustedUrl, UpdateInfo, trusted_url};
pub use version::is_newer;

/// 按运行环境构造 checker（版本、bundle 路径、内置公钥都自动探测）。
pub fn detect(data_dir: impl Into<std::path::PathBuf>) -> Checker {
    Checker::new(Config::detect(data_dir.into()))
}
