//! 最近**自定义**全局限速（KB/s），新的在前。
//!
//! 规则移植自 `macos/Sources/Siphon/Managers/SpeedLimitRecent.swift`，并与
//! `shared/specs/speed_limit_recent_cases.tsv` 的共享夹具逐条对齐 —— 同一份
//! 夹具也被 Windows 版与 FluxDown 使用，因此任何规则改动都必须三端同时成立。
//!
//! 与「最近三个值」的朴素实现有两处关键差异：
//! 1. **内置预设不占槽位** —— 之后选了预设不会挤掉一个真正的自定义值；
//! 2. **记录已存在的值会把它移到最前**，而不是插入重复项；且当结果不会变化时
//!    返回 `None`，让调用方跳过一次多余的偏好写入。

use serde::{Deserialize, Serialize};

/// 最多保留的自定义值个数。
pub const LIMIT: usize = 3;

/// UI 暴露的预设（KB/s）。取值与共享夹具一致。
pub const PRESETS_KBPS: [i64; 4] = [1024, 5120, 10240, 51200];

/// 是否值得记录：必须为正，且不能是内置预设。
pub fn is_recordable(kbps: i64) -> bool {
    kbps > 0 && !PRESETS_KBPS.contains(&kbps)
}

/// 偏好里可能出现的取值形状。
///
/// Swift 版面对的是 `UserDefaults` 的 `Any?`，需要额外排除 `Bool`（它在
/// Foundation 里是 `NSNumber` 子类）。这里把形状显式化，使规则可以完全离线
/// 确定性测试。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(untagged)]
pub enum PrefValue {
    Null,
    Bool(bool),
    Int(i64),
    Float(f64),
    Str(String),
    Array(Vec<PrefValue>),
}

impl PrefValue {
    /// 与 Swift `integerValue` 对齐：布尔与字符串一律不算整数；
    /// 浮点必须有限且无小数部分。
    fn as_integer(&self) -> Option<i64> {
        match self {
            Self::Int(v) => Some(*v),
            Self::Float(v) => {
                if v.is_finite() && *v == v.round() {
                    Some(*v as i64)
                } else {
                    None
                }
            }
            Self::Bool(_) | Self::Str(_) | Self::Null | Self::Array(_) => None,
        }
    }
}

/// 归一化持久化的偏好值。
///
/// 任何「不是数组」的值都变成空列表；非整数、预设与重复项被丢弃，
/// 其余保持文档顺序，最多 [`LIMIT`] 条。
pub fn read(value: Option<&PrefValue>) -> Vec<i64> {
    let Some(PrefValue::Array(items)) = value else {
        return Vec::new();
    };
    let mut recent: Vec<i64> = Vec::with_capacity(LIMIT);
    for item in items {
        // 注意顺序：Swift 版先解析整数、再判容量上限、最后判是否可记录。
        // 「先判容量」会让夹具 `caps at limit` 在遇到不可记录项时提前 break，
        // 因此这三步的次序是规则的一部分，不能重排。
        let Some(kbps) = item.as_integer() else {
            continue;
        };
        if recent.len() >= LIMIT {
            break;
        }
        if is_recordable(kbps) && !recent.contains(&kbps) {
            recent.push(kbps);
        }
    }
    recent
}

