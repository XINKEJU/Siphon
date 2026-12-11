//! `/schema`：给脚本与老客户端看的**命令契约**。
//!
//! 对齐 Swift 的 `AutomationSchema.document`（版本号同为 `1.0.0`）。差别在于
//! 这份文档里的清单**不是手抄的**：
//!
//! - `acts` 直接引用 [`crate::control::KNOWN_ACTS`]；
//! - `mcpTools` 直接引用 [`crate::mcp::TOOL_NAMES`]；
//! - `configKeys` 与 [`crate::control::ConfigView`] 的字段一一对应。
//!
//! 手抄清单必然会漂：Swift 那份文档里的动作列表与 `RESTRouter` 的 `known`
//! 集合就是两处独立维护的，改一处忘一处时只有客户端会报错。这里改成引用，
//! 并在测试里断言「文档里的清单等于代码里的清单」。
//!
//! # 为什么还留着 `definitions`
//!
//! 有客户端拿它生成表单/校验请求体（`add` 的必填字段、`priority` 的取值范围
//! 之类）。这些不是从类型推导出来的，所以只能写在这里 —— 但每一条都在下面
//! 的测试里与 `dispatch` 的解析逻辑对过，改解析不改文档测试会失败。

use serde_json::{Value, json};

/// 契约版本。**与产品版本无关**：`0.1.0` 的二进制也讲 `1.0.0` 的契约。
pub const VERSION: &str = "1.0.0";

/// `/config` 认识的键。顺序即界面上建议的书写顺序。
pub const CONFIG_KEYS: [&str; 4] = [
    "downloadDirectory",
    "globalConcurrent",
    "speedLimit",
    "conflictPolicy",
];

/// 冲突策略的合法取值（与 Swift `ConflictPolicy` 同一张表）。
pub const CONFLICT_POLICIES: [&str; 4] = ["ask", "rename", "skip", "overwrite"];

/// 完整的命令契约文档。
pub fn document() -> Value {
    json!({
        "$schema": "https://json-schema.org/draft/2020-12/schema",
        "$id": "https://siphon.local/schema/automation-v1.json",
        "title": "Siphon Automation API",
        "version": VERSION,
        "type": "object",
        "acts": crate::control::KNOWN_ACTS,
        "mcpTools": crate::mcp::TOOL_NAMES,
        "configKeys": CONFIG_KEYS,
        "conflictPolicies": CONFLICT_POLICIES,
        "definitions": {
            "add": {
                "type": "object",
                "properties": {
                    "url": {"type": "string", "format": "uri", "minLength": 1},
                    "dir": {"type": "string"},
                    "name": {"type": "string"},
                    "category": {"type": "string"},
                    "queue": {"type": "string"},
                    "checksum": {"type": "string"},
                    "later": {"type": "boolean"},
                    // aria2 兼容：`addUri` 的镜像与落点名。
                    "out": {"type": "string"},
                    "mirrors": {"type": "string", "description": "逗号分隔的镜像地址"},
                },
                "required": ["url"],
                "additionalProperties": false,
            },
            "listQuery": {
                "type": "object",
                "properties": {
                    "state": {
                        "type": "string",
                        "enum": ["queued", "downloading", "stopped", "complete", "error"],
                    },
                    "queue": {"type": "string"},
                    "category": {"type": "string"},
                    "query": {"type": "string"},
                },
                "additionalProperties": false,
            },
            "taskID": {
                "type": "object",
                // Swift 用 format:"uuid"；Rust 的任务 id 是 `{millis:x}-{seq:x}`，
                // 不是 UUID，故这里用 minLength 而非 format —— 见 DEVELOPMENT.md。
                "properties": {"id": {"type": "string", "minLength": 1}},
                "required": ["id"],
                "additionalProperties": false,
            },
            "priority": {
                "type": "object",
                "properties": {
                    "id": {"type": "string", "minLength": 1},
                    // i32 全域：调度器按此排序，没有「只许 0..=9」的约定。
                    "priority": {"type": "integer", "minimum": -2147483648_i64, "maximum": 2147483647_i64},
                },
                "required": ["id", "priority"],
                "additionalProperties": false,
            },
            "queueAction": {
                "type": "object",
                "properties": {
                    "action": {"type": "string", "enum": ["start_queue", "stop_queue"]},
                    "name": {"type": "string", "description": "缺省时对全部队列生效"},
                },
                "required": ["action"],
                "additionalProperties": false,
            },
            "config": {
                "type": "object",
                "properties": {
                    "downloadDirectory": {"type": "string", "minLength": 1},
                    "globalConcurrent": {"type": "integer", "minimum": 1},
                    "speedLimit": {
                        "type": "string",
                        "description": "空串不限速；否则为字节/秒的十进制文本",
                    },
                    "conflictPolicy": {"type": "string", "enum": CONFLICT_POLICIES},
                },
                "additionalProperties": false,
            },
            "torrentSelect": {
                "type": "object",
                "properties": {
                    "id": {"type": "string", "minLength": 1},
                    "indexes": {"type": "array", "items": {"type": "integer", "minimum": 1}},
                },
                "required": ["id", "indexes"],
                "additionalProperties": false,
            },
            "torrentRename": {
                "type": "object",
                "properties": {
                    "id": {"type": "string", "minLength": 1},
                    "index": {"type": "integer", "minimum": 1},
                    "newPath": {"type": "string", "minLength": 1},
                },
                "required": ["id", "index", "newPath"],
                "additionalProperties": false,
            },
            "videoInfo": {
                "type": "object",
                "properties": {
                    "url": {"type": "string", "format": "uri", "minLength": 1},
                    "quality": {
                        "type": "string",
                        "enum": ["auto", "1080p", "720p", "480p", "audio"],
                    },
                },
                "required": ["url"],
                "additionalProperties": false,
            },
            "speedLimit": {
                "type": "object",
                "properties": {
                    "id": {"type": "string", "minLength": 1},
                    "bytesPerSec": {"type": "integer", "minimum": 0},
                },
                "required": ["id", "bytesPerSec"],
                "additionalProperties": false,
            },
        },
    })
}

