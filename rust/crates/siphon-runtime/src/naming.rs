//! 文件落点：把「适配器给的名字」变成磁盘上安全、唯一的目标路径。
//!
//! 两件事，都很容易做错：
//!
//! 1. **名字净化**：名字来自远端页面（`Content-Disposition`、`og:title`、URL 末段），
//!    完全不可信。`../`、绝对路径、控制字符、Windows 保留名都要在落盘前处理掉，
//!    否则一次下载就能把文件写到下载目录之外。
//! 2. **冲突消解**：同名文件不能覆盖（用户已有同名文件是常态）。规则与 Swift 版
//!    一致：`a.zip` → `a (1).zip` → `a (2).zip`。比较用**小写路径**，因为 macOS /
//!    Windows 的默认文件系统大小写不敏感，`A.zip` 与 `a.zip` 是同一个文件。

use std::collections::BTreeSet;
use std::path::{Path, PathBuf};

/// 文件名长度上限（字符数，不是字节数）。
///
/// 主流文件系统单个组件上限 255 字节，UTF-8 中文最多 3 字节/字、emoji 4 字节/字，
/// 180 字符留足余量，同时不会把名字截成不可读的碎片。
pub const MAX_NAME_CHARS: usize = 180;

/// Windows 保留设备名（不带扩展名也算保留）。
const RESERVED: [&str; 22] = [
    "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8",
    "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
];

/// 把任意字符串压成可以安全落盘的文件名。没有可用字符时返回 `None`。
///
/// 净化规则（逐条都有对应测试）：
/// - 路径分隔符与 NUL 换成 `_`（保留视觉形态，避免 `..` 被拼成真实路径）；
/// - 控制字符丢弃；
/// - 去掉首尾空白与**尾部点号**（Windows 不允许文件名以点或空格结尾）；
///   前导点是合法的（`.bashrc`），但整名全是点时返回 `None`；
/// - Windows 保留名加前缀 `_`；
/// - 按字符数截断到 [`MAX_NAME_CHARS`]，不切坏 UTF-8。
pub fn sanitize_file_name(raw: &str) -> Option<String> {
    let mut out = String::with_capacity(raw.len());
    for ch in raw.chars() {
        match ch {
            '/' | '\\' | '\0' => out.push('_'),
            c if c.is_control() => {}
            c => out.push(c),
        }
    }
    let mut name: String = out.trim().chars().take(MAX_NAME_CHARS).collect();
    // 截断与去空白之后可能又落在尾点上（`a.txt..........`、`..`）。
    while name.ends_with('.') || name.ends_with(' ') {
        name.pop();
    }
    if name.chars().all(|c| c == '.') || name.is_empty() {
        return None;
    }
    if is_reserved(&name) {
        name.insert(0, '_');
    }
    Some(name)
}

fn is_reserved(name: &str) -> bool {
    let stem = name.split('.').next().unwrap_or(name);
    RESERVED.iter().any(|r| r.eq_ignore_ascii_case(stem))
}

/// 在 `dir` 下给 `name` 找一个不冲突的路径。
///
/// `taken` 是**本轮已经分配出去**的小写路径集合（调用方还需把磁盘上已存在的
/// 文件也视作占用 —— 本函数会 `exists()` 检查，但只查一次，避免每次改名都打
/// 一次文件系统）。
pub fn unique_destination(dir: &Path, name: &str, taken: &mut BTreeSet<String>) -> PathBuf {
    let (stem, ext) = split_extension(name);
    for n in 0..10_000 {
        let candidate = if n == 0 {
            name.to_string()
        } else if ext.is_empty() {
            format!("{stem} ({n})")
        } else {
            format!("{stem} ({n}){ext}")
        };
        let path = dir.join(&candidate);
        let key = path.to_string_lossy().to_lowercase();
        if taken.contains(&key) || path.exists() {
            continue;
        }
        taken.insert(key);
        return path;
    }
    // 一万个重名：退回带时间戳的名字，而不是死循环。
    let fallback = dir.join(format!(
        "{stem}-{}{ext}",
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.as_millis())
            .unwrap_or(0)
    ));
    taken.insert(fallback.to_string_lossy().to_lowercase());
    fallback
}

