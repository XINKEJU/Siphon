//! 跨端契约回归测试。
//!
//! 这些测试把 `shared/contracts/` 的契约文件用 `include_str!` 编进测试二进制：
//! 契约一改，本文件会重新编译，字段集/枚举/投影的漂移会直接让测试失败。
//! 在此之前，所有「Rust 结构与契约一致」的结论都靠人工逐字段比对，CI 无法发现偏差。
//!
//! 覆盖：
//! - `task-record.v1.json`  ↔ `siphon_core::TaskRecord`
//! - `sidecar.v1.json`      ↔ `siphon_engine_http::sidecar::Sidecar`
//! - `state-machine.v1.md`  ↔ `DownloadState` / `MdmStatus` 的取值与投影
//!
//! `aria2-rpc.v1.md` 的 24 个方法要到阶段 3（`siphon-api`）才有 Rust 对应物，
//! 届时在同一位置补绑定，避免先写一个只校验文档自身的空测试。

use std::collections::{BTreeMap, BTreeSet};
use std::fs;

use serde_json::{Value, json};
use siphon_core::{DownloadState, MdmStatus, TaskRecord};
use siphon_engine_http::sidecar::{SIDECAR_VERSION, Sidecar, SidecarError};

const TASK_RECORD_CONTRACT: &str = include_str!("../../../../shared/contracts/task-record.v1.json");
const SIDECAR_CONTRACT: &str = include_str!("../../../../shared/contracts/sidecar.v1.json");
const STATE_MACHINE_CONTRACT: &str =
    include_str!("../../../../shared/contracts/state-machine.v1.md");

/// 契约 `properties` 的完整键集。
fn declared_keys(schema: &Value) -> BTreeSet<String> {
    schema["properties"]
        .as_object()
        .expect("契约必须有 properties 对象")
        .keys()
        .cloned()
        .collect()
}

/// Rust 结构体序列化后实际写出的键集。
fn serialized_keys(value: &Value) -> BTreeSet<String> {
    value
        .as_object()
        .expect("结构必须序列化为对象")
        .keys()
        .cloned()
        .collect()
}

fn required_keys(schema: &Value) -> BTreeSet<String> {
    schema["required"]
        .as_array()
        .expect("契约必须有 required 数组")
        .iter()
        .map(|v| v.as_str().expect("required 项必须是字符串").to_owned())
        .collect()
}

/// 所有可选字段都置 `Some` 的记录：序列化后应恰好产出契约声明的全部键。
///
/// 少填一个可选字段（`skip_serializing_if` 会把它省略），字段集比对就会红 ——
/// 这正是这个夹具的用途：契约加了字段而实现没跟上，或反过来，都要立刻暴露。
fn fully_populated_record() -> TaskRecord {
    TaskRecord {
        id: "gid-1".into(),
        name: "file.bin".into(),
        source: "https://origin.test/file.bin".into(),
        destination: "/tmp/file.bin".into(),
        proto: "https".into(),
        state: "active".into(),
        queue_name: "Default".into(),
        downloaded: 10,
        total: 100,
        error: Some("none".into()),
        last_attempt_at: Some("2026-12-10T03:00:00Z".into()),
        completed_at: Some("2026-12-10T04:00:00Z".into()),
        uploaded: Some(0),
        origin: Some("https://origin.test/".into()),
        options: Some(BTreeMap::from([(
            "referer".to_owned(),
            "https://origin.test/".to_owned(),
        )])),
        checksum: Some("sha256:00".into()),
        mirrors: Some(vec!["https://mirror.test/file.bin".into()]),
        piece_hashes: Some(vec!["00".into()]),
        piece_length: Some(1024),
        speed_limit: Some(2048),
        priority: Some(1),
        boost: Some(false),
        connections: Some(8),
        ytdlp: Some(false),
        ytdlp_format: Some("best".into()),
        gallerydl: Some(false),
        hls_bandwidth: Some(1_000_000),
        category: Some("Video".into()),
        note: Some("note".into()),
        start_at: Some("2026-12-11T00:00:00Z".into()),
        was_active: Some(true),
        created_at: Some("2026-12-10T02:00:00Z".into()),
        extra: BTreeMap::new(),
    }
}