/// 记录一个自定义值。`None` 表示无需写偏好。
pub fn push(recent: &[i64], kbps: i64) -> Option<Vec<i64>> {
    if !is_recordable(kbps) || recent.first() == Some(&kbps) {
        return None;
    }
    let mut next = Vec::with_capacity(LIMIT);
    next.push(kbps);
    next.extend(
        recent
            .iter()
            .copied()
            .filter(|v| *v != kbps)
            .take(LIMIT - 1),
    );
    Some(next)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::path::PathBuf;

    fn fixture_path() -> PathBuf {
        PathBuf::from(env!("CARGO_MANIFEST_DIR"))
            .join("../../../shared/specs/speed_limit_recent_cases.tsv")
    }

    fn parse_tokens(raw: &str) -> Vec<PrefValue> {
        raw.split(';')
            .map(|token| match token {
                "NULL" => PrefValue::Null,
                t if t.starts_with("I:") => PrefValue::Int(t[2..].parse().unwrap()),
                t if t.starts_with("S:") => PrefValue::Str(t[2..].to_string()),
                t if t.starts_with("F:") => PrefValue::Float(t[2..].parse().unwrap()),
                t => PrefValue::Str(t.to_string()),
            })
            .collect()
    }

    fn parse_expected(raw: &str) -> Option<Vec<i64>> {
        if raw.is_empty() {
            return None;
        }
        Some(raw.split(';').map(|t| t.parse().unwrap()).collect())
    }

    fn parse_push_input(raw: &str) -> (Vec<i64>, i64) {
        let mut recent = Vec::new();
        let mut kbps = 0;
        for part in raw.split(';') {
            if let Some(list) = part.strip_prefix("recent=") {
                recent = if list.is_empty() {
                    Vec::new()
                } else {
                    list.split(',').map(|t| t.parse().unwrap()).collect()
                };
            } else if let Some(v) = part.strip_prefix("kbps=") {
                kbps = v.parse().unwrap_or(0);
            }
        }
        (recent, kbps)
    }

    /// 共享夹具逐条对齐 —— 与 `macos/Tests/SpeedLimitRecentTests` 跑的是同一份。
    #[test]
    fn matches_shared_fixture() {
        let text = std::fs::read_to_string(fixture_path())
            .expect("shared/specs/speed_limit_recent_cases.tsv 必须可读");
        let text = text.trim_start_matches('\u{feff}'); // 夹具带 BOM
        let mut ran = 0;
        for line in text.lines() {
            let trimmed = line.trim();
            if trimmed.is_empty() || trimmed.starts_with('#') || trimmed.starts_with("op\t") {
                continue;
            }
            let fields: Vec<&str> = trimmed.splitn(4, '\t').collect();
            assert!(fields.len() >= 3, "夹具行格式错误：{trimmed}");
            let (op, name, input) = (fields[0], fields[1], fields[2]);
            let expected_raw = fields.get(3).copied().unwrap_or("");

            if op == "read" {
                let value = if input == "NULL" {
                    None
                } else if let Some(scalar) = input.strip_prefix("SCALAR:") {
                    Some(PrefValue::Str(scalar.to_string()))
                } else {
                    Some(PrefValue::Array(parse_tokens(input)))
                };
                let actual = read(value.as_ref());
                let expected = parse_expected(expected_raw).unwrap_or_default();
                assert_eq!(actual, expected, "read/{name}");
            } else if op == "push" {
                let (recent, kbps) = parse_push_input(input);
                let actual = push(&recent, kbps);
                let expected = parse_expected(expected_raw);
                assert_eq!(actual, expected, "push/{name}");
            } else {
                panic!("夹具出现未知 op {op}（{name}）");
            }
            ran += 1;
        }
        assert_eq!(ran, 16, "夹具应包含 16 条用例");
    }

    #[test]
    fn rejects_booleans_and_non_integral_floats() {
        let value = PrefValue::Array(vec![
            PrefValue::Bool(true),
            PrefValue::Float(750.5),
            PrefValue::Float(750.0),
            PrefValue::Str("300".into()),
            PrefValue::Int(300),
        ]);
        assert_eq!(read(Some(&value)), vec![750, 300]);
    }

    #[test]
    fn non_array_values_read_as_empty() {
        assert!(read(None).is_empty());
        assert!(read(Some(&PrefValue::Int(750))).is_empty());
        assert!(read(Some(&PrefValue::Str("750".into()))).is_empty());
        assert!(read(Some(&PrefValue::Null)).is_empty());
    }
}
