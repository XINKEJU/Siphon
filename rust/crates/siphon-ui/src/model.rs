//! 界面状态与纯投影逻辑。
//!
//! `TaskView` 来自控制面（与 CLI / 浏览器看到的是同一份数据）。本模块只做
//! 三件事：分类树过滤、关键字过滤、排序；再加上选中集与对话框状态。
//! 全部不依赖 egui，可以脱离窗口完整单测。

use std::collections::{BTreeMap, BTreeSet};

pub use siphon_api::control::SiteRule;
use siphon_api::control::{QueueView, TaskView};
use siphon_core::mdm_contract::DownloadInfo;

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
        ("finished", crate::i18n::ts("已完成")),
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

/// 任务的内容分类；老服务端没给 `category` 时退回队列名（同一字段的历史含义）。
pub fn category_of(task: &TaskView) -> &str {
    if task.category.is_empty() {
        &task.queue
    } else {
        &task.category
    }
}

/// 分类节点是否接纳某任务。
pub fn category_matches(node: &str, task: &TaskView) -> bool {
    match node {
        "all" => true,
        "unfinished" => !matches!(task.state.as_str(), "completed" | "removed"),
        "finished" => matches!(task.state.as_str(), "completed" | "removed"),
        other => category_of(task) == other,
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

/// 一列在过滤时用来比对的可读文本。与表格绘制保持同源，避免「看到的」
/// 和「过滤命中的」不一致。
pub fn column_text(key: SortKey, task: &TaskView) -> String {
    match key {
        SortKey::Name => task.name.clone(),
        SortKey::Category => crate::format::category_label(category_of(task)).to_string(),
        SortKey::Queue => queue_text(task),
        SortKey::State => crate::format::state_label(&task.state).to_string(),
        SortKey::Size => crate::format::bytes(task.total),
        SortKey::Progress => format!(
            "{:.0}%",
            crate::format::progress(task.downloaded, task.total) * 100.0
        ),
        SortKey::Speed => crate::format::speed(task.speed),
        SortKey::Eta => crate::format::eta(task.downloaded, task.total, task.speed),
        SortKey::Added => task
            .added_at
            .as_deref()
            .map(crate::format::iso_datetime)
            .unwrap_or_else(|| "—".to_string()),
        // 与 macOS 表格同义：`origin` 是用户粘的原文（视频页/短链），没有就退回
        // 真正下载的 URL —— 两者都缺时说明记录不完整，不能编。
        SortKey::Source => source_text(task),
        SortKey::Note => note_text(task),
    }
}

/// 「队列」列：调度用的队列名。空队列名不算数据缺失（老记录可能没写），
/// 统一显示成 `main`，与后端默认队列一致 —— 否则一列里一半空白。
pub fn queue_text(task: &TaskView) -> String {
    if task.queue.is_empty() {
        "main".to_string()
    } else {
        task.queue.clone()
    }
}

/// 「来源」列：优先用户粘贴的原始链接，退回下载 URL。
pub fn source_text(task: &TaskView) -> String {
    match task.origin.as_deref() {
        Some(origin) if !origin.is_empty() => origin.to_string(),
        _ if !task.url.is_empty() => task.url.clone(),
        _ => "—".to_string(),
    }
}

/// 「备注」列：用户备注优先，没有就显示错误原因（与 macOS 的 description 列一致）。
pub fn note_text(task: &TaskView) -> String {
    match task.note.as_deref() {
        Some(note) if !note.is_empty() => note.to_string(),
        _ => match task.error.as_deref() {
            Some(error) if !error.is_empty() => error.to_string(),
            _ => "—".to_string(),
        },
    }
}

/// 添加时间排序键（Unix 秒）。`addedAt` 缺失时退回任务 id 的毫秒前缀
/// （`fresh_id` 的 `<十六进制毫秒>-<序号>` 形态），再不行当 0 ——
/// 「未知」排在升序最前、降序最后，不会插进真实时间中间。
fn added_rank(task: &TaskView) -> i64 {
    if let Some(epoch) = task.added_at.as_deref().and_then(crate::format::iso_epoch) {
        return epoch;
    }
    task.id
        .split_once('-')
        .and_then(|(millis, _)| i64::from_str_radix(millis, 16).ok())
        .map(|millis| millis / 1_000)
        .unwrap_or(0)
}

/// 每列过滤：所有设置了过滤词的列都必须命中（AND），空值忽略。
/// 大小写不敏感，子串匹配，与全局 `query_matches` 一致。
pub fn column_filters_match(filters: &BTreeMap<SortKey, String>, task: &TaskView) -> bool {
    filters.iter().all(|(key, needle)| {
        let needle = needle.trim();
        needle.is_empty()
            || column_text(*key, task)
                .to_lowercase()
                .contains(&needle.to_lowercase())
    })
}

/// 排序字段，同时充当列的标识（表头显隐、每列过滤都用它做键）。
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Default)]
pub enum SortKey {
    Name,
    Category,
    Queue,
    State,
    Size,
    Progress,
    Speed,
    Eta,
    #[default]
    Added,
    Source,
    Note,
}

/// 排序方向。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum SortDir {
    Asc,
    #[default]
    Desc,
}

/// 详情窗口的分页。默认落在「状态」——那是用户双击任务最想先看到的。
///
/// 「文件 / 连接 / 追踪器」只对种子有意义，Tab 条按任务种类过滤；
/// 「限速 / 完成」对每种任务都成立。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum DetailTab {
    #[default]
    Status,
    Files,
    Peers,
    Trackers,
    Limiter,
    Completion,
    /// 生命周期事件（已加入队列 / 开始下载 / 已暂停 / 下载完成 / 失败 …）。
    Events,
}

impl DetailTab {
    pub const ALL: [Self; 7] = [
        Self::Status,
        Self::Files,
        Self::Peers,
        Self::Trackers,
        Self::Limiter,
        Self::Completion,
        Self::Events,
    ];

    /// 只对种子任务出现的分页。
    pub fn torrent_only(self) -> bool {
        matches!(self, Self::Files | Self::Peers | Self::Trackers)
    }

    /// 当前任务没有种子数据时退回「状态」，不让 Tab 条停在看不见的分页上。
    pub fn resolved(self, has_torrent: bool) -> Self {
        if self.torrent_only() && !has_torrent {
            Self::Status
        } else {
            self
        }
    }

    pub fn label(self) -> &'static str {
        match self {
            Self::Status => crate::i18n::ts("状态"),
            Self::Files => "文件",
            Self::Peers => "连接",
            Self::Trackers => "追踪器",
            Self::Limiter => crate::i18n::ts("限速"),
            Self::Completion => crate::i18n::ts("完成"),
            Self::Events => "事件",
        }
    }

    /// 分页的悬停说明：一句话讲清这个分页能做什么、不能做什么。
    pub fn hint(self) -> &'static str {
        match self {
            Self::Status => "进度、速度、连接数与落点",
            Self::Files => "种子内的文件与下载选择",
            Self::Peers => "当前连接的对端",
            Self::Trackers => "种子声明的 tracker（不报 announce 状态）",
            Self::Limiter => "单任务限速（只读，见页内说明）",
            Self::Completion => "完成时间、保存位置与备注",
            Self::Events => "最近 30 条状态变化（重启后仍可查）",
        }
    }
}

/// 对任务切片做「分类 → 关键字 → 排序」过滤，返回新Vec而不改动输入。
/// `Added` 按真实添加时间（`addedAt`，缺失时退回 id 里的毫秒前缀）排，
/// 不再按 id 字符串字典序 —— 两者在十六进制前缀长度变化时会给出不同顺序。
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
            SortKey::Category => category_of(left).cmp(category_of(right)),
            SortKey::Queue => queue_text(left)
                .to_lowercase()
                .cmp(&queue_text(right).to_lowercase()),
            SortKey::State => left.state.cmp(&right.state),
            SortKey::Size => left.total.cmp(&right.total),
            SortKey::Progress => {
                let a = crate::format::progress(left.downloaded, left.total);
                let b = crate::format::progress(right.downloaded, right.total);
                a.total_cmp(&b)
            }
            SortKey::Speed => left.speed.cmp(&right.speed),
            // 剩余时间按秒数比；算不出来的（速度 0 / 大小未知）排最后。
            SortKey::Eta => eta_rank(left).cmp(&eta_rank(right)),
            SortKey::Added => added_rank(left).cmp(&added_rank(right)),
            SortKey::Source => source_text(left)
                .to_lowercase()
                .cmp(&source_text(right).to_lowercase()),
            SortKey::Note => note_text(left)
                .to_lowercase()
                .cmp(&note_text(right).to_lowercase()),
        };
        if dir == SortDir::Desc {
            order.reverse()
        } else {
            order
        }
    });
    result
}