fn fully_populated_sidecar() -> Sidecar {
    Sidecar {
        version: SIDECAR_VERSION,
        total: 100,
        etag: Some("\"v1\"".into()),
        last_modified: Some("Thu, 10 Dec 2026 00:00:00 GMT".into()),
        resume_attempts: 2,
        parts: vec![[0, 10, 99]],
        completed: Some(false),
    }
}

#[test]
fn task_record_fields_are_bound_to_contract() {
    let schema: Value = serde_json::from_str(TASK_RECORD_CONTRACT).expect("契约必须是合法 JSON");
    let actual = serialized_keys(&serde_json::to_value(fully_populated_record()).unwrap());
    assert_eq!(
        actual,
        declared_keys(&schema),
        "TaskRecord 的字段集与 task-record.v1.json 的 properties 不一致：契约漂移或 Rust 字段遗漏/改名"
    );
    assert!(
        required_keys(&schema).is_subset(&actual),
        "契约必填字段在 TaskRecord 序列化结果中缺失"
    );
    assert_eq!(
        schema["additionalProperties"],
        Value::Bool(true),
        "task-record 契约刻意允许未知字段（向下兼容），改动需同步三端读取策略"
    );
}

#[test]
fn task_record_state_enum_is_bound_to_contract() {
    let schema: Value = serde_json::from_str(TASK_RECORD_CONTRACT).unwrap();
    let contract_states: BTreeSet<&str> = schema["properties"]["state"]["enum"]
        .as_array()
        .expect("state 必须声明 enum")
        .iter()
        .map(|v| v.as_str().expect("enum 项必须是字符串"))
        .collect();
    let rust_states: BTreeSet<&str> = DownloadState::ALL.iter().map(|s| s.as_str()).collect();
    assert_eq!(
        contract_states, rust_states,
        "契约 state 枚举与 DownloadState::ALL 不一致"
    );
}

#[test]
fn task_record_deserializes_minimal_contract_shape() {
    // 只给 required 字段：所有可选字段必须能缺省，且未 seed 的引擎不得凭空造 uploaded=0。
    let fixture = json!({
        "id": "gid-1",
        "name": "file.bin",
        "source": "https://origin.test/file.bin",
        "destination": "/tmp/file.bin",
        "proto": "https",
        "state": "pending",
        "queueName": "Default",
        "downloaded": 0,
        "total": 0
    });
    let record: TaskRecord = serde_json::from_value(fixture).expect("最小形状必须可反序列化");
    assert_eq!(record.state, "pending");
    assert!(
        record.uploaded.is_none(),
        "未 seed 引擎的 uploaded 必须是 null"
    );
    assert!(record.completed_at.is_none());
    assert!(record.options.is_none());

    let schema: Value = serde_json::from_str(TASK_RECORD_CONTRACT).unwrap();
    let actual = serialized_keys(&serde_json::to_value(record).unwrap());
    assert!(required_keys(&schema).is_subset(&actual));
}

#[test]
fn task_record_preserves_future_fields_on_roundtrip() {
    // 契约 x-siphon-rules.forward-compat：旧客户端读盘→写回不得丢弃新版本字段。
    let fixture = json!({
        "id": "gid-1",
        "name": "file.bin",
        "source": "https://origin.test/file.bin",
        "destination": "/tmp/file.bin",
        "proto": "https",
        "state": "pending",
        "queueName": "Default",
        "downloaded": 0,
        "total": 0,
        "futureFlag": {"enabled": true, "levels": [1, 2, 3]}
    });
    let record: TaskRecord = serde_json::from_value(fixture.clone()).unwrap();
    assert_eq!(record.extra["futureFlag"], fixture["futureFlag"]);

    let round = serde_json::to_value(&record).unwrap();
    assert_eq!(
        round["futureFlag"], fixture["futureFlag"],
        "未知字段（含嵌套对象/数组）必须原样写回"
    );
    let schema: Value = serde_json::from_str(TASK_RECORD_CONTRACT).unwrap();
    let mut expected = required_keys(&schema);
    expected.insert("futureFlag".to_owned());
    assert_eq!(
        serialized_keys(&round),
        expected,
        "写回必须同时包含必填字段与被保留的未知字段；未设置的可选字段仍应省略"
    );
}

