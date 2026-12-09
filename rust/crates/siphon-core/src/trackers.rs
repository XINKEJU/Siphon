//! BitTorrent tracker 自动订阅（借鉴 Motrix `tracker-manager` / Gopeed `trackers`）。
//!
//! 移植自 `macos/Sources/Siphon/Managers/TrackerManager.swift`。只保留**纯解析与
//! 合并**逻辑：抓取、定时器与推送到 BT 引擎属于服务层。
//!
//! 注意：Swift 版通过 aria2 的 `changeGlobalOption → bt-tracker` 全局生效；
//! 「私有种子不套用全局 tracker」的保护在引擎侧（拿到 torrent 元数据之后）
//! 决定，见 `siphon-engine-bt`。

use std::collections::BTreeSet;

/// 公开 tracker 列表镜像。多于一个可在单源被限流或宕机时提高覆盖率。
pub const DEFAULT_SOURCES: [&str; 3] = [
    "https://raw.githubusercontent.com/ngosang/trackerslist/master/trackers_best.txt",
    "https://raw.githubusercontent.com/XIU2/TrackersListCollection/master/best.txt",
    "https://raw.githubusercontent.com/ngosang/trackerslist/master/trackers_all.txt",
];

/// 刷新间隔（秒）。Swift 版是 6 小时。
pub const REFRESH_INTERVAL_SECS: u64 = 6 * 3600;

/// 允许的 tracker scheme。
const ACCEPTED_PREFIXES: [&str; 4] = ["udp://", "http://", "https://", "wss://"];

/// 从一份列表文本里抽取合法 tracker。
///
/// 空行与 `#` 注释行跳过；只接受 [`ACCEPTED_PREFIXES`]。
pub fn parse_list(text: &str) -> BTreeSet<String> {
    text.lines()
        .map(str::trim)
        .filter(|line| !line.is_empty() && !line.starts_with('#'))
        .filter(|line| ACCEPTED_PREFIXES.iter().any(|p| line.starts_with(p)))
        .map(str::to_string)
        .collect()
}

/// 用户黑名单：按行拆分，去空白，丢弃空行。
pub fn parse_blacklist(raw: &str) -> BTreeSet<String> {
    raw.lines()
        .map(str::trim)
        .filter(|line| !line.is_empty())
        .map(str::to_string)
        .collect()
}

/// 合并：去掉黑名单项后按字典序排序（与 Swift 版 `apply` 一致）。
pub fn merge(collected: &BTreeSet<String>, blacklist: &BTreeSet<String>) -> Vec<String> {
    collected
        .iter()
        .filter(|t| !blacklist.contains(*t))
        .cloned()
        .collect()
}

/// 全部源都没有返回数据时的错误文案（UI 直接展示）。
pub const ALL_SOURCES_FAILED: &str = "所有 Tracker 源均未返回数据（可能离线或被拦截）";

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_and_filters_lines() {
        let text = "\
# comment
udp://tracker.example:1337/announce

  http://tracker2.example/announce  
https://tracker3.example/announce
wss://tracker4.example
ftp://nope.example
not a url
";
        let set = parse_list(text);
        assert_eq!(set.len(), 4);
        assert!(set.contains("udp://tracker.example:1337/announce"));
        assert!(set.contains("http://tracker2.example/announce"));
        assert!(set.contains("wss://tracker4.example"));
        assert!(!set.contains("ftp://nope.example"));
    }

    #[test]
    fn blacklist_and_merge() {
        let collected = parse_list("udp://a\nudp://b\nudp://c\n");
        let black = parse_blacklist("udp://b\n\n  udp://c  \n");
        assert_eq!(black.len(), 2);
        assert_eq!(merge(&collected, &black), vec!["udp://a".to_string()]);
        // 合并结果有序且去重（输入是集合）。
        assert_eq!(
            merge(&parse_list("udp://z\nudp://a\nudp://a\n"), &BTreeSet::new()),
            vec!["udp://a".to_string(), "udp://z".to_string()]
        );
    }

    #[test]
    fn empty_input_yields_empty_set() {
        assert!(parse_list("").is_empty());
        assert!(parse_list("\n\n#only comments\n").is_empty());
        assert!(parse_blacklist("  \n\n").is_empty());
    }
}
