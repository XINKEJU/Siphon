//! aria2 JSON-RPC 2.0 兼容层。
//!
//! 语义严格对齐 `shared/contracts/aria2-rpc.v1.md`（由 `tests/contracts.rs`
//! 用 `include_str!` 绑定）。所有长度/速度字段以**字符串**返回 —— aria2 客户端
//! 硬依赖这一点。所有业务错误走 JSON-RPC `error` 对象，不产生 HTTP 4xx/5xx。

use std::collections::BTreeMap;
use std::path::PathBuf;

use serde_json::{Map, Value, json};
use siphon_core::DownloadState;
use siphon_protocols::uri::Uri;

use crate::store::{AddRequest, GlobalOptions, TaskSnapshot, TaskStore};

/// `aria2.getVersion` 对外报告的版本。**契约的一部分**，客户端据此 gate 功能。
pub const REPORTED_VERSION: &str = "1.37.0";

/// `enabledFeatures` 列表，与 Swift `Aria2CompatRouter` 一致。
pub const ENABLED_FEATURES: [&str; 10] = [
    "Async DNS",
    "BitTorrent",
    "Firefox3 Cookie",
    "GZip",
    "HTTPS",
    "Message Digest",
    "Metalink",
    "XML-RPC",
    "SFTP",
    "WebDAV",
];

/// 契约 §2 的 24 个方法名。`system.listMethods` 必须原样返回本表。
pub const METHODS: [&str; 24] = [
    "aria2.getVersion",
    "aria2.getSessionInfo",
    "aria2.getGlobalStat",
    "aria2.getGlobalOption",
    "aria2.changeGlobalOption",
    "aria2.addUri",
    "aria2.tellStatus",
    "aria2.tellActive",
    "aria2.tellWaiting",
    "aria2.tellStopped",
    "aria2.getFiles",
    "aria2.pause",
    "aria2.forcePause",
    "aria2.unpause",
    "aria2.forceUnpause",
    "aria2.remove",
    "aria2.forceRemove",
    "aria2.pauseAll",
    "aria2.unpauseAll",
    "aria2.purgeDownloadResult",
    "aria2.removeDownloadResult",
    "aria2.saveSession",
    "system.listMethods",
    "system.multicall",
];

/// JSON-RPC 错误码（契约 §6）。
pub const CODE_INVALID_PARAMS: i64 = -32602;
pub const CODE_BUSINESS: i64 = -1;

// ---------------------------------------------------------------- 纯映射

/// 从任务 UUID 派生 aria2 gid：去连字符、取前 16 位、大写（契约 §5）。
pub fn gid_for(id: &str) -> String {
    let hex: String = id.chars().filter(|c| *c != '-').collect();
    hex.chars().take(16).collect::<String>().to_uppercase()
}

/// 按 gid 在 store 里反查任务（无状态，无需会话表）。
pub fn task_id_for_gid<S: TaskStore>(gid: &str, store: &S) -> Option<String> {
    let wanted = gid.to_uppercase();
    store
        .list()
        .into_iter()
        .find(|t| gid_for(&t.id) == wanted)
        .map(|t| t.id)
}

/// `out` 路径穿越防护：只取最后一段，拒绝空 / `.` / `..` / 尾斜杠（契约 §4.1）。
pub fn safe_file_name(out: Option<&str>) -> Option<String> {
    let out = out?;
    if out.is_empty() || out.ends_with('/') || out.ends_with('\\') {
        return None;
    }
    let name = out.rsplit(['/', '\\']).next().unwrap_or("");
    if name.is_empty() || name == "." || name == ".." {
        return None;
    }
    Some(name.to_owned())
}

/// 解析 aria2 `header` 选项：`["Name: value", ...]` + referer + user-agent（契约 §4）。
pub fn header_options(options: &Map<String, Value>) -> BTreeMap<String, String> {
    let mut result = BTreeMap::new();
    if let Some(headers) = options.get("header").and_then(Value::as_array) {
        for line in headers.iter().filter_map(Value::as_str) {
            let Some(colon) = line.find(':') else {
                continue;
            };
            let name = line[..colon].trim();
            let value = line[colon + 1..].trim();
            if name.is_empty() {
                continue;
            }
            result.insert(name.to_owned(), value.to_owned());
        }
    }
    for (key, target) in [("referer", "Referer"), ("user-agent", "User-Agent")] {
        if let Some(value) = options.get(key).and_then(Value::as_str)
            && !value.is_empty()
        {
            result.insert(target.to_owned(), value.to_owned());
        }
    }
    result
}

