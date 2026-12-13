//! 目录列表的真实 I/O：`curl -X PROPFIND` 与 `curl --list-only`。
//!
//! 解析在 [`siphon_protocols::listing`]（纯逻辑），这里只负责把子进程跑起来。
//! 为什么不自己写 WebDAV / FTP 客户端：`curl` 的 FTP 后端已经把难的部分做完了
//! （EPSV 优先的数据连接、`MLSD` 失败自动回退 `LIST`、`--list-only` 直接要列表），
//! 而 PROPFIND 只是一次带请求体的 HTTP 请求。Swift 版同样这么做。

use std::sync::{Arc, Mutex};

use siphon_protocols::listing::{self, ListingEntry};

use crate::child::{self, LineFn};
use crate::engine::Cancel;
use crate::error::CurlError;
use crate::tools;

/// 列表超时：目录可能很大，但不该无限等。
const CONNECT_TIMEOUT: &str = "20";

/// 目录列表器。
#[derive(Clone, Debug)]
pub struct DirLister {
    curl: Option<String>,
}

impl Default for DirLister {
    fn default() -> Self {
        Self::new()
    }
}

impl DirLister {
    pub fn new() -> Self {
        Self {
            curl: tools::resolve("SIPHON_CURL_PATH", "curl", &["/usr/bin/curl", "/bin/curl"]),
        }
    }

    /// 测试/自定义路径用。
    pub fn with_curl(curl: Option<impl Into<String>>) -> Self {
        Self {
            curl: curl.map(Into::into),
        }
    }

    pub fn available(&self) -> bool {
        self.curl.is_some()
    }

    /// 列出目录。`headers` 是用户给的 option（凭据、UA 之类）；
    /// `env` 用来带代理（与下载子进程同一套）。
    ///
    /// 只返回**文件**条目：子目录被丢弃，理由见
    /// [`siphon_protocols::listing`] 的模块文档（不递归）。
    pub fn list_files(
        &self,
        url: &str,
        headers: &[(String, String)],
        env: &[(String, String)],
    ) -> Result<Vec<ListingEntry>, CurlError> {
        let entries = self.list(url, headers, env)?;
        Ok(entries.into_iter().filter(|e| !e.is_directory).collect())
    }

    /// 列出目录（含子目录条目）。
    pub fn list(
        &self,
        url: &str,
        headers: &[(String, String)],
        env: &[(String, String)],
    ) -> Result<Vec<ListingEntry>, CurlError> {
        let curl = self.curl.clone().ok_or(CurlError::ToolMissing {
            tool: "curl",
            path: "CURL".into(),
        })?;
        let scheme = siphon_protocols::Uri::parse(url)
            .map(|uri| uri.scheme().to_ascii_lowercase())
            .unwrap_or_default();
        let is_webdav = matches!(scheme.as_str(), "webdav" | "webdavs");
        let mut args: Vec<String> = vec![
            "--globoff".into(),
            "--silent".into(),
            "--show-error".into(),
            "--connect-timeout".into(),
            CONNECT_TIMEOUT.into(),
        ];
        if is_webdav {
            args.push("--request".into());
            args.push("PROPFIND".into());
            args.push("--header".into());
            args.push("Depth: 1".into());
            args.push("--header".into());
            args.push("Content-Type: application/xml".into());
            args.push("--data-binary".into());
            args.push(listing::PROPFIND_BODY.to_string());
            // 目录 URL 可能被 301 到带尾斜杠的形式。
            args.push("--location".into());
        } else {
            args.push("--list-only".into());
        }
        for (key, value) in headers {
            // `dir` / `out` 是 aria2 的内部键，不是请求头。
            if matches!(key.to_ascii_lowercase().as_str(), "dir" | "out") {
                continue;
            }
            args.push("--header".into());
            args.push(format!("{key}: {value}"));
        }
        args.push(url.to_string());

        let collected: Arc<Mutex<Vec<String>>> = Arc::new(Mutex::new(Vec::new()));
        let sink = Arc::clone(&collected);
        let on_line: LineFn = Arc::new(move |line: &str| {
            if let Ok(mut lines) = sink.lock() {
                lines.push(line.to_string());
            }
        });
        let outcome = child::run(
            &curl,
            &args,
            env,
            &Cancel::default(),
            std::time::Duration::from_millis(250),
            on_line,
            &mut || {},
        )?;
        if !outcome.succeeded() {
            return Err(CurlError::ToolFailed {
                tool: "curl",
                message: if outcome.stderr.trim().is_empty() {
                    format!("退出码 {:?}", outcome.code)
                } else {
                    outcome.stderr.trim().to_string()
                },
            });
        }
        let text = collected
            .lock()
            .map(|lines| lines.join("\n"))
            .unwrap_or_default();
        Ok(if is_webdav {
            listing::webdav::parse_multistatus(&text)
        } else {
            listing::ftp::parse_listing(&text)
        })
    }
}