/// 剩余秒数；`i64::MAX` 表示「算不出来」。排序时沉底，而不是混在最快的那批里。
fn eta_rank(task: &TaskView) -> i64 {
    if task.speed <= 0 || task.total <= 0 {
        return i64::MAX;
    }
    (task.total - task.downloaded).max(0) / task.speed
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
    /// 由「添加种子」直达入口置位：绘制时把焦点交给链接框，用户粘贴
    /// magnet 链接后可直接回车提交。普通「添加任务」入口不置位。
    pub focus_url: bool,
}

impl AddDialog {
    /// 打开对话框（保留上次填的目录/类别，但清掉上次的错误）。
    pub fn open(&mut self) {
        self.open = true;
        self.error.clear();
    }

    /// 添加种子直达：打开对话框并请求聚焦链接框，便于直接粘贴 magnet。
    pub fn open_torrent(&mut self) {
        self.open();
        self.focus_url = true;
    }

    pub fn close(&mut self) {
        self.open = false;
    }
}

/// 查找对话框。查询串直接驱动主列表过滤（`query_matches`），「下一个」在
/// 当前可见结果里轮转选中，不新造一套匹配逻辑，避免两处判定漂移。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct FindDialog {
    pub open: bool,
    pub query: String,
    /// 「找到 N 项 / 没有匹配」这类即时反馈。
    pub message: String,
}

impl FindDialog {
    pub fn open(&mut self) {
        self.open = true;
        self.message.clear();
    }
}

/// 批量添加对话框：一次粘贴多行链接，逐条走与单个添加相同的后端入口。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct BatchDialog {
    pub open: bool,
    /// 每行一个链接；空行与 `#` 注释行会被忽略。
    pub text: String,
    pub category: String,
    pub queue: String,
    pub start_paused: bool,
    pub error: String,
}

impl BatchDialog {
    /// 解析出有效链接：去空白、丢空行与 `#` 注释；重复项保留首次。
    pub fn links(&self) -> Vec<String> {
        let mut seen = std::collections::BTreeSet::new();
        let mut out = Vec::new();
        for line in self.text.lines() {
            if out.len() >= 1000 {
                break;
            }
            let url = line.trim();
            if url.is_empty() || url.starts_with('#') {
                continue;
            }
            if seen.insert(url.to_string()) {
                out.push(url.to_string());
            }
        }
        out
    }

    pub fn open(&mut self) {
        self.open = true;
        self.error.clear();
    }
}

/// 批量序列的类型（对齐 macOS `BatchSequencePanel.Mode`）。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum SequenceKind {
    #[default]
    Number,
    Letter,
    List,
}

/// 序列生成器的输入。模板里必须含一个 `*`，生成时逐项替换。
///
/// 数字/字母字段用字符串存，直接绑 egui 输入框——用户在框里输入的中间态
/// （空串、"1x"）也要能表达，解析放到 [`build_sequence`] 里做并给出具体错误。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SequenceSpec {
    pub kind: SequenceKind,
    pub template: String,
    /// 数字模式的起止/步长/补零宽度（字符串形式，解析时校验）。
    pub start: String,
    pub end: String,
    pub step: String,
    pub width: String,
    /// 字母模式的起止字符（单字符字符串）。
    pub letter_start: String,
    pub letter_end: String,
    /// 列表模式：逗号分隔的 token。
    pub list: String,
}

impl Default for SequenceSpec {
    fn default() -> Self {
        Self {
            kind: SequenceKind::Number,
            template: "https://example.com/file_*.jpg".to_string(),
            start: "1".into(),
            end: "10".into(),
            step: "1".into(),
            width: String::new(),
            letter_start: "a".into(),
            letter_end: "z".into(),
            list: String::new(),
        }
    }
}

/// 序列项上限：与批量对话框的 1000 上限一致，防止一次误生成几千条。
pub const SEQUENCE_LIMIT: usize = 1000;

/// 把序列模板展开成具体的 URL 列表。错误只来自用户输入，文案可直接显示。
///
/// 输出是**具体链接**（不是花括号模板），追加到批量框后由用户确认——所见即所得，
/// 也绕开"生成器语法"和 normalizer 花括号语法两套规则并存造成的困惑。
pub fn build_sequence(spec: &SequenceSpec) -> Result<Vec<String>, String> {
    if !spec.template.contains('*') {
        return Err("模板里要有一个 * 作为占位符".to_string());
    }
    let tokens: Vec<String> = match spec.kind {
        SequenceKind::Number => {
            let parse = |field: &str, raw: &str| -> Result<i64, String> {
                raw.trim()
                    .parse::<i64>()
                    .map_err(|_| format!("数字序列的{field}不是整数：{raw}"))
            };
            let start = parse("起点", &spec.start)?;
            let end = parse("终点", &spec.end)?;
            let step = if spec.step.trim().is_empty() {
                1
            } else {
                parse("步长", &spec.step)?
            };
            if step == 0 {
                return Err("步长不能为 0".to_string());
            }
            let width = if spec.width.trim().is_empty() {
                0
            } else {
                parse("补零", &spec.width)?.clamp(0, 16) as usize
            };
            if (end - start).signum() != step.signum() && start != end {
                return Err("数字区间的方向与步长不一致".to_string());
            }
            let mut out = Vec::new();
            let mut n = start;
            loop {
                if (step > 0 && n > end) || (step < 0 && n < end) {
                    break;
                }
                let token = if width > 0 {
                    format!("{n:0width$}", width = width)
                } else {
                    n.to_string()
                };
                out.push(token);
                if out.len() >= SEQUENCE_LIMIT {
                    break;
                }
                n = n.saturating_add(step);
            }
            out
        }
        SequenceKind::Letter => {
            let one = |raw: &str| -> Result<char, String> {
                let mut chars = raw.trim().chars();
                let ch = chars
                    .next()
                    .ok_or_else(|| "字母起点/终点不能为空".to_string())?;
                if chars.next().is_some() {
                    return Err("字母起点/终点必须恰好一个字符".to_string());
                }
                Ok(ch)
            };
            let a = one(&spec.letter_start)? as u32;
            let b = one(&spec.letter_end)? as u32;
            let step = if a <= b { 1i64 } else { -1i64 };
            let mut out = Vec::new();
            let mut c = a as i64;
            loop {
                if let Some(ch) = char::from_u32(c as u32) {
                    out.push(ch.to_string());
                }
                if out.len() >= SEQUENCE_LIMIT || c == b as i64 {
                    break;
                }
                c += step;
            }
            out
        }
        SequenceKind::List => spec
            .list
            .split(',')
            .map(str::trim)
            .filter(|token| !token.is_empty())
            .take(SEQUENCE_LIMIT)
            .map(str::to_string)
            .collect(),
    };
    if tokens.is_empty() {
        return Err("序列没有有效项".to_string());
    }
    Ok(tokens
        .into_iter()
        .map(|token| spec.template.replace('*', &token))
        .collect())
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
    /// 乌龟模式限速，文本语义同 `speed_limit`。
    pub turtle_limit: String,
    /// 「只在用电脑时限速」：用户离开电脑时放开全速。
    pub only_when_active: bool,
    /// 后端算出的实际生效限速（只读展示）：手动 + 乌龟 + 只在用电脑时折叠。
    pub effective_speed_limit: String,
    /// 用户此刻是否在电脑前（只读展示，用于解释上面的生效值）。
    pub user_active: bool,
    /// 冲突策略只读展示；Rust 侧固定 `rename`，不提供编辑。
    pub conflict_policy: String,
    /// 「保存与分类」：新任务按分类落到子目录。
    pub auto_categorize: bool,
    /// 分类 key → 子目录名（后端给的**生效值**，空串 = 下载根目录）。
    pub category_folders: std::collections::BTreeMap<String, String>,
    /// IPFS / IPNS 网关（后端给的生效值）。
    pub ipfs_gateway: String,
    /// S3 端点 / 区域 / Access Key（**不含** Secret Key）。
    pub s3_endpoint: String,
    pub s3_region: String,
    pub s3_access_key: String,
    pub s3_use_https: bool,
    /// Secret Key 是否已保存（后端只报存在性）。
    pub s3_secret_set: bool,
    /// Secret Key 输入框：空串 = 保持原值。密码类字段从不回填。
    pub s3_secret_key: String,
    /// 勾上 = 清掉已保存的 Secret Key。
    pub clear_s3_secret: bool,
    /// 代理模式：`off` / `manual` / `system`。
    pub proxy_mode: String,
    /// 代理类型：`http` / `socks5`。
    pub proxy_kind: String,
    pub proxy_host: String,
    /// 端口用文本暂存：空串与非法输入都要能表达，并在保存时给出具体错误。
    pub proxy_port: String,
    pub proxy_username: String,
    /// 代理密码输入框：空串 = 保持原值。
    pub proxy_password: String,
    /// 勾上 = 清掉已保存的代理密码。
    pub clear_proxy_password: bool,
    pub proxy_no_proxy: String,
    /// 代理密码是否已保存（只读展示）。
    pub proxy_secret_set: bool,
    /// 系统只配置了 PAC：本实现不求值，代理不会生效（只读展示）。
    pub proxy_pac_unevaluated: bool,
    /// 站点规则整表（Referer / UA / 自定义头 / 文件名前后缀）。
    pub site_rules: Vec<siphon_api::control::SiteRule>,
    /// 站点登录草稿（密码输入框不回填，勾「清除」才发空串）。
    pub site_logins: Vec<SiteLoginDraft>,
    /// Cookie 罐已缓存的主机数（只读，后端 `GET /config` 给）。
    pub cookie_hosts: usize,
    /// debrid token 草稿：键是 provider id，值是密码框文本（空 = 不改动）。
    pub debrid_tokens: BTreeMap<String, DebridTokenDraft>,
    /// 上次保存后端如实回执的「没照做」说明；重新打开时清空。
    pub notes: Vec<String>,
    pub error: String,
}

