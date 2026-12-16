//! 轻量 i18n：中文原文作 key，查内嵌 TSV 得到目标语言。
//!
//! 与 macOS `MDMI18n.t("中文原文")` 同一套键体系：`shared/i18n/keys.txt` 的 697 个
//! 目录键中，544 个是中文原文键（含 15 个以「1. 」开头、带点号的长提示），153 个
//! 是 `menu.tasks` 这类语义键；中文原文键在 `en.tsv` 中 100% 命中，本模块只收前者。
//! 零新依赖、零运行时文件 IO —— 三种核心语言的 TSV 用 `include_str!` 内嵌
//! （共 ~167 KB，与 152 KB 的图标同量级）。
//!
//! **缺键不空白**：查不到时用 key 本身（中文原文），所以未翻译的新文案会退化成
//! 中文，不会变成空串或 `%%key%%` 这类占位符。

use std::collections::HashMap;
use std::sync::OnceLock;

/// 支持的语言。设置页下拉直接列这三种（macOS 92 语种中 reviewed 的核心子集）。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, serde::Serialize, serde::Deserialize)]
pub enum Language {
    #[default]
    ZhHans,
    ZhHant,
    En,
}

impl Language {
    /// 偏好文件里存的稳定 id（与 TSV 文件名一致）。
    pub fn id(self) -> &'static str {
        match self {
            Self::ZhHans => "zh-Hans",
            Self::ZhHant => "zh-Hant",
            Self::En => "en",
        }
    }

    /// 设置页显示名。
    pub fn label(self) -> &'static str {
        match self {
            Self::ZhHans => "简体中文",
            Self::ZhHant => "繁體中文",
            Self::En => "English",
        }
    }

    pub const ALL: [Self; 3] = [Self::ZhHans, Self::ZhHant, Self::En];

    pub fn from_id(raw: &str) -> Option<Self> {
        Self::ALL
            .into_iter()
            .find(|lang| lang.id().eq_ignore_ascii_case(raw.trim()))
    }
}

/// 内嵌的 TSV 原文。用 include_str! 编进二进制，无需运行时资源目录。
const ZH_HANS: &str = include_str!("../assets/i18n/zh-Hans.tsv");
const ZH_HANT: &str = include_str!("../assets/i18n/zh-Hant.tsv");
const EN: &str = include_str!("../assets/i18n/en.tsv");

/// 解析 TSV 成 `中文原文 -> 译文`。跳过 `#` 注释行；只收「键含中文」的行，
/// 避免把 `menu.tasks -> Tasks` 这类纯 ASCII 语义键也塞进表（它们不作 t() 的 key）。
/// 不能按「键含点号」判定语义键：中文长提示常以「1. 点…」开头，点号是其正文的一部分。
fn parse(tsv: &'static str) -> HashMap<&'static str, &'static str> {
    let mut table = HashMap::new();
    for line in tsv.lines() {
        if line.starts_with('#') {
            continue;
        }
        let Some((key, value)) = line.split_once('\t') else {
            continue;
        };
        if !key.chars().any(is_cjk) {
            continue;
        }
        table.insert(key, value);
    }
    table
}

fn is_cjk(ch: char) -> bool {
    matches!(ch, '\u{3400}'..='\u{9FFF}' | '\u{F900}'..='\u{FAFF}')
}

static ZH_HANS_TABLE: OnceLock<HashMap<&'static str, &'static str>> = OnceLock::new();
static ZH_HANT_TABLE: OnceLock<HashMap<&'static str, &'static str>> = OnceLock::new();
static EN_TABLE: OnceLock<HashMap<&'static str, &'static str>> = OnceLock::new();

fn table(language: Language) -> &'static HashMap<&'static str, &'static str> {
    match language {
        Language::ZhHans => ZH_HANS_TABLE.get_or_init(|| parse(ZH_HANS)),
        Language::ZhHant => ZH_HANT_TABLE.get_or_init(|| parse(ZH_HANT)),
        Language::En => EN_TABLE.get_or_init(|| parse(EN)),
    }
}

/// 当前进程的语言。由 app 启动时从偏好设置，设置页切换时更新。
static CURRENT: OnceLock<std::sync::RwLock<Language>> = OnceLock::new();

fn current_lock() -> &'static std::sync::RwLock<Language> {
    CURRENT.get_or_init(|| std::sync::RwLock::new(Language::ZhHans))
}

