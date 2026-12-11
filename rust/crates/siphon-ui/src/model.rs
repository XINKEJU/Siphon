//! 界面状态与纯投影逻辑。
//!
//! `TaskView` 来自控制面（与 CLI / 浏览器看到的是同一份数据）。本模块只做
//! 三件事：分类树过滤、关键字过滤、排序；再加上选中集与对话框状态。
//! 全部不依赖 egui，可以脱离窗口完整单测。

use std::collections::BTreeSet;

use siphon_api::control::TaskView;

/// 左侧分类树的一个节点。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CategoryNode {
    pub key: String,
    pub label: String,
}

/// 内置分类树：根 + 六态入口 + 内容分类。自定义分类由后端 `CategorySet` 追加。
pub fn builtin_tree() -> Vec<CategoryNode> {
    [
        ("all", "全部任务"),
        ("unfinished", "未完成"),
        ("finished", "已完成"),
        ("general", "通用"),
        ("compressed", "压缩包"),
        ("documents", "文档"),
        ("music", "音乐"),
        ("programs", "程序"),
        ("video", "视频"),
        ("torrents", "种子"),
    ]
    .into_iter()
    .map(|(key, label)| CategoryNode {
        key: key.to_string(),
        label: label.to_string(),
    })
    .collect()
}

/// 分类节点是否接纳某任务。分类来自任务的 `queue` 字段（后端把类别放这里），
/// `category` 字段在 `TaskView` 中不存在，故只能按 queue 判定。
pub fn category_matches(node: &str, task: &TaskView) -> bool {
    match node {
        "all" => true,
        "unfinished" => !matches!(task.state.as_str(), "completed" | "removed"),
        "finished" => matches!(task.state.as_str(), "completed" | "removed"),
        other => task.queue == other,
    }
}

/// 关键字过滤：匹配文件名、URL 或错误文本，大小写不敏感。空串匹配全部。
pub fn query_matches(query: &str, task: &TaskView) -> bool {
    let needle = query.trim();
    if needle.is_empty() {
        return true;
    }
    let needle = needle.to_lowercase();
    task.name.to_lowercase().contains(&needle)
        || task.url.to_lowercase().contains(&needle)
        || task
            .error
            .as_deref()
            .is_some_and(|error| error.to_lowercase().contains(&needle))
}

/// 排序字段。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum SortKey {
    Name,
    Size,
    Progress,
    Speed,
    #[default]
    Added,
}

/// 排序方向。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum SortDir {
    Asc,
    #[default]
    Desc,
}

/// 对任务切片做「分类 → 关键字 → 排序」过滤，返回新Vec而不改动输入。
/// `Added` 用 id（形如 `<millis>-<seq>`）当代理键，因为 `TaskView` 没有 added 字段。
pub fn filter_and_sort(
    tasks: &[TaskView],
    category: &str,
    query: &str,
    key: SortKey,
    dir: SortDir,
) -> Vec<TaskView> {
    let mut result: Vec<TaskView> = tasks
        .iter()
        .filter(|task| category_matches(category, task) && query_matches(query, task))
        .cloned()
        .collect();
    result.sort_by(|left, right| {
        let order = match key {
            SortKey::Name => left.name.cmp(&right.name),
            SortKey::Size => left.total.cmp(&right.total),
            SortKey::Progress => {
                let a = crate::format::progress(left.downloaded, left.total);
                let b = crate::format::progress(right.downloaded, right.total);
                a.total_cmp(&b)
            }
            SortKey::Speed => left.speed.cmp(&right.speed),
            SortKey::Added => left.id.cmp(&right.id),
        };
        if dir == SortDir::Desc {
            order.reverse()
        } else {
            order
        }
    });
    result
}

/// 正在进行的添加对话框状态。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct AddDialog {
    pub open: bool,
    pub url: String,
    pub name: String,
    pub category: String,
    pub queue: String,
    pub start_paused: bool,
    pub error: String,
}

impl AddDialog {
    /// 打开对话框（保留上次填的目录/类别，但清掉上次的错误）。
    pub fn open(&mut self) {
        self.open = true;
        self.error.clear();
    }

    pub fn close(&mut self) {
        self.open = false;
    }
}

/// 设置窗口的编辑草稿。字段与后端 `ConfigView` 一一对应，但用 `String` 存数字，
/// 这样用户输入到一半（`""` / `"abc"`）也能留在框里，点保存时才校验。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct SettingsDialog {
    pub open: bool,
    pub download_directory: String,
    /// 全局并发上限；空串表示不修改。保存时必须能解析成 >= 1 的整数。
    pub global_concurrent: String,
    /// 限速文本：空串 = 不限速，其余是字节/秒的十进制文本（与后端同形）。
    pub speed_limit: String,
    /// 冲突策略只读展示；Rust 侧固定 `rename`，不提供编辑。
    pub conflict_policy: String,
    /// 上次保存后端如实回执的「没照做」说明；重新打开时清空。
    pub notes: Vec<String>,
    pub error: String,
}

