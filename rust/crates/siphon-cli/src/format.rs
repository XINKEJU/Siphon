//! 命令行的输出格式。
//!
//! 每一行都必须**能被人和脚本同时读**：`list` 的一行是
//! `<id> [<state>] <name> (<已下载>/<总计>)`，与 Swift 版逐字一致 —— 已经有
//! 脚本按这个形状切分，改一个空格就是破坏兼容。
//!
//! 纯函数，零 I/O，因此可以逐条断言。

/// 人读的字节数。`<= 0` 一律 `0 B`（未知大小与零大小在界面上没区别）。
///
/// 与 Swift 的 `String(format: "%.1f %@")` 同形：**一位小数**、
/// 1024 进制、最大 `TB`。`100` 字节显示成 `100.0 B` 看着笨，但换格式
/// 会让既有脚本的数值解析全错 —— 保持不动。
pub fn format_bytes(bytes: i64) -> String {
    if bytes <= 0 {
        return "0 B".to_string();
    }
    const UNITS: [&str; 5] = ["B", "KB", "MB", "GB", "TB"];
    let mut value = bytes as f64;
    let mut unit = 0;
    while value >= 1024.0 && unit < UNITS.len() - 1 {
        value /= 1024.0;
        unit += 1;
    }
    format!("{value:.1} {}", UNITS[unit])
}

/// `list` 的一行。
pub fn task_line(task: &serde_json::Value) -> String {
    let id = task["id"].as_str().unwrap_or_default();
    let state = task["state"].as_str().unwrap_or_default();
    let name = task["name"].as_str().unwrap_or_default();
    // 字段缺失按 0 处理：老服务端可能没有 `downloaded`，那时显示 `0 B`
    // 比整行消失好。
    let downloaded = task["downloaded"].as_i64().unwrap_or(0);
    let total = task["total"].as_i64().unwrap_or(0);
    format!(
        "{id} [{state}] {name} ({}/{})",
        format_bytes(downloaded),
        format_bytes(total)
    )
}

/// `status` 的整段报告。
///
/// 状态计数按**字典序**排：HashMap 的随机顺序会让同样的任务表每次输出不同，
/// 这让 `diff` 与快照测试都失效。
pub fn status_report(app: &str, tasks: &[serde_json::Value]) -> String {
    use std::collections::BTreeMap;

    let mut counts: BTreeMap<&str, usize> = BTreeMap::new();
    let mut total: i64 = 0;
    for task in tasks {
        let state = task["state"].as_str().unwrap_or("unknown");
        *counts.entry(state).or_default() += 1;
        total += task["total"].as_i64().unwrap_or(0);
    }

    let mut lines = vec![
        format!("app: {app}"),
        format!("tasks: {}  total: {}", tasks.len(), format_bytes(total)),
    ];
    for (state, count) in counts {
        lines.push(format!("  {state}: {count}"));
    }
    lines.join("\n")
}

/// 名字/链接里是否含查询串（大小写不敏感）。
///
/// 大小写不敏感是有意的：文件名在 macOS 上本来就不区分大小写，用户搜
/// `ubuntu` 却因为服务器上写着 `Ubuntu` 而搜不到，只会让人以为任务丢了。
pub fn text_matches(task: &serde_json::Value, needle: &str) -> bool {
    let needle = needle.to_lowercase();
    ["name", "url"].iter().any(|key| {
        task[*key]
            .as_str()
            .is_some_and(|value| value.to_lowercase().contains(&needle))
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn bytes_use_one_decimal_and_binary_steps() {
        assert_eq!(format_bytes(0), "0 B");
        assert_eq!(format_bytes(-5), "0 B");
        assert_eq!(format_bytes(100), "100.0 B");
        assert_eq!(format_bytes(1023), "1023.0 B");
        assert_eq!(format_bytes(1024), "1.0 KB");
        assert_eq!(format_bytes(1536), "1.5 KB");
        assert_eq!(format_bytes(1024 * 1024), "1.0 MB");
        assert_eq!(format_bytes(3 * 1024 * 1024 * 1024), "3.0 GB");
        // 到 TB 就停，不再往上换单位。
        assert_eq!(format_bytes(2 * 1024_i64.pow(4)), "2.0 TB");
        assert_eq!(format_bytes(1024_i64.pow(5)), "1024.0 TB");
    }

    #[test]
    fn task_line_matches_the_swift_shape() {
        let task = json!({
            "id": "abc",
            "name": "ubuntu.iso",
            "state": "active",
            "downloaded": 1024,
            "total": 2048
        });
        assert_eq!(task_line(&task), "abc [active] ubuntu.iso (1.0 KB/2.0 KB)");
    }

    #[test]
    fn task_line_tolerates_missing_fields() {
        // 未知大小：显示 0 B 而不是整行消失。
        assert_eq!(
            task_line(&json!({"id": "x", "state": "paused", "name": "n"})),
            "x [paused] n (0 B/0 B)"
        );
    }

    #[test]
    fn status_counts_are_sorted_and_totaled() {
        let tasks = [
            json!({"id": "1", "state": "active", "total": 1024}),
            json!({"id": "2", "state": "completed", "total": 1024}),
            json!({"id": "3", "state": "active", "total": 0}),
        ];
        let report = status_report("Siphon", &tasks);
        assert_eq!(
            report,
            "app: Siphon\ntasks: 3  total: 2.0 KB\n  active: 2\n  completed: 1"
        );
    }

    #[test]
    fn empty_task_list_reports_zero() {
        assert_eq!(
            status_report("Siphon", &[]),
            "app: Siphon\ntasks: 0  total: 0 B"
        );
    }

    #[test]
    fn text_search_is_case_insensitive_over_name_and_url() {
        let task = json!({"name": "Ubuntu-24.04.iso", "url": "https://mirror.example/UBUNTU"});
        assert!(text_matches(&task, "ubuntu"));
        assert!(text_matches(&task, "MIRROR"));
        assert!(!text_matches(&task, "debian"));
    }
}