/// 拆成 (主名, 扩展名含点)。前导点不算扩展名（`.bashrc` 的主名是 `.bashrc`）。
fn split_extension(name: &str) -> (String, String) {
    match name.rfind('.') {
        Some(i) if i > 0 && i + 1 < name.len() => (name[..i].to_string(), name[i..].to_string()),
        _ => (name.to_string(), String::new()),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;
    use tempfile::TempDir;

    #[test]
    fn sanitize_strips_paths_and_trailing_dots() {
        assert_eq!(
            sanitize_file_name("a/b\\c.txt").as_deref(),
            Some("a_b_c.txt")
        );
        assert_eq!(
            sanitize_file_name("  report.pdf  ").as_deref(),
            Some("report.pdf")
        );
        assert_eq!(sanitize_file_name("...").as_deref(), None);
        assert_eq!(sanitize_file_name(".."), None);
        assert_eq!(sanitize_file_name("."), None);
        assert_eq!(sanitize_file_name("   "), None);
        // 尾部点被去掉，中间与前导的点保留（前导点是合法的隐藏文件名）。
        assert_eq!(sanitize_file_name("..a.b..").as_deref(), Some("..a.b"));
        assert_eq!(sanitize_file_name(".bashrc").as_deref(), Some(".bashrc"));
    }

    #[test]
    fn sanitize_drops_control_characters() {
        assert_eq!(sanitize_file_name("a\u{0}b\u{7}c").as_deref(), Some("a_bc"));
        assert_eq!(sanitize_file_name("\u{1}\u{2}").as_deref(), None);
    }

    #[test]
    fn sanitize_protects_windows_reserved_names() {
        assert_eq!(sanitize_file_name("CON.txt").as_deref(), Some("_CON.txt"));
        assert_eq!(sanitize_file_name("lpt9").as_deref(), Some("_lpt9"));
        // 只是以保留名开头不算保留名。
        assert_eq!(
            sanitize_file_name("console.log").as_deref(),
            Some("console.log")
        );
    }

    #[test]
    fn sanitize_truncates_without_breaking_utf8() {
        let long = "报文".repeat(200);
        let out = sanitize_file_name(&long).unwrap();
        assert_eq!(out.chars().count(), MAX_NAME_CHARS);
        assert!(out.chars().all(|c| c == '报' || c == '文'));
    }

    #[test]
    fn unique_destination_appends_counter() {
        let dir = TempDir::new().unwrap();
        let mut taken = BTreeSet::new();
        let a = unique_destination(dir.path(), "a.zip", &mut taken);
        assert_eq!(a.file_name().unwrap(), "a.zip");
        let b = unique_destination(dir.path(), "a.zip", &mut taken);
        assert_eq!(b.file_name().unwrap(), "a (1).zip");
        let c = unique_destination(dir.path(), "a.zip", &mut taken);
        assert_eq!(c.file_name().unwrap(), "a (2).zip");
    }

    #[test]
    fn unique_destination_avoids_files_already_on_disk() {
        let dir = TempDir::new().unwrap();
        fs::write(dir.path().join("a.zip"), b"x").unwrap();
        let mut taken = BTreeSet::new();
        let p = unique_destination(dir.path(), "a.zip", &mut taken);
        assert_eq!(p.file_name().unwrap(), "a (1).zip");
    }

    #[test]
    fn unique_destination_is_case_insensitive() {
        let dir = TempDir::new().unwrap();
        let mut taken = BTreeSet::new();
        unique_destination(dir.path(), "A.zip", &mut taken);
        let p = unique_destination(dir.path(), "a.zip", &mut taken);
        assert_eq!(p.file_name().unwrap(), "a (1).zip");
    }

    #[test]
    fn unique_destination_handles_dotfiles_and_extensionless() {
        let dir = TempDir::new().unwrap();
        let mut taken = BTreeSet::new();
        unique_destination(dir.path(), ".bashrc", &mut taken);
        let p = unique_destination(dir.path(), ".bashrc", &mut taken);
        assert_eq!(p.file_name().unwrap(), ".bashrc (1)");

        let q = unique_destination(dir.path(), "README", &mut taken);
        let q2 = unique_destination(dir.path(), "README", &mut taken);
        assert_eq!(q.file_name().unwrap(), "README");
        assert_eq!(q2.file_name().unwrap(), "README (1)");
    }
}