impl SettingsDialog {
    /// 从后端当前值重置草稿（丢弃未保存的编辑）。
    pub fn reload(&mut self, config: &siphon_api::control::ConfigView) {
        self.download_directory = config.download_directory.clone();
        self.global_concurrent = config.global_concurrent.to_string();
        self.speed_limit = config.speed_limit.clone();
        self.conflict_policy = config.conflict_policy.clone();
        self.notes.clear();
        self.error.clear();
    }
}

/// 设置窗口暂存的一次保存意图：只提交用户**实际改动**的字段，避免把只读的
/// `conflictPolicy` 也写回去触发后端的「没照做」提示。
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct ConfigPatch {
    pub download_directory: Option<String>,
    pub global_concurrent: Option<usize>,
    /// `Some("")` 表示显式解除限速；`None` 表示本次不碰限速。
    pub speed_limit: Option<String>,
}

/// 校验草稿并生成增量 patch。
///
/// - 并发为空 → 不修改；非数字 / 0 → 报错（后端也拒绝，提前在 UI 拦住）。
/// - 限速文本交给后端的 `check_limit_text` 判合法性，这里只保留原样。
/// - 目录与当前值相同 → 不下发（避免无谓地建目录 / 触发盘符错误）。
pub fn build_config_patch(
    draft: &SettingsDialog,
    current: &siphon_api::control::ConfigView,
) -> Result<ConfigPatch, String> {
    let mut patch = ConfigPatch::default();
    let directory = draft.download_directory.trim();
    if !directory.is_empty() && directory != current.download_directory {
        patch.download_directory = Some(directory.to_string());
    }
    let concurrent = draft.global_concurrent.trim();
    if !concurrent.is_empty() && concurrent != current.global_concurrent.to_string() {
        let n = concurrent
            .parse::<usize>()
            .map_err(|_| format!("全局并发必须是正整数，收到：{concurrent}"))?;
        if n == 0 {
            return Err("全局并发必须 >= 1".to_string());
        }
        patch.global_concurrent = Some(n);
    }
    if draft.speed_limit != current.speed_limit {
        patch.speed_limit = Some(draft.speed_limit.clone());
    }
    Ok(patch)
}

/// 进度详情窗口当前展示的任务 id；`None` 表示没打开。
pub type DetailTarget = Option<String>;

/// 整个窗口的 UI 状态。后端句柄不在这里——它在 `SiphonApp` 中，避免状态被
/// 误当成可克隆的数据。
#[derive(Debug, Default)]
pub struct UiState {
    pub tasks: Vec<TaskView>,
    pub selected: BTreeSet<String>,
    pub category: String,
    pub query: String,
    pub sort_key: SortKey,
    pub sort_dir: SortDir,
    pub add: AddDialog,
    pub settings: SettingsDialog,
    /// 进度详情窗口的目标任务 id（按 id 查，刷新后仍能跟上同一任务）。
    pub detail: DetailTarget,
    /// 最近一次操作的结果提示（成功或失败都显示，避免静默失败）。
    pub notice: String,
    /// 缩放系数（1.0 = 100%）。
    pub zoom: f32,
    pub dark_mode: bool,
    pub confirm_remove: bool,
}

impl UiState {
    pub fn new() -> Self {
        Self {
            category: "all".to_string(),
            zoom: 1.0,
            ..Self::default()
        }
    }

    pub fn visible(&self) -> Vec<TaskView> {
        filter_and_sort(
            &self.tasks,
            &self.category,
            &self.query,
            self.sort_key,
            self.sort_dir,
        )
    }

    /// 切换选中：按住 Ctrl 多选由绘制层处理，这里只负责集合增删。
    pub fn toggle_select(&mut self, id: &str, additive: bool) {
        if !additive {
            self.selected.clear();
        }
        if !self.selected.remove(id) {
            self.selected.insert(id.to_string());
        }
    }