#[cfg(all(test, unix))]
mod process_tests {
    use super::*;
    use std::fs;
    use std::os::unix::fs::PermissionsExt;
    use tempfile::TempDir;

    fn fake(dir: &TempDir, name: &str, body: &str) -> String {
        let path = dir.path().join(name);
        fs::write(&path, format!("#!/bin/sh\n{body}\n")).unwrap();
        fs::set_permissions(&path, fs::Permissions::from_mode(0o755)).unwrap();
        path.to_string_lossy().into_owned()
    }

    #[test]
    fn ftp_listing_runs_curl_list_only_and_keeps_files() {
        let dir = TempDir::new().unwrap();
        // 假 curl：把参数记到文件，输出一份 MLSD 列表（含一个目录）。
        let log = dir.path().join("args.txt");
        let curl = fake(
            &dir,
            "curl",
            &format!(
                r#"printf '%s\n' "$@" > '{}'
printf 'type=file;size=10; a.bin\ntype=dir; sub\n'
"#,
                log.display()
            ),
        );
        let lister = DirLister::with_curl(Some(curl));
        let files = lister
            .list_files("ftp://host/pub/", &[], &[])
            .expect("列表应成功");
        assert_eq!(files.len(), 1);
        assert_eq!(files[0].name, "a.bin");
        assert_eq!(files[0].size, 10);
        let args = fs::read_to_string(&log).unwrap();
        assert!(args.contains("--list-only"), "{args}");
        assert!(!args.contains("PROPFIND"), "{args}");
        assert!(args.trim_end().ends_with("ftp://host/pub/"), "{args}");
    }

    #[test]
    fn webdav_listing_sends_propfind_with_depth_one() {
        let dir = TempDir::new().unwrap();
        let log = dir.path().join("args.txt");
        let curl = fake(
            &dir,
            "curl",
            &format!(
                r#"printf '%s\n' "$@" > '{}'
cat <<'XML'
<?xml version="1.0"?>
<D:multistatus xmlns:D="DAV:"><D:response><D:href>/d/</D:href></D:response><D:response><D:href>/d/x.bin</D:href><D:propstat><D:prop><D:resourcetype/><D:getcontentlength>5</D:getcontentlength></D:prop></D:propstat></D:response></D:multistatus>
XML
"#,
                log.display()
            ),
        );
        let lister = DirLister::with_curl(Some(curl));
        let files = lister
            .list_files("webdav://host/d/", &[], &[])
            .expect("PROPFIND 应成功");
        // 目录自身被过滤掉（`list_files` 只看文件）。
        assert_eq!(files.len(), 1, "{files:?}");
        assert_eq!(files[0].name, "x.bin");
        let args = fs::read_to_string(&log).unwrap();
        assert!(args.contains("PROPFIND"), "{args}");
        assert!(args.contains("Depth: 1"), "{args}");
        assert!(args.contains("--data-binary"), "{args}");
    }

    #[test]
    fn a_failing_curl_reports_its_stderr() {
        let dir = TempDir::new().unwrap();
        let curl = fake(&dir, "curl", "echo '550 No such directory' >&2; exit 21");
        let lister = DirLister::with_curl(Some(curl));
        let error = lister.list_files("ftp://host/nope/", &[], &[]).unwrap_err();
        assert!(error.to_string().contains("550"), "{error}");
    }

    #[test]
    fn a_missing_curl_is_reported_as_such() {
        let lister = DirLister::with_curl(None::<String>);
        assert!(!lister.available());
        let error = lister.list("ftp://host/", &[], &[]).unwrap_err();
        assert!(matches!(error, CurlError::ToolMissing { .. }), "{error:?}");
    }
}
