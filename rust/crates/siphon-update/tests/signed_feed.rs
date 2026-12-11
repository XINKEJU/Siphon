//! 发布签名链路的端到端固定向量。
//!
//! 这里硬编码的 feed 是由 `siphon-update-sign` 用仓库的发布私钥签出来的
//! （私钥不在库里）。它的作用是**锁住签名载荷格式**：一旦 `signed_payload`
//! 的字段顺序、分隔符或摘要归一化方式被改动，这份签名立刻失效，测试变红。
//!
//! 单纯用 RFC 8032 向量只能证明「验签实现是对的」，证明不了「我们签的东西
//! 和验的东西是同一串字节」。

use siphon_update::config;
use siphon_update::signature::{self, Verdict};
use siphon_update::source::parse_feed;

const SIGNED_FEED: &str = r#"{
  "version": "0.2.0",
  "url": "https://github.com/XINKEJU/Siphon/releases/download/v0.2.0/Siphon-Rust-0.2.0.zip",
  "sha256": "79adb2ee747ca71ed288e2130bdc021cf7bc2d1b579d83c0258a39a8766b1945",
  "signature": "m0bqyCzalD6Xjg7XcE1/C9zykeaagdklXaoPcgrYiBdwNW7UpieaFfsCBZNVnFv38SAMoGOCkCtCA8cszBblCg==",
  "notes": "测试向量"
}"#;

fn baked_key() -> [u8; 32] {
    config::baked_public_key()
        .expect("构建应内置更新公钥（rust/keys/update-public-key.txt）；否则签名链路无法验证")
}

#[test]
fn signed_feed_verifies_against_the_baked_key() {
    let info = parse_feed(SIGNED_FEED).expect("feed 应能解析");
    let payload = info.signed_payload().expect("feed 摘要合法");
    assert_eq!(
        signature::verify(info.signature.as_deref(), &payload, Some(&baked_key())),
        Verdict::Valid
    );
}

#[test]
fn any_field_edit_breaks_the_signature() {
    let info = parse_feed(SIGNED_FEED).unwrap();
    let key = baked_key();

    let mut other_version = info.clone();
    other_version.version = "0.2.1".into();
    assert_eq!(
        signature::verify(
            other_version.signature.as_deref(),
            &other_version.signed_payload().unwrap(),
            Some(&key)
        ),
        Verdict::Invalid
    );

    let mut other_sha = info.clone();
    other_sha.sha256 = Some("b".repeat(64));
    assert_eq!(
        signature::verify(
            other_sha.signature.as_deref(),
            &other_sha.signed_payload().unwrap(),
            Some(&key)
        ),
        Verdict::Invalid
    );

    let mut other_url = info;
    other_url.url = "https://evil.example.com/Siphon.zip".into();
    assert_eq!(
        signature::verify(
            other_url.signature.as_deref(),
            &other_url.signed_payload().unwrap(),
            Some(&key)
        ),
        Verdict::Invalid
    );
}

#[test]
fn without_a_built_key_a_signed_feed_is_still_unavailable() {
    let info = parse_feed(SIGNED_FEED).unwrap();
    let payload = info.signed_payload().unwrap();
    assert_eq!(
        signature::verify(info.signature.as_deref(), &payload, None),
        Verdict::Unavailable
    );
}
