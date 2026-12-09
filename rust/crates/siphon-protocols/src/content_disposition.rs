//! RFC 6266 / RFC 5987 `Content-Disposition` 文件名解析。
//!
//! 移植自 `macos/Sources/Siphon/Protocols/ContentDisposition.swift`。
//!
//! 服务端常只在响应头里给出友好文件名（`filename*=UTF-8''…`），而 URL 路径是不透明
//! id（`/download?id=123`）。没有这个解析器，这类下载会落成 `download` / `123`，
//! 连扩展名都没有。

use crate::percent;

/// 从响应头值里取出安全的单层文件名。
pub fn filename(value: Option<&str>) -> Option<String> {
    let value = value?;
    if value.is_empty() {
        return None;
    }
    let params = parse_params(value);
    // RFC 5987 扩展参数优先于普通回退。
    if let Some(extended) = params.iter().find(|(k, _)| k == "filename*")
        && let Some(decoded) = decode_extended(&extended.1)
    {
        return safe_name(&decoded);
    }
    if let Some(plain) = params.iter().find(|(k, _)| k == "filename") {
        return safe_name(&plain.1.replace("\\\"", "\""));
    }
    None
}

/// 按 `;` 拆分参数，但引号内的 `;` 不算分隔符。
///
/// 返回 `(小写键, 去掉外层引号的值)`。
fn parse_params(value: &str) -> Vec<(String, String)> {
    let mut params = Vec::new();
    for part in split_parameters(value) {
        let Some(eq) = part.find('=') else { continue };
        let key = part[..eq].trim().to_ascii_lowercase();
        let mut val = part[eq + 1..].trim().to_string();
        if val.starts_with('"') {
            val.remove(0);
            if val.ends_with('"') {
                val.pop();
            }
        }
        params.push((key, val));
    }
    params
}

fn split_parameters(value: &str) -> Vec<String> {
    let mut parts = Vec::new();
    let mut current = String::new();
    let mut quoted = false;
    let mut escaped = false;
    for ch in value.chars() {
        if escaped {
            current.push(ch);
            escaped = false;
            continue;
        }
        if ch == '\\' && quoted {
            escaped = true;
            current.push(ch);
            continue;
        }
        if ch == '"' {
            quoted = !quoted;
        }
        if ch == ';' && !quoted {
            parts.push(std::mem::take(&mut current));
        } else {
            current.push(ch);
        }
    }
    if !current.is_empty() {
        parts.push(current);
    }
    parts
}

/// `UTF-8''%E4%B8%AD.mp4` → `中.mp4`；未知字符集按 UTF-8 处理。
fn decode_extended(raw: &str) -> Option<String> {
    let mut value = raw;
    if value.starts_with('"') {
        value = &value[1..];
    }
    if value.ends_with('"') {
        value = &value[..value.len() - 1];
    }
    let mut charset = String::from("utf-8");
    let mut encoded = value;
    if let Some(first) = value.find('\'') {
        charset = value[..first].to_ascii_lowercase();
        let rest = &value[first + 1..];
        encoded = match rest.find('\'') {
            Some(second) => &rest[second + 1..],
            None => rest,
        };
    }
    let encoded = encoded.replace('+', " ");
    let bytes = percent::decode(&encoded).unwrap_or_else(|| encoded.clone().into_bytes());
    if charset == "iso-8859-1" || charset == "latin1" {
        // Latin-1 → UTF-8 是纯字节扩展，无损。
        return Some(bytes.iter().map(|&b| b as char).collect());
    }
    Some(String::from_utf8_lossy(&bytes).into_owned())
}

/// 只保留最后一个路径分量并剥掉控制字符，敌意响应头永远逃不出下载目录。
pub fn safe_name(raw: &str) -> Option<String> {
    let mut name = raw.replace('\\', "/");
    if let Some(last) = name.rsplit('/').next() {
        name = last.to_string();
    }
    name = name
        .chars()
        .filter(|c| {
            let v = *c as u32;
            v >= 0x20 && v != 0x7f
        })
        .collect();
    let mut name = name.trim().to_string();
    if name == "." || name == ".." || name.is_empty() {
        return None;
    }
    // 前导点会在 Finder 里产生不可见文件，剥掉。
    while name.starts_with('.') {
        name.remove(0);
    }
    if name.is_empty() { None } else { Some(name) }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn plain_filename() {
        assert_eq!(
            filename(Some("attachment; filename=\"report.pdf\"")).as_deref(),
            Some("report.pdf")
        );
        assert_eq!(
            filename(Some("attachment; filename=report.pdf")).as_deref(),
            Some("report.pdf")
        );
    }

    #[test]
    fn extended_parameter_wins_over_plain() {
        let v = "attachment; filename=\"fallback.bin\"; filename*=UTF-8''%E4%B8%AD.mp4";
        assert_eq!(filename(Some(v)).as_deref(), Some("中.mp4"));
    }

    #[test]
    fn semicolon_inside_quotes_is_not_a_separator() {
        let v = "attachment; filename=\"a;b.bin\"; size=1";
        assert_eq!(filename(Some(v)).as_deref(), Some("a;b.bin"));
    }

    #[test]
    fn hostile_headers_cannot_escape_the_directory() {
        assert_eq!(
            filename(Some("attachment; filename=\"../../etc/passwd\"")).as_deref(),
            Some("passwd")
        );
        assert_eq!(
            filename(Some(
                "attachment; filename=\"..\\\\..\\\\windows\\\\system32\\\\evil.dll\""
            ))
            .as_deref(),
            Some("evil.dll")
        );
    }

    #[test]
    fn control_characters_are_stripped() {
        assert_eq!(
            filename(Some("attachment; filename=\"a\u{1}b\u{7f}.bin\"")).as_deref(),
            Some("ab.bin")
        );
    }

    #[test]
    fn rejects_empty_and_dot_names() {
        assert_eq!(filename(None), None);
        assert_eq!(filename(Some("")), None);
        assert_eq!(filename(Some("attachment")), None);
        assert_eq!(filename(Some("attachment; filename=\"..\"")), None);
        assert_eq!(filename(Some("attachment; filename=\".\"")), None);
        assert_eq!(filename(Some("attachment; filename=\"...\"")), None);
    }

    #[test]
    fn latin1_charset_is_expanded_losslessly() {
        // %E9 在 Latin-1 是 é；按 UTF-8 解会变成 U+FFFD。
        assert_eq!(
            filename(Some("attachment; filename*=iso-8859-1''caf%E9.txt")).as_deref(),
            Some("café.txt")
        );
    }

    #[test]
    fn leading_dots_are_stripped() {
        assert_eq!(safe_name(".hidden"), Some("hidden".to_string()));
        assert_eq!(safe_name("..hidden"), Some("hidden".to_string()));
    }
}
