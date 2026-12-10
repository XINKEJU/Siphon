//! 令牌的带外读取与失效缓存。
//!
//! 令牌只从 0600 文件（或显式环境变量）读取，**绝不**经回环 HTTP 获取：
//! `/ping` 是无鉴权探针，任何本地进程都能请求它，若在那里返回令牌就等于
//! 交出整个控制面。401 时网关失效缓存并重读一次，因此设置里旋转令牌无需
//! 重启浏览器。

use std::env;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::Mutex;

use siphon_core::local_auth;

/// 显式覆盖令牌（测试与手工启动用）。
pub const TOKEN_ENV: &str = "SIPHON_LOCAL_API_TOKEN";
/// 覆盖令牌文件所在的支持目录（测试用）。
pub const SUPPORT_DIR_ENV: &str = "SIPHON_SUPPORT_DIR";

#[derive(Debug, Clone)]
pub struct TokenSource {
    env_override: Option<String>,
    file: PathBuf,
}

impl TokenSource {
    pub fn from_env() -> Self {
        let root = env::var_os(SUPPORT_DIR_ENV)
            .map(PathBuf::from)
            .unwrap_or_else(default_support_dir);
        Self {
            env_override: env::var(TOKEN_ENV).ok().filter(|s| !s.is_empty()),
            file: root.join(local_auth::DEFAULT_FILE_NAME),
        }
    }

    pub fn new(root: impl Into<PathBuf>) -> Self {
        Self {
            env_override: None,
            file: root.into().join(local_auth::DEFAULT_FILE_NAME),
        }
    }

    pub fn file(&self) -> &Path {
        &self.file
    }

    pub fn read(&self) -> Option<String> {
        if let Some(token) = &self.env_override {
            return Some(token.clone());
        }
        read_bootstrap_file(&self.file)
    }
}

/// 读取 0600 令牌文件。拒绝符号链接、目录、群/其他可读文件与空内容。
pub fn read_bootstrap_file(path: &Path) -> Option<String> {
    // 必须用 symlink_metadata：metadata 会跟随链接，被 planted symlink 指到
    // 任意可读文件的风险正是这里要防的。
    let meta = fs::symlink_metadata(path).ok()?;
    if !meta.file_type().is_file() {
        return None;
    }
    #[cfg(unix)]
    {
        use std::os::unix::fs::MetadataExt;
        if !local_auth::is_owner_only(meta.mode()) {
            return None;
        }
    }
    let raw = fs::read_to_string(path).ok()?;
    local_auth::normalize_stored(&raw).map(str::to_owned)
}

/// Rust 版支持目录：与 Swift 版 `Siphon` 错位，避免同机共存时互相读到令牌。
pub fn default_support_dir() -> PathBuf {
    #[cfg(target_os = "macos")]
    {
        home_dir()
            .map(|h| h.join("Library/Application Support/SiphonRust"))
            .unwrap_or_else(|| PathBuf::from("/tmp/SiphonRust"))
    }
    #[cfg(target_os = "windows")]
    {
        env::var_os("APPDATA")
            .map(PathBuf::from)
            .or_else(|| home_dir().map(|h| h.join("AppData/Roaming")))
            .map(|p| p.join("SiphonRust"))
            .unwrap_or_else(|| PathBuf::from("SiphonRust"))
    }
    #[cfg(not(any(target_os = "macos", target_os = "windows")))]
    {
        env::var_os("XDG_DATA_HOME")
            .map(PathBuf::from)
            .or_else(|| home_dir().map(|h| h.join(".local/share")))
            .map(|p| p.join("SiphonRust"))
            .unwrap_or_else(|| PathBuf::from("SiphonRust"))
    }
}

fn home_dir() -> Option<PathBuf> {
    #[cfg(windows)]
    let raw = env::var_os("USERPROFILE").or_else(|| env::var_os("HOME"));
    #[cfg(not(windows))]
    let raw = env::var_os("HOME");
    raw.map(PathBuf::from)
}

#[derive(Debug)]
pub struct TokenCache {
    source: TokenSource,
    cached: Mutex<Option<String>>,
}

impl TokenCache {
    pub fn new(source: TokenSource) -> Self {
        Self {
            source,
            cached: Mutex::new(None),
        }
    }

    /// 返回当前令牌；首次调用时读盘并缓存。环境变量始终优先生效。
    pub fn current(&self) -> Option<String> {
        let mut guard = self.cached.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(token) = guard.as_ref() {
            return Some(token.clone());
        }
        let token = self.source.read()?;
        *guard = Some(token.clone());
        Some(token)
    }

    pub fn invalidate(&self) {
        let mut guard = self.cached.lock().unwrap_or_else(|e| e.into_inner());
        *guard = None;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rejects_loose_permissions_and_symlinks() {
        let dir = tempfile::tempdir().unwrap();
        let loose = dir.path().join("loose");
        fs::write(&loose, "token").unwrap();
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            fs::set_permissions(&loose, fs::Permissions::from_mode(0o644)).unwrap();
            assert_eq!(read_bootstrap_file(&loose), None);
            fs::set_permissions(&loose, fs::Permissions::from_mode(0o600)).unwrap();
            assert_eq!(read_bootstrap_file(&loose).as_deref(), Some("token"));

            let link = dir.path().join("link");
            std::os::unix::fs::symlink(&loose, &link).unwrap();
            assert_eq!(read_bootstrap_file(&link), None);
        }
        #[cfg(not(unix))]
        assert_eq!(read_bootstrap_file(&loose).as_deref(), Some("token"));
    }

    #[test]
    fn trims_whitespace_and_rejects_empty() {
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join(local_auth::DEFAULT_FILE_NAME);
        fs::write(&file, "  tok \n").unwrap();
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            fs::set_permissions(&file, fs::Permissions::from_mode(0o600)).unwrap();
        }
        let source = TokenSource::new(dir.path());
        assert_eq!(source.read().as_deref(), Some("tok"));

        fs::write(&file, "  \n").unwrap();
        assert_eq!(source.read(), None);
    }

    #[test]
    fn cache_reloads_after_invalidation() {
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join(local_auth::DEFAULT_FILE_NAME);
        fs::write(&file, "old").unwrap();
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            fs::set_permissions(&file, fs::Permissions::from_mode(0o600)).unwrap();
        }
        let cache = TokenCache::new(TokenSource::new(dir.path()));
        assert_eq!(cache.current().as_deref(), Some("old"));
        fs::write(&file, "new").unwrap();
        assert_eq!(cache.current().as_deref(), Some("old"));
        cache.invalidate();
        assert_eq!(cache.current().as_deref(), Some("new"));
    }
}