/// `~` 展开（契约 §4：`dir` 须展开）。仅处理行首 `~` / `~/`。
pub fn expand_tilde(path: &str) -> PathBuf {
    if path == "~" {
        return std::env::var_os("HOME")
            .map(PathBuf::from)
            .unwrap_or_else(|| PathBuf::from("~"));
    }
    if let Some(rest) = path.strip_prefix("~/")
        && let Some(home) = std::env::var_os("HOME")
    {
        return PathBuf::from(home).join(rest);
    }
    PathBuf::from(path)
}

/// 状态映射：`DownloadState` → aria2 `status`（契约 §3.3，与五态投影不同）。
pub fn aria2_status(state: DownloadState) -> &'static str {
    match state {
        DownloadState::Active => "active",
        DownloadState::Pending => "waiting",
        DownloadState::Paused => "paused",
        DownloadState::Completed => "complete",
        DownloadState::Error => "error",
        DownloadState::Removed => "removed",
    }
}

// ---------------------------------------------------------------- payload

fn status_payload(task: &TaskSnapshot) -> Map<String, Value> {
    let p = &task.progress;
    let mut m = Map::new();
    let s = |v: i64| Value::String(v.to_string());
    m.insert("gid".into(), Value::String(gid_for(&task.id)));
    m.insert(
        "status".into(),
        Value::String(aria2_status(task.state).into()),
    );
    m.insert("totalLength".into(), s(p.total_bytes));
    m.insert("completedLength".into(), s(p.downloaded_bytes));
    m.insert("downloadSpeed".into(), s(p.speed_bytes_per_sec));
    m.insert("uploadLength".into(), s(p.uploaded_bytes.unwrap_or(0)));
    m.insert(
        "uploadSpeed".into(),
        s(p.upload_speed_bytes_per_sec.unwrap_or(0)),
    );
    m.insert(
        "connections".into(),
        Value::String(p.connected_peers.to_string()),
    );
    m.insert(
        "numSeeders".into(),
        Value::String(p.connected_peers.to_string()),
    );
    m.insert(
        "seeder".into(),
        Value::String(
            if p.upload_speed_bytes_per_sec.is_some() {
                "true"
            } else {
                "false"
            }
            .into(),
        ),
    );
    m.insert(
        "dir".into(),
        Value::String(task.parent_dir().to_string_lossy().into_owned()),
    );
    m.insert(
        "files".into(),
        Value::Array(vec![Value::Object(files_payload(task))]),
    );
    if let Some(error) = &task.error {
        m.insert("errorCode".into(), Value::String("1".into()));
        m.insert("errorMessage".into(), Value::String(error.clone()));
    }
    m
}

fn files_payload(task: &TaskSnapshot) -> Map<String, Value> {
    let p = &task.progress;
    let mut m = Map::new();
    m.insert("index".into(), Value::String("1".into()));
    m.insert(
        "path".into(),
        Value::String(task.destination.to_string_lossy().into_owned()),
    );
    m.insert("length".into(), Value::String(p.total_bytes.to_string()));
    m.insert(
        "completedLength".into(),
        Value::String(p.downloaded_bytes.to_string()),
    );
    m.insert("selected".into(), Value::String("true".into()));
    m
}

/// `keys` 参数非空时只保留指定字段（契约 §3.1）。
fn reduce(payload: Map<String, Value>, keys: Option<&[String]>) -> Value {
    match keys {
        None | Some([]) => Value::Object(payload),
        Some(keys) => Value::Object(
            payload
                .into_iter()
                .filter(|(k, _)| keys.contains(k))
                .collect(),
        ),
    }
}

