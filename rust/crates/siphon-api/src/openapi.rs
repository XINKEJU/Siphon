//! 控制面的 OpenAPI 3 自描述文档。
//!
//! 对齐 Swift `OpenAPIDocument.swift`：`GET /openapi.json` 返回的路径表必须与
//! [`crate::control::dispatch`] 实际接的路径一致。这里不写复杂的 schema 引用，
//! 只保证「路径、方法、一句话说明」齐全 —— 生成客户端与联调排错够用，又不
//! 会因为模型演进频繁漂移。

use serde_json::{Value, json};

use crate::schema::VERSION;

/// 文档里声明的全部路径。
pub const PATHS: [&str; 29] = [
    "/ping",
    "/openapi.json",
    "/schema",
    "/rules",
    "/extension-seen",
    "/act",
    "/add",
    "/browser/add",
    "/browser/video",
    "/recent",
    "/tasks",
    "/tasks/{id}",
    "/pause",
    "/resume",
    "/remove",
    "/pause-all",
    "/resume-all",
    "/remove-completed",
    "/config",
    "/queues",
    "/queue",
    "/priority",
    "/torrents",
    "/torrents/{id}",
    "/torrent/select",
    "/torrent/rename",
    "/torrent/recheck",
    "/video/info",
    "/jsonrpc",
];

fn okay() -> Value {
    json!({"200": {"description": "JSON 应答"}})
}

fn get(summary: &str) -> Value {
    json!({"summary": summary, "responses": okay()})
}

fn post(summary: &str) -> Value {
    json!({
        "summary": summary,
        "requestBody": {
            "required": true,
            "content": {"application/json": {"schema": {"type": "object"}}},
        },
        "responses": okay(),
    })
}

/// 生成 OpenAPI 文档。
pub fn document() -> Value {
    json!({
        "openapi": "3.0.3",
        "info": {
            "title": "Siphon Control API",
            "version": VERSION,
            "description": "Siphon 回环控制面。除 /ping 外都需要 Bearer 令牌；\
                            与 aria2 JSON-RPC 共用同一个端口。REST POST 可带 \
                            Idempotency-Key 头做幂等重放（同 key 异请求体回 409 \
                            idempotency_conflict），详见 \
                            ../../shared/contracts/automation-contract.v1.md。",
        },
        "servers": [{"url": "http://127.0.0.1:18801"}],
        "paths": {
            "/ping": {"get": get("服务探针（免鉴权）")},
            "/openapi.json": {"get": get("本文件")},
            "/schema": {"get": get("自动化契约：动作、配置项、MCP 工具")},
            "/rules": {
                "get": get("浏览器接管规则与能力位"),
                "post": post("带 hello 的浏览器接管规则（记录扩展连接）"),
            },
            "/extension-seen": {"post": post("记录一次扩展连接并回可读摘要")},
            "/act": {"post": post("执行动作（pause/resume/remove/队列）")},
            "/add": {"post": post("按 URL 新建任务")},
            "/browser/add": {"post": post("浏览器交接下载（同步返回真实结果）")},
            "/browser/video": {"post": post("浏览器交接视频（yt-dlp 解析）")},
            "/recent": {"get": get("最近任务（不含本地路径）")},
            "/tasks": {"get": get("任务列表")},
            "/tasks/{id}": {"get": get("单条任务（含落点）")},
            "/pause": {"post": post("暂停单个任务")},
            "/resume": {"post": post("继续单个任务")},
            "/remove": {"post": post("移除任务并删除文件")},
            "/pause-all": {"post": post("暂停全部可暂停任务")},
            "/resume-all": {"post": post("继续全部已暂停任务")},
            "/remove-completed": {"post": post("移除全部已完成任务")},
            "/config": {
                "get": get("读取配置"),
                "post": post("写入配置"),
            },
            "/queues": {"get": get("全局并发与队列表")},
            "/queue": {"post": post("启动/停止队列")},
            "/priority": {"post": post("修改任务优先级")},
            "/torrents": {"get": get("BT 任务列表")},
            "/torrents/{id}": {"get": get("单个种子详情")},
            "/torrent/select": {"post": post("选择种子内的文件")},
            "/torrent/rename": {"post": post("重命名种子内的文件")},
            "/torrent/recheck": {"post": post("强制重校验")},
            "/video/info": {"post": post("解析页面上的媒体变体")},
            "/jsonrpc": {"post": post("aria2 JSON-RPC 兼容层")},
        },
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn every_declared_path_is_documented() {
        let doc = document();
        let paths = doc["paths"].as_object().unwrap();
        assert_eq!(paths.len(), PATHS.len());
        for path in PATHS {
            assert!(paths.contains_key(path), "缺少 {path}");
        }
    }

    #[test]
    fn document_reports_the_contract_version() {
        let doc = document();
        assert_eq!(doc["info"]["version"], json!(VERSION));
        assert_eq!(doc["openapi"], json!("3.0.3"));
    }
}
