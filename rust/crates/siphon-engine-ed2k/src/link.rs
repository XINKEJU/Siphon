//! `ed2k://` 链接解析。
//!
//! 移植自 `macos/Sources/Siphon/Engines/ED2K/ED2KURI.swift`，支持 eMule 风格的文件
//! 链接与可选的 `|sources,host:port,...|` 段：
//!
//! ```text
//! ed2k://|file|Ubuntu.iso|5368709120|0123456789ABCDEF0123456789ABCDEF|/
//! ed2k://|file|Name.zip|12345|AABB..|/|sources,1.2.3.4:4662|/
//! ```
//!
//! 与 Swift 版的差异：
//!
//! 1. scheme 大小写不敏感。Swift 的 `parse(URL)` 用 `lowercased().hasPrefix` 判定，
//!    却用大小写敏感的 `hasPrefix` 截断，混合大小写会误判为格式错误；这里直接按
//!    ASCII 不区分大小写截断。
//! 2. 百分号解码只作用于文件名字段。Swift 的 `parse(URL)` 先解码整条链接再按 `|`
//!    切分，文件名里的 `%7C` 会变成分隔符；这里先切分后解码，避免该缺陷。
//! 3. `|server|` 服务器链接与 Swift 版一样**不支持**，返回
//!    [`Ed2kError::MalformedLink`]。
//! 4. 源端口限定在 `u16` 范围；Swift 用 `Int` 接受越界端口，直到连接阶段才失败。

use crate::error::Ed2kError;

/// 一个 eD2K 源（peer 或服务器）地址。
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Source {
    pub host: String,
    pub port: u16,
}

/// 解析后的 `ed2k://` 文件链接。
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Ed2kLink {
    /// 文件名（已做百分号解码）。
    pub file_name: String,
    /// 文件大小（字节）。Swift 版允许负数，由传输层拒绝，这里保持一致。
    pub file_size: i64,
    /// 32 位大写十六进制 eD2K 哈希。
    pub hash_hex: String,
    /// 链接内嵌的源，顺序与链接一致。
    pub sources: Vec<Source>,
    /// 调用方传入的原始字符串。
    pub raw: String,
}

impl Ed2kLink {
    /// 把 [`Ed2kLink::hash_hex`] 转成 16 字节哈希。
    pub fn hash_bytes(&self) -> Result<[u8; 16], Ed2kError> {
        crate::hash::from_hex(&self.hash_hex)
    }
}

/// 解析一条 `ed2k://|file|...|/` 链接。
pub fn parse(raw: &str) -> Result<Ed2kLink, Ed2kError> {
    let body = strip_scheme(raw).ok_or(Ed2kError::NotAnEd2kLink)?;
    // 保留空字段，才能识别末尾的 `/` 并发现缺失段。
    let parts: Vec<&str> = body.split('|').collect();
    if parts.len() < 5 || !parts[0].is_empty() || parts[1] != "file" {
        return Err(Ed2kError::MalformedLink(
            "期望 ed2k://|file|...|/".to_string(),
        ));
    }

    let file_name = percent_decode(parts[2]);
    let file_size = parts[3]
        .parse::<i64>()
        .map_err(|_| Ed2kError::MalformedLink("文件大小无效".to_string()))?;
    let hash_hex = parts[4].to_ascii_uppercase();
    if hash_hex.len() != 32 || !hash_hex.bytes().all(|byte| byte.is_ascii_hexdigit()) {
        return Err(Ed2kError::MalformedLink(
            "eD2K 哈希必须是 32 位十六进制".to_string(),
        ));
    }

    let mut sources = Vec::new();
    for part in &parts[5..] {
        let Some(list) = part.strip_prefix("sources,") else {
            continue;
        };
        for entry in list.split(',') {
            let mut fields = entry.splitn(2, ':');
            let (Some(host), Some(port)) = (fields.next(), fields.next()) else {
                continue;
            };
            if let Ok(port) = port.parse::<u16>() {
                sources.push(Source {
                    host: host.to_string(),
                    port,
                });
            }
        }
    }

    Ok(Ed2kLink {
        file_name,
        file_size,
        hash_hex,
        sources,
        raw: raw.to_string(),
    })
}

fn strip_scheme(raw: &str) -> Option<&str> {
    const SCHEME: &str = "ed2k://";
    let prefix = raw.get(..SCHEME.len())?;
    if prefix.eq_ignore_ascii_case(SCHEME) {
        Some(&raw[SCHEME.len()..])
    } else {
        None
    }
}

fn percent_decode(value: &str) -> String {
    let bytes = value.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut index = 0;
    while index < bytes.len() {
        if let Some(byte) = decode_escape(&bytes[index..]) {
            out.push(byte);
            index += 3;
        } else {
            out.push(bytes[index]);
            index += 1;
        }
    }
    String::from_utf8(out).unwrap_or_else(|_| value.to_string())
}

