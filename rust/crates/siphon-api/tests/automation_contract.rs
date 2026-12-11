//! 自动化契约 v1 回归测试（校验 + 幂等）。
//!
//! `include_str!` 把契约编进测试二进制：契约一改，测试重新编译并校验。
//! 绑定点：契约版本、必填 definitions、幂等错误码/文案、指纹公式、缓存上限。
//! 任一项漂移都让测试失败，防止 Swift↔Rust 静默失配。

use serde_json::json;
use siphon_api::schema::{VERSION, document, schema_for, validate};

const CONTRACT: &str = include_str!("../../../../shared/contracts/automation-contract.v1.md");

#[test]
fn contract_version_is_bound() {
    assert!(CONTRACT.contains("当前 `1.0.0`"), "契约版本表述已变化");
    assert_eq!(VERSION, "1.0.0");
    assert_eq!(document()["version"], json!(VERSION));
}

#[test]
fn every_required_definition_is_declared_in_the_contract_and_code() {
    for name in [
        "add",
        "taskID",
        "listQuery",
        "priority",
        "queueAction",
        "config",
        "torrentSelect",
        "torrentRename",
        "videoInfo",
        "speedLimit",
    ] {
        assert!(
            CONTRACT.contains(&format!("`{name}`")),
            "契约未声明 definition {name}"
        );
        assert!(schema_for(name).is_some(), "代码缺少 definition {name}");
    }
}

#[test]
fn idempotency_error_shape_is_bound() {
    assert!(
        CONTRACT.contains("idempotency_conflict"),
        "契约缺少幂等错误码"
    );
    assert!(
        CONTRACT.contains("Idempotency key already used with a different request"),
        "契约缺少幂等错误文案"
    );
    // 代码里回的错误码与文案必须与契约逐字一致。
    let source = include_str!("../src/control_server.rs");
    assert!(
        source.contains("idempotency_conflict"),
        "control_server 未回 idempotency_conflict"
    );
    assert!(
        source.contains("Idempotency key already used with a different request"),
        "control_server 的幂等错误文案与契约不一致"
    );
}

#[test]
fn fingerprint_formula_and_cache_limit_are_bound() {
    assert!(
        CONTRACT.contains("SHA256( \"<METHOD> <path>\\n<body>\" )"),
        "契约的指纹公式表述已变化"
    );
    assert!(
        CONTRACT.contains("缓存上限 **256**"),
        "契约的缓存上限表述已变化"
    );
    let source = include_str!("../src/idempotency.rs");
    assert!(
        source.contains("const LIMIT: usize = 256"),
        "代码的缓存上限漂移"
    );
    assert!(
        source.contains("hasher.update(b\"\\n\")"),
        "指纹的分隔符与契约不一致"
    );
}

#[test]
fn validator_enforces_contract_keywords() {
    // required
    assert_eq!(
        validate(&json!({}), &schema_for("add").unwrap(), ""),
        Some(".url is required".to_string())
    );
    // additionalProperties:false
    assert_eq!(
        validate(
            &json!({"url": "https://x", "extra": 1}),
            &schema_for("add").unwrap(),
            ""
        ),
        Some(".extra is not allowed".to_string())
    );
    // enum + minimum + items
    assert!(
        validate(
            &json!({"id": "x", "indexes": [1, 2]}),
            &schema_for("torrentSelect").unwrap(),
            ""
        )
        .is_none()
    );
    assert_eq!(
        validate(
            &json!({"id": "x", "bytesPerSec": -1}),
            &schema_for("speedLimit").unwrap(),
            ""
        ),
        Some(".bytesPerSec must be >= 0".to_string())
    );
}
