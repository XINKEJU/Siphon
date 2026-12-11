//! 发布签名：把「谁能授权一个更新包」从更新源地址里拿出来。
//!
//! 更新源地址存在本机配置里，任何本地进程都能改；只靠源里自带的哈希，
//! 改源的人可以连包一起换掉。因此自定义源的包必须带一条 Ed25519 签名，
//! 覆盖 `"<version>\n<sha256>\n<url>"`，并用**编译进应用**的公钥验签。
//! 私钥离线保管，由发布脚本使用 —— 更新源被改写也签不出这条签名。
//!
//! GitHub 来源不要求签名：它的信任锚是「资产摘要 + 暂存包代码签名校验」，
//! 且包必须来自 HTTPS 的 GitHub 资产地址。

use ed25519_dalek::{Signature, VerifyingKey};

/// 一条签名（或"没有签名"）的判定结果。
///
/// `Unavailable` 与 `Missing` 必须分开：前者是「这个构建没内置公钥」，
/// 后者是「源里没带签名」。两者的用户提示与处理方式不同。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Verdict {
    Valid,
    Invalid,
    Missing,
    Unavailable,
}

impl std::fmt::Display for Verdict {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        formatter.write_str(match self {
            Self::Valid => "签名有效",
            Self::Invalid => "签名与内置公钥不匹配",
            Self::Missing => "更新源没有提供签名",
            Self::Unavailable => "此构建未内置更新公钥，自动安装已禁用",
        })
    }
}

/// 公钥：32 字节裸数据，用 base64 存放在 Info.plist / 环境变量里。
pub fn decode_public_key(raw: Option<&str>) -> Option<[u8; 32]> {
    let raw = raw?.trim();
    if raw.is_empty() {
        return None;
    }
    let bytes = decode_base64(raw)?;
    bytes.try_into().ok()
}

/// 验签。`key` 为 `None` 表示本构建没有内置公钥。
pub fn verify(signature: Option<&str>, payload: &str, key: Option<&[u8; 32]>) -> Verdict {
    let Some(key) = key else {
        return Verdict::Unavailable;
    };
    let Some(signature) = signature.map(str::trim).filter(|s| !s.is_empty()) else {
        return Verdict::Missing;
    };
    let Ok(verifying) = VerifyingKey::from_bytes(key) else {
        return Verdict::Invalid;
    };
    let Some(bytes) = decode_base64(signature) else {
        return Verdict::Invalid;
    };
    let Ok(bytes) = <[u8; 64]>::try_from(bytes) else {
        return Verdict::Invalid;
    };
    match verifying.verify_strict(payload.as_bytes(), &Signature::from_bytes(&bytes)) {
        Ok(()) => Verdict::Valid,
        Err(_) => Verdict::Invalid,
    }
}