/// 设置当前语言（启动恢复 / 设置页切换）。
pub fn set_language(language: Language) {
    if let Ok(mut guard) = current_lock().write() {
        *guard = language;
    }
}

pub fn language() -> Language {
    current_lock()
        .read()
        .map(|guard| *guard)
        .unwrap_or_default()
}

/// 翻译一个中文原文 key。缺键回退原文；占位符 `%@` 按参数顺序替换。
///
/// 参数先 `to_string()` 再替换，不做 `%@` 的 C 格式化 —— 项目纪律：给
/// `String(format:)` 喂整数会崩（`%@` 当对象指针），这里从根上避开。
pub fn t(key: &str) -> String {
    translate(language(), key)
}

pub fn translate(language: Language, key: &str) -> String {
    let text = table(language).get(key).copied().unwrap_or(key);
    text.to_string()
}

/// 静态文案翻译：内部 TSV 是 `include_str!`，译文天然是 `&'static str`。
/// 传入的 key 也限定 `'static`（UI 里都是字面量），因此可直接替换 `&str` /
/// `&'static str` 位置，不分配、不改函数签名。缺键同样回退原文。
pub fn ts(key: &'static str) -> &'static str {
    table(language()).get(key).copied().unwrap_or(key)
}

/// 带位置参数的翻译：`t_args("%@ 个活动中", &[n.to_string()])`。
pub fn t_args(key: &str, args: &[String]) -> String {
    t_with_args(language(), key, args)
}

pub fn t_with_args(language: Language, key: &str, args: &[String]) -> String {
    let text = translate(language, key);
    let mut out = text;
    for arg in args {
        out = out.replacen("%@", arg, 1);
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn language_ids_round_trip() {
        for lang in Language::ALL {
            assert_eq!(Language::from_id(lang.id()), Some(lang));
        }
        assert_eq!(Language::from_id(" EN "), Some(Language::En));
        assert_eq!(Language::from_id("fr"), None, "只支持三种核心语言");
    }

    #[test]
    fn chinese_keys_translate_to_english() {
        // 从 en.tsv 里取一个确实存在的中文原文键。
        assert_eq!(
            translate(Language::En, "关闭窗口后继续运行"),
            "Keep running after closing the window"
        );
        // 简体中文下 key 就是译文本身。
        assert_eq!(
            translate(Language::ZhHans, "关闭窗口后继续运行"),
            "关闭窗口后继续运行"
        );
    }

    #[test]
    fn missing_key_falls_back_to_itself() {
        assert_eq!(
            translate(Language::En, "一个全新的未翻译文案"),
            "一个全新的未翻译文案"
        );
    }

    #[test]
    fn percent_at_placeholders_are_replaced_in_order() {
        let out = t_with_args(Language::En, "%@ 个活动中", &["7".into()]);
        assert_eq!(out, "7 active");
        // 参数少于占位符时，剩余 %@ 保持原样（不 panic）。
        assert_eq!(
            t_with_args(Language::En, "%@ / %@", &["1".into()]),
            "1 / %@"
        );
    }

    #[test]
    fn semantic_keys_are_not_loaded_as_chinese_keys() {
        // menu.tasks 是语义键，不该出现在中文键表里（t 会原样返回）。
        assert_eq!(translate(Language::En, "menu.tasks"), "menu.tasks");
    }

    #[test]
    fn all_chinese_keys_catalog_entries_are_translatable_to_english() {
        // shared/i18n/keys.txt 的 544 个中文原文键应 100% 在 en 表命中；
        // 153 个纯 ASCII 语义键（menu.tasks 等）不走 t()，不在断言范围内。
        let keys = include_str!("../../../../shared/i18n/keys.txt");
        let en = table(Language::En);
        let mut missing = Vec::new();
        let mut checked = 0;
        for key in keys.lines() {
            if key.is_empty() || key.starts_with('#') || !key.chars().any(is_cjk) {
                continue;
            }
            checked += 1;
            if !en.contains_key(key) {
                missing.push(key);
            }
        }
        assert!(checked > 500, "中文原文键数量异常：{}", checked);
        assert!(
            missing.is_empty(),
            "en.tsv 缺少 {} 个键：{:?}",
            missing.len(),
            missing.first()
        );
    }
}
