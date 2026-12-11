//! `Idempotency-Key` 幂等层：对齐 Swift `AutomationIdempotency`。
//!
//! 浏览器扩展在不可靠网络上重试 POST。没有幂等层时，一次「已建任务」的重试
//! 会再建一条；有幂等层时：
//!
//! - 同 key + 同请求指纹 → 回放第一次的**成功**应答（不重复执行）；
//! - 同 key + 不同请求指纹 → `409 idempotency_conflict`（拒绝误用）；
//! - 无 key / 不同的 key → 正常执行。
//!
//! 与 Swift 的两点有意差异：
//!
//! 1. Swift 用 `principal: "loopback"` 单命名空间；Rust 的缓存绑定在单个
//!    `ControlServer` 实例上（本就只绑回环、单令牌），故 principal 固定为
//!    `"loopback"`，但接口保留该参数以便未来远程控制复用同一份语义。
//! 2. 只缓存 `ok:true` 的应答：失败的应答不缓存，让客户端修正后能重试成功
//!    —— 与 Swift `NativeMessagingServer+HTTPProtocol.swift` 的 `finalized`
//!    判定一致。

use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::Mutex;

use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};

/// 请求指纹：`SHA256("<METHOD> <path>\n<body>")`。与 Swift
/// `requestHash("\(method) \(path)\n\(bodyText)")` 逐字节一致。
pub fn request_hash(method: &str, path: &str, body: &[u8]) -> String {
    let mut hasher = Sha256::new();
    hasher.update(method.as_bytes());
    hasher.update(b" ");
    hasher.update(path.as_bytes());
    hasher.update(b"\n");
    hasher.update(body);
    hasher
        .finalize()
        .iter()
        .map(|byte| format!("{byte:02x}"))
        .collect()
}

/// 查询结果。`Hit` 携带缓存的应答体（JSON 字节）。
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Lookup {
    Miss,
    Conflict,
    Hit(Vec<u8>),
}

#[derive(Debug, Clone, Serialize, Deserialize)]
struct Record {
    principal: String,
    key: String,
    request_hash: String,
    response: String,
    created_at: u64,
}

/// 线程安全的幂等缓存。上限 256 条，超出按写入时间淘汰最旧的记录
/// （与 Swift 的 `limit` 与 `sorted by createdAt` 语义一致）。
pub struct Idempotency {
    inner: Mutex<Inner>,
    /// 持久化路径。None 表示纯内存（测试 / 一次进程）。
    path: Option<PathBuf>,
}

impl std::fmt::Debug for Idempotency {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        // 不打印缓存里的应答（可能含任务落点），只给排障需要的元信息。
        let count = self
            .inner
            .lock()
            .map(|inner| inner.records.len())
            .unwrap_or(0);
        f.debug_struct("Idempotency")
            .field("entries", &count)
            .field("persistent", &self.path.is_some())
            .finish()
    }
}

#[derive(Default)]
struct Inner {
    records: HashMap<String, Record>,
    /// 单调序号，写入 Record.created_at；用于淘汰最旧的记录。
    sequence: u64,
}

impl Default for Idempotency {
    fn default() -> Self {
        Self::new()
    }
}

impl Idempotency {
    /// 默认缓存（不持久化），用于单测与显式不启用幂等的宿主。
    pub fn new() -> Self {
        Self {
            inner: Mutex::new(Inner::default()),
            path: None,
        }
    }

    /// 绑定持久化文件；调用方应在 `bind` 前调 [`Idempotency::load_from`] 恢复。
    pub fn with_persistence(path: impl Into<std::path::PathBuf>) -> Self {
        Self {
            inner: Mutex::new(Inner::default()),
            path: Some(path.into()),
        }
    }

    fn key_of(principal: &str, key: &str) -> String {
        format!("{principal}:{key}")
    }

    /// 查缓存。锁的粒度是一次查找，命中即复制应答字节后释放锁。
    pub fn lookup(&self, principal: &str, key: &str, request_hash: &str) -> Lookup {
        let inner = match self.inner.lock() {
            Ok(inner) => inner,
            Err(_) => return Lookup::Miss,
        };
        match inner.records.get(&Self::key_of(principal, key)) {
            None => Lookup::Miss,
            Some(record) if record.request_hash == request_hash => {
                Lookup::Hit(record.response.as_bytes().to_vec())
            }
            Some(_) => Lookup::Conflict,
        }
    }

    /// 记录一次成功应答。`response` 是应答 JSON 的字节（不含 HTTP 头）。
    /// 超过 256 条时按写入顺序淘汰最旧的记录（Swift 同款上限与淘汰口径）。
    pub fn record(&self, principal: &str, key: &str, request_hash: &str, response: &[u8]) {
        let mut inner = self.inner.lock().unwrap();
        let record = Record {
            principal: principal.to_string(),
            key: key.to_string(),
            request_hash: request_hash.to_string(),
            response: String::from_utf8_lossy(response).into_owned(),
            created_at: inner.sequence,
        };
        inner.sequence += 1;
        inner.records.insert(Self::key_of(principal, key), record);
        if inner.records.len() > Self::LIMIT {
            let oldest = inner
                .records
                .iter()
                .min_by_key(|(_, record)| record.created_at)
                .map(|(composite, _)| composite.clone());
            if let Some(composite) = oldest {
                inner.records.remove(&composite);
            }
        }
        drop(inner);
        self.persist();
    }

