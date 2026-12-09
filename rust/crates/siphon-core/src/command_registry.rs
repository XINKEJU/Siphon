//! ⌘K 命令面板的可搜索动作目录。
//!
//! 移植自 `macos/Sources/Siphon/Managers/CommandRegistry.swift`。
//! 注册表只持有元数据；触发动作是视图层的事，因此本模块无依赖、可独立测试。
//!
//! 打分确定且稳定：精确 id / 前缀匹配优于子串匹配，声明顺序打破平局。
//! `title` 在静止状态下是 i18n 键；翻译后的标题由调用方通过 `translated`
//! 传入，这样中文查询能命中显示文本，而注册表不必再存一份翻译。

/// 一个动作的元数据。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Action {
    pub id: String,
    /// 静止时是 i18n 键。
    pub title: String,
    pub keywords: String,
    pub symbol: String,
}

impl Action {
    pub fn new(id: &str, title: &str, keywords: &str, symbol: &str) -> Self {
        Self {
            id: id.to_string(),
            title: title.to_string(),
            keywords: keywords.to_string(),
            symbol: symbol.to_string(),
        }
    }
}

/// 桌面动作目录。
pub fn actions() -> Vec<Action> {
    vec![
        Action::new(
            "add",
            "command.add",
            "new url download add tianjia xiazai",
            "plus",
        ),
        Action::new(
            "grabber",
            "command.grabber",
            "link grabber lianjie zhuaqu",
            "link",
        ),
        Action::new(
            "startAll",
            "command.startAll",
            "resume start play all kaishi quanbu",
            "play.fill",
        ),
        Action::new(
            "pauseAll",
            "command.pauseAll",
            "pause all zanting quanbu",
            "pause.fill",
        ),
        Action::new(
            "removeCompleted",
            "command.removeCompleted",
            "clean completed qingchu wancheng",
            "trash",
        ),
        Action::new(
            "find",
            "command.find",
            "search find chazhao sousuo",
            "magnifyingglass",
        ),
        Action::new(
            "settings",
            "command.settings",
            "preferences settings shezhi",
            "gearshape",
        ),
        Action::new(
            "shortcuts",
            "command.shortcuts",
            "keyboard shortcuts kuaijiejian",
            "keyboard",
        ),
        Action::new(
            "recent",
            "command.recent",
            "recent history zuijin wancheng",
            "clock",
        ),
        Action::new(
            "toggleSidebar",
            "command.toggleSidebar",
            "sidebar ce Bianlan",
            "sidebar.left",
        ),
    ]
}

/// 按查询给动作排序。空查询保持声明顺序。
pub fn matches<'a>(
    query: &str,
    actions: &'a [Action],
    translated: &dyn Fn(&str) -> String,
) -> Vec<&'a Action> {
    let needle = query.trim().to_lowercase();
    if needle.is_empty() {
        return actions.iter().collect();
    }
    let mut scored: Vec<(u8, usize, &Action)> = Vec::new();
    for (index, action) in actions.iter().enumerate() {
        let title = format!("{} {}", action.title, translated(&action.title)).to_lowercase();
        let id = action.id.to_lowercase();
        let keywords = action.keywords.to_lowercase();
        let score = if id == needle {
            0
        } else if title == needle {
            1
        } else if title.starts_with(&needle) {
            2
        } else if id.starts_with(&needle) {
            3
        } else if keywords.split(' ').any(|k| k.starts_with(&needle)) {
            4
        } else if title.contains(&needle) || id.contains(&needle) {
            5
        } else if keywords.contains(&needle) {
            6
        } else {
            continue;
        };
        scored.push((score, index, action));
    }
    scored.sort_by(|a, b| a.0.cmp(&b.0).then_with(|| a.1.cmp(&b.1)));
    scored.into_iter().map(|(_, _, action)| action).collect()
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::BTreeSet;

    fn ids<'a>(v: &[&'a Action]) -> Vec<&'a str> {
        v.iter().map(|a| a.id.as_str()).collect()
    }

    fn zh(key: &str) -> String {
        match key {
            "command.settings" => "打开设置".to_string(),
            "command.find" => "查找任务".to_string(),
            "command.add" => "添加下载任务".to_string(),
            other => other.to_string(),
        }
    }

    #[test]
    fn matches_swift_vectors() {
        let all = actions();
        let identity = |k: &str| k.to_string();

        assert_eq!(matches("", &all, &identity).len(), all.len());
        assert_eq!(ids(&matches("setting", &all, &identity))[0], "settings");
        assert_eq!(ids(&matches("设置", &all, &zh))[0], "settings");
        assert_eq!(ids(&matches("pause", &all, &identity))[0], "pauseAll");
        assert_eq!(ids(&matches("play", &all, &identity))[0], "startAll");
        assert!(matches("zzzz", &all, &identity).is_empty());
        assert_eq!(ids(&matches("查找", &all, &zh))[0], "find");
        assert_eq!(ids(&matches("add", &all, &identity))[0], "add");
        assert_eq!(ids(&matches("  add  ", &all, &identity))[0], "add");
    }

    #[test]
    fn ranking_is_deterministic_and_ids_unique() {
        let all = actions();
        let identity = |k: &str| k.to_string();
        let a = ids(&matches("all", &all, &identity));
        let b = ids(&matches("all", &all, &identity));
        assert_eq!(a, b);
        let unique: BTreeSet<&str> = all.iter().map(|x| x.id.as_str()).collect();
        assert_eq!(unique.len(), all.len());
    }

    #[test]
    fn exact_id_outranks_keyword_and_substring() {
        let all = actions();
        let identity = |k: &str| k.to_string();
        // "add" 精确命中 id（0 分），优于任何子串/关键词命中。
        let ranked = ids(&matches("add", &all, &identity));
        assert_eq!(ranked[0], "add");
        // "recent" 精确命中 id，而不是仅关键词包含。
        assert_eq!(ids(&matches("recent", &all, &identity))[0], "recent");
    }
}