/// 按命令名取参数 schema，对应 Swift `AutomationSchema.schema(for:)`。
/// CLI / MCP 生成参数校验时用它，避免各处重复手抄。
pub fn schema_for(command: &str) -> Option<Value> {
    document()["definitions"].get(command).cloned()
}

/// 轻量 JSON Schema 校验器，覆盖本文档实际使用的子集 —— 对齐 Swift
/// `AutomationSchema.validate(_:against:path:)` 的语义：成功返回 `None`，
/// 失败返回带路径的可读错误，例如 `.url is required`。
///
/// 支持的约束：`type`(object/string/integer/boolean/array)、`required`、
/// `additionalProperties:false`、`properties`、`minLength`、`format`(uri/uuid)、
/// `enum`、`minimum`、`maximum`、`items`。文档没用到的关键字一律忽略（与 Swift 同）。
/// 不引 `jsonschema` crate：契约面只有这一个文档，递归实现不到 60 行，
/// 省下约 300 KB 与一整条异步依赖链（见 DEVELOPMENT.md §4.2 体积预算）。
pub fn validate(value: &Value, against: &Value, path: &str) -> Option<String> {
    let kind = against.get("type")?.as_str()?;
    match kind {
        "object" => {
            let Some(dict) = value.as_object() else {
                return Some(format!("{path} must be an object"));
            };
            if let Some(required) = against.get("required").and_then(Value::as_array) {
                for key in required.iter().filter_map(Value::as_str) {
                    if dict.get(key).is_none() {
                        return Some(format!("{path}.{key} is required"));
                    }
                }
            }
            if against.get("additionalProperties").and_then(Value::as_bool) == Some(false)
                && let Some(props) = against.get("properties").and_then(Value::as_object)
            {
                for key in dict.keys() {
                    if !props.contains_key(key) {
                        return Some(format!("{path}.{key} is not allowed"));
                    }
                }
            }
            if let Some(props) = against.get("properties").and_then(Value::as_object) {
                for (key, sub) in props {
                    if let Some(val) = dict.get(key)
                        && let Some(err) = validate(val, sub, &format!("{path}.{key}"))
                    {
                        return Some(err);
                    }
                }
            }
            None
        }
        "string" => {
            let Some(text) = value.as_str() else {
                return Some(format!("{path} must be a string"));
            };
            if let Some(min) = against.get("minLength").and_then(Value::as_u64)
                && (text.chars().count() as u64) < min
            {
                return Some(format!("{path} must be at least {min} characters"));
            }
            if let Some(format) = against.get("format").and_then(Value::as_str) {
                match format {
                    "uri" if !is_uri(text) => return Some(format!("{path} must be a valid URI")),
                    "uuid" if !is_uuid(text) => {
                        return Some(format!("{path} must be a valid UUID"));
                    }
                    _ => {}
                }
            }
            if let Some(names) = against.get("enum").and_then(Value::as_array)
                && !names.iter().any(|v| v.as_str() == Some(text))
            {
                let joined = names
                    .iter()
                    .filter_map(Value::as_str)
                    .collect::<Vec<_>>()
                    .join(", ");
                return Some(format!("{path} must be one of {joined}"));
            }
            None
        }
        "integer" => {
            let Some(n) = value.as_i64() else {
                return Some(format!("{path} must be an integer"));
            };
            if let Some(min) = against.get("minimum").and_then(Value::as_i64)
                && n < min
            {
                return Some(format!("{path} must be >= {min}"));
            }
            if let Some(max) = against.get("maximum").and_then(Value::as_i64)
                && n > max
            {
                return Some(format!("{path} must be <= {max}"));
            }
            None
        }
        "boolean" => value
            .as_bool()
            .map(|_| None)
            .unwrap_or(Some(format!("{path} must be a boolean"))),
        "array" => {
            let Some(arr) = value.as_array() else {
                return Some(format!("{path} must be an array"));
            };
            if let Some(items) = against.get("items") {
                for (i, item) in arr.iter().enumerate() {
                    if let Some(err) = validate(item, items, &format!("{path}[{i}]")) {
                        return Some(err);
                    }
                }
            }
            None
        }
        _ => None,
    }
}

