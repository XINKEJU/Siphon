//! 百分号编解码（RFC 3986）。
//!
//! 手写而非引入 `percent-encoding`：本项目只需要「解码成字节」与
//! 「按给定保留集编码」两个操作，`percent-encoding` 的 trait 体系在这里是净开销。

/// 把 `%XX` 序列解码为原始字节。
///
/// 遇到截断的 `%` 或非十六进制字符返回 `None`（调用方决定是报错还是原样保留）。
pub fn decode(s: &str) -> Option<Vec<u8>> {
    let b = s.as_bytes();
    let mut out = Vec::with_capacity(b.len());
    let mut i = 0;
    while i < b.len() {
        if b[i] == b'%' {
            if i + 2 >= b.len() {
                return None;
            }
            let hi = hex(b[i + 1])?;
            let lo = hex(b[i + 2])?;
            out.push(hi << 4 | lo);
            i += 3;
        } else {
            out.push(b[i]);
            i += 1;
        }
    }
    Some(out)
}

/// 解码并按 UTF-8 有损还原。非法序列原样保留，不失败。
pub fn decode_lossy(s: &str) -> String {
    match decode(s) {
        Some(bytes) => String::from_utf8_lossy(&bytes).into_owned(),
        None => s.to_string(),
    }
}

/// 按 `keep` 判定保留集编码，其余字节写成大写 `%XX`。
pub fn encode_with(s: &str, keep: impl Fn(u8) -> bool) -> String {
    let mut out = String::with_capacity(s.len());
    for &b in s.as_bytes() {
        if keep(b) {
            out.push(b as char);
        } else {
            out.push('%');
            out.push(HEX[(b >> 4) as usize]);
            out.push(HEX[(b & 0x0f) as usize]);
        }
    }
    out
}

/// RFC 3986 unreserved 集合：`A-Za-z0-9-._~`。
pub fn is_unreserved(b: u8) -> bool {
    b.is_ascii_alphanumeric() || matches!(b, b'-' | b'.' | b'_' | b'~')
}

/// SigV4 规范查询串编码：只保留 unreserved。
pub fn encode_rfc3986(s: &str) -> String {
    encode_with(s, is_unreserved)
}

/// S3 对象键路径编码：unreserved + 字面 `*`。
///
/// `*` 编码成 `%2A` 会让本地算出的签名与 S3 期望的不一致，得到
/// `403 SignatureDoesNotMatch`；其余字符（含 `?` `#` `&` `=`）必须编码，
/// 否则请求 URL 本身会解析错。
pub fn encode_s3_path(s: &str) -> String {
    encode_with(s, |b| is_unreserved(b) || b == b'*')
}

/// URL 路径段编码：unreserved + 路径里允许出现的子分隔符与 `/`。
///
/// 对齐 Swift 的 `addingPercentEncoding(withAllowedCharacters: .urlPathAllowed)`：
/// 保留 `/` 与 `!$&'()*+,;=:@`，其余（含 `?` `#` 空格与非 ASCII）一律编码。
/// 用于把文件名安全地拼进下载路径（archive.org 的 `/download/<id>/<name>`）。
pub fn encode_path(s: &str) -> String {
    encode_with(s, |b| {
        is_unreserved(b)
            || matches!(
                b,
                b'/' | b'!'
                    | b'$'
                    | b'&'
                    | b'\''
                    | b'('
                    | b')'
                    | b'*'
                    | b'+'
                    | b','
                    | b';'
                    | b'='
                    | b':'
                    | b'@'
            )
    })
}

const HEX: [char; 16] = [
    '0', '1', '2', '3', '4', '5', '6', '7', '8', '9', 'A', 'B', 'C', 'D', 'E', 'F',
];

fn hex(b: u8) -> Option<u8> {
    match b {
        b'0'..=b'9' => Some(b - b'0'),
        b'a'..=b'f' => Some(b - b'a' + 10),
        b'A'..=b'F' => Some(b - b'A' + 10),
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn decodes_mixed_sequences() {
        assert_eq!(decode("a%20b").unwrap(), b"a b");
        assert_eq!(decode("%E6%96%87").unwrap(), "文".as_bytes());
        assert_eq!(decode("plain").unwrap(), b"plain");
    }

    #[test]
    fn rejects_truncated_escape() {
        assert!(decode("a%2").is_none());
        assert!(decode("a%zz").is_none());
    }

    #[test]
    fn lossy_decode_keeps_broken_input() {
        assert_eq!(decode_lossy("a%2"), "a%2");
    }

    #[test]
    fn rfc3986_keeps_unreserved_only() {
        assert_eq!(encode_rfc3986("a b/c"), "a%20b%2Fc");
        assert_eq!(encode_rfc3986("aA0-._~"), "aA0-._~");
        assert_eq!(encode_rfc3986("/"), "%2F");
    }

    #[test]
    fn s3_path_keeps_star_literal() {
        assert_eq!(encode_s3_path("path/with*star.bin"), "path%2Fwith*star.bin");
        assert!(!encode_s3_path("x*").contains("%2A"));
    }
}