/// 站点登录的 UI 草稿：用户名明文回填，密码框永远空着。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct SiteLoginDraft {
    pub host: String,
    pub username: String,
    /// 密码输入框：空串 = 保持原值（后端按 host 保留旧密码）。
    pub password: String,
    /// 后端是否已有密码（决定是否显示「清除」勾选框）。
    pub secret_set: bool,
    /// 勾上 = 清掉已保存的密码。
    pub clear_secret: bool,
}

/// debrid token 的 UI 草稿：token 框永不回填，只显示「已保存」与清除勾选。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct DebridTokenDraft {
    /// token 输入框：空串 = 保持原值。
    pub token: String,
    /// 后端是否已有 token。
    pub secret_set: bool,
    /// 勾上 = 清除已保存的 token。
    pub clear_secret: bool,
}

impl SettingsDialog {
    /// 从后端当前值重置草稿（丢弃未保存的编辑）。
    pub fn reload(&mut self, config: &siphon_api::control::ConfigView) {
        self.download_directory = config.download_directory.clone();
        self.global_concurrent = config.global_concurrent.to_string();
        self.speed_limit = config.speed_limit.clone();
        self.turtle_limit = config.turtle_limit.clone();
        self.only_when_active = config.only_when_active;
        self.effective_speed_limit = config.effective_speed_limit.clone();
        self.user_active = config.user_active;
        self.conflict_policy = config.conflict_policy.clone();
        self.auto_categorize = config.auto_categorize;
        self.category_folders = effective_folders(config);
        self.ipfs_gateway = config.ipfs_gateway.clone();
        self.s3_endpoint = config.s3.endpoint.clone();
        self.s3_region = config.s3.region.clone();
        self.s3_access_key = config.s3.access_key.clone();
        self.s3_use_https = config.s3.use_https;
        self.s3_secret_set = config.s3.secret_set;
        self.s3_secret_key.clear();
        self.clear_s3_secret = false;
        self.proxy_mode = config.proxy.mode.clone();
        self.proxy_kind = config.proxy.kind.clone();
        self.proxy_host = config.proxy.host.clone();
        self.proxy_port = if config.proxy.port == 0 {
            String::new()
        } else {
            config.proxy.port.to_string()
        };
        self.proxy_username = config.proxy.username.clone();
        self.proxy_password.clear();
        self.clear_proxy_password = false;
        self.proxy_no_proxy = config.proxy.no_proxy.clone();
        self.proxy_secret_set = config.proxy.secret_set;
        self.proxy_pac_unevaluated = config.proxy.pac_unevaluated;
        self.site_rules = config.site_rules.clone();
        self.site_logins = config
            .site_logins
            .iter()
            .map(|view| SiteLoginDraft {
                host: view.host.clone(),
                username: view.username.clone(),
                password: String::new(),
                secret_set: view.secret_set,
                clear_secret: false,
            })
            .collect();
        // debrid：为全部服务商建空草稿，只把后端报告「已保存」的标记出来。
        // token 永不回填到输入框。
        self.debrid_tokens = siphon_api::control::DEBRID_PROVIDERS
            .iter()
            .map(|(id, _, _)| {
                let secret_set = config
                    .debrid_tokens
                    .iter()
                    .any(|view| view.provider_id.eq_ignore_ascii_case(id) && view.secret_set);
                (
                    (*id).to_string(),
                    DebridTokenDraft {
                        token: String::new(),
                        secret_set,
                        clear_secret: false,
                    },
                )
            })
            .collect();
        self.cookie_hosts = config.cookie_hosts;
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
    /// 乌龟限速，语义同 `speed_limit`。
    pub turtle_limit: Option<String>,
    /// `Some` 表示用户翻转了这个开关。
    pub only_when_active: Option<bool>,
    /// 「保存与分类」开关；`Some` 表示用户翻转了它。
    pub auto_categorize: Option<bool>,
    /// 整表替换的分类目录名；`Some` 表示表里有改动。
    pub category_folders: Option<std::collections::BTreeMap<String, String>>,
    /// IPFS 网关；`Some("")` = 回到内置默认。
    pub ipfs_gateway: Option<String>,
    /// S3 段：只带**改过的**键；`secret_key` 只在用户输入或勾了清除时出现。
    pub s3: Option<S3Patch>,
    /// 代理段：同样只带改过的键。
    pub proxy: Option<ProxyPatch>,
    /// 站点规则整表；`Some` 表示表里有改动（整表替换）。
    pub site_rules: Option<Vec<siphon_api::control::SiteRule>>,
    /// 站点登录整表；每条的 password 只在输入或勾清除时才带。
    pub site_logins: Option<Vec<SiteLoginPatch>>,
    /// debrid token 增量：键是 provider id，值是 token（空串 = 清除）。
    /// 只带用户实际输入或勾了清除的服务商。
    pub debrid_tokens: Option<BTreeMap<String, String>>,
}

/// `/config` 的一条站点登录增量。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct SiteLoginPatch {
    pub host: String,
    pub username: String,
    /// `Some("")` = 清除已保存的密码；`None` = 保持原值。
    pub password: Option<String>,
}

/// `/config` 的 `s3` 段。`None` 的字段 = 本次不动。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct S3Patch {
    pub endpoint: Option<String>,
    pub region: Option<String>,
    pub access_key: Option<String>,
    pub use_https: Option<bool>,
    /// `Some("")` = 清除已保存的 Secret Key。
    pub secret_key: Option<String>,
}

impl S3Patch {
    pub fn is_empty(&self) -> bool {
        self == &Self::default()
    }
}

/// `/config` 的 `proxy` 段。`None` 的字段 = 本次不动。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct ProxyPatch {
    pub mode: Option<String>,
    pub kind: Option<String>,
    pub host: Option<String>,
    pub port: Option<u16>,
    pub username: Option<String>,
    /// `Some("")` = 清除已保存的密码。
    pub password: Option<String>,
    pub no_proxy: Option<String>,
}

impl ProxyPatch {
    pub fn is_empty(&self) -> bool {
        self == &Self::default()
    }
}