fn decode_escape(rest: &[u8]) -> Option<u8> {
    if rest.len() < 3 || rest[0] != b'%' {
        return None;
    }
    Some(hex_value(rest[1])? * 16 + hex_value(rest[2])?)
}

fn hex_value(byte: u8) -> Option<u8> {
    match byte {
        b'0'..=b'9' => Some(byte - b'0'),
        b'a'..=b'f' => Some(byte - b'a' + 10),
        b'A'..=b'F' => Some(byte - b'A' + 10),
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::{Source, parse};

    const HASH: &str = "ABCDEF0123456789ABCDEF0123456789";

    #[test]
    fn parses_file_link_with_source() {
        let raw = format!("ed2k://|file|source.bin|380985|{HASH}|/|sources,127.0.0.1:18770|/");
        let link = parse(&raw).expect("有效链接");
        assert_eq!(link.file_name, "source.bin");
        assert_eq!(link.file_size, 380_985);
        assert_eq!(link.hash_hex, HASH);
        assert_eq!(
            link.sources,
            vec![Source {
                host: "127.0.0.1".to_string(),
                port: 18770,
            }]
        );
        assert_eq!(link.raw, raw);
    }

    #[test]
    fn uppercases_lowercase_hash() {
        let link = parse("ed2k://|file|a.bin|10|abcdef0123456789abcdef0123456789|/").unwrap();
        assert_eq!(link.hash_hex, HASH);
        assert_eq!(
            link.hash_bytes().unwrap(),
            [
                0xab, 0xcd, 0xef, 0x01, 0x23, 0x45, 0x67, 0x89, 0xab, 0xcd, 0xef, 0x01, 0x23, 0x45,
                0x67, 0x89,
            ]
        );
    }

    #[test]
    fn parses_multiple_sources_and_skips_bad_entries() {
        let raw = format!(
            "ed2k://|file|movie.avi|123456789|{HASH}|/|sources,1.2.3.4:4662,5.6.7.8:1234,bad|/"
        );
        let link = parse(&raw).unwrap();
        assert_eq!(
            link.sources,
            vec![
                Source {
                    host: "1.2.3.4".to_string(),
                    port: 4662,
                },
                Source {
                    host: "5.6.7.8".to_string(),
                    port: 1234,
                },
            ]
        );
    }

    #[test]
    fn decodes_special_characters_in_file_name() {
        let raw = "ed2k://|file|%E4%B8%AD%E6%96%87%20%7C.bin|10|ABCDEF0123456789ABCDEF0123456789|/";
        let link = parse(raw).unwrap();
        assert_eq!(link.file_name, "中文 |.bin", "name 字段内解码，不重新切分");
    }

    #[test]
    fn keeps_literal_unicode_and_spaces_in_file_name() {
        let link =
            parse("ed2k://|file|我的 文件 %ZZ.bin|10|ABCDEF0123456789ABCDEF0123456789|/").unwrap();
        assert_eq!(link.file_name, "我的 文件 %ZZ.bin", "非法转义原样保留");
    }

    #[test]
    fn scheme_is_case_insensitive() {
        let link = parse("ED2K://|file|a.bin|10|ABCDEF0123456789ABCDEF0123456789|/").unwrap();
        assert_eq!(link.file_name, "a.bin");
    }

    #[test]
    fn rejects_non_ed2k_input() {
        assert!(matches!(
            parse("https://example.com/file.bin"),
            Err(super::Ed2kError::NotAnEd2kLink)
        ));
    }

    #[test]
    fn rejects_server_links_like_swift() {
        let error = parse("ed2k://|server|1.2.3.4|4661|/").unwrap_err();
        assert!(matches!(error, super::Ed2kError::MalformedLink(_)));
    }

    #[test]
    fn rejects_malformed_fields() {
        for raw in [
            "ed2k://|file|a.bin|not-a-number|ABCDEF0123456789ABCDEF0123456789|/",
            "ed2k://|file|a.bin|10|ABCDEF0123456789ABCDEF012345678|/",
            "ed2k://|file|a.bin|10|ZZZZEF0123456789ABCDEF0123456789|/",
            "ed2k://|file|a.bin|10|",
        ] {
            assert!(
                matches!(parse(raw), Err(super::Ed2kError::MalformedLink(_))),
                "必须拒绝：{raw}"
            );
        }
    }

    #[test]
    fn accepts_zero_and_negative_size_at_parse_time() {
        // Swift 的 `Int64(parts[3])` 同样接受这些值；传输层负责拒绝非正大小。
        assert_eq!(
            parse("ed2k://|file|a.bin|0|ABCDEF0123456789ABCDEF0123456789|/")
                .unwrap()
                .file_size,
            0
        );
        assert_eq!(
            parse("ed2k://|file|a.bin|-1|ABCDEF0123456789ABCDEF0123456789|/")
                .unwrap()
                .file_size,
            -1
        );
    }
}