/// 宽松的 base64 解码：忽略空白，遇到 `=` 停止，长度不足则补零。
///
/// 不引 base64 crate：这里只解 32 / 64 字节的短串，多一个依赖换不来什么。
/// 「宽松」只针对空白与缺失的 padding，**非法字符一律拒绝**，不允许把坏串
/// 猜成一个看似合法的签名。
fn decode_base64(input: &str) -> Option<Vec<u8>> {
    let mut out = Vec::with_capacity(input.len() * 3 / 4 + 3);
    let mut buffer: u32 = 0;
    let mut bits: u32 = 0;
    for byte in input.bytes() {
        let value = match byte {
            b'A'..=b'Z' => byte - b'A',
            b'a'..=b'z' => byte - b'a' + 26,
            b'0'..=b'9' => byte - b'0' + 52,
            b'+' => 62,
            b'/' => 63,
            b'=' => break,
            b'\n' | b'\r' | b' ' | b'\t' => continue,
            _ => return None,
        };
        buffer = (buffer << 6) | u32::from(value);
        bits += 6;
        if bits >= 8 {
            bits -= 8;
            out.push((buffer >> bits) as u8);
            buffer &= (1 << bits) - 1;
        }
    }
    if bits > 0 && buffer != 0 {
        return None;
    }
    Some(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    /// RFC 8032 §7.1 TEST 1：空消息的签名向量。
    const TEST_PUBLIC_KEY: &str =
        "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a";
    const TEST_SIGNATURE: &str = "e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b";

    fn hex_to_bytes(hex: &str) -> Vec<u8> {
        (0..hex.len())
            .step_by(2)
            .map(|i| u8::from_str_radix(&hex[i..i + 2], 16).unwrap())
            .collect()
    }

    fn b64(bytes: &[u8]) -> String {
        const TABLE: &[u8] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        let mut out = String::new();
        for chunk in bytes.chunks(3) {
            let b = [
                chunk[0],
                *chunk.get(1).unwrap_or(&0),
                *chunk.get(2).unwrap_or(&0),
            ];
            let n = (u32::from(b[0]) << 16) | (u32::from(b[1]) << 8) | u32::from(b[2]);
            out.push(TABLE[(n >> 18) as usize & 63] as char);
            out.push(TABLE[(n >> 12) as usize & 63] as char);
            if chunk.len() > 1 {
                out.push(TABLE[(n >> 6) as usize & 63] as char);
            } else {
                out.push('=');
            }
            if chunk.len() > 2 {
                out.push(TABLE[n as usize & 63] as char);
            } else {
                out.push('=');
            }
        }
        out
    }

    fn test_key() -> [u8; 32] {
        hex_to_bytes(TEST_PUBLIC_KEY).try_into().unwrap()
    }

    #[test]
    fn rfc8032_vector_verifies() {
        let key = test_key();
        let sig = b64(&hex_to_bytes(TEST_SIGNATURE));
        assert_eq!(verify(Some(&sig), "", Some(&key)), Verdict::Valid);
    }

    #[test]
    fn tampered_payload_is_invalid() {
        let key = test_key();
        let sig = b64(&hex_to_bytes(TEST_SIGNATURE));
        assert_eq!(verify(Some(&sig), "x", Some(&key)), Verdict::Invalid);
    }

    #[test]
    fn missing_signature_is_distinct_from_unavailable_key() {
        assert_eq!(verify(None, "", Some(&test_key())), Verdict::Missing);
        assert_eq!(verify(Some("   "), "", Some(&test_key())), Verdict::Missing);
        // 没有公钥时，即便源里带了签名也无法判定 —— 不能当成通过。
        assert_eq!(verify(Some("abc"), "", None), Verdict::Unavailable);
    }

    #[test]
    fn malformed_signatures_are_invalid() {
        let key = test_key();
        assert_eq!(
            verify(Some("not base64!"), "", Some(&key)),
            Verdict::Invalid
        );
        assert_eq!(verify(Some("YWJj"), "", Some(&key)), Verdict::Invalid); // 3 字节
    }

    #[test]
    fn public_key_decoding_requires_exactly_32_bytes() {
        let key = test_key();
        assert_eq!(decode_public_key(Some(&b64(&key))), Some(key));
        assert_eq!(decode_public_key(Some("")), None);
        assert_eq!(decode_public_key(None), None);
        assert_eq!(decode_public_key(Some(&b64(&[0u8; 31]))), None);
        assert_eq!(decode_public_key(Some(&b64(&[0u8; 33]))), None);
    }

    #[test]
    fn base64_decoder_rejects_garbage_and_tolerates_whitespace() {
        assert_eq!(decode_base64("YWJj").unwrap(), b"abc");
        assert_eq!(decode_base64("YQ==").unwrap(), b"a");
        assert_eq!(decode_base64(" YW\nJj ").unwrap(), b"abc");
        assert!(decode_base64("Y WJj*").is_none());
        // 末段有多余非零位 → 不是合法编码。
        assert!(decode_base64("YR==").is_none());
    }

    #[test]
    fn invalid_point_key_is_rejected_not_panicking() {
        // 全 0xff 不是一个合法的压缩 Edwards 点。
        let bad = [0xffu8; 32];
        assert_eq!(verify(Some("YWJj"), "", Some(&bad)), Verdict::Invalid);
    }
}