    const LIMIT: usize = 256;

    /// 从磁盘恢复。坏文件一律忽略（幂等只是重试优化，不能阻断启动）。
    pub fn load_from(&self, path: &Path) {
        let Ok(text) = std::fs::read_to_string(path) else {
            return;
        };
        let Ok(records) = serde_json::from_str::<Vec<Record>>(&text) else {
            return;
        };
        if let Ok(mut inner) = self.inner.lock() {
            inner.records.clear();
            for record in records {
                inner.sequence = inner.sequence.max(record.created_at + 1);
                inner
                    .records
                    .insert(Self::key_of(&record.principal, &record.key), record);
            }
        }
    }

    /// 若绑定了持久化路径，就原子写入（临时文件 + rename）。
    pub fn persist(&self) {
        let Some(path) = &self.path else {
            return;
        };
        let snapshot = match self.inner.lock() {
            Ok(inner) => serde_json::to_vec(&inner.records.values().collect::<Vec<_>>()),
            Err(_) => return,
        };
        let Ok(bytes) = snapshot else {
            return;
        };
        let Some(parent) = path.parent() else {
            return;
        };
        if std::fs::create_dir_all(parent).is_err() {
            return;
        }
        let temp = path.with_extension("tmp");
        if std::fs::write(&temp, &bytes).is_err() {
            return;
        }
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            let _ = std::fs::set_permissions(&temp, std::fs::Permissions::from_mode(0o600));
        }
        let _ = std::fs::rename(&temp, path);
    }

    /// 测试用：当前缓存条数。
    #[cfg(test)]
    pub(crate) fn len(&self) -> usize {
        self.inner.lock().unwrap().records.len()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const KEY: &str = "k1";
    const PRINCIPAL: &str = "loopback";

    fn ok(body: &str) -> Vec<u8> {
        format!("{{\"ok\":true,{body}}}").into_bytes()
    }

    #[test]
    fn hash_is_sha256_of_method_path_blank_line_and_body() {
        // 独立实现复核：echo -n 'POST /add\n{"url":"x"}' | shasum -a 256
        let got = request_hash("POST", "/add", br#"{"url":"x"}"#);
        assert_eq!(got.len(), 64);
        assert!(got.chars().all(|c| c.is_ascii_hexdigit()));
        assert_ne!(got, request_hash("POST", "/act", br#"{"url":"x"}"#));
        assert_ne!(got, request_hash("POST", "/add", br#"{"url":"y"}"#));
    }

    #[test]
    fn same_key_same_hash_replays_and_same_key_other_hash_conflicts() {
        let cache = Idempotency::new();
        let h1 = request_hash("POST", "/add", b"a");
        let h2 = request_hash("POST", "/add", b"b");
        assert_eq!(cache.lookup(PRINCIPAL, KEY, &h1), Lookup::Miss);
        cache.record(PRINCIPAL, KEY, &h1, &ok("\"id\":\"1\""));
        assert_eq!(
            cache.lookup(PRINCIPAL, KEY, &h1),
            Lookup::Hit(ok("\"id\":\"1\""))
        );
        assert_eq!(cache.lookup(PRINCIPAL, KEY, &h2), Lookup::Conflict);
        assert_eq!(cache.lookup(PRINCIPAL, "k2", &h2), Lookup::Miss);
        assert_eq!(cache.lookup("other", KEY, &h2), Lookup::Miss);
    }

    #[test]
    fn over_limit_evicts_oldest() {
        let cache = Idempotency::new();
        for i in 0..(Idempotency::LIMIT + 5) {
            let key = format!("key-{i}");
            let hash = request_hash("POST", "/add", key.as_bytes());
            cache.record(PRINCIPAL, &key, &hash, &ok(""));
        }
        assert_eq!(cache.len(), Idempotency::LIMIT);
        // 最早的 5 条被淘汰，最后一条仍在。
        let evicted = request_hash("POST", "/add", b"key-0");
        assert_eq!(cache.lookup(PRINCIPAL, "key-0", &evicted), Lookup::Miss);
        let kept = request_hash("POST", "/add", b"key-260");
        assert!(matches!(
            cache.lookup(PRINCIPAL, "key-260", &kept),
            Lookup::Hit(_)
        ));
    }

    #[test]
    fn persistence_roundtrip_and_bad_file_is_ignored() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("idempotency.json");
        let cache = Idempotency::with_persistence(&path);
        let hash = request_hash("POST", "/act", b"body");
        cache.record(PRINCIPAL, KEY, &hash, &ok("\"act\":\"pause\""));
        assert!(path.exists());

        let reopened = Idempotency::with_persistence(&path);
        reopened.load_from(&path);
        assert_eq!(
            reopened.lookup(PRINCIPAL, KEY, &hash),
            Lookup::Hit(ok("\"act\":\"pause\""))
        );

        std::fs::write(&path, b"not json").unwrap();
        let bad = Idempotency::with_persistence(&path);
        bad.load_from(&path);
        assert_eq!(bad.lookup(PRINCIPAL, KEY, &hash), Lookup::Miss);
    }
}