    pub fn selected_ids(&self) -> Vec<String> {
        self.selected.iter().cloned().collect()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn task(id: &str, name: &str, state: &str, queue: &str, total: i64, speed: i64) -> TaskView {
        TaskView {
            id: id.to_string(),
            name: name.to_string(),
            url: format!("https://example.com/{name}"),
            state: state.to_string(),
            queue: queue.to_string(),
            priority: 0,
            downloaded: 0,
            total,
            speed,
            peers: 0,
            destination: None,
            error: None,
        }
    }

    #[test]
    fn category_and_query_filter() {
        let tasks = vec![
            task("1", "a.zip", "active", "compressed", 100, 10),
            task("2", "b.mp3", "completed", "music", 200, 0),
            task("3", "c.pdf", "error", "documents", 300, 0),
        ];
        assert_eq!(
            filter_and_sort(&tasks, "all", "", SortKey::Added, SortDir::Asc).len(),
            3
        );
        assert_eq!(
            filter_and_sort(&tasks, "unfinished", "", SortKey::Added, SortDir::Asc).len(),
            2
        );
        assert_eq!(
            filter_and_sort(&tasks, "finished", "", SortKey::Added, SortDir::Asc).len(),
            1
        );
        assert_eq!(
            filter_and_sort(&tasks, "music", "", SortKey::Added, SortDir::Asc).len(),
            1
        );
        assert_eq!(
            filter_and_sort(&tasks, "all", "MP3", SortKey::Added, SortDir::Asc).len(),
            1
        );
        assert_eq!(
            filter_and_sort(&tasks, "all", "example.com", SortKey::Added, SortDir::Asc).len(),
            3
        );
        assert_eq!(tasks.len(), 3, "过滤不能改动输入");
    }

    #[test]
    fn sorting_by_size_speed_and_name() {
        let tasks = vec![
            task("3", "c", "active", "", 300, 30),
            task("1", "a", "active", "", 100, 10),
            task("2", "b", "active", "", 200, 20),
        ];
        let by_size = filter_and_sort(&tasks, "all", "", SortKey::Size, SortDir::Desc);
        assert_eq!(by_size[0].id, "3");
        let by_size_asc = filter_and_sort(&tasks, "all", "", SortKey::Size, SortDir::Asc);
        assert_eq!(by_size_asc[0].id, "1");
        let by_speed = filter_and_sort(&tasks, "all", "", SortKey::Speed, SortDir::Desc);
        assert_eq!(by_speed[0].id, "3");
        let by_name = filter_and_sort(&tasks, "all", "", SortKey::Name, SortDir::Asc);
        assert_eq!(by_name[0].name, "a");
    }

    #[test]
    fn selection_toggle_and_ids() {
        let mut state = UiState::new();
        state.toggle_select("a", false);
        state.toggle_select("b", true);
        assert_eq!(state.selected_ids(), vec!["a", "b"]);
        state.toggle_select("a", true);
        assert_eq!(state.selected_ids(), vec!["b"]);
        state.toggle_select("c", false);
        assert_eq!(state.selected_ids(), vec!["c"]);
    }

    #[test]
    fn builtin_tree_has_expected_roots() {
        let tree = builtin_tree();
        assert_eq!(tree.len(), 10);
        assert_eq!(tree[0].key, "all");
        assert!(tree.iter().any(|node| node.key == "torrents"));
    }

    fn config(dir: &str, concurrent: usize, limit: &str) -> siphon_api::control::ConfigView {
        siphon_api::control::ConfigView {
            download_directory: dir.to_string(),
            global_concurrent: concurrent,
            speed_limit: limit.to_string(),
            conflict_policy: "rename".to_string(),
        }
    }

    #[test]
    fn config_patch_only_carries_changed_fields() {
        let current = config("/downloads", 4, "");
        let mut draft = SettingsDialog::default();
        draft.reload(&current);
        assert_eq!(
            build_config_patch(&draft, &current).unwrap(),
            ConfigPatch::default()
        );

        // 只改并发：目录与限速不下发，避免无谓建目录/触发后端 notes。
        draft.global_concurrent = "8".into();
        let patch = build_config_patch(&draft, &current).unwrap();
        assert_eq!(patch.global_concurrent, Some(8));
        assert_eq!(patch.download_directory, None);
        assert_eq!(patch.speed_limit, None);
    }

    #[test]
    fn config_patch_rejects_bad_concurrency_and_allows_clearing_limit() {
        let current = config("/downloads", 4, "1024");
        let mut draft = SettingsDialog::default();
        draft.reload(&current);
        draft.global_concurrent = "abc".into();
        assert!(build_config_patch(&draft, &current).is_err());
        draft.global_concurrent = "0".into();
        assert!(
            build_config_patch(&draft, &current)
                .unwrap_err()
                .contains(">= 1")
        );

        // 空串是「解除限速」的显式意图，不是「不改」。
        draft.global_concurrent = "4".into();
        draft.speed_limit.clear();
        let patch = build_config_patch(&draft, &current).unwrap();
        assert_eq!(patch.speed_limit, Some(String::new()));
    }

    #[test]
    fn settings_reload_clears_stale_notes() {
        let mut draft = SettingsDialog::default();
        draft.notes.push("上次限速没生效".into());
        draft.error = "旧错误".into();
        draft.reload(&config("/d", 2, "2048"));
        assert!(draft.notes.is_empty());
        assert!(draft.error.is_empty());
        assert_eq!(draft.speed_limit, "2048");
    }
}
