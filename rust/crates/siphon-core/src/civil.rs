//! 公历日期换算（Howard Hinnant 的 `days_from_civil` / `civil_from_days`）。
//!
//! 不引入 `chrono` / `time`：体积预算见 `docs/DEVELOPMENT.md` §4。
//! `siphon-protocols::s3` 的 SigV4 时间戳与 [`crate::transfer_stats`] 的日键
//! 共用这一份实现，避免两份算法各自漂移。

/// days since 1970-01-01 → `(year, month, day)`。
pub fn civil_from_days(z: i64) -> (i64, u32, u32) {
    let z = z + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let doe = (z - era * 146_097) as u64; // [0, 146096]
    let yoe = (doe - doe / 1460 + doe / 36524 - doe / 146_096) / 365; // [0, 399]
    let y = yoe as i64 + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100); // [0, 365]
    let mp = (5 * doy + 2) / 153; // [0, 11]
    let d = (doy - (153 * mp + 2) / 5 + 1) as u32; // [1, 31]
    let m = if mp < 10 { mp + 3 } else { mp - 9 } as u32; // [1, 12]
    (if m <= 2 { y + 1 } else { y }, m, d)
}

/// `(year, month, day)` → days since 1970-01-01。
///
/// 不校验月日是否合法（与 Hinnant 原实现一致）：调用方若需要校验，
/// 先用 [`is_valid_ymd`]。
pub fn days_from_civil(y: i64, m: u32, d: u32) -> i64 {
    let y = if m <= 2 { y - 1 } else { y };
    let era = if y >= 0 { y } else { y - 399 } / 400;
    let yoe = (y - era * 400) as u64; // [0, 399]
    let mp = if m > 2 { m - 3 } else { m + 9 } as u64; // [0, 11]
    let doy = (153 * mp + 2) / 5 + u64::from(d) - 1; // [0, 365]
    let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy; // [0, 146096]
    era * 146_097 + doe as i64 - 719_468
}

/// 月日是否落在公历合法范围内（含闰年判定）。
pub fn is_valid_ymd(y: i64, m: u32, d: u32) -> bool {
    if !(1..=12).contains(&m) || d == 0 {
        return false;
    }
    let dim = match m {
        1 | 3 | 5 | 7 | 8 | 10 | 12 => 31,
        4 | 6 | 9 | 11 => 30,
        2 => {
            if (y % 4 == 0 && y % 100 != 0) || y % 400 == 0 {
                29
            } else {
                28
            }
        }
        _ => return false,
    };
    d <= dim
}

/// 解析 `yyyy-MM-dd` 日键 → days since epoch。格式或取值非法返回 `None`。
pub fn parse_day_key(key: &str) -> Option<i64> {
    let (y, rest) = key.split_once('-')?;
    let (m, d) = rest.split_once('-')?;
    if y.len() != 4 || m.len() != 2 || d.len() != 2 {
        return None;
    }
    let y: i64 = y.parse().ok()?;
    let m: u32 = m.parse().ok()?;
    let d: u32 = d.parse().ok()?;
    if !is_valid_ymd(y, m, d) {
        return None;
    }
    Some(days_from_civil(y, m, d))
}

/// days since epoch → `yyyy-MM-dd` 日键。
pub fn format_day_key(days: i64) -> String {
    let (y, m, d) = civil_from_days(days);
    format!("{y:04}-{m:02}-{d:02}")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn round_trips_known_dates() {
        for (days, key) in [
            (0, "1970-01-01"),
            (1_369_353_600 / 86_400, "2013-05-24"),
            (19_723, "2024-01-01"),
        ] {
            assert_eq!(format_day_key(days), key);
            assert_eq!(parse_day_key(key), Some(days));
        }
    }

    #[test]
    fn handles_leap_days_and_boundaries() {
        // 2024-02-29 存在，2023-02-29 不存在。
        assert!(parse_day_key("2024-02-29").is_some());
        assert!(parse_day_key("2023-02-29").is_none());
        assert!(parse_day_key("2024-13-01").is_none());
        assert!(parse_day_key("2024-00-10").is_none());
        assert!(parse_day_key("2024-1-01").is_none());
        assert!(parse_day_key("not-a-date").is_none());
        // 1900 不是闰年（整百且不整四百），2000 是。
        assert!(parse_day_key("1900-02-29").is_none());
        assert!(parse_day_key("2000-02-29").is_some());
    }

    #[test]
    fn civil_conversions_are_inverse() {
        for days in [-719_528_i64, -1, 0, 1, 19_723, 100_000] {
            let (y, m, d) = civil_from_days(days);
            assert_eq!(days_from_civil(y, m, d), days, "days={days}");
        }
    }
}
