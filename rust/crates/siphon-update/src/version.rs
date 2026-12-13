//! 版本比较：纯函数，独立于网络与文件系统。
//!
//! 语义与 Swift 版 `UpdateChecker.isNewer` 逐条对齐：按 `.` 切分，逐段比较；
//! 两边段数不等时缺的段按 `"0"` 补齐；**两边都能解析成整数**时按数值比，
//! 否则按字符串比（所以 `1.0.0-beta` 与 `1.0.0` 的先后由字典序决定，
//! 而不是假装懂预发布语义）。

/// `candidate` 是否严格新于 `current`。
///
/// 相等返回 `false`（包括 `1.2` 与 `1.2.0`）：调用方只在「真的有新版本」时
/// 才显示安装入口，不该因为补零差异而提示升级。
pub fn is_newer(candidate: &str, current: &str) -> bool {
    let candidate: Vec<&str> = candidate.trim().split('.').collect();
    let current: Vec<&str> = current.trim().split('.').collect();
    let width = candidate.len().max(current.len());
    for i in 0..width {
        let a = candidate.get(i).copied().unwrap_or("0");
        let b = current.get(i).copied().unwrap_or("0");
        match (a.parse::<i64>(), b.parse::<i64>()) {
            (Ok(na), Ok(nb)) => {
                if na != nb {
                    return na > nb;
                }
            }
            _ => {
                if a != b {
                    return a > b;
                }
            }
        }
    }
    false
}

/// 去掉 GitHub tag 的前导 `v` / `V`。`v0.6.3` → `0.6.3`；其余原样返回。
pub fn strip_tag_prefix(tag: &str) -> &str {
    tag.strip_prefix(['v', 'V']).unwrap_or(tag)
}

/// tag → 版本号；**不是版本形态的 tag 返回 `None`**（与 Swift 版
/// `UpdateChecker.versionFromTag` 逐条对齐）。
///
/// 为什么需要这道闸：GitHub 的 `releases.atom` 按 **ref 创建时间**排序，而且
/// 除了正式发布还带裸 tag。本仓库的归档标记 `archive/windows-native`
/// （2026-12-11 推上去）因此排在了 feed 最前面，旧实现直接取第一个
/// `/releases/tag/` 命中，于是 macOS 端把一条 Windows 分支归档当成新版本：
/// 显示 `新版本 archive%2Fwindows-native`（斜杠还是百分号编码的），真正的
/// 0.6.4 反而看不到。两个缺陷叠加才发作：tag 里的 `/` 编码成 `%2F`，而
/// [`is_newer`] 遇到非数字段退回字典序，`"archive…" > "0"` 恒真。
///
/// 形态判定：前导 `v` 可有可无，核心是 2–4 段纯 ASCII 数字（`0.7.0`、`1.2`）；
/// `-`/`+` 之后的后缀原样保留，好让同一核心的两个预发布仍能按字典序比较。
pub fn version_from_tag(tag: &str) -> Option<String> {
    let decoded = percent_decode(tag);
    let trimmed = decoded.trim();
    let version = strip_tag_prefix(trimmed);
    if version.is_empty() {
        return None;
    }
    let core = version.split(['-', '+']).next().unwrap_or_default();
    let parts: Vec<&str> = core.split('.').collect();
    if parts.len() < 2 || parts.len() > 4 {
        return None;
    }
    let numeric = parts
        .iter()
        .all(|part| !part.is_empty() && part.chars().all(|c| c.is_ascii_digit()));
    if !numeric {
        return None;
    }
    Some(version.to_string())
}

/// `%2F` → `/`。Atom 里的 tag 是路径段编码过的（分支名带斜杠只能这样写），
/// 展示与比较前都要还原，否则会出现「版本号里带 %2F」这种怪相。非法转义原样保留。
fn percent_decode(value: &str) -> String {
    let bytes = value.as_bytes();
    let mut out: Vec<u8> = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'%' && i + 2 < bytes.len() {
            let hex = std::str::from_utf8(&bytes[i + 1..i + 3]).ok();
            if let Some(byte) = hex.and_then(|h| u8::from_str_radix(h, 16).ok()) {
                out.push(byte);
                i += 3;
                continue;
            }
        }
        out.push(bytes[i]);
        i += 1;
    }
    String::from_utf8_lossy(&out).into_owned()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn numeric_segments_compare_as_numbers() {
        assert!(is_newer("0.2.0", "0.1.9"));
        assert!(is_newer("0.10.0", "0.9.0"));
        assert!(is_newer("1.0", "0.99.99"));
        assert!(!is_newer("0.9.0", "0.10.0"));
        assert!(!is_newer("1.0.0", "1.0.0"));
        // 补零不算升级：否则每次检查都会提示「有新版本」。
        assert!(!is_newer("1.2", "1.2.0"));
        assert!(!is_newer("1.2.0", "1.2"));
    }

    #[test]
    fn non_numeric_segments_fall_back_to_string_order() {
        // 与 Swift 一致：一方不是数字就整体按字典序比，不猜预发布语义。
        assert!(is_newer("1.0.1", "1.0.0"));
        assert!(!is_newer("1.0.0", "1.0.0-beta"));
        assert!(is_newer("1.0.0-beta", "1.0.0-alpha"));
    }

    #[test]
    fn tag_prefix_is_stripped_once() {
        assert_eq!(strip_tag_prefix("v0.6.3"), "0.6.3");
        assert_eq!(strip_tag_prefix("V1.0"), "1.0");
        assert_eq!(strip_tag_prefix("0.6.3"), "0.6.3");
        assert_eq!(strip_tag_prefix("vv1"), "v1");
    }

    #[test]
    fn empty_inputs_are_not_newer() {
        assert!(!is_newer("", ""));
        assert!(!is_newer(" ", "0"));
        assert!(is_newer("0.0.1", ""));
    }

    #[test]
    fn version_from_tag_accepts_dotted_numbers() {
        assert_eq!(version_from_tag("v0.6.4").as_deref(), Some("0.6.4"));
        assert_eq!(version_from_tag("0.6.4").as_deref(), Some("0.6.4"));
        assert_eq!(version_from_tag("1.2").as_deref(), Some("1.2"));
        // 后缀原样保留：同一核心的两个预发布仍要能按字典序排。
        assert_eq!(
            version_from_tag("v1.0.0-beta.2").as_deref(),
            Some("1.0.0-beta.2")
        );
        assert_eq!(version_from_tag("1.0.0+7").as_deref(), Some("1.0.0+7"));
    }

    #[test]
    fn branch_tags_are_not_versions() {
        // GitHub 的 atom 里 tag 是路径段编码的，斜杠写成 %2F。
        assert_eq!(version_from_tag("archive%2Fwindows-native"), None);
        assert_eq!(version_from_tag("archive/windows-native"), None);
        assert_eq!(version_from_tag("nightly"), None);
        assert_eq!(version_from_tag("v7"), None);
        assert_eq!(version_from_tag("v"), None);
        assert_eq!(version_from_tag(""), None);
    }
}