fn global_stat<S: TaskStore>(store: &S) -> Value {
    let tasks = store.list();
    let active: Vec<_> = tasks
        .iter()
        .filter(|t| t.state == DownloadState::Active)
        .collect();
    let waiting = tasks
        .iter()
        .filter(|t| matches!(t.state, DownloadState::Pending | DownloadState::Paused))
        .count();
    let stopped = tasks
        .iter()
        .filter(|t| matches!(t.state, DownloadState::Completed | DownloadState::Error))
        .count();
    let download_speed: i64 = active.iter().map(|t| t.progress.speed_bytes_per_sec).sum();
    let upload_speed: i64 = active
        .iter()
        .map(|t| t.progress.upload_speed_bytes_per_sec.unwrap_or(0))
        .sum();
    json!({
        "downloadSpeed": download_speed.to_string(),
        "uploadSpeed": upload_speed.to_string(),
        "numActive": active.len().to_string(),
        "numWaiting": waiting.to_string(),
        "numStopped": stopped.to_string(),
        "numStoppedTotal": stopped.to_string(),
    })
}

fn global_option(options: &GlobalOptions) -> Value {
    json!({
        "max-overall-download-limit": options.max_overall_download_limit,
        "dir": options.dir.to_string_lossy(),
        "max-concurrent-downloads": options.max_concurrent_downloads.to_string(),
    })
}

// ---------------------------------------------------------------- 分发

/// 单个方法的结果：成功值或 (code, message)。
type DispatchResult = Result<Value, (i64, String)>;