#[test]
fn sidecar_fields_are_bound_to_contract() {
    let schema: Value = serde_json::from_str(SIDECAR_CONTRACT).expect("契约必须是合法 JSON");
    let actual = serialized_keys(&serde_json::to_value(fully_populated_sidecar()).unwrap());
    assert_eq!(
        actual,
        declared_keys(&schema),
        "Sidecar 的字段集与 sidecar.v1.json 的 properties 不一致"
    );
    assert!(
        required_keys(&schema).is_subset(&actual),
        "契约必填字段在 Sidecar 序列化结果中缺失"
    );
    assert_eq!(
        schema["additionalProperties"],
        Value::Bool(false),
        "sidecar 契约禁止未知字段，读取端必须用 deny_unknown_fields 拒绝"
    );
    assert_eq!(
        schema["properties"]["version"]["const"],
        json!(SIDECAR_VERSION),
        "契约版本号与 Rust 的 SIDECAR_VERSION 不一致"
    );
}

#[test]
fn sidecar_load_accepts_contract_shape_and_rejects_drift() {
    let dir = tempfile::tempdir().unwrap();
    let destination = dir.path().join("payload.bin");
    let path = Sidecar::path_for(&destination);

    // 契约允许的全部 7 个字段都得能读回。
    fs::write(
        &path,
        json!({
            "version": 1,
            "total": 100,
            "etag": "\"v1\"",
            "lastModified": "Thu, 10 Dec 2026 00:00:00 GMT",
            "resumeAttempts": 2,
            "parts": [[0, 10, 99]],
            "completed": null
        })
        .to_string(),
    )
    .unwrap();
    let loaded = Sidecar::load(&destination)
        .unwrap()
        .expect("sidecar 应存在");
    assert_eq!(loaded.sidecar.version, SIDECAR_VERSION);
    assert_eq!(loaded.sidecar.total, 100);
    assert_eq!(loaded.sidecar.etag.as_deref(), Some("\"v1\""));
    assert_eq!(loaded.sidecar.resume_attempts, 2);
    assert_eq!(loaded.sidecar.parts, vec![[0, 10, 99]]);
    assert_eq!(loaded.sidecar.completed, None);
    loaded.sidecar.validate().unwrap();

    // 未知字段必须拒绝（additionalProperties: false）。
    fs::write(
        &path,
        json!({"version": 1, "total": 100, "parts": [], "bogus": 1}).to_string(),
    )
    .unwrap();
    assert!(
        matches!(Sidecar::load(&destination), Err(SidecarError::Json(_))),
        "sidecar 出现未知字段必须拒绝，不能静默忽略"
    );

    // 契约 x-siphon-rules：短行必须丢弃，不能越界访问。
    fs::write(
        &path,
        json!({"version": 1, "total": 100, "parts": [[0, 10, 99], [0, 1]]}).to_string(),
    )
    .unwrap();
    let loaded = Sidecar::load(&destination)
        .unwrap()
        .expect("sidecar 应存在");
    assert_eq!(loaded.dropped_rows, 1);
    assert_eq!(loaded.sidecar.parts, vec![[0, 10, 99]]);
}

#[test]
fn state_machine_projection_is_bound_to_contract() {
    for state in DownloadState::ALL {
        let projected = state.to_mdm().as_str();
        let bound = STATE_MACHINE_CONTRACT.lines().any(|line| {
            line.contains('→')
                && line.split_whitespace().next() == Some(state.as_str())
                && line.contains(projected)
        });
        assert!(
            bound,
            "契约缺少 {} → {} 的投影行",
            state.as_str(),
            projected
        );
    }
    for status in MdmStatus::ALL {
        assert!(
            STATE_MACHINE_CONTRACT.contains(status.as_str()),
            "契约缺少五态状态 {}",
            status.as_str()
        );
    }
    assert!(DownloadState::Completed.is_terminal());
    assert!(DownloadState::Removed.is_terminal());
    assert!(!DownloadState::Paused.is_terminal());
}
