//! 「传输已完成」这个断言的守卫。
//!
//! 移植自 `macos/Sources/Siphon/Engines/Shared/CompletionSizePolicy.swift`。
//!
//! 只看子进程退出码或本地拷贝结果的引擎曾经读一下目标文件大小就设
//! `total = downloaded = size` 再报 `.completed`。那是循环论证：磁盘上有什么
//! 就成了成功的定义。零字节或被截断的结果因此与健康下载无法区分，而用户
//! 没给校验和时没有别的东西会质疑它。
//!
//! 现在引擎必须提供**独立证据**（本次运行写入的字节数、独立已知的总量），
//! 并在磁盘文件与之矛盾时拒绝完成。

use std::fs;
use std::io;
use std::path::Path;

/// 完成判定所需的证据。
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Evidence {
    pub exists: bool,
    pub is_regular_file: bool,
    pub actual_bytes: i64,
    /// 本次运行写入的字节数（curl `%{size_download}` 等），未知为 `None`。
    pub reported_bytes: Option<i64>,
    /// 独立已知的总量（续传偏移 + 上报值、源文件大小……）。
    pub expected_bytes: Option<i64>,
    /// 合法空载荷，例如 `data:,` 或空 HTTP body。
    pub allows_empty: bool,
}

/// `None` 表示完成可信；否则是应当作为错误状态呈现给用户的原因。
pub fn failure(e: &Evidence) -> Option<String> {
    if !e.exists {
        return Some("目标文件不存在，传输没有真正落盘".into());
    }
    if !e.is_regular_file {
        return Some("目标不是普通文件（目录、符号链接或特殊文件），无法确认完成".into());
    }
    if let Some(expected) = e.expected_bytes
        && expected >= 0
        && e.actual_bytes != expected
    {
        return Some(format!(
            "完成尺寸不符：期望 {expected} 字节，实际 {} 字节",
            e.actual_bytes
        ));
    }
    if let Some(reported) = e.reported_bytes
        && reported > 0
        && e.actual_bytes < reported
    {
        return Some(format!(
            "落盘尺寸 {} 小于引擎上报的 {reported} 字节",
            e.actual_bytes
        ));
    }
    if e.actual_bytes == 0 && !e.allows_empty && e.expected_bytes.unwrap_or(0) == 0 {
        return Some("目标文件为空，疑似传输被截断或未写入".into());
    }
    None
}

/// 读取磁盘证据。
///
/// `symlink_metadata` 不跟随符号链接，因此符号链接可以被识别并排除
/// （Swift 版用 `attributesOfItem` 会跟随，所以额外查了 resource values）。
pub fn evidence_at(
    path: &Path,
    reported: Option<i64>,
    expected: Option<i64>,
    allows_empty: bool,
) -> Evidence {
    let meta = match fs::symlink_metadata(path) {
        Ok(m) => m,
        Err(_) => {
            return Evidence {
                exists: false,
                is_regular_file: false,
                actual_bytes: 0,
                reported_bytes: reported,
                expected_bytes: expected,
                allows_empty,
            };
        }
    };
    let is_link = meta.file_type().is_symlink();
    Evidence {
        exists: true,
        is_regular_file: meta.is_file() && !is_link,
        actual_bytes: meta.len() as i64,
        reported_bytes: reported,
        expected_bytes: expected,
        allows_empty,
    }
}

/// 便捷封装：直接对路径做完整判定。
pub fn failure_at(
    path: &Path,
    reported: Option<i64>,
    expected: Option<i64>,
    allows_empty: bool,
) -> Option<String> {
    failure(&evidence_at(path, reported, expected, allows_empty))
}

