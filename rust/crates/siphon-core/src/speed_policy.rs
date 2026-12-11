//! 限速文本 ↔ 字节/秒。
//!
//! 对齐 Swift `SpeedPolicy.parseLimitText`：**只接受**非负十进制整数，
//! 空串表示不限速，`0` 也表示不限速。带单位的写法（`2M`）**不**在这里接受 ——
//! 一旦容许 `M`/`MB`/`MiB` 三种写法，用户输入 `2MB` 与 `2M` 会解析出两个
//! 不同的数，而界面上只有一个输入框。真要支持单位，应当由输入控件自己的
//! 格式化层完成，再把确定的字节数交出来。
//!
//! # 为什么单独一个模块
//!
//! aria2 兼容层（`siphon-runtime` 的 `ManagerStore`）与回环控制面的
//! `/config` 都要解析同一个文本框。两份各写一次的结果是：一处接受 `0`、
//! 另一处把 `0` 当成错误；或者一处去掉空白、另一处没去。用户看不出差别，
//! 只有「CLI 设的限速不生效」这种幽灵 bug 能暴露它。

use std::fmt;

/// 一次解析的结果。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum LimitText {
    /// 空串或 `0`：不限速。
    Unlimited,
    BytesPerSecond(i64),
    Invalid,
}

/// 解析限速文本。前后空白会被忽略。
pub fn parse_limit_text(text: &str) -> LimitText {
    let trimmed = text.trim();
    if trimmed.is_empty() {
        return LimitText::Unlimited;
    }
    // 先挡掉正负号以外的东西，再交给 `parse`：`"+5"` 在 Rust 里能解析，
    // 但它在界面上是个笔误，不该被当成 5 B/s 默默接受。
    if !trimmed.bytes().all(|b| b.is_ascii_digit()) {
        return LimitText::Invalid;
    }
    match trimmed.parse::<i64>() {
        Ok(0) => LimitText::Unlimited,
        Ok(value) => LimitText::BytesPerSecond(value),
        Err(_) => LimitText::Invalid,
    }
}

/// 便利包装：`None` = 不限速，`Some(bytes)` = 限速，非法值给 `Err(文案)`。
///
/// 非法值**必须**能被调用方区分出来：静默当成 0（不限速）会把「限速 10 MB」
/// 悄悄变成「全速下载」，这是最容易被忽略的一类失效。
pub fn check_limit_text(text: &str) -> Result<Option<i64>, LimitTextError> {
    match parse_limit_text(text) {
        LimitText::Unlimited => Ok(None),
        LimitText::BytesPerSecond(value) => Ok(Some(value)),
        LimitText::Invalid => Err(LimitTextError(text.trim().to_string())),
    }
}

/// 非法限速文本。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct LimitTextError(pub String);

impl fmt::Display for LimitTextError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(
            f,
            "限速值必须是 0 或正整数（字节/秒），留空表示不限速：{}",
            self.0
        )
    }
}

impl std::error::Error for LimitTextError {}

/// 反向：`None` → 空串（控制面 `speedLimit` 的「不限速」写法）。
///
/// aria2 那边要的是 `"0"`，那份格式化留在 `siphon-runtime` 的
/// `ManagerStore` 里：同一个概念在两个协议里有两个合法写法，把它折成一个
/// 「通用」函数只会有一边不认。
pub fn format_limit_text(limit: Option<i64>) -> String {
    match limit {
        Some(value) if value > 0 => value.to_string(),
        _ => String::new(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn empty_and_zero_mean_unlimited() {
        assert_eq!(parse_limit_text(""), LimitText::Unlimited);
        assert_eq!(parse_limit_text("   "), LimitText::Unlimited);
        assert_eq!(parse_limit_text("0"), LimitText::Unlimited);
        assert_eq!(check_limit_text("0"), Ok(None));
    }

    #[test]
    fn plain_bytes_parse() {
        assert_eq!(
            parse_limit_text("1048576"),
            LimitText::BytesPerSecond(1048576)
        );
        assert_eq!(check_limit_text(" 512 "), Ok(Some(512)));
    }

    #[test]
    fn negative_and_signed_values_are_rejected() {
        assert_eq!(parse_limit_text("-1"), LimitText::Invalid);
        assert_eq!(parse_limit_text("+5"), LimitText::Invalid);
        assert_eq!(parse_limit_text("1e6"), LimitText::Invalid);
    }

    #[test]
    fn units_are_rejected_instead_of_guessed() {
        // `2M` 到底是多少？不猜。见模块文档。
        assert_eq!(parse_limit_text("2M"), LimitText::Invalid);
        assert_eq!(parse_limit_text("2MB"), LimitText::Invalid);
        assert!(check_limit_text("2M").is_err());
    }

    #[test]
    fn error_message_quotes_the_input() {
        let error = check_limit_text("2M").unwrap_err();
        assert!(error.to_string().contains("2M"), "{error}");
    }

    #[test]
    fn formatting_is_the_inverse_for_the_values_that_matter() {
        assert_eq!(format_limit_text(None), "");
        assert_eq!(format_limit_text(Some(0)), "");
        assert_eq!(format_limit_text(Some(1024)), "1024");
        assert_eq!(
            check_limit_text(&format_limit_text(Some(1024))),
            Ok(Some(1024))
        );
    }
}
