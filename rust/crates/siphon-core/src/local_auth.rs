//! 回环控制面（REST / MCP）的 Bearer 令牌。
//!
//! 移植自 `macos/Sources/Siphon/Managers/LocalAuthToken.swift` 与
//! `macos/Sources/SiphonBridge/LocalAuthBootstrap.swift` 的**纯逻辑部分**。
//!
//! 为什么需要令牌：只绑回环只能挡住远端主机，任何网页都能对 `127.0.0.1`
//! 发跨域 POST（「简单请求」不需要预检），旧的 `Access-Control-Allow-Origin: *`
//! 还让页面能把任务列表读回去 —— 包括内嵌凭据的任务 URL。每安装一份令牌同时
//! 堵住两条路：页面无法在不触发预检的情况下附加 `Authorization`，也无法在没有
//! CORS 授权的情况下读响应。
//!
//! 令牌**绝不经回环 socket 传输**：应用把它写进 0600 文件（0700 目录），
//! Native Messaging 网关从文件读。

use std::io::Write;
use std::path::Path;

/// 默认的 bootstrap 文件名。
pub const DEFAULT_FILE_NAME: &str = "local-api-token";

/// 读取 0600 令牌文件。拒绝符号链接、目录、群/其他可读文件与空内容。
///
/// 与 Native Messaging 网关的读取规则同源：两处各写一份必然漂移，
/// 而这条规则一旦放松就是把令牌交给同机其他用户。
pub fn read_token_file(path: &Path) -> Option<String> {
    // 必须用 symlink_metadata：metadata 会跟随链接，被 planted symlink 指到
    // 任意可读文件的风险正是这里要防的。
    let meta = std::fs::symlink_metadata(path).ok()?;
    if !meta.file_type().is_file() {
        return None;
    }
    #[cfg(unix)]
    {
        use std::os::unix::fs::MetadataExt;
        if !is_owner_only(meta.mode()) {
            return None;
        }
    }
    let raw = std::fs::read_to_string(path).ok()?;
    normalize_stored(&raw).map(str::to_owned)
}

/// 以 0600 写入令牌文件。目录权限由调用方保证 0700。
///
/// 拒绝覆盖符号链接：否则本地攻击者可以先放一个链接，让应用把令牌写进
/// 不该写的位置。
pub fn write_token_file(path: &Path, token: &str) -> std::io::Result<()> {
    if let Ok(meta) = std::fs::symlink_metadata(path)
        && meta.file_type().is_symlink()
    {
        return Err(std::io::Error::new(
            std::io::ErrorKind::InvalidInput,
            "令牌文件是符号链接，拒绝覆盖",
        ));
    }
    let mut options = std::fs::OpenOptions::new();
    options.write(true).create(true).truncate(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.mode(0o600);
    }
    let mut file = options.open(path)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(path, std::fs::Permissions::from_mode(0o600))?;
    }
    file.write_all(token.as_bytes())?;
    file.write_all(b"\n")?;
    file.sync_all()
}

/// bootstrap 文件名的合法性检查。
///
/// 调用方提供的名字必须是**裸文件名**：不含分隔符、不含 `..`、不是 `.`。
/// 违反时返回 `false` —— Swift 版用 `precondition` 直接崩，这里返回布尔让
/// 调用方决定（服务层不应因一个配置错误而 panic）。
pub fn is_safe_file_name(name: &str) -> bool {
    !name.is_empty()
        && !name.contains('/')
        && !name.contains('\\')
        && !name.contains("..")
        && name != "."
}

/// 与长度无关的常量时间比较，避免响应时序泄露秘密。
///
/// 与 Swift `Keychain.constantTimeEqual` 逐字节等价：长度差也参与异或，
/// 因此不会在第一个不同字节处提前返回。
pub fn constant_time_eq(a: &str, b: &str) -> bool {
    let x = a.as_bytes();
    let y = b.as_bytes();
    let mut diff = x.len() ^ y.len();
    for i in 0..x.len().max(y.len()) {
        let l = x.get(i).copied().unwrap_or(0);
        let r = y.get(i).copied().unwrap_or(0);
        diff |= usize::from(l ^ r);
    }
    diff == 0
}

/// 从 `Authorization` 头里取出候选令牌，同时接受裸令牌。
pub fn presented_token(header: &str) -> &str {
    header.strip_prefix("Bearer ").unwrap_or(header)
}

/// 校验一个呈现的令牌。`None` 或空串一律拒绝。
pub fn verify(presented: Option<&str>, current: &str) -> bool {
    let Some(presented) = presented else {
        return false;
    };
    if presented.is_empty() {
        return false;
    }
    constant_time_eq(presented_token(presented), current)
}

/// 读回 bootstrap 文件时是否接受该权限位。
///
/// 群/其他可访问（`mode & 0o077 != 0`）一律拒绝：令牌文件必须是仅属主可读写。
pub const fn is_owner_only(mode: u32) -> bool {
    mode & 0o077 == 0
}

/// 读回的内容是否是可用令牌：去空白后非空。
pub fn normalize_stored(raw: &str) -> Option<&str> {
    let trimmed = raw.trim();
    (!trimmed.is_empty()).then_some(trimmed)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn constant_time_eq_matches_and_rejects() {
        assert!(constant_time_eq("abc", "abc"));
        assert!(constant_time_eq("", ""));
        assert!(!constant_time_eq("abc", "abd"));
        assert!(!constant_time_eq("abc", "ab"));
        assert!(!constant_time_eq("ab", "abc"));
        assert!(!constant_time_eq("abc", ""));
        // 长度相同但内容不同。
        assert!(!constant_time_eq("token-a", "token-b"));
    }

    #[test]
    fn accepts_bearer_and_bare_token() {
        assert!(verify(Some("Bearer s3cret"), "s3cret"));
        assert!(verify(Some("s3cret"), "s3cret"));
        assert!(!verify(Some("Bearer wrong"), "s3cret"));
        assert!(!verify(Some("Bearer "), "s3cret"));
        assert!(!verify(Some(""), "s3cret"));
        assert!(!verify(None, "s3cret"));
        // 前缀大小写敏感：只认 `Bearer `（与 Swift 版一致）。
        assert!(!verify(Some("bearer s3cret"), "s3cret"));
    }

    #[test]
    fn file_name_safety() {
        assert!(is_safe_file_name(DEFAULT_FILE_NAME));
        assert!(is_safe_file_name("aria2-rpc-secret"));
        assert!(!is_safe_file_name(""));
        assert!(!is_safe_file_name("."));
        assert!(!is_safe_file_name(".."));
        assert!(!is_safe_file_name("a/b"));
        assert!(!is_safe_file_name("a\\b"));
        assert!(!is_safe_file_name("..hidden"));
        assert!(!is_safe_file_name("../escape"));
    }

    #[test]
    fn permission_and_content_guards() {
        assert!(is_owner_only(0o600));
        assert!(is_owner_only(0o400));
        assert!(is_owner_only(0o700));
        assert!(!is_owner_only(0o640));
        assert!(!is_owner_only(0o644));
        assert!(!is_owner_only(0o601));

        assert_eq!(normalize_stored("  tok \n"), Some("tok"));
        assert_eq!(normalize_stored("   "), None);
        assert_eq!(normalize_stored(""), None);
    }
}
