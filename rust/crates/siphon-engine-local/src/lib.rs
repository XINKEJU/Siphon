//! 本地导入引擎：`file://` 拷贝与 `data:` URI 落盘。
//!
//! 对应 Swift 版的 `Engines/Local/LocalEngine.swift`。这两类源都没法交给 aria2
//! （`addUri` 不接受本地文件；`data:` 没有网络栈），因此单独实现。
//!
//! 上层（`siphon-runtime`）把它包成 [`BlockingDriver`]：`pause` 置取消标志并
//! 等线程收尾，`resume` 用同一个任务重新提交（从头拷，见 [`engine`] 的说明）。
//!
//! # 能力位
//!
//! 只声明 `PerTaskLimit`（令牌桶确实生效）。不声明 `GlobalLimit` —— 全局限速
//! 由上层把 `min(全局, 单任务)` 折叠进 `task.speed_limit`，任何引擎都不该自己
//! 承诺全局。

pub mod data_uri;
pub mod engine;

pub use data_uri::{DataUriError, base64_decode, base64_encode, decode as decode_data_uri};
pub use engine::{
    CHUNK, LocalError, LocalRequest, Outcome, ProgressFn, file_path_from_url, handles, run,
};

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;
    use std::sync::atomic::AtomicBool;
    use std::sync::{Arc, Mutex};

    use tempfile::TempDir;

    fn write_source(dir: &TempDir, name: &str, content: &[u8]) -> std::path::PathBuf {
        let path = dir.path().join(name);
        fs::write(&path, content).unwrap();
        path
    }

    fn file_url(path: &std::path::Path) -> String {
        format!("file://{}", path.to_string_lossy())
    }

    #[test]
    fn copies_a_file_and_reports_progress() {
        let dir = TempDir::new().unwrap();
        let src = write_source(&dir, "src.bin", &vec![7u8; 600 * 1024]);
        let dest = dir.path().join("out/renamed.bin");
        let seen = Arc::new(Mutex::new(Vec::new()));
        let cb_seen = Arc::clone(&seen);
        let mut req = LocalRequest::new(file_url(&src), &dest);
        req.progress = Some(Arc::new(move |done, total| {
            cb_seen.lock().unwrap().push((done, total));
        }));

        let outcome = run(&req).unwrap();
        assert_eq!(outcome.total, 600 * 1024);
        assert_eq!(outcome.downloaded, 600 * 1024);
        assert_eq!(fs::read(&dest).unwrap().len(), 600 * 1024);
        let calls = seen.lock().unwrap();
        assert!(calls.len() >= 3, "分块推进应有多次进度回调：{calls:?}");
        assert_eq!(calls.last().unwrap(), &(600 * 1024, 600 * 1024));
    }

    #[test]
    fn missing_source_is_reported_not_silently_empty() {
        let dir = TempDir::new().unwrap();
        let req = LocalRequest::new(file_url(&dir.path().join("nope.bin")), dir.path().join("o"));
        assert!(matches!(run(&req).unwrap_err(), LocalError::Missing(_)));
        assert!(!req.destination.exists());
    }

    #[test]
    fn a_directory_source_is_refused() {
        let dir = TempDir::new().unwrap();
        let req = LocalRequest::new(file_url(dir.path()), dir.path().join("o"));
        assert!(matches!(run(&req).unwrap_err(), LocalError::NotAFile(_)));
    }

    #[test]
    fn cancel_stops_the_copy_and_reports_cancelled() {
        let dir = TempDir::new().unwrap();
        let src = write_source(&dir, "big.bin", &vec![1u8; 2 * 1024 * 1024]);
        let dest = dir.path().join("out.bin");
        let cancel = Arc::new(AtomicBool::new(false));
        let flag = Arc::clone(&cancel);
        let mut req = LocalRequest::new(file_url(&src), &dest);
        req.cancel = Some(Arc::clone(&cancel));
        // 第一块之后取消。
        req.progress = Some(Arc::new(move |_, _| {
            flag.store(true, std::sync::atomic::Ordering::SeqCst);
        }));
        let error = run(&req).unwrap_err();
        assert!(error.is_cancelled(), "{error:?}");
    }

    #[test]
    fn existing_destination_is_replaced_not_appended() {
        let dir = TempDir::new().unwrap();
        let src = write_source(&dir, "src.txt", b"new");
        let dest = dir.path().join("dest.txt");
        fs::write(&dest, b"stale content that is longer").unwrap();
        run(&LocalRequest::new(file_url(&src), &dest)).unwrap();
        assert_eq!(fs::read(&dest).unwrap(), b"new");
    }

    #[test]
    fn empty_source_is_a_valid_result() {
        let dir = TempDir::new().unwrap();
        let src = write_source(&dir, "empty.txt", b"");
        let dest = dir.path().join("empty.out");
        let outcome = run(&LocalRequest::new(file_url(&src), &dest)).unwrap();
        assert_eq!(
            outcome,
            Outcome {
                total: 0,
                downloaded: 0
            }
        );
        assert_eq!(fs::read(&dest).unwrap(), b"");
    }

    #[test]
    fn data_uri_payload_is_written_verbatim() {
        let dir = TempDir::new().unwrap();
        let dest = dir.path().join("hello.txt");
        let req = LocalRequest::new("data:text/plain;base64,aGVsbG8=", &dest);
        let outcome = run(&req).unwrap();
        assert_eq!(outcome.total, 5);
        assert_eq!(fs::read(&dest).unwrap(), b"hello");
    }

    #[test]
    fn percent_encoded_file_paths_are_decoded() {
        let dir = TempDir::new().unwrap();
        let src = write_source(&dir, "with space.bin", b"x");
        let url = format!(
            "file://{}",
            dir.path().join("with%20space.bin").to_string_lossy()
        );
        let dest = dir.path().join("copied.bin");
        run(&LocalRequest::new(url, &dest)).unwrap();
        assert_eq!(fs::read(&dest).unwrap(), b"x");
        assert!(handles(&file_url(&src)));
    }

    #[test]
    fn file_url_variants_map_to_the_same_path() {
        assert_eq!(
            file_path_from_url("file:///tmp/a%20b").as_deref(),
            Some(std::path::Path::new("/tmp/a b"))
        );
        assert_eq!(
            file_path_from_url("file://localhost/tmp/x").as_deref(),
            Some(std::path::Path::new("/tmp/x"))
        );
        assert_eq!(
            file_path_from_url("file:/tmp/x").as_deref(),
            Some(std::path::Path::new("/tmp/x"))
        );
        // Windows 盘符前多出的斜杠要被去掉。
        assert_eq!(
            file_path_from_url("file:///C:/Users/x").as_deref(),
            Some(std::path::Path::new("C:/Users/x"))
        );
        assert!(file_path_from_url("https://example.com/a").is_none());
        assert!(file_path_from_url("file://").is_none());
    }

    #[test]
    fn non_local_sources_are_not_claimed() {
        assert!(!handles("https://example.com/a.zip"));
        assert!(handles("data:,x"));
        assert!(handles("FILE:///tmp/a".to_ascii_lowercase().as_str()));
    }
}