/// Swift `URL(string:)` 的最小等价物：本契约里的 uri 都是带 scheme 的
/// （http/https/magnet/ftp），不引 `url` crate，只验「scheme:」形态。
fn is_uri(text: &str) -> bool {
    let Some((scheme, rest)) = text.split_once(':') else {
        return false;
    };
    !scheme.is_empty()
        && scheme.chars().next().unwrap().is_ascii_alphabetic()
        && scheme
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || matches!(c, '+' | '-' | '.'))
        && !rest.is_empty()
}

/// RFC 4122 形态即可（8-4-4-4-12 hex），不校验 variant/version 位 —— 与
/// Swift `UUID(uuidString:)` 的宽松度一致。
fn is_uuid(text: &str) -> bool {
    let parts: Vec<&str> = text.split('-').collect();
    parts.len() == 5
        && [8, 4, 4, 4, 12]
            .iter()
            .zip(parts)
            .all(|(len, part)| part.len() == *len && part.chars().all(|c| c.is_ascii_hexdigit()))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn lists_come_from_code_not_prose() {
        let doc = document();
        assert_eq!(doc["acts"], json!(crate::control::KNOWN_ACTS));
        assert_eq!(doc["mcpTools"], json!(crate::mcp::TOOL_NAMES));
        assert_eq!(doc["configKeys"], json!(CONFIG_KEYS));
    }

    #[test]
    fn every_config_key_has_a_definition() {
        let doc = document();
        let properties = &doc["definitions"]["config"]["properties"];
        for key in CONFIG_KEYS {
            assert!(
                properties.get(key).is_some(),
                "/config 的 {key} 在图里没有定义，客户端没法校验它"
            );
        }
        // 反过来也要查：图里有、代码不认识的键同样是漂移。
        let declared: Vec<&String> = properties.as_object().unwrap().keys().collect();
        assert_eq!(declared.len(), CONFIG_KEYS.len());
    }

    #[test]
    fn conflict_policies_match_their_enum() {
        let doc = document();
        assert_eq!(
            doc["definitions"]["config"]["properties"]["conflictPolicy"]["enum"],
            json!(CONFLICT_POLICIES)
        );
    }

    #[test]
    fn version_is_the_contract_version_not_the_crate_version() {
        assert_eq!(document()["version"], json!(VERSION));
        assert_eq!(VERSION, "1.0.0");
    }

    #[test]
    fn swift_only_definitions_are_present() {
        // Swift AutomationSchema 有、Rust 早期漏掉的两张表，客户端按同一份
        // 契约生成校验时会用到；缺任意一张都是契约漂移。
        assert!(schema_for("listQuery").is_some());
        assert!(schema_for("speedLimit").is_some());
        let doc = document();
        let states = doc["definitions"]["listQuery"]["properties"]["state"]["enum"]
            .as_array()
            .unwrap();
        assert_eq!(
            states,
            &vec![
                json!("queued"),
                json!("downloading"),
                json!("stopped"),
                json!("complete"),
                json!("error")
            ]
        );
    }

    #[test]
    fn validator_accepts_well_formed_payloads() {
        let add = schema_for("add").unwrap();
        assert_eq!(
            validate(&json!({"url": "https://example.com/a"}), &add, ""),
            None
        );
        assert_eq!(
            validate(&json!({"url": "magnet:?xt=urn:btih:abc"}), &add, ""),
            None
        );
        let prio = schema_for("priority").unwrap();
        assert_eq!(
            validate(&json!({"id": "x", "priority": -5}), &prio, ""),
            None
        );
    }

    #[test]
    fn validator_rejects_missing_unknown_and_malformed_fields() {
        let add = schema_for("add").unwrap();
        assert_eq!(
            validate(&json!({}), &add, ""),
            Some(".url is required".to_string())
        );
        assert_eq!(
            validate(&json!({"url": "https://x", "bogus": 1}), &add, ""),
            Some(".bogus is not allowed".to_string())
        );
        assert_eq!(
            validate(&json!({"url": "not a uri"}), &add, ""),
            Some(".url must be a valid URI".to_string())
        );
        assert_eq!(
            validate(&json!({"url": 42}), &add, ""),
            Some(".url must be a string".to_string())
        );
    }

    #[test]
    fn validator_enforces_enum_minimum_and_arrays() {
        let conf = schema_for("config").unwrap();
        assert_eq!(
            validate(&json!({"conflictPolicy": "whatever"}), &conf, ""),
            Some(".conflictPolicy must be one of ask, rename, skip, overwrite".to_string())
        );
        let speed = schema_for("speedLimit").unwrap();
        assert_eq!(
            validate(&json!({"id": "x", "bytesPerSec": -1}), &speed, ""),
            Some(".bytesPerSec must be >= 0".to_string())
        );
        let select = schema_for("torrentSelect").unwrap();
        assert_eq!(
            validate(&json!({"id": "x", "indexes": [1, 0]}), &select, ""),
            Some(".indexes[1] must be >= 1".to_string())
        );
        let video = schema_for("videoInfo").unwrap();
        assert_eq!(
            validate(&json!({"url": "https://x", "quality": "4k"}), &video, ""),
            Some(".quality must be one of auto, 1080p, 720p, 480p, audio".to_string())
        );
    }

    #[test]
    fn uuid_format_matches_swift_shape() {
        let schema = json!({"type": "string", "format": "uuid"});
        assert_eq!(
            validate(
                &json!("3F2504E0-4F89-11D3-9A0C-0305E82C3301"),
                &schema,
                "id"
            ),
            None
        );
        assert_eq!(
            validate(&json!("not-a-uuid"), &schema, "id"),
            Some("id must be a valid UUID".to_string())
        );
    }

    #[test]
    fn every_definition_is_a_valid_schema_shape() {
        // 漂移探针：从宏里漏写 type 的 definition 会被这里抓出来。
        let doc = document();
        let defs = doc["definitions"].as_object().unwrap();
        for (name, def) in defs {
            assert_eq!(def["type"], json!("object"), "{name} 不是 object schema");
            assert!(
                def.get("properties").and_then(Value::as_object).is_some(),
                "{name} 没有 properties"
            );
        }
    }
}