/// 后端给的分类目录表 + 内置默认值补齐。
///
/// 老服务端不返回 `categoryFolders`，直接拿空表画界面会显示一排空输入框，
/// 让人以为「所有分类都存到根目录」。补的默认值来自 `siphon-core`，与后端
/// 真正落点用的是同一份规则，不是界面另写一套。
fn effective_folders(
    config: &siphon_api::control::ConfigView,
) -> std::collections::BTreeMap<String, String> {
    let mut table = config.category_folders.clone();
    for (key, folder) in siphon_core::product::default_category_folders() {
        table.entry(key).or_insert(folder);
    }
    table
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
    if draft.turtle_limit != current.turtle_limit {
        patch.turtle_limit = Some(draft.turtle_limit.clone());
    }
    if draft.only_when_active != current.only_when_active {
        patch.only_when_active = Some(draft.only_when_active);
    }
    if draft.auto_categorize != current.auto_categorize {
        patch.auto_categorize = Some(draft.auto_categorize);
    }
    // 整表比较：后端回的是生效表，草稿带着同一张表，所以「有差异」等价于
    // 「用户改过目录名」。空串是合法意图（存到根目录），不能被过滤掉。
    if draft.category_folders != effective_folders(current) {
        patch.category_folders = Some(draft.category_folders.clone());
    }
    // ---- 站点规则 ----
    // 整表比较；改了就整表下发。空主机是无效规则，提前拦住（后端也拒绝）。
    if draft.site_rules != current.site_rules {
        if let Some(bad) = draft
            .site_rules
            .iter()
            .find(|rule| rule.host.trim().is_empty())
        {
            return Err(format!(
                "站点规则有一条没填主机（id={}）：主机是匹配键，不能为空",
                bad.id
            ));
        }
        patch.site_rules = Some(draft.site_rules.clone());
    }
    // ---- 站点登录 ----
    // 密码框空且没勾清除 = 保持原值（不进 patch）；否则整表下发。
    let logins_changed = draft.site_logins.len() != current.site_logins.len()
        || draft
            .site_logins
            .iter()
            .zip(current.site_logins.iter())
            .any(|(draft, view)| {
                draft.host != view.host
                    || draft.username != view.username
                    || !draft.password.is_empty()
                    || draft.clear_secret
            })
        || draft
            .site_logins
            .iter()
            .any(|login| login.host.trim().is_empty());
    if logins_changed {
        if let Some(bad) = draft
            .site_logins
            .iter()
            .find(|login| login.host.trim().is_empty())
        {
            return Err(format!(
                "站点登录有一条没填主机（{}）：主机是匹配键，不能为空",
                bad.username
            ));
        }
        patch.site_logins = Some(
            draft
                .site_logins
                .iter()
                .map(|login| SiteLoginPatch {
                    host: login.host.clone(),
                    username: login.username.clone(),
                    password: if !login.password.is_empty() {
                        Some(login.password.clone())
                    } else if login.clear_secret && login.secret_set {
                        Some(String::new())
                    } else {
                        None
                    },
                })
                .collect(),
        );
    }
    // ---- debrid token ----
    // 只带用户输入了新 token 或勾了清除的服务商；空框且没勾清除 = 不碰。
    let mut debrid = BTreeMap::new();
    for (id, draft_token) in &draft.debrid_tokens {
        if !draft_token.token.trim().is_empty() {
            debrid.insert(id.clone(), draft_token.token.trim().to_string());
        } else if draft_token.clear_secret && draft_token.secret_set {
            // 空串 = 后端清除该服务商的 token。
            debrid.insert(id.clone(), String::new());
        }
    }
    if !debrid.is_empty() {
        patch.debrid_tokens = Some(debrid);
    }
    // ---- 协议网关 ----
    let ipfs = draft.ipfs_gateway.trim().trim_end_matches('/');
    if ipfs != current.ipfs_gateway.trim().trim_end_matches('/') {
        if !ipfs.is_empty() && !(ipfs.starts_with("http://") || ipfs.starts_with("https://")) {
            return Err("IPFS 网关必须以 http:// 或 https:// 开头".to_string());
        }
        patch.ipfs_gateway = Some(ipfs.to_string());
    }
    let mut s3 = S3Patch::default();
    let endpoint = draft.s3_endpoint.trim();
    if endpoint != current.s3.endpoint.trim() {
        s3.endpoint = Some(endpoint.to_string());
    }
    let region = draft.s3_region.trim();
    if region != current.s3.region.trim() {
        s3.region = Some(region.to_string());
    }
    let access_key = draft.s3_access_key.trim();
    if access_key != current.s3.access_key.trim() {
        s3.access_key = Some(access_key.to_string());
    }
    if draft.s3_use_https != current.s3.use_https {
        s3.use_https = Some(draft.s3_use_https);
    }
    if !draft.s3_secret_key.is_empty() {
        // 输入的密钥原样下发：后端只去首尾空白，中间字符是密钥的一部分。
        s3.secret_key = Some(draft.s3_secret_key.clone());
    } else if draft.clear_s3_secret && current.s3.secret_set {
        s3.secret_key = Some(String::new());
    }
    if !s3.is_empty() {
        patch.s3 = Some(s3);
    }
    // ---- 代理 ----
    let mut proxy = ProxyPatch::default();
    let mode = draft.proxy_mode.trim();
    if !matches!(mode, "off" | "manual" | "system") {
        return Err(format!(
            "代理模式只接受 off / manual / system（收到 {mode}）"
        ));
    }
    if mode != current.proxy.mode {
        proxy.mode = Some(mode.to_string());
    }
    if mode == "manual" {
        let kind = draft.proxy_kind.trim();
        if !matches!(kind, "http" | "socks5") {
            return Err(format!("代理类型只接受 http / socks5（收到 {kind}）"));
        }
        // 从别的模式切进来时带**全量**：后端在 `off` 时已经把 manual 清掉了，
        // 只发「改过的字段」会让它拿不到主机名。已经就是手动模式时只发改过的，
        // 否则「看一眼设置再保存」会把环境变量发现的代理固化成用户配置。
        let switched = mode != current.proxy.mode;
        if switched || kind != current.proxy.kind {
            proxy.kind = Some(kind.to_string());
        }
        let host = draft.proxy_host.trim();
        if host.is_empty() {
            return Err("手动代理需要主机名（例如 127.0.0.1）".to_string());
        }
        if switched || host != current.proxy.host.trim() {
            proxy.host = Some(host.to_string());
        }
        let port_text = draft.proxy_port.trim();
        let port = port_text
            .parse::<u16>()
            .ok()
            .filter(|port| *port > 0)
            .ok_or_else(|| format!("代理端口必须是 1–65535 的整数，收到：{port_text}"))?;
        if switched || port != current.proxy.port {
            proxy.port = Some(port);
        }
        let username = draft.proxy_username.trim();
        if switched || username != current.proxy.username.trim() {
            proxy.username = Some(username.to_string());
        }
        if !draft.proxy_password.is_empty() {
            proxy.password = Some(draft.proxy_password.clone());
        } else if draft.clear_proxy_password && current.proxy.secret_set {
            proxy.password = Some(String::new());
        }
    }
    if draft.proxy_no_proxy.trim() != current.proxy.no_proxy.trim() {
        proxy.no_proxy = Some(draft.proxy_no_proxy.trim().to_string());
    }
    if !proxy.is_empty() {
        patch.proxy = Some(proxy);
    }
    Ok(patch)
}

/// 进度详情窗口当前展示的任务 id；`None` 表示没打开。
pub type DetailTarget = Option<String>;

/// 优先级档位。后端是 i32，界面只给三档 —— 让用户输任意整数既没有语义，
/// 也没法在表格里一眼看出「谁先下」。
pub const PRIORITY_HIGH: i32 = 10;
pub const PRIORITY_NORMAL: i32 = 0;
pub const PRIORITY_LOW: i32 = -10;

/// 优先级 → 中文档位。非三档整数的值（CLI 设置过）按方向就近归类。
pub fn priority_label(priority: i32) -> &'static str {
    if priority >= PRIORITY_HIGH {
        crate::i18n::ts("高")
    } else if priority <= PRIORITY_LOW {
        crate::i18n::ts("低")
    } else {
        crate::i18n::ts("普通")
    }
}

/// 顶部/状态栏用的任务计数。
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct Counts {
    pub total: usize,
    pub active: usize,
    pub waiting: usize,
    pub paused: usize,
    pub done: usize,
    pub failed: usize,
}

impl Counts {
    /// 从任务列表投影。`removed` 不计入任何一栏：它留在库里只为对账，
    /// 出现在「已完成 3」里会让用户以为有三个文件落盘了。
    pub fn of(tasks: &[TaskView]) -> Self {
        let mut counts = Self {
            total: tasks.len(),
            ..Self::default()
        };
        for task in tasks {
            match task.state.as_str() {
                "active" => counts.active += 1,
                "pending" => counts.waiting += 1,
                "paused" => counts.paused += 1,
                "completed" => counts.done += 1,
                "error" => counts.failed += 1,
                _ => {}
            }
        }
        counts
    }

    /// 「正在进行」= 下载中 + 等待中。
    pub fn running(&self) -> usize {
        self.active + self.waiting
    }
}

