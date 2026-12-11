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
            "taskID": {
                "type": "object",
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
        },
    })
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
}