/// 读取失败（非「不存在」）时返回 IO 错误，供调用方区分。
pub fn evidence_at_checked(path: &Path) -> io::Result<Option<fs::Metadata>> {
    match fs::symlink_metadata(path) {
        Ok(m) => Ok(Some(m)),
        Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(None),
        Err(e) => Err(e),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Write;

    fn tmp_with(name: &str, data: &[u8]) -> (tempfile::TempDir, std::path::PathBuf) {
        let d = tempfile::tempdir().unwrap();
        let p = d.path().join(name);
        let mut f = fs::File::create(&p).unwrap();
        f.write_all(data).unwrap();
        (d, p)
    }

    #[test]
    fn healthy_file_passes() {
        let e = Evidence {
            exists: true,
            is_regular_file: true,
            actual_bytes: 1000,
            reported_bytes: Some(1000),
            expected_bytes: Some(1000),
            allows_empty: false,
        };
        assert_eq!(failure(&e), None);
    }

    #[test]
    fn missing_file_fails() {
        let e = Evidence {
            exists: false,
            ..Default::default()
        };
        assert!(failure(&e).unwrap().contains("不存在"));
    }

    #[test]
    fn non_regular_file_fails() {
        let e = Evidence {
            exists: true,
            is_regular_file: false,
            actual_bytes: 10,
            ..Default::default()
        };
        assert!(failure(&e).unwrap().contains("普通文件"));
    }

    #[test]
    fn truncated_file_fails_against_expected() {
        let e = Evidence {
            exists: true,
            is_regular_file: true,
            actual_bytes: 400,
            reported_bytes: Some(400),
            expected_bytes: Some(1000),
            allows_empty: false,
        };
        let msg = failure(&e).unwrap();
        assert!(msg.contains("完成尺寸不符"), "{msg}");
        assert!(msg.contains("1000") && msg.contains("400"), "{msg}");
    }

    #[test]
    fn on_disk_smaller_than_reported_fails() {
        let e = Evidence {
            exists: true,
            is_regular_file: true,
            actual_bytes: 400,
            reported_bytes: Some(900),
            expected_bytes: None,
            allows_empty: false,
        };
        assert!(failure(&e).unwrap().contains("小于引擎上报"));
    }

    #[test]
    fn zero_byte_file_fails_unless_empty_is_allowed() {
        let base = Evidence {
            exists: true,
            is_regular_file: true,
            actual_bytes: 0,
            reported_bytes: None,
            expected_bytes: None,
            allows_empty: false,
        };
        assert!(failure(&base).unwrap().contains("为空"));

        // `data:,` 这类合法空载荷。
        let allowed = Evidence {
            allows_empty: true,
            ..base
        };
        assert_eq!(failure(&allowed), None);

        // 与 Swift 一致的保守行为：`expectedBytes == 0` **仍然**判失败。
        // 条件是 `(expectedBytes ?? 0) == 0`，所以只有 allowsEmpty 才能豁免。
        // 「已知是 0 字节」不足以证明传输成功 —— 截断同样会得到 0 字节。
        let expected_zero = Evidence {
            expected_bytes: Some(0),
            ..base
        };
        assert!(failure(&expected_zero).unwrap().contains("为空"));
    }

    #[test]
    fn negative_expected_is_ignored() {
        // expected < 0 表示「未知」，不应触发尺寸不符。
        let e = Evidence {
            exists: true,
            is_regular_file: true,
            actual_bytes: 100,
            reported_bytes: None,
            expected_bytes: Some(-1),
            allows_empty: false,
        };
        assert_eq!(failure(&e), None);
    }

    #[test]
    fn evidence_at_reads_real_file() {
        let (_d, p) = tmp_with("f.bin", &[0u8; 123]);
        let e = evidence_at(&p, Some(123), Some(123), false);
        assert!(e.exists && e.is_regular_file);
        assert_eq!(e.actual_bytes, 123);
        assert_eq!(failure(&e), None);
    }

    #[test]
    fn evidence_at_missing_file() {
        let e = evidence_at(Path::new("/nonexistent/x"), None, None, false);
        assert!(!e.exists);
        assert!(failure(&e).is_some());
    }

    #[test]
    #[cfg(unix)]
    fn symlink_is_not_a_regular_file() {
        let d = tempfile::tempdir().unwrap();
        let target = d.path().join("real.bin");
        fs::write(&target, b"hello").unwrap();
        let link = d.path().join("link.bin");
        std::os::unix::fs::symlink(&target, &link).unwrap();

        let e = evidence_at(&link, None, None, false);
        assert!(e.exists);
        assert!(!e.is_regular_file, "symlink must not count as regular file");
        assert!(failure(&e).unwrap().contains("普通文件"));
    }

    #[test]
    fn directory_is_not_a_regular_file() {
        let d = tempfile::tempdir().unwrap();
        let e = evidence_at(d.path(), None, None, false);
        assert!(e.exists);
        assert!(!e.is_regular_file);
    }

    #[test]
    fn evidence_at_checked_distinguishes_missing_from_error() {
        let d = tempfile::tempdir().unwrap();
        assert!(
            evidence_at_checked(&d.path().join("nope"))
                .unwrap()
                .is_none()
        );
        assert!(evidence_at_checked(d.path()).unwrap().is_some());
    }
}