fn dispatch<S: TaskStore>(method: &str, params: &[Value], store: &S) -> DispatchResult {
    let fail = |code, msg: String| Err((code, msg));
    let ok_str = |s: &str| Ok(Value::String(s.into()));

    match method {
        "aria2.getVersion" => Ok(json!({
            "version": REPORTED_VERSION,
            "enabledFeatures": ENABLED_FEATURES,
        })),
        "aria2.getSessionInfo" => Ok(json!({ "sessionId": uuid::Uuid::new_v4().to_string() })),
        "system.listMethods" => Ok(Value::Array(
            METHODS.iter().map(|m| Value::String((*m).into())).collect(),
        )),
        "aria2.getGlobalStat" => Ok(global_stat(store)),
        "aria2.getGlobalOption" => Ok(global_option(&store.global_options())),
        "aria2.changeGlobalOption" => {
            let Some(options) = params.first().and_then(Value::as_object) else {
                return fail(CODE_INVALID_PARAMS, "params must be an object".into());
            };
            if let Some(limit) = options
                .get("max-overall-download-limit")
                .and_then(Value::as_str)
            {
                store
                    .set_speed_limit(limit)
                    .map_err(|e| (CODE_BUSINESS, e.0))?;
            }
            ok_str("OK")
        }
        "aria2.addUri" => {
            let Some(uris) = params.first().and_then(Value::as_array) else {
                return fail(
                    CODE_INVALID_PARAMS,
                    "first param must be an array of URIs".into(),
                );
            };
            let Some(first) = uris
                .first()
                .and_then(Value::as_str)
                .filter(|s| !s.is_empty())
            else {
                return fail(
                    CODE_INVALID_PARAMS,
                    "first param must be a non-empty array of URIs".into(),
                );
            };
            let options = params.get(1).and_then(Value::as_object);
            let (headers, directory, name, mirrors) = if let Some(o) = options {
                (
                    header_options(o),
                    o.get("dir")
                        .and_then(Value::as_str)
                        .filter(|s| !s.is_empty())
                        .map(expand_tilde),
                    safe_file_name(o.get("out").and_then(Value::as_str)),
                    uris.iter()
                        .skip(1)
                        .filter_map(Value::as_str)
                        .map(str::to_owned)
                        .collect(),
                )
            } else {
                (BTreeMap::new(), None, None, Vec::new())
            };
            // 主源走 URI 解析校验（归一化由 siphon-protocols 承接）。
            let normalized = Uri::parse_opt(first)
                .map(|u| u.to_string())
                .unwrap_or_else(|| first.to_owned());
            let req = AddRequest {
                url: normalized,
                name,
                headers,
                mirrors,
                directory,
            };
            let added = store.add(req).map_err(|e| (CODE_BUSINESS, e.0))?;
            Ok(Value::String(gid_for(&added.id)))
        }
        "aria2.tellStatus" => {
            let Some(gid) = params.first().and_then(Value::as_str) else {
                return fail(CODE_INVALID_PARAMS, "gid is required".into());
            };
            let Some(id) = task_id_for_gid(gid, store) else {
                return fail(CODE_BUSINESS, format!("GID {gid} is not found"));
            };
            let task = store
                .get(&id)
                .ok_or_else(|| (CODE_BUSINESS, format!("GID {gid} is not found")))?;
            let keys = parse_keys(params.get(1));
            Ok(reduce(status_payload(&task), keys.as_deref()))
        }
        "aria2.tellActive" | "aria2.tellWaiting" | "aria2.tellStopped" => {
            let (offset, count, keys): (usize, usize, Option<Vec<String>>) = match method {
                "aria2.tellActive" => (0, usize::MAX, parse_keys(params.first())),
                _ => {
                    let offset =
                        params.first().and_then(Value::as_i64).unwrap_or(0).max(0) as usize;
                    let count =
                        params.get(1).and_then(Value::as_i64).unwrap_or(1000).max(0) as usize;
                    let keys = parse_keys(params.get(2));
                    (offset, count, keys)
                }
            };
            let wanted = |state: DownloadState| match method {
                "aria2.tellActive" => state == DownloadState::Active,
                "aria2.tellWaiting" => {
                    matches!(state, DownloadState::Pending | DownloadState::Paused)
                }
                _ => matches!(state, DownloadState::Completed | DownloadState::Error),
            };
            let list: Vec<_> = store
                .list()
                .into_iter()
                .filter(|t| wanted(t.state))
                .skip(offset)
                .take(count)
                .map(|t| reduce(status_payload(&t), keys.as_deref()))
                .collect();
            Ok(Value::Array(list))
        }
        "aria2.getFiles" => {
            let Some(gid) = params.first().and_then(Value::as_str) else {
                return fail(CODE_INVALID_PARAMS, "gid is required".into());
            };
            let Some(id) = task_id_for_gid(gid, store) else {
                return fail(CODE_BUSINESS, format!("GID {gid} is not found"));
            };
            let task = store
                .get(&id)
                .ok_or_else(|| (CODE_BUSINESS, format!("GID {gid} is not found")))?;
            Ok(Value::Array(vec![Value::Object(files_payload(&task))]))
        }
        "aria2.pause" | "aria2.forcePause" | "aria2.unpause" | "aria2.forceUnpause" => {
            let Some(gid) = params.first().and_then(Value::as_str) else {
                return fail(CODE_INVALID_PARAMS, "gid is required".into());
            };
            let Some(id) = task_id_for_gid(gid, store) else {
                return fail(CODE_BUSINESS, format!("GID {gid} is not found"));
            };
            let result = if method.contains("npause") {
                store.resume(&id)
            } else {
                store.pause(&id)
            };
            result.map_err(|e| (CODE_BUSINESS, e.0))?;
            Ok(Value::String(gid.into()))
        }
        "aria2.remove" | "aria2.forceRemove" => {
            let Some(gid) = params.first().and_then(Value::as_str) else {
                return fail(CODE_INVALID_PARAMS, "gid is required".into());
            };
            let Some(id) = task_id_for_gid(gid, store) else {
                return fail(CODE_BUSINESS, format!("GID {gid} is not found"));
            };
            store.remove(&id).map_err(|e| (CODE_BUSINESS, e.0))?;
            Ok(Value::String(gid.into()))
        }
        "aria2.pauseAll" => {
            store.pause_all().map_err(|e| (CODE_BUSINESS, e.0))?;
            ok_str("OK")
        }
        "aria2.unpauseAll" => {
            store.resume_all().map_err(|e| (CODE_BUSINESS, e.0))?;
            ok_str("OK")
        }
        "aria2.purgeDownloadResult" => {
            store.remove_completed().map_err(|e| (CODE_BUSINESS, e.0))?;
            ok_str("OK")
        }
        "aria2.removeDownloadResult" => {
            let Some(gid) = params.first().and_then(Value::as_str) else {
                return fail(CODE_INVALID_PARAMS, "gid is required".into());
            };
            if let Some(id) = task_id_for_gid(gid, store) {
                store.remove(&id).map_err(|e| (CODE_BUSINESS, e.0))?;
            }
            ok_str("OK")
        }
        "aria2.saveSession" => {
            store.save().map_err(|e| (CODE_BUSINESS, e.0))?;
            ok_str("OK")
        }
        // system.multicall 在协议层单独处理，不应到达这里。
        "system.multicall" => fail(
            CODE_INVALID_PARAMS,
            "multicall must be handled by protocol layer".into(),
        ),
        _ => fail(
            -32601,
            format!("method {method} is not supported by Siphon"),
        ),
    }
}

