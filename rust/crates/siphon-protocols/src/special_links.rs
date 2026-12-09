//! 国内下载器的三个「加密」专用链解码器。
//!
//! 移植自 `macos/Sources/Siphon/Protocols/SpecialLinks.swift`。
//!
//! 它们根本不是加密：真实 URL 前后粘上固定前后缀，整体做 base64。
//!
//! ```text
//! thunder://  = base64( "AA" + url + "ZZ" )
//! flashget:// = base64( "[FLASHGET]" + url + "[FLASHGET]" )
//! qqdl://     = base64( url )
//! ```
//!
//! 解码刻意宽松：野外链接会缺 base64 填充、带 `&<port>` 尾巴、大小写混用、
//! 甚至把 URL 包在引号里。
//!
//! # 与 Swift 版的差异
//!
//! Swift 版用 `NSRegularExpression` 从解码后的文本里捞第一个 URL；这里改为手写扫描。
//! `regex` crate 会给二进制增加数百 KB，与最小体积目标冲突，而这条规则
//! （「已知 scheme + `:` 或 `?` 开头，吞到空白/引号/尖括号为止」）手写只有 30 行。

use crate::base64;
use crate::uri::Uri;

/// 支持的专用链 scheme（小写）。
pub const SCHEMES: [&str; 3] = ["thunder", "flashget", "qqdl"];

/// 专用链解码错误。
#[derive(Debug, Clone, PartialEq, Eq, thiserror::Error)]
pub enum SpecialLinkError {
    #[error("专用链为空")]
    EmptyPayload,
    #[error("专用链的 base64 内容无法解码")]
    InvalidBase64,
    #[error("专用链中没有找到可用的下载链接")]
    NoUrlFound,
    #[error("不支持的专用链格式：{0}")]
    Unsupported(String),
}

/// 把普通 URL 编码成指定 scheme 的专用链（测试与导出链接用）。
pub fn encode(url: &str, scheme: &str) -> String {
    let s = scheme.to_ascii_lowercase();
    let payload = match s.as_str() {
        "thunder" => format!("AA{url}ZZ"),
        "flashget" => format!("[FLASHGET]{url}[FLASHGET]"),
        // qqdl 与未知 scheme 都直接编码原文（与 Swift 版一致）。
        _ => url.to_string(),
    };
    format!("{s}://{}", base64::encode(payload.as_bytes()))
}

/// 把任一格式的专用链解码为底层 URL。
pub fn decode(raw: &str) -> Result<Uri, SpecialLinkError> {
    let Some(marker) = raw.find("://") else {
        return Err(SpecialLinkError::Unsupported(raw.to_string()));
    };
    let scheme = raw[..marker].to_ascii_lowercase();
    if !SCHEMES.contains(&scheme.as_str()) {
        return Err(SpecialLinkError::Unsupported(scheme));
    }

    let mut payload = &raw[marker + 3..];
    // flashget 链接常带 "&<port>" 尾巴，或在 base64 块后追加查询串。
    if scheme == "flashget"
        && let Some(amp) = payload.find('&')
    {
        payload = &payload[..amp];
    }
    if let Some(q) = payload.find('?') {
        // 仅当查询串不可能是 base64 的一部分时才截断（base64 填充含 `=`）。
        let head = &payload[..q];
        if !head.contains('=') {
            payload = head;
        }
    }
    let payload = payload.trim();
    if payload.is_empty() {
        return Err(SpecialLinkError::EmptyPayload);
    }

    // 补回填充；URL-safe 字母表偶尔也被用到。
    let mut b64: String = payload
        .chars()
        .filter(|c| !matches!(c, '\r' | '\n' | ' '))
        .map(|c| match c {
            '-' => '+',
            '_' => '/',
            other => other,
        })
        .collect();
    match b64.len() % 4 {
        2 => b64.push_str("=="),
        3 => b64.push('='),
        1 => return Err(SpecialLinkError::InvalidBase64),
        _ => {}
    }
    let Some(data) = base64::decode(&b64) else {
        return Err(SpecialLinkError::InvalidBase64);
    };
    if data.is_empty() {
        return Err(SpecialLinkError::InvalidBase64);
    }
    // 有损解码是刻意的：包装字节是 ASCII，但损坏的生产端可能往 URL 周围塞垃圾。
    let text = String::from_utf8_lossy(&data);

    first_url(&text).ok_or(SpecialLinkError::NoUrlFound)
}

/// 可被识别的下载 scheme（小写），顺序无关。
const URL_SCHEMES: [&str; 9] = [
    "https", "http", "ftps", "ftp", "ed2k", "magnet", "thunder", "flashget", "qqdl",
];