/// 设置窗口「更新」分节的界面状态。
///
/// 更新源与自动检查**不属于后端 config**：它们直接落在数据目录的
/// `update-preferences.json` 里，由界面/CLI/无界面宿主共用。因此这里的草稿
/// 与后端的四项设置分开保存，也不参与「保存」按钮的提交。
#[derive(Debug, Clone, Default)]
pub struct UpdateUi {
    pub current_version: String,
    /// 最近一次检查/安装的一行结论。
    pub status: String,
    /// 发现的新版本；`None` 表示已是最新或尚未检查。
    pub available: Option<siphon_update::UpdateInfo>,
    pub checking: bool,
    pub installing: bool,
    /// 下载/校验进度。
    pub progress: Option<siphon_update::Progress>,
    pub source: siphon_update::SourceChoice,
    /// GitHub 仓库草稿（`owner/repo`）。
    pub repo: String,
    /// 自定义 feed 草稿。
    pub feed_url: String,
    pub auto_check: bool,
    /// 安装前的确认状态：为真时展开确认区，不直接下载。
    pub confirm: bool,
    /// 安装失败的原因。成功时进程会退出，用不到这个字段。
    pub error: String,
    /// 安装日志路径（helper 启动后给出）。
    pub install_log: Option<String>,
}

impl UpdateUi {
    /// 从落盘偏好与当前版本恢复。
    pub fn from_preferences(prefs: &siphon_update::Preferences, current_version: String) -> Self {
        let repo = prefs.repo.clone().unwrap_or_default();
        Self {
            current_version,
            source: prefs.source,
            auto_check: prefs.auto_check,
            repo: if repo.is_empty() {
                siphon_update::config::DEFAULT_REPO.to_string()
            } else {
                repo
            },
            feed_url: prefs.feed_url.clone().unwrap_or_default(),
            ..Self::default()
        }
    }

    /// 把一次检查结果落到界面上。失败与「已是最新」必须显示成不同的话。
    pub fn apply(&mut self, outcome: siphon_update::CheckOutcome) {
        self.checking = false;
        self.installing = false;
        self.progress = None;
        self.error.clear();
        self.confirm = false;
        self.status = outcome.message();
        self.available = match outcome {
            siphon_update::CheckOutcome::Available(info) => Some(*info),
            _ => None,
        };
    }

    /// 安装按钮是否可用：有可安装的新版本，且没有正在进行的操作。
    pub fn can_install(&self) -> bool {
        self.available
            .as_ref()
            .is_some_and(siphon_update::UpdateInfo::installable)
            && !self.checking
            && !self.installing
    }

    /// 打开发布页的地址（无法自动安装时用）。
    pub fn release_page(&self) -> Option<&str> {
        let info = self.available.as_ref()?;
        if info.installable() {
            return None;
        }
        info.page_url.as_deref().or(Some(info.url.as_str()))
    }

    /// 下载进度百分比；总长未知时返回 `None`。
    pub fn percent(&self) -> Option<f32> {
        let progress = self.progress?;
        let total = progress.total.filter(|total| *total > 0)?;
        Some((progress.done as f32 / total as f32 * 100.0).clamp(0.0, 100.0))
    }