fn parse_keys(value: Option<&Value>) -> Option<Vec<String>> {
    value.and_then(Value::as_array).map(|a| {
        a.iter()
            .filter_map(Value::as_str)
            .map(str::to_owned)
            .collect()
    })
}

// ---------------------------------------------------------------- 协议层

/// 处理一个 JSON-RPC 2.0 请求体，返回响应体（始终 HTTP 200）。
pub fn handle_request<S: TaskStore>(body: &[u8], store: &S) -> Value {
    let request: Value = match serde_json::from_slice(body) {
        Ok(v) => v,
        Err(_) => return error_response(Value::Null, -32600, "invalid request"),
    };
    let id = request.get("id").cloned().unwrap_or(Value::Null);
    let Some(method) = request.get("method").and_then(Value::as_str) else {
        return error_response(id, -32600, "invalid request");
    };
    let mut params: Vec<Value> = request
        .get("params")
        .and_then(Value::as_array)
        .cloned()
        .unwrap_or_default();
    // AriaNg 惯例：token 放首个参数，HTTP 层已鉴权，这里接受并丢弃。
    if let Some(first) = params.first().and_then(Value::as_str)
        && first.starts_with("token:")
    {
        params.remove(0);
    }

    if method == "system.multicall" {
        let calls = params
            .first()
            .and_then(Value::as_array)
            .cloned()
            .unwrap_or_default();
        let results: Vec<Value> = calls
            .iter()
            .map(|call| {
                let Some(name) = call.get("methodName").and_then(Value::as_str) else {
                    return Value::Array(vec![
                        json!({"code": -32600, "message": "invalid request"}),
                    ]);
                };
                let sub: Vec<Value> = call
                    .get("params")
                    .and_then(Value::as_array)
                    .cloned()
                    .unwrap_or_default();
                match dispatch(name, &sub, store) {
                    Ok(value) => Value::Array(vec![value]),
                    Err((code, message)) => json!({"code": code, "message": message}),
                }
            })
            .collect();
        return success_response(id, Value::Array(results));
    }

    match dispatch(method, &params, store) {
        Ok(value) => success_response(id, value),
        Err((code, message)) => error_response(id, code, &message),
    }
}

fn success_response(id: Value, result: Value) -> Value {
    json!({ "jsonrpc": "2.0", "id": id, "result": result })
}

fn error_response(id: Value, code: i64, message: &str) -> Value {
    json!({ "jsonrpc": "2.0", "id": id, "error": {"code": code, "message": message} })
}