/// 从解码后的文本里捞出第一个像样的下载 URL。
///
/// 等价于 Swift 版的正则
/// `(?i)(?:https?|ftp|ftps|ed2k|magnet|thunder|flashget|qqdl)(?::|\?)[^\s"'<>\\\[\]]+`。
pub fn first_url(text: &str) -> Option<Uri> {
    let bytes = text.as_bytes();
    let mut i = 0;
    while i < bytes.len() {
        if let Some(len) = match_scheme(text, i) {
            let end = scan_url_end(text, i + len);
            if end > i + len {
                let mut candidate = text[i..end].to_string();
                // thunder 把载荷包成 "AA" + URL + "ZZ"。扫描是贪婪的，
                // 否则尾巴标记会被算进 URL。
                let blob = text.trim();
                if blob.starts_with("AA") && blob.ends_with("ZZ") && candidate.ends_with("ZZ") {
                    candidate.truncate(candidate.len() - 2);
                }
                let candidate =
                    candidate.trim_matches(|c| matches!(c, ',' | ';' | ')' | ']' | '}' | '"'));
                if let Some(u) = Uri::parse_opt(candidate) {
                    return Some(u);
                }
            }
        }
        i += 1;
    }
    None
}

/// 若 `text[i..]` 以某个已知 scheme 开头且紧跟 `:` 或 `?`，返回 scheme 长度。
fn match_scheme(text: &str, i: usize) -> Option<usize> {
    let rest = &text[i..];
    for s in URL_SCHEMES {
        if rest.len() > s.len() {
            let head = &rest[..s.len()];
            if head.eq_ignore_ascii_case(s) && matches!(rest.as_bytes()[s.len()], b':' | b'?') {
                return Some(s.len());
            }
        }
    }
    None
}

/// URL 主体：吞到空白、引号、尖括号、反斜杠、方括号为止。
fn scan_url_end(text: &str, from: usize) -> usize {
    let bytes = text.as_bytes();
    let mut i = from;
    while i < bytes.len() {
        let c = bytes[i];
        if c.is_ascii_whitespace() || matches!(c, b'"' | b'\'' | b'<' | b'>' | b'\\' | b'[' | b']')
        {
            break;
        }
        i += 1;
    }
    i
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn round_trips_all_three_schemes() {
        let plain = "https://example.com/%E6%96%87%E4%BB%B6.zip";
        for scheme in SCHEMES {
            let link = encode(plain, scheme);
            assert_eq!(decode(&link).unwrap().to_string(), plain, "{scheme}");
        }
    }

    #[test]
    fn round_trips_percent_encoded_path() {
        // 保留原始百分号编码是硬要求：解码器不得做任何「顺手规范化」。
        let plain = "https://example.com/%E6%96%87%E4%BB%B6.zip";
        let link = encode(plain, "thunder");
        assert_eq!(decode(&link).unwrap().to_string(), plain);
    }

    #[test]
    fn accepts_missing_base64_padding() {
        let link = format!(
            "thunder://{}",
            base64::encode(b"AAhttps://example.com/a.binZZ").replace('=', "")
        );
        assert_eq!(
            decode(&link).unwrap().to_string(),
            "https://example.com/a.bin"
        );
    }

    #[test]
    fn accepts_flashget_port_trailer() {
        let link = format!("{}&1926", encode("http://example.com/a.bin", "flashget"));
        assert_eq!(
            decode(&link).unwrap().to_string(),
            "http://example.com/a.bin"
        );
    }

    #[test]
    fn scheme_matching_is_case_insensitive() {
        let link = encode("https://example.com/a.bin", "thunder");
        let upper = link.replacen("thunder://", "THUNDER://", 1);
        assert_eq!(
            decode(&upper).unwrap().to_string(),
            "https://example.com/a.bin"
        );
    }

    #[test]
    fn rejects_malformed_payloads() {
        assert!(matches!(
            decode("thunder://!!!!"),
            Err(SpecialLinkError::InvalidBase64)
        ));
        assert!(matches!(
            decode("thunder://"),
            Err(SpecialLinkError::EmptyPayload)
        ));
        assert!(matches!(
            decode("https://example.com"),
            Err(SpecialLinkError::Unsupported(_))
        ));
        assert!(matches!(
            decode("no-scheme-here"),
            Err(SpecialLinkError::Unsupported(_))
        ));
    }

    #[test]
    fn rejects_payload_without_url() {
        // 合法 base64，但内容里没有可识别的下载链接。
        let link = format!("qqdl://{}", base64::encode(b"just some text"));
        assert!(matches!(decode(&link), Err(SpecialLinkError::NoUrlFound)));
    }

    #[test]
    fn first_url_strips_thunder_wrapper() {
        let u = first_url("AAhttps://example.com/a.binZZ").unwrap();
        assert_eq!(u.to_string(), "https://example.com/a.bin");
    }

    #[test]
    fn first_url_trims_wrapper_punctuation() {
        let u = first_url("(https://example.com/a.bin)").unwrap();
        assert_eq!(u.to_string(), "https://example.com/a.bin");
    }

    #[test]
    fn first_url_picks_earliest_scheme() {
        let u = first_url("noise https://a.example/1 then ftp://b.example/2").unwrap();
        assert_eq!(u.to_string(), "https://a.example/1");
    }

    #[test]
    fn first_url_handles_magnet() {
        let u = first_url("AAmagnet:?xt=urn:btih:ABCZZ").unwrap();
        assert_eq!(u.scheme(), "magnet");
    }
}