    /// 安装确认区要展示的事实 —— 让用户在按下"安装"前看到从哪来、装什么。
    pub fn confirm_summary(&self) -> Option<String> {
        let info = self.available.as_ref()?;
        let host = siphon_update::trusted_url(&info.url)
            .map(|url| url.host)
            .unwrap_or_else(|| "未知来源".to_string());
        let digest = info
            .sha256
            .as_deref()
            .map(|sha| format!("{}…", &sha[..sha.len().min(16)]))
            .unwrap_or_else(|| "无".to_string());
        let trust = match info.origin {
            siphon_update::Origin::Github => "GitHub 资产摘要 + 代码签名校验",
            siphon_update::Origin::Feed => "发布签名（内置公钥）+ 代码签名校验",
        };
        Some(format!(
            "版本 {} · 来源 {} · SHA-256 {} · {}",
            info.version, host, digest, trust
        ))
    }
}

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
    /// 更新分节的状态（设置窗口内）。
    pub update: UpdateUi,
    /// 进度详情窗口的目标任务 id（按 id 查，刷新后仍能跟上同一任务）。
    pub detail: DetailTarget,
    /// 详情窗口当前分页（状态 / 限速 / 完成）。
    pub detail_tab: DetailTab,
    /// 详情窗口用的完整体（含落点、错误等列表不返回的字段）。
    /// 与列表同一节奏刷新：逐帧回查会把速度采样打乱。
    pub detail_task: Option<TaskView>,
    /// 最近一次操作的结果提示（成功或失败都显示，避免静默失败）。
    pub notice: String,
    /// 队列快照（`/queues`）；空表示后端没配置队列。
    pub queues: Vec<QueueView>,
    /// 全局并发上限，来自 `/queues`。
    pub global_concurrent: usize,
    /// 队列窗口是否打开。
    pub queues_open: bool,
    /// 连选锚点：上一次单击的行 id。
    pub anchor: Option<String>,
    /// 「关于」窗口。
    pub about_open: bool,
    /// 「快捷键」窗口（帮助菜单）。
    pub shortcuts_open: bool,
    /// 「查找」对话框：输入关键字并逐个定位匹配任务。
    pub find: FindDialog,
    /// 「批量添加」对话框：一次粘贴多行链接。
    pub batch: BatchDialog,
    /// 批量序列生成器的草稿（在批量对话框里展开成多条链接）。
    pub sequence: SequenceSpec,
    /// 被隐藏的列（表头右键「列」菜单控制）。文件名列永不隐藏。
    pub hidden_cols: BTreeSet<SortKey>,
    /// 每列过滤词（表头右键输入）。按列标识存，空值视为无过滤。
    pub column_filters: BTreeMap<SortKey, String>,
    /// 「列」设置窗口是否打开（视图菜单入口，列出所有列勾选框）。
    pub columns_open: bool,
    /// 最近下载快照（`/recent`，按完成时间倒序，后端已排好）。
    pub recent: Vec<DownloadInfo>,
    /// 内容区是否切到「最近下载」视图。
    ///
    /// 早先这是一个独立弹窗，用户反馈「为什么要单独开一个窗口」——历史记录
    /// 是主列表的另一种读法，嵌在内容区里才符合直觉（切回任一分类即退出）。
    pub recent_view: bool,
    /// 右侧预览窗格是否打开（视图菜单 / 窗格右上角切换）。默认关闭：预览会
    /// 吃掉列表宽度，没选中任务时只是一块空白。
    pub preview_open: bool,
    /// 预览窗格用的完整体（含落点）。`/tasks` 列表刻意不返回 `destination`，
    /// 由 app 层按唯一选中的 id 单独取一次；未打开或多选时为空。
    pub preview_task: Option<TaskView>,
    /// 缩放系数（1.0 = 100%）。
    pub zoom: f32,
    pub dark_mode: bool,
    /// 强调色方案（外观偏好，落 ui-preferences.json，不进控制面）。
    pub accent: crate::theme::Accent,
    /// 界面语言（外观偏好，落 ui-preferences.json）。
    pub language: crate::i18n::Language,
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
        .into_iter()
        .filter(|task| column_filters_match(&self.column_filters, task))
        .collect()
    }

    /// 单击选行：`additive` = ⌘/Ctrl，`range` = Shift。
    ///
    /// Shift 连选必须按**当前可见顺序**取区间，而不是按 id 排序 —— 用户看到
    /// 的是筛选后的列表，选中范围要跟眼睛一致。
    pub fn select_row(&mut self, id: &str, additive: bool, range: bool, order: &[String]) {
        if range
            && let Some(anchor) = self.anchor.clone()
            && let Some(from) = order.iter().position(|row| row == &anchor)
            && let Some(to) = order.iter().position(|row| row == id)
        {
            let (low, high) = if from <= to { (from, to) } else { (to, from) };
            self.selected = order[low..=high].iter().cloned().collect();
            return;
        }
        self.toggle_select(id, additive);
        self.anchor = Some(id.to_string());
    }

    /// 任务计数（不受当前分类/搜索影响，状态栏看的是全局）。
    pub fn counts(&self) -> Counts {
        Counts::of(&self.tasks)
    }

    /// 全局下载速度（仅统计正在下载的任务）。
    pub fn total_speed(&self) -> i64 {
        self.tasks
            .iter()
            .filter(|task| task.state == "active")
            .map(|task| task.speed)
            .sum()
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

    #[test]
    fn sequence_number_letter_and_list_expand() {
        let spec = SequenceSpec {
            template: "https://h/f_*.bin".into(),
            start: "1".into(),
            end: "3".into(),
            step: "1".into(),
            width: String::new(),
            ..Default::default()
        };
        assert_eq!(
            build_sequence(&spec).unwrap(),
            vec![
                "https://h/f_1.bin".to_string(),
                "https://h/f_2.bin".to_string(),
                "https://h/f_3.bin".to_string(),
            ]
        );

        let padded = SequenceSpec {
            end: "2".into(),
            width: "3".into(),
            ..spec.clone()
        };
        assert_eq!(
            build_sequence(&padded).unwrap(),
            vec![
                "https://h/f_001.bin".to_string(),
                "https://h/f_002.bin".to_string(),
            ]
        );

        let letters = SequenceSpec {
            kind: SequenceKind::Letter,
            template: "https://h/*/x.iso".into(),
            letter_start: "a".into(),
            letter_end: "c".into(),
            ..Default::default()
        };
        assert_eq!(
            build_sequence(&letters).unwrap(),
            vec![
                "https://h/a/x.iso".to_string(),
                "https://h/b/x.iso".to_string(),
                "https://h/c/x.iso".to_string(),
            ]
        );

        let list = SequenceSpec {
            kind: SequenceKind::List,
            template: "https://h/*.zip".into(),
            list: "alpha, beta, gamma".into(),
            ..Default::default()
        };
        assert_eq!(build_sequence(&list).unwrap().len(), 3);
    }

    #[test]
    fn sequence_rejects_bad_templates_and_is_bounded() {
        let no_star = SequenceSpec {
            template: "https://h/a.bin".into(),
            ..Default::default()
        };
        assert!(build_sequence(&no_star).is_err());

        let backwards = SequenceSpec {
            start: "10".into(),
            end: "1".into(),
            step: "1".into(),
            ..Default::default()
        };
        assert!(build_sequence(&backwards).is_err());

        // 单字符字母表不会超过 1000；数字区间到极限会截断而非爆量。
        let huge = SequenceSpec {
            end: "5000".into(),
            ..Default::default()
        };
        assert_eq!(build_sequence(&huge).unwrap().len(), SEQUENCE_LIMIT);
    }

    #[test]
    fn column_filters_are_case_insensitive_and_anded() {
        let tasks = vec![
            task("1", "Ubuntu ISO", "active", "general", 1000, 100),
            task("2", "ubuntu 补丁", "paused", "programs", 500, 0),
            task("3", "Movie.mkv", "completed", "video", 2000, 0),
        ];
        let mut filters = BTreeMap::new();
        filters.insert(SortKey::Name, "ubuntu".to_string());
        let hit = filter_and_sort(&tasks, "all", "", SortKey::Name, SortDir::Asc)
            .into_iter()
            .filter(|task| column_filters_match(&filters, task))
            .collect::<Vec<_>>();
        assert_eq!(hit.len(), 2, "名称过滤应大小写不敏感命中两条 ubuntu");
        // 再叠加「分类」过滤：AND 后只剩 program 那条。
        filters.insert(SortKey::Category, "程序".to_string());
        let hit = filter_and_sort(&tasks, "all", "", SortKey::Name, SortDir::Asc)
            .into_iter()
            .filter(|task| column_filters_match(&filters, task))
            .collect::<Vec<_>>();
        assert_eq!(hit.len(), 1);
        assert_eq!(hit[0].id, "2");
    }

    #[test]
    fn empty_column_filter_matches_all() {
        let tasks = [task("1", "A", "active", "general", 100, 0)];
        let mut filters = BTreeMap::new();
        filters.insert(SortKey::Name, "   ".to_string());
        assert!(column_filters_match(&filters, &tasks[0]));
    }

    #[test]
    fn add_torrent_opens_dialog_and_requests_url_focus() {
        let mut dialog = AddDialog {
            error: "上次的错误".to_string(),
            ..Default::default()
        };
        dialog.open_torrent();
        assert!(dialog.open);
        assert!(dialog.focus_url);
        assert!(dialog.error.is_empty(), "打开对话框应清掉上次错误");
    }

    #[test]
    fn batch_links_skip_blanks_comments_and_duplicates() {
        let dialog = BatchDialog {
            text: "  https://a/1.zip  \n\n# 注释行\n https://a/2.iso \nhttps://example.com/a.zip\n  # 另一个注释\n".to_string(),
            ..Default::default()
        };
        assert_eq!(
            dialog.links(),
            vec![
                "https://a/1.zip".to_string(),
                "https://a/2.iso".to_string(),
                "https://example.com/a.zip".to_string()
            ]
        );
    }

    #[test]
    fn batch_links_cap_at_one_thousand() {
        let text = (0..1200)
            .map(|i| format!("https://example.com/{i}.zip"))
            .collect::<Vec<_>>()
            .join("\n");
        let dialog = BatchDialog {
            text,
            ..Default::default()
        };
        // 上限 1000，防止一次误粘贴几千行把添加线程与后端打爆。
        assert_eq!(dialog.links().len(), 1000);
    }

    #[test]
    fn added_sort_uses_real_time_not_id_text() {
        // 旧实现按 id 字符串比：`ffff-0` > `1a-0`，看似「新」，实际时间更早。
        let mut older = task("ffff-0", "old", "completed", "general", 100, 0);
        older.added_at = Some("2026-12-01T00:00:00Z".to_string());
        let mut newer = task("1a-0", "new", "active", "general", 100, 0);
        newer.added_at = Some("2026-12-13T00:00:00Z".to_string());
        let tasks = vec![newer, older];

        let asc = filter_and_sort(&tasks, "all", "", SortKey::Added, SortDir::Asc);
        assert_eq!(asc[0].name, "old", "升序应按真实添加时间");
        let desc = filter_and_sort(&tasks, "all", "", SortKey::Added, SortDir::Desc);
        assert_eq!(desc[0].name, "new");
    }

    #[test]
    fn added_sort_falls_back_to_the_id_millis_prefix() {
        // 旧记录没有 addedAt：id 前缀是十六进制毫秒（`fresh_id` 的形态）。
        let mut older = task("1a-0", "old", "completed", "general", 100, 0);
        older.added_at = None;
        let mut newer = task("1000-0", "new", "active", "general", 100, 0);
        newer.added_at = None;
        let tasks = vec![newer, older];
        let desc = filter_and_sort(&tasks, "all", "", SortKey::Added, SortDir::Desc);
        assert_eq!(desc[0].name, "new", "0x1000 ms 晚于 0x1a ms");
    }

    #[test]
    fn queue_column_falls_back_to_the_default_queue_and_sorts() {
        let mut item = task("1", "a.zip", "active", "beta", 100, 0);
        assert_eq!(queue_text(&item), "beta");
        // 老记录可能没写队列名：显示默认队列，而不是空一格。
        item.queue = String::new();
        assert_eq!(queue_text(&item), "main");
        assert_eq!(column_text(SortKey::Queue, &item), "main");

        let mut filters = BTreeMap::new();
        filters.insert(SortKey::Queue, "mai".to_string());
        assert!(column_filters_match(&filters, &item));

        let fast = task("2", "b.zip", "active", "alpha", 100, 0);
        let slow = task("3", "c.zip", "active", "zeta", 100, 0);
        let tasks = vec![slow, fast];
        let asc = filter_and_sort(&tasks, "all", "", SortKey::Queue, SortDir::Asc);
        assert_eq!(asc[0].queue, "alpha");
        assert_eq!(asc[1].queue, "zeta");
    }

    #[test]
    fn source_and_note_columns_follow_the_macos_semantics() {
        let mut item = task("1", "a.zip", "error", "general", 100, 0);
        item.error = Some("连接被拒绝".to_string());
        // 没有 origin 时退回下载 URL；备注列退回错误原因。
        assert_eq!(source_text(&item), item.url);
        assert_eq!(note_text(&item), "连接被拒绝");
        // 有 origin / note 时优先它们（origin 是用户粘的原文，不是下载地址）。
        item.origin = Some("https://video.example/watch/1".to_string());
        item.note = Some("季度报告".to_string());
        assert_eq!(source_text(&item), "https://video.example/watch/1");
        assert_eq!(note_text(&item), "季度报告");
        // 两列的空态都是破折号，不冒出空串。
        let bare = task("2", "b", "active", "general", 1, 0);
        assert_eq!(note_text(&bare), "—");
        assert_eq!(column_text(SortKey::Added, &bare), "—");
    }

    #[test]
    fn added_and_source_columns_are_filterable() {
        let mut item = task("1", "a.zip", "active", "general", 100, 0);
        item.added_at = Some("2026-12-13T08:00:00Z".to_string());
        item.origin = Some("https://mirror.example/file.zip".to_string());
        let mut filters = BTreeMap::new();
        filters.insert(SortKey::Added, "2026-12".to_string());
        filters.insert(SortKey::Source, "mirror.example".to_string());
        assert!(column_filters_match(&filters, &item));
        filters.insert(SortKey::Source, "elsewhere.example".to_string());
        assert!(!column_filters_match(&filters, &item));
    }

    fn task(id: &str, name: &str, state: &str, queue: &str, total: i64, speed: i64) -> TaskView {
        TaskView {
            id: id.to_string(),
            name: name.to_string(),
            url: format!("https://example.com/{name}"),
            state: state.to_string(),
            queue: queue.to_string(),
            category: queue.to_string(),
            priority: 0,
            downloaded: 0,
            total,
            speed,
            peers: 0,
            destination: None,
            error: None,
            ..Default::default()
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
    fn sorting_by_new_columns_is_stable_for_unknown_eta() {
        let mut fast = task("1", "fast", "active", "video", 1000, 100);
        fast.downloaded = 900;
        let mut slow = task("2", "slow", "active", "music", 1000, 10);
        slow.downloaded = 0;
        // 速度 0 → 剩余时间未知，必须排在所有可知的后面（升序）。
        let unknown = task("3", "unknown", "paused", "general", 1000, 0);
        let tasks = vec![slow.clone(), unknown.clone(), fast.clone()];
        let by_eta = filter_and_sort(&tasks, "all", "", SortKey::Eta, SortDir::Asc);
        assert_eq!(by_eta[0].id, "1");
        assert_eq!(by_eta[1].id, "2");
        assert_eq!(by_eta[2].id, "3");
        // 分类按 key 排序，与显示名无关，但顺序必须稳定。
        let by_category = filter_and_sort(&tasks, "all", "", SortKey::Category, SortDir::Asc);
        assert_eq!(by_category[0].queue, "general");
        let by_state = filter_and_sort(&tasks, "all", "", SortKey::State, SortDir::Asc);
        assert_eq!(by_state[0].state, "active");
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
    fn counts_classify_every_state_once() {
        let tasks = vec![
            task("1", "a", "active", "", 10, 1),
            task("2", "b", "pending", "", 10, 0),
            task("3", "c", "paused", "", 10, 0),
            task("4", "d", "completed", "", 10, 0),
            task("5", "e", "error", "", 10, 0),
            task("6", "f", "removed", "", 10, 0),
        ];
        let counts = Counts::of(&tasks);
        assert_eq!(counts.total, 6);
        assert_eq!(counts.active, 1);
        assert_eq!(counts.waiting, 1);
        assert_eq!(counts.paused, 1);
        assert_eq!(counts.done, 1);
        assert_eq!(counts.failed, 1);
        // removed 不属于任何一类，加起来允许小于总数 —— 这是刻意的。
        assert_eq!(counts.running(), 2);
    }

    #[test]
    fn shift_click_selects_the_visible_range() {
        let mut state = UiState::new();
        let order = vec!["c".to_string(), "a".to_string(), "b".to_string()];
        state.select_row("c", false, false, &order);
        // 可见顺序里 a 在 c 之后，b 在 a 之后 → 区间是 c..=b，而不是 id 序。
        state.select_row("b", false, true, &order);
        assert_eq!(state.selected_ids(), vec!["a", "b", "c"]);
        // 反向连选得到同样的集合。
        state.select_row("c", false, false, &order);
        state.select_row("b", false, true, &order);
        assert_eq!(state.selected_ids().len(), 3);
        // 无锚点时退化成普通单击。
        let mut fresh = UiState::new();
        fresh.select_row("a", false, true, &order);
        assert_eq!(fresh.selected_ids(), vec!["a"]);
    }

    #[test]
    fn priority_bands() {
        assert_eq!(priority_label(0), "普通");
        assert_eq!(priority_label(10), "高");
        assert_eq!(priority_label(99), "高");
        assert_eq!(priority_label(-10), "低");
        assert_eq!(priority_label(-3), "普通");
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
            ..Default::default()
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
    fn config_patch_carries_save_and_categorize_changes() {
        let current = config("/downloads", 4, "");
        let mut draft = SettingsDialog::default();
        draft.reload(&current);
        // 只翻开关：目录表没动就不该跟着下发。
        draft.auto_categorize = true;
        let patch = build_config_patch(&draft, &current).unwrap();
        assert_eq!(patch.auto_categorize, Some(true));
        assert_eq!(patch.category_folders, None);

        // 改一个目录名：整表下发（后端按整表替换）。
        draft
            .category_folders
            .insert("video".to_string(), "Movies".to_string());
        let patch = build_config_patch(&draft, &current).unwrap();
        let folders = patch.category_folders.expect("改过目录名应当整表下发");
        assert_eq!(folders.get("video").map(String::as_str), Some("Movies"));
        // 其余分类保持内置目录名，客户端不得把它们悄悄清空。
        assert_eq!(
            folders.get("compressed").map(String::as_str),
            Some("压缩包")
        );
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
    fn config_patch_carries_gateway_changes() {
        let current = config("/downloads", 4, "");
        let mut draft = SettingsDialog::default();
        draft.reload(&current);
        // 没动过：网关两段都不下发。
        let patch = build_config_patch(&draft, &current).unwrap();
        assert!(patch.ipfs_gateway.is_none());
        assert!(patch.s3.is_none());

        // 尾斜杠收敛后再比较与下发，避免「只多了个斜杠」也算一次修改。
        draft.ipfs_gateway = "https://gw.example/".into();
        draft.s3_endpoint = " minio.example:9000 ".into();
        draft.s3_region = "cn-east-1".into();
        draft.s3_access_key = "AK".into();
        draft.s3_secret_key = "SK".into();
        draft.s3_use_https = false;
        let patch = build_config_patch(&draft, &current).unwrap();
        assert_eq!(patch.ipfs_gateway.as_deref(), Some("https://gw.example"));
        let s3 = patch.s3.expect("改过 S3 应下发");
        assert_eq!(s3.endpoint.as_deref(), Some("minio.example:9000"));
        assert_eq!(s3.region.as_deref(), Some("cn-east-1"));
        assert_eq!(s3.access_key.as_deref(), Some("AK"));
        assert_eq!(s3.secret_key.as_deref(), Some("SK"));
        assert_eq!(s3.use_https, Some(false));

        // scheme 不对的网关在界面层就拦住，不必等后端 400。
        draft.ipfs_gateway = "ipfs://bafyCID".into();
        assert!(
            build_config_patch(&draft, &current)
                .unwrap_err()
                .contains("http")
        );
    }

    #[test]
    fn gateway_secret_is_only_sent_when_typed_or_cleared() {
        let mut current = config("/downloads", 4, "");
        current.s3.secret_set = true;
        current.s3.endpoint = "minio.example:9000".into();
        current.s3.region = "us-east-1".into();
        current.s3.access_key = "AK".into();
        let mut draft = SettingsDialog::default();
        draft.reload(&current);
        assert!(draft.s3_secret_key.is_empty(), "密钥永不回填");

        // 只改端点：不带 secretKey，后端保持原值。
        draft.s3_endpoint = "other.example".into();
        let patch = build_config_patch(&draft, &current).unwrap();
        assert_eq!(
            patch.s3.expect("端点变了应下发").secret_key,
            None,
            "没输入密钥时不得下发空串（那会被当成清除）"
        );

        // 勾「清除」才发空串。
        draft.clear_s3_secret = true;
        let patch = build_config_patch(&draft, &current).unwrap();
        assert_eq!(patch.s3.unwrap().secret_key.as_deref(), Some(""));
    }

    #[test]
    fn config_patch_carries_manual_proxy_in_full() {
        let current = config("/downloads", 4, "");
        let mut draft = SettingsDialog::default();
        draft.reload(&current);

        // 切到手动：主机端口必须齐全。
        draft.proxy_mode = "manual".into();
        assert!(
            build_config_patch(&draft, &current).is_err(),
            "缺主机端口应拦住"
        );

        draft.proxy_host = "127.0.0.1".into();
        draft.proxy_port = "7890".into();
        draft.proxy_kind = "socks5".into();
        draft.proxy_password = "secret".into();
        let patch = build_config_patch(&draft, &current).unwrap();
        let proxy = patch.proxy.expect("切模式应下发");
        assert_eq!(proxy.mode.as_deref(), Some("manual"));
        // 手动模式全量下发：后端从 off 切回来时手里没有旧主机名可用。
        assert_eq!(proxy.host.as_deref(), Some("127.0.0.1"));
        assert_eq!(proxy.port, Some(7890));
        assert_eq!(proxy.kind.as_deref(), Some("socks5"));
        assert_eq!(proxy.password.as_deref(), Some("secret"));

        // 端口非法。
        draft.proxy_port = "0".into();
        assert!(
            build_config_patch(&draft, &current)
                .unwrap_err()
                .contains("端口")
        );
        draft.proxy_port = "70000".into();
        assert!(build_config_patch(&draft, &current).is_err());

        // 切回直连：只发 mode，不把主机端口塞回去。
        // 「当前」要是手动模式 —— 否则草稿从 off 改回 off 本来就等于没改。
        let mut manual_current = config("/downloads", 4, "");
        manual_current.proxy.mode = "manual".into();
        manual_current.proxy.host = "127.0.0.1".into();
        manual_current.proxy.port = 7890;
        manual_current.proxy.secret_set = true;
        let mut draft = SettingsDialog::default();
        draft.reload(&manual_current);
        draft.proxy_mode = "off".into();
        let patch = build_config_patch(&draft, &manual_current).unwrap();
        let proxy = patch.proxy.expect("切模式应下发");
        assert_eq!(proxy.mode.as_deref(), Some("off"));
        assert_eq!(proxy.host, None);
        assert_eq!(proxy.port, None);
    }

    #[test]
    fn an_untouched_manual_proxy_is_not_rewritten() {
        // 「当前」是环境变量发现的代理：它显示成 manual，但不是用户配的。
        let mut current = config("/downloads", 4, "");
        current.proxy.mode = "manual".into();
        current.proxy.host = "127.0.0.1".into();
        current.proxy.port = 7890;
        current.proxy.username = "env".into();
        let mut draft = SettingsDialog::default();
        draft.reload(&current);

        // 只改下载并发：不能把环境变量那份代理顺手固化成配置。
        draft.global_concurrent = "6".into();
        let patch = build_config_patch(&draft, &current).unwrap();
        assert_eq!(patch.global_concurrent, Some(6));
        assert_eq!(patch.proxy, None, "没动过的代理不该被写回");

        // 真改了端口则只带端口。
        draft.proxy_port = "7891".into();
        let proxy = build_config_patch(&draft, &current)
            .unwrap()
            .proxy
            .expect("改过端口应下发");
        assert_eq!(proxy.port, Some(7891));
        assert_eq!(proxy.host, None);
        assert_eq!(proxy.mode, None);
    }

    #[test]
    fn settings_reload_clears_typed_secrets() {
        let mut current = config("/downloads", 4, "");
        current.proxy.secret_set = true;
        current.proxy.mode = "manual".into();
        current.proxy.host = "10.0.0.1".into();
        current.proxy.port = 3128;
        let mut draft = SettingsDialog {
            proxy_password: "typed".into(),
            s3_secret_key: "typed".into(),
            clear_proxy_password: true,
            clear_s3_secret: true,
            ..Default::default()
        };
        draft.reload(&current);
        assert!(draft.proxy_password.is_empty());
        assert!(draft.s3_secret_key.is_empty());
        assert!(!draft.clear_proxy_password);
        assert!(!draft.clear_s3_secret);
        assert_eq!(draft.proxy_port, "3128");
        assert!(draft.proxy_secret_set);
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

    #[test]
    fn settings_reload_carries_cookie_host_count() {
        let mut current = config("/d", 2, "");
        current.cookie_hosts = 3;
        let mut draft = SettingsDialog::default();
        draft.reload(&current);
        assert_eq!(draft.cookie_hosts, 3);
    }

    #[test]
    fn debrid_tokens_are_marked_and_only_changed_ones_are_submitted() {
        let mut current = config("/d", 2, "");
        current.debrid_tokens = vec![siphon_api::control::DebridTokenView {
            provider_id: "real-debrid".into(),
            secret_set: true,
        }];
        let mut draft = SettingsDialog::default();
        draft.reload(&current);

        // 5 家都有草稿；已配置那家标记 secret_set，token 框永远空。
        assert_eq!(draft.debrid_tokens.len(), 5);
        assert!(draft.debrid_tokens["real-debrid"].secret_set);
        assert!(draft.debrid_tokens["real-debrid"].token.is_empty());
        assert!(!draft.debrid_tokens["torbox"].secret_set);

        // 没改任何 token → patch 不带 debridTokens。
        assert!(
            build_config_patch(&draft, &current)
                .unwrap()
                .debrid_tokens
                .is_none()
        );

        // 给 torbox 输入 token → 只带它一家。
        draft.debrid_tokens.get_mut("torbox").unwrap().token = " tok ".into();
        let patch = build_config_patch(&draft, &current).unwrap();
        let debrid = patch.debrid_tokens.expect("应下发 debridTokens");
        assert_eq!(debrid.len(), 1);
        assert_eq!(debrid.get("torbox").unwrap(), "tok");

        // 勾选清除已保存的 real-debrid → 空串意图也被带上。
        draft
            .debrid_tokens
            .get_mut("real-debrid")
            .unwrap()
            .clear_secret = true;
        let debrid = build_config_patch(&draft, &current)
            .unwrap()
            .debrid_tokens
            .unwrap();
        assert_eq!(debrid.get("real-debrid").unwrap(), "");
    }

    fn update_info(version: &str, sha: Option<String>) -> siphon_update::UpdateInfo {
        siphon_update::UpdateInfo {
            version: version.to_string(),
            url: "https://github.com/XINKEJU/Siphon/releases/download/v1/a.zip".to_string(),
            sha256: sha,
            notes: None,
            signature: None,
            page_url: Some("https://github.com/XINKEJU/Siphon/releases/tag/v1".to_string()),
            tag: Some("v1".to_string()),
            origin: siphon_update::Origin::Github,
        }
    }

    #[test]
    fn update_ui_distinguishes_failure_from_up_to_date() {
        let mut ui = UpdateUi {
            checking: true,
            ..UpdateUi::default()
        };
        ui.apply(siphon_update::CheckOutcome::Failed("断网".into()));
        assert!(!ui.checking);
        assert!(ui.status.contains("失败"));
        assert!(!ui.status.contains("已是最新"));
        assert!(ui.available.is_none());

        ui.apply(siphon_update::CheckOutcome::UpToDate {
            current: "0.1.0".into(),
        });
        assert!(ui.status.contains("已是最新"));
    }

    #[test]
    fn install_is_only_offered_with_a_verified_digest() {
        let mut ui = UpdateUi::default();
        ui.apply(siphon_update::CheckOutcome::Available(Box::new(
            update_info("0.2.0", Some("a".repeat(64))),
        )));
        assert!(ui.can_install());
        assert!(ui.release_page().is_none());

        // 只有发布页、没有校验值的版本：不能自动装，但能打开页面。
        ui.apply(siphon_update::CheckOutcome::Available(Box::new(
            update_info("0.3.0", None),
        )));
        assert!(!ui.can_install());
        assert_eq!(
            ui.release_page(),
            Some("https://github.com/XINKEJU/Siphon/releases/tag/v1")
        );
    }

    #[test]
    fn progress_percent_handles_unknown_total() {
        let mut ui = UpdateUi::default();
        assert_eq!(ui.percent(), None);
        ui.progress = Some(siphon_update::Progress {
            stage: siphon_update::Stage::Downloading,
            done: 50,
            total: None,
        });
        assert_eq!(ui.percent(), None);
        ui.progress = Some(siphon_update::Progress {
            stage: siphon_update::Stage::Downloading,
            done: 50,
            total: Some(200),
        });
        assert_eq!(ui.percent(), Some(25.0));
        // 服务端给了错误的总长也不能画出 >100% 的进度。
        ui.progress = Some(siphon_update::Progress {
            stage: siphon_update::Stage::Downloading,
            done: 400,
            total: Some(200),
        });
        assert_eq!(ui.percent(), Some(100.0));
    }

    #[test]
    fn confirm_summary_names_host_and_trust_anchor() {
        let mut ui = UpdateUi::default();
        assert!(ui.confirm_summary().is_none());
        ui.available = Some(update_info("0.2.0", Some("abcdef0123456789".repeat(4))));
        let summary = ui.confirm_summary().unwrap();
        assert!(summary.contains("0.2.0"));
        assert!(summary.contains("github.com"));
        assert!(summary.contains("abcdef0123456789…"));
        assert!(summary.contains("GitHub 资产摘要"));
    }

    #[test]
    fn preferences_seed_the_update_draft() {
        let prefs = siphon_update::Preferences {
            source: siphon_update::SourceChoice::Feed,
            repo: None,
            feed_url: Some("https://e.com/u.json".into()),
            auto_check: false,
            ..siphon_update::Preferences::default()
        };
        let ui = UpdateUi::from_preferences(&prefs, "0.1.0".into());
        assert_eq!(ui.source, siphon_update::SourceChoice::Feed);
        assert_eq!(ui.feed_url, "https://e.com/u.json");
        assert!(!ui.auto_check);
        // 仓库留空时填默认值，输入框不能是空白。
        assert_eq!(ui.repo, siphon_update::config::DEFAULT_REPO);
    }
}
