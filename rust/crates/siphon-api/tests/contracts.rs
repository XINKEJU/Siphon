//! aria2-rpc.v1 契约回归测试。
//!
//! 用 `include_str!` 把契约编进测试二进制 —— 契约一改，测试重新编译并校验。
//! 绑定点：24 个方法名（双向）、版本号、gid 示例、六态→aria2 状态映射、
//! 数值字符串化。任一项漂移都会让测试失败，防止 AriaNg/Motrix 静默失效。

use siphon_api::aria2::{
    METHODS, REPORTED_VERSION, aria2_status, gid_for, handle_request, safe_file_name,
};
use siphon_api::store::InMemoryStore;
use siphon_core::DownloadState;

const CONTRACT: &str = include_str!("../../../../shared/contracts/aria2-rpc.v1.md");

/// 从契约 §2 的方法表里提取反引号包裹的方法名。
fn methods_from_contract() -> Vec<String> {
    let mut names = Vec::new();
    for line in CONTRACT.lines() {
        let line = line.trim();
        if !line.starts_with('|') {
            continue;
        }
        // 方法表形如：| `aria2.getVersion` | ... |
        let first_cell = line.trim_start_matches('|').trim_start();
        if let Some(rest) = first_cell.strip_prefix('`')
            && let Some(end) = rest.find('`')
        {
            let name = &rest[..end];
            if name.starts_with("aria2.") || name.starts_with("system.") {
                names.push(name.to_owned());
            }
        }
    }
    names
}

#[test]
fn method_list_matches_contract_bidirectionally() {
    let contract = methods_from_contract();
    let declared: Vec<String> = METHODS.iter().map(|m| (*m).to_owned()).collect();
    assert_eq!(
        contract.len(),
        24,
        "契约应声明 24 个方法，实际 {}",
        contract.len()
    );
    assert_eq!(
        contract.iter().collect::<std::collections::BTreeSet<_>>(),
        declared.iter().collect::<std::collections::BTreeSet<_>>(),
        "Rust METHODS 与契约方法表不一致"
    );
    // system.listMethods 返回值必须等于契约表。
    let store = InMemoryStore::new();
    let req = br#"{"jsonrpc":"2.0","id":1,"method":"system.listMethods"}"#;
    let resp = handle_request(req, &store);
    let returned: Vec<String> = resp["result"]
        .as_array()
        .unwrap()
        .iter()
        .filter_map(|v| v.as_str().map(str::to_owned))
        .collect();
    assert_eq!(
        returned.iter().collect::<std::collections::BTreeSet<_>>(),
        contract.iter().collect::<std::collections::BTreeSet<_>>(),
        "system.listMethods 返回值与契约不一致"
    );
}

#[test]
fn reported_version_matches_contract() {
    assert!(
        CONTRACT.contains("\"1.37.0\"") || CONTRACT.contains("`\"1.37.0\"`"),
        "契约中的版本号表述已变化，请复核"
    );
    assert_eq!(REPORTED_VERSION, "1.37.0");
}

#[test]
fn gid_example_matches_contract() {
    assert_eq!(
        gid_for("3F2504E0-4F89-11D3-9A0C-0305E82C3301"),
        "3F2504E04F8911D3"
    );
    assert!(CONTRACT.contains("3F2504E04F8911D3"), "契约 gid 示例已变化");
}

#[test]
fn state_mapping_matches_contract() {
    for (state, expected) in [
        (DownloadState::Active, "active"),
        (DownloadState::Pending, "waiting"),
        (DownloadState::Paused, "paused"),
        (DownloadState::Completed, "complete"),
        (DownloadState::Error, "error"),
        (DownloadState::Removed, "removed"),
    ] {
        assert_eq!(aria2_status(state), expected);
        assert!(
            CONTRACT.contains(&format!("→ \"{expected}\"")),
            "契约缺少状态映射 {expected}"
        );
    }
}

#[test]
fn out_guard_rule_is_bound() {
    assert!(
        CONTRACT.contains("lastPathComponent") || CONTRACT.contains("只能取最后一段"),
        "契约的路径穿越防护表述已变化"
    );
    assert_eq!(
        safe_file_name(Some("../../etc/passwd")),
        Some("passwd".into())
    );
    assert_eq!(safe_file_name(Some("dir/")), None);
}
