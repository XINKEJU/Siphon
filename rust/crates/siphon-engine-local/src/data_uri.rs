//! RFC 2397 `data:` URI 的编解码。
//!
//! 移植自 `macos/Sources/Siphon/Engines/Local/LocalEngine.swift` 里的
//! `DataURICodec`。**手写 base64**：这里只用到标准字母表、无填充宽容的
//! 解码与编码，引一个 crate 不划算（体积预算见 `docs/DEVELOPMENT.md` §4.3）。
//!
//! 两处与 Swift 版的差异：
//!
//! 1. **先校验字母表再解码**，不做「遇到非法字符就静默跳过」——那会把
//!    「用户粘错了一个字符」变成「文件内容悄悄错了」。
//! 2. 百分号解码走 `siphon-protocols` 的 [`percent`]，与 URL 归一化用同一份
//!    实现，避免两套规则。

use siphon_protocols::percent;

#[derive(Debug, Clone, PartialEq, Eq, thiserror::Error)]
pub enum DataUriError {
    #[error("data: URI 缺少逗号分隔符")]
    Malformed,
    #[error("data: URI 的 base64 内容无效：{0}")]
    InvalidBase64(String),
}

const ALPHABET: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

fn value_of(byte: u8) -> Option<u8> {
    match byte {
        b'A'..=b'Z' => Some(byte - b'A'),
        b'a'..=b'z' => Some(byte - b'a' + 26),
        b'0'..=b'9' => Some(byte - b'0' + 52),
        b'+' => Some(62),
        b'/' => Some(63),
        _ => None,
    }
}

/// 标准字母表 base64 解码。
///
/// 宽容点（与多数实现一致）：忽略 ASCII 空白；末尾缺填充按剩余位补齐。
/// 不宽容的：字母表外字符直接报错，长度落在 `len % 4 == 1` 也报错
/// （那种长度不可能由任何 base64 编码产生）。
pub fn base64_decode(input: &str) -> Result<Vec<u8>, DataUriError> {
    let mut out = Vec::with_capacity(input.len() / 4 * 3);
    let mut acc: u32 = 0;
    let mut bits = 0u32;
    let mut symbols = 0usize;
    for byte in input.bytes() {
        if byte.is_ascii_whitespace() {
            continue;
        }
        if byte == b'=' {
            break;
        }
        let Some(value) = value_of(byte) else {
            return Err(DataUriError::InvalidBase64(format!(
                "第 {} 个字符 {:?} 不在 base64 字母表内",
                symbols + 1,
                byte as char
            )));
        };
        symbols += 1;
        acc = (acc << 6) | u32::from(value);
        bits += 6;
        if bits >= 8 {
            bits -= 8;
            out.push((acc >> bits) as u8);
            acc &= (1 << bits) - 1;
        }
    }
    if symbols % 4 == 1 {
        return Err(DataUriError::InvalidBase64(
            "长度不可能由 base64 编码产生".into(),
        ));
    }
    Ok(out)
}

/// 标准字母表 base64 编码（带 `=` 填充）。
pub fn base64_encode(input: &[u8]) -> String {
    let mut out = String::with_capacity(input.len().div_ceil(3) * 4);
    for chunk in input.chunks(3) {
        let b = [
            chunk[0],
            chunk.get(1).copied().unwrap_or(0),
            chunk.get(2).copied().unwrap_or(0),
        ];
        let n = (u32::from(b[0]) << 16) | (u32::from(b[1]) << 8) | u32::from(b[2]);
        out.push(ALPHABET[(n >> 18) as usize & 63] as char);
        out.push(ALPHABET[(n >> 12) as usize & 63] as char);
        out.push(if chunk.len() > 1 {
            ALPHABET[(n >> 6) as usize & 63] as char
        } else {
            '='
        });
        out.push(if chunk.len() > 2 {
            ALPHABET[n as usize & 63] as char
        } else {
            '='
        });
    }
    out
}