/// 便捷方法：把响应序列化为字节。
pub fn encode_response(value: &Value) -> Vec<u8> {
    serde_json::to_vec(value).unwrap_or_else(|_| {
        br#"{"jsonrpc":"2.0","error":{"code":-32603,"message":"encode failed"}}"#.to_vec()
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use siphon_core::DownloadProgress;

    #[test]
    fn gid_mapping_is_stateless_and_matches_contract_example() {
        assert_eq!(
            gid_for("3F2504E0-4F89-11D3-9A0C-0305E82C3301"),
            "3F2504E04F8911D3"
        );
        // 小写输入亦得到大写 gid。
        assert_eq!(
            gid_for("3f2504e04f8911d39a0c0305e82c3301"),
            "3F2504E04F8911D3"
        );
    }

    #[test]
    fn out_rejects_path_traversal() {
        assert_eq!(safe_file_name(Some("f.bin")), Some("f.bin".into()));
        assert_eq!(
            safe_file_name(Some("../../etc/passwd")),
            Some("passwd".into())
        );
        assert_eq!(safe_file_name(Some("a/b/f.bin")), Some("f.bin".into()));
        assert_eq!(safe_file_name(Some("dir/")), None);
        assert_eq!(safe_file_name(Some("..")), None);
        assert_eq!(safe_file_name(Some(".")), None);
        assert_eq!(safe_file_name(None), None);
    }

    #[test]
    fn header_options_parse_and_trim() {
        let options = json!({
            "header": ["X-Test:  value ", "BadLine", " : empty-name"],
            "referer": "https://ref.example",
            "user-agent": "UA/1.0"
        });
        let m = options.as_object().unwrap();
        let headers = header_options(m);
        assert_eq!(headers.get("X-Test").map(String::as_str), Some("value"));
        assert_eq!(
            headers.get("Referer").map(String::as_str),
            Some("https://ref.example")
        );
        assert_eq!(
            headers.get("User-Agent").map(String::as_str),
            Some("UA/1.0")
        );
        assert!(!headers.contains_key(""));
    }

    #[test]
    fn status_mapping_differs_from_mdm() {
        assert_eq!(aria2_status(DownloadState::Pending), "waiting");
        assert_eq!(aria2_status(DownloadState::Completed), "complete");
        assert_eq!(aria2_status(DownloadState::Removed), "removed");
    }

    fn sample_store() -> crate::store::InMemoryStore {
        let store = crate::store::InMemoryStore::new();
        store.insert(TaskSnapshot {
            id: "AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE".into(),
            state: DownloadState::Active,
            source: "https://example.com/f.bin".into(),
            destination: PathBuf::from("/dl/f.bin"),
            progress: DownloadProgress {
                downloaded_bytes: 50,
                total_bytes: 100,
                speed_bytes_per_sec: 25,
                connected_peers: 3,
                uploaded_bytes: Some(7),
                upload_speed_bytes_per_sec: Some(2),
            },
            error: None,
            origin: None,
        });
        store
    }

    #[test]
    fn tell_status_returns_string_fields() {
        let store = sample_store();
        let gid = gid_for("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE");
        let req = json!({"jsonrpc":"2.0","id":1,"method":"aria2.tellStatus","params":[gid]});
        let resp = handle_request(serde_json::to_vec(&req).unwrap().as_slice(), &store);
        let status = &resp["result"];
        assert_eq!(status["gid"], gid);
        assert_eq!(status["totalLength"], "100");
        assert_eq!(status["completedLength"], "50");
        assert_eq!(status["downloadSpeed"], "25");
        assert_eq!(status["connections"], "3");
        assert_eq!(status["seeder"], "true");
    }

    #[test]
    fn unknown_gid_returns_business_error() {
        let store = sample_store();
        let req = json!({"jsonrpc":"2.0","id":9,"method":"aria2.tellStatus","params":["DEADBEEF"]});
        let resp = handle_request(serde_json::to_vec(&req).unwrap().as_slice(), &store);
        assert_eq!(resp["error"]["code"], CODE_BUSINESS);
        assert!(resp["id"] == 9);
    }

    #[test]
    fn add_uri_and_pause_roundtrip() {
        let store = sample_store();
        let add = json!({
            "jsonrpc":"2.0","id":1,"method":"aria2.addUri",
            "params":[["https://example.com/new.bin"], {"out":"../evil.bin"}]
        });
        let resp = handle_request(serde_json::to_vec(&add).unwrap().as_slice(), &store);
        let gid = resp["result"].as_str().unwrap().to_owned();
        assert_eq!(gid.len(), 16);
        let paused = json!({"jsonrpc":"2.0","id":2,"method":"aria2.pause","params":[gid.clone()]});
        let resp2 = handle_request(serde_json::to_vec(&paused).unwrap().as_slice(), &store);
        assert_eq!(resp2["result"], gid);
        let task = store
            .list()
            .into_iter()
            .find(|t| gid_for(&t.id) == gid)
            .unwrap();
        assert_eq!(task.state, DownloadState::Paused);
        // out 防护：文件名只取末段，不会走出目录。
        assert_eq!(task.destination.file_name().unwrap(), "evil.bin");
    }

    #[test]
    fn multicall_wraps_results_and_errors() {
        let store = sample_store();
        let req = json!({
            "jsonrpc":"2.0","id":1,"method":"system.multicall",
            "params":[[
                {"methodName":"aria2.getVersion","params":[]},
                {"methodName":"aria2.tellStatus","params":["DEADBEEF"]}
            ]]
        });
        let resp = handle_request(serde_json::to_vec(&req).unwrap().as_slice(), &store);
        let results = resp["result"].as_array().unwrap();
        assert_eq!(results[0][0]["version"], REPORTED_VERSION);
        assert_eq!(results[1]["code"], CODE_BUSINESS);
    }

    #[test]
    fn token_param_is_dropped() {
        let store = sample_store();
        let req = json!({
            "jsonrpc":"2.0","id":1,"method":"aria2.getVersion",
            "params":["token:secret"]
        });
        let resp = handle_request(serde_json::to_vec(&req).unwrap().as_slice(), &store);
        assert_eq!(resp["result"]["version"], REPORTED_VERSION);
    }
}
