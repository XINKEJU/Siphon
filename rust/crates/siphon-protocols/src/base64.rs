//! 标准 base64（RFC 4648）编解码。
//!
//! 手写而非引入 `base64` crate：专用链与 data URI 只需要「标准字母表 + 容忍缺填充」
//! 这一种形态，40 行足够，且不引入 API 版本面。

const ALPHABET: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

/// 标准字母表编码，恒带 `=` 填充。
pub fn encode(data: &[u8]) -> String {
    let mut out = String::with_capacity(data.len().div_ceil(3) * 4);
    for chunk in data.chunks(3) {
        let b0 = chunk[0] as u32;
        let b1 = *chunk.get(1).unwrap_or(&0) as u32;
        let b2 = *chunk.get(2).unwrap_or(&0) as u32;
        let n = b0 << 16 | b1 << 8 | b2;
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

/// 宽松解码：接受 URL-safe 字母表、忽略空白、容忍缺失填充。
///
/// 与 `Foundation.Data(base64Encoded:)` 的差异：这里**不**拒绝多余填充，
/// 因为野外链接的填充数量经常不规范，而拒绝只会让用户看到「无法解码」。
pub fn decode(input: &str) -> Option<Vec<u8>> {
    let mut acc: u32 = 0;
    let mut bits: u32 = 0;
    let mut out = Vec::with_capacity(input.len() / 4 * 3);
    let mut seen_pad = false;
    for &c in input.as_bytes() {
        if c.is_ascii_whitespace() {
            continue;
        }
        if c == b'=' {
            seen_pad = true;
            continue;
        }
        // 填充之后不允许再出现数据字符。
        if seen_pad {
            return None;
        }
        let v = match c {
            b'A'..=b'Z' => c - b'A',
            b'a'..=b'z' => c - b'a' + 26,
            b'0'..=b'9' => c - b'0' + 52,
            b'+' | b'-' => 62,
            b'/' | b'_' => 63,
            _ => return None,
        };
        acc = acc << 6 | v as u32;
        bits += 6;
        if bits >= 8 {
            bits -= 8;
            out.push((acc >> bits) as u8);
        }
    }
    // 残留 6 bit 说明有一个无法凑成整字节的尾字符 —— 非法长度。
    if bits >= 6 {
        return None;
    }
    Some(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn round_trips_all_lengths() {
        for len in 0..=16usize {
            let data: Vec<u8> = (0..len).map(|i| i as u8 * 7 + 1).collect();
            assert_eq!(decode(&encode(&data)).unwrap(), data, "len {len}");
        }
    }

    #[test]
    fn matches_rfc4648_vectors() {
        assert_eq!(encode(b""), "");
        assert_eq!(encode(b"f"), "Zg==");
        assert_eq!(encode(b"fo"), "Zm8=");
        assert_eq!(encode(b"foo"), "Zm9v");
        assert_eq!(encode(b"foob"), "Zm9vYg==");
        assert_eq!(encode(b"fooba"), "Zm9vYmE=");
        assert_eq!(encode(b"foobar"), "Zm9vYmFy");
    }

    #[test]
    fn accepts_url_safe_and_missing_padding() {
        let std = encode(&[0xfb, 0xff, 0xbe]);
        assert_eq!(std, "+/++");
        let url_safe = std.replace('+', "-").replace('/', "_");
        assert_eq!(decode(&url_safe).unwrap(), vec![0xfb, 0xff, 0xbe]);
        assert_eq!(decode("Zm9vYmE").unwrap(), b"fooba");
    }

    #[test]
    fn rejects_invalid_characters_and_length() {
        assert!(decode("!!!!").is_none());
        // 填充之后再出现数据字符必须拒绝（`Zm=v` 里 `=` 之后还有 `v`）。
        assert!(decode("Zm=vYmFy").is_none(), "填充后还有数据");
        // 尾部单个 `=` 是合法填充，不是「填充后有数据」。
        assert_eq!(decode("Zm9vYmFy=").unwrap(), b"foobar");
        assert!(decode("Z").is_none(), "单字符无法凑成字节");
    }

    #[test]
    fn ignores_embedded_whitespace() {
        assert_eq!(decode("Zm9v\nYmFy").unwrap(), b"foobar");
    }
}