/// 解析 `data:[<mediatype>][;base64],<data>`，返回字节与媒体类型（小写）。
pub fn decode(raw: &str) -> Result<(Vec<u8>, String), DataUriError> {
    let lower_ok = raw.len() >= 5 && raw[..5].eq_ignore_ascii_case("data:");
    if !lower_ok {
        return Err(DataUriError::Malformed);
    }
    let rest = &raw[5..];
    let Some((meta, body)) = rest.split_once(',') else {
        return Err(DataUriError::Malformed);
    };
    let meta_lower = meta.to_ascii_lowercase();
    let media_type = meta_lower
        .split(';')
        .next()
        .filter(|s| !s.trim().is_empty())
        .map(|s| s.trim().to_string())
        .unwrap_or_else(|| "text/plain".to_string());
    let bytes = if meta_lower.contains(";base64") {
        base64_decode(body)?
    } else {
        percent::decode_lossy(body).into_bytes()
    };
    Ok((bytes, media_type))
}

/// `bytes` → 指定媒体类型的 base64 `data:` URI。
pub fn encode(bytes: &[u8], media_type: &str) -> String {
    let media = if media_type.trim().is_empty() {
        "application/octet-stream"
    } else {
        media_type.trim()
    };
    format!("data:{media};base64,{}", base64_encode(bytes))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn base64_round_trips_and_matches_known_vectors() {
        // RFC 4648 §10 的测试向量。
        assert_eq!(base64_encode(b""), "");
        assert_eq!(base64_encode(b"f"), "Zg==");
        assert_eq!(base64_encode(b"fo"), "Zm8=");
        assert_eq!(base64_encode(b"foo"), "Zm9v");
        assert_eq!(base64_encode(b"foob"), "Zm9vYg==");
        assert_eq!(base64_encode(b"fooba"), "Zm9vYmE=");
        assert_eq!(base64_encode(b"foobar"), "Zm9vYmFy");
        for text in ["", "f", "fo", "foo", "foob", "fooba", "foobar"] {
            assert_eq!(
                base64_decode(&base64_encode(text.as_bytes())).unwrap(),
                text.as_bytes()
            );
        }
    }

    #[test]
    fn base64_accepts_paddingless_and_whitespace() {
        assert_eq!(base64_decode("Zm9vYg").unwrap(), b"foob");
        assert_eq!(base64_decode("Zm9v\nYg==").unwrap(), b"foob");
    }

    #[test]
    fn base64_rejects_foreign_characters_and_impossible_length() {
        let err = base64_decode("Zm9v!").unwrap_err();
        assert!(matches!(err, DataUriError::InvalidBase64(_)), "{err:?}");
        // `len % 4 == 1` 不可能来自任何编码，静默丢字符会造成内容悄悄出错。
        assert!(base64_decode("Zm9vY").is_err());
    }

    #[test]
    fn decodes_base64_and_percent_payloads() {
        let (bytes, media) = decode("data:application/octet-stream;base64,Zm9vYmFy").unwrap();
        assert_eq!(bytes, b"foobar");
        assert_eq!(media, "application/octet-stream");

        let (bytes, media) = decode("data:text/plain,hello%20world").unwrap();
        assert_eq!(bytes, b"hello world");
        assert_eq!(media, "text/plain");

        // 无媒体类型时按 RFC 2397 默认 `text/plain`。
        assert_eq!(decode("data:,plain").unwrap().1, "text/plain");
        // 大小写不敏感的 `base64` 标记。
        assert_eq!(decode("data:;BASE64,Zm9v").unwrap().0, b"foo");
    }

    #[test]
    fn malformed_headers_are_rejected() {
        assert_eq!(
            decode("data:text/plain").unwrap_err(),
            DataUriError::Malformed
        );
        assert_eq!(decode("nttp:x,y").unwrap_err(), DataUriError::Malformed);
    }

    #[test]
    fn encode_uses_the_given_media_type() {
        assert_eq!(encode(b"foo", "text/plain"), "data:text/plain;base64,Zm9v");
        assert_eq!(
            encode(b"foo", ""),
            "data:application/octet-stream;base64,Zm9v"
        );
    }
}
