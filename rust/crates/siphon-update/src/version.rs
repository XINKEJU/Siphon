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
}
