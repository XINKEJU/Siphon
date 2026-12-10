//! gallery-dl 引擎：图片站/相册页 → 一整个目录。
//!
//! 移植自 `macos/Sources/Siphon/Engines/Gallery/GalleryDlEngine.swift`。
//!
//! 与 yt-dlp 一样**不参与协议路由**：由上层按站点规则或用户要求显式投递。
//!
//! # 与 yt-dlp 的三处不同
//!
//! 1. **产物是目录**，不是单文件：gallery-dl 每个帖子建一个子目录，任务的落点
//!    就是这个目录。完成判定看目录总字节数（`> 0` 才算下到了东西）。
//! 2. **进度是文件计数**（`3/12`），不是字节。这与 Swift 版一致 —— 图片单张
//!    KB 级，按张数更贴近观感，且 gallery-dl 不报字节总量。
//! 3. **限速参数按 KiB 传**：gallery-dl 的 `--limit-rate` 文档写作 `500k` /
//!    `2.5M`，给裸整数会被当成别的单位。这里统一传 `<字节/1024>k`，不足 1 KiB
//!    按 1 KiB。
//!
//! # 删除语义
//!
//! `remove` **不删已下载的图片**（与 Swift 版一致）：MDM 的「移除任务」从不
//! 删除已完成的相册内容。

use std::fs;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use crate::child::{self, LineFn};
use crate::engine::{Cancel, Outcome, Progress};
use crate::error::CurlError;
use crate::tools;

/// 一次 gallery-dl 下载。
#[derive(Clone, Debug)]
pub struct GalleryDlRequest {
    pub source: String,
    /// 目标目录（gallery-dl 会往里写文件）。
    pub folder: PathBuf,
    pub user_agent: Option<String>,
    pub speed_limit: Option<i64>,
    pub env: Vec<(String, String)>,
    pub poll_interval: Duration,
}

impl GalleryDlRequest {
    pub fn new(source: impl Into<String>, folder: impl Into<PathBuf>) -> Self {
        Self {
            source: source.into(),
            folder: folder.into(),
            user_agent: None,
            speed_limit: None,
            env: Vec::new(),
            poll_interval: Duration::from_millis(250),
        }
    }
}

/// gallery-dl 引擎。
pub struct GalleryDlEngine {
    binary: Option<String>,
}

impl Default for GalleryDlEngine {
    fn default() -> Self {
        Self::new()
    }
}

impl GalleryDlEngine {
    pub fn new() -> Self {
        Self {
            binary: tools::resolve(
                "SIPHON_GALLERYDL_PATH",
                "gallery-dl",
                &[
                    "/opt/homebrew/bin/gallery-dl",
                    "/usr/local/bin/gallery-dl",
                    "/usr/bin/gallery-dl",
                    "/opt/local/bin/gallery-dl",
                ],
            ),
        }
    }

    pub fn with_binary(mut self, path: Option<impl Into<String>>) -> Self {
        self.binary = path.map(Into::into);
        self
    }

    pub fn available(&self) -> bool {
        self.binary.is_some()
    }

    /// 跑一次相册下载。取消返回 `Ok(Outcome { cancelled: true, .. })`。
    pub fn download(
        &self,
        req: &GalleryDlRequest,
        cancel: &Cancel,
        progress: &mut dyn FnMut(Progress),
    ) -> Result<Outcome, CurlError> {
        let binary = self.binary.clone().ok_or(CurlError::ToolMissing {
            tool: "gallery-dl",
            path: "GALLERYDL".into(),
        })?;
        let args = arguments(req);

        let pending: Arc<Mutex<Vec<Progress>>> = Arc::default();
        let on_line: LineFn = {
            let pending = Arc::clone(&pending);
            Arc::new(move |line: &str| {
                if let Some((done, total)) = parse_counts(line) {
                    pending
                        .lock()
                        .unwrap_or_else(|e| e.into_inner())
                        .push(Progress {
                            downloaded: done,
                            total: Some(total),
                            speed: 0,
                        });
                }
            })
        };
        let mut on_tick = || {
            let latest = {
                let mut guard = pending.lock().unwrap_or_else(|e| e.into_inner());
                guard.pop()
            };
            if let Some(latest) = latest {
                progress(latest);
            }
        };

        let outcome = child::run(
            &binary,
            &args,
            &req.env,
            cancel,
            req.poll_interval,
            on_line,
            &mut on_tick,
        )?;
        // 快进程可能在第一次轮询前就跑完：退出后补一次，把 stdout 线程里
        // 攒下的计数交出去。
        if !outcome.cancelled && outcome.succeeded() {
            on_tick();
        }
        if outcome.cancelled {
            return Ok(Outcome {
                bytes: directory_size(&req.folder),
                resumed_from: 0,
                cancelled: true,
            });
        }
        if !outcome.succeeded() {
            return Err(CurlError::ToolFailed {
                tool: "gallery-dl",
                message: if outcome.stderr.trim().is_empty() {
                    format!("gallery-dl 退出码 {:?}", outcome.code)
                } else {
                    outcome.stderr.trim().to_string()
                },
            });
        }
        let bytes = directory_size(&req.folder);
        if bytes <= 0 {
            return Err(CurlError::ToolFailed {
                tool: "gallery-dl",
                message: if outcome.stderr.is_empty() {
                    "gallery-dl 已退出，但没有下载任何文件".to_string()
                } else {
                    outcome.stderr.clone()
                },
            });
        }
        progress(Progress {
            downloaded: bytes,
            total: Some(bytes),
            speed: 0,
        });
        Ok(Outcome {
            bytes,
            resumed_from: 0,
            cancelled: false,
        })
    }
}

/// 参数表。纯函数，便于对照 Swift 版。
pub fn arguments(req: &GalleryDlRequest) -> Vec<String> {
    let mut args: Vec<String> = vec![
        "--no-mtime".into(),
        "--retries".into(),
        "3".into(),
        "--timeout".into(),
        "30".into(),
    ];
    // `-d` 是父目录，`-D` 是本次的子目录名：任务的落点是「父/子」，
    // 直接把 `-d <落点>` 交给 gallery-dl 会让它少建一层。
    if let Some(parent) = req.folder.parent() {
        args.push("-d".into());
        args.push(parent.to_string_lossy().into_owned());
        let name = req
            .folder
            .file_name()
            .map(|n| n.to_string_lossy().into_owned())
            .unwrap_or_else(|| "gallery".to_string());
        args.push("-D".into());
        args.push(name);
    } else {
        args.push("-d".into());
        args.push(req.folder.to_string_lossy().into_owned());
    }
    if let Some(ua) = &req.user_agent
        && !ua.is_empty()
    {
        args.push("--user-agent".into());
        args.push(ua.clone());
    }
    if let Some(limit) = req.speed_limit
        && limit > 0
    {
        args.push("--limit-rate".into());
        args.push(format!("{}k", (limit / 1024).max(1)));
    }
    args.push(req.source.clone());
    args
}

/// 解析 `3/12`、`[download] 3/12`、`# 3/12` 这类行里的计数。
///
/// 取**最后一条含 `/` 的行**（gallery-dl 会刷进度），两侧只取尾部数字。
pub fn parse_counts(text: &str) -> Option<(i64, i64)> {
    let line = text.lines().rev().find(|l| l.contains('/'))?;
    let mut parts = line.split('/');
    let done = trailing_number(parts.next()?)?;
    let total = trailing_number(parts.next()?)?;
    if total <= 0 {
        return None;
    }
    Some((done, total))
}

fn trailing_number(part: &str) -> Option<i64> {
    let digits: String = part
        .chars()
        .rev()
        .take_while(|c| c.is_ascii_digit())
        .collect::<Vec<_>>()
        .into_iter()
        .rev()
        .collect();
    if digits.is_empty() {
        None
    } else {
        digits.parse().ok()
    }
}

/// 目录总字节数（跳过隐藏文件，与 Swift 版 `directorySize` 一致）。
pub fn directory_size(dir: &Path) -> i64 {
    let mut total = 0i64;
    let Ok(entries) = fs::read_dir(dir) else {
        return 0;
    };
    for entry in entries.flatten() {
        let path = entry.path();
        let hidden = path
            .file_name()
            .map(|n| n.to_string_lossy().starts_with('.'))
            .unwrap_or(false);
        if hidden {
            continue;
        }
        match entry.metadata() {
            Ok(meta) if meta.is_dir() => total += directory_size(&path),
            Ok(meta) => total += meta.len() as i64,
            Err(_) => {}
        }
    }
    total
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn counts_are_parsed_from_the_last_progress_line() {
        assert_eq!(parse_counts("# 3/12"), Some((3, 12)));
        assert_eq!(parse_counts("[download] 7/12"), Some((7, 12)));
        assert_eq!(
            parse_counts("one\n# 1/5\n# 4/5\n[download] 9/12\n"),
            Some((9, 12))
        );
        assert_eq!(parse_counts("no counts here"), None);
        assert_eq!(parse_counts("a/0"), None);
    }

    #[test]
    fn arguments_split_parent_and_folder_and_use_the_kib_form() {
        let req = GalleryDlRequest {
            source: "https://example.com/post".into(),
            folder: PathBuf::from("/tmp/gallery/pic-set"),
            user_agent: Some("Siphon/1.0".into()),
            speed_limit: Some(500 * 1024),
            env: Vec::new(),
            poll_interval: Duration::from_millis(10),
        };
        let args = arguments(&req);
        let joined = args.join(" ");
        assert!(joined.contains("-d /tmp/gallery"), "{joined}");
        assert!(joined.contains("-D pic-set"), "{joined}");
        assert!(joined.contains("--user-agent Siphon/1.0"), "{joined}");
        assert!(joined.contains("--limit-rate 500k"), "{joined}");
        assert_eq!(args.last().unwrap(), "https://example.com/post");
        assert!(!joined.contains("--no-mtime false"));
    }

    #[test]
    fn tiny_limits_become_one_kib_instead_of_zero() {
        let req = GalleryDlRequest {
            source: "x".into(),
            folder: PathBuf::from("/tmp/p"),
            user_agent: None,
            speed_limit: Some(10),
            env: Vec::new(),
            poll_interval: Duration::from_millis(10),
        };
        assert!(arguments(&req).join(" ").contains("--limit-rate 1k"));
    }

    #[test]
    fn directory_size_recurses_and_skips_hidden_entries() {
        let dir = tempfile::TempDir::new().unwrap();
        std::fs::create_dir_all(dir.path().join("sub")).unwrap();
        std::fs::write(dir.path().join("a.jpg"), b"12345").unwrap();
        std::fs::write(dir.path().join("sub/b.jpg"), b"67").unwrap();
        std::fs::write(dir.path().join(".hidden"), b"ignored").unwrap();
        assert_eq!(directory_size(dir.path()), 7);
        assert_eq!(directory_size(&dir.path().join("nope")), 0);
    }
}

#[cfg(all(test, unix))]
mod process_tests {
    use super::*;
    use std::os::unix::fs::PermissionsExt;
    use tempfile::TempDir;

    fn fake(dir: &TempDir, script: &str) -> String {
        let path = dir.path().join("gallery-dl");
        std::fs::write(&path, format!("#!/bin/sh\n{script}\n")).unwrap();
        std::fs::set_permissions(&path, std::fs::Permissions::from_mode(0o755)).unwrap();
        path.to_string_lossy().into_owned()
    }

    fn request(dir: &TempDir) -> (GalleryDlRequest, std::path::PathBuf) {
        let folder = dir.path().join("album");
        let mut req = GalleryDlRequest::new("https://example.com/post", &folder);
        req.poll_interval = Duration::from_millis(20);
        req.env = vec![(
            "FAKE_FOLDER".to_string(),
            folder.to_string_lossy().into_owned(),
        )];
        (req, folder)
    }

    #[test]
    fn success_reports_file_counts_and_total_bytes() {
        let dir = TempDir::new().unwrap();
        let bin = fake(
            &dir,
            "printf '# 1/2\\n'\n\
             printf '[download] 2/2\\n'\n\
             mkdir -p \"$FAKE_FOLDER\"\n\
             printf 'aaaa' > \"$FAKE_FOLDER/1.jpg\"\n\
             printf 'bb' > \"$FAKE_FOLDER/2.jpg\"",
        );
        let engine = GalleryDlEngine::new().with_binary(Some(bin));
        let (req, folder) = request(&dir);
        let mut seen = Vec::new();
        let outcome = engine
            .download(&req, &Cancel::default(), &mut |p| seen.push(p))
            .unwrap();
        assert_eq!(outcome.bytes, 6);
        assert_eq!(directory_size(&folder), 6);
        // 文件计数进度的 total 是「张数」，最后一条是字节数。
        assert!(seen.iter().any(|p| p.total == Some(2)), "{seen:?}");
        assert_eq!(seen.last().unwrap().total, Some(6));
    }

    #[test]
    fn non_zero_exit_carries_the_stderr_tail() {
        let dir = TempDir::new().unwrap();
        let bin = fake(&dir, "printf 'unsupported URL\\n' >&2; exit 1");
        let engine = GalleryDlEngine::new().with_binary(Some(bin));
        let (req, _folder) = request(&dir);
        let error = engine
            .download(&req, &Cancel::default(), &mut |_| {})
            .unwrap_err();
        match error {
            CurlError::ToolFailed { tool, message } => {
                assert_eq!(tool, "gallery-dl");
                assert!(message.contains("unsupported URL"), "{message}");
            }
            other => panic!("{other:?}"),
        }
    }

    #[test]
    fn success_without_any_file_is_an_error() {
        let dir = TempDir::new().unwrap();
        let bin = fake(&dir, "mkdir -p \"$FAKE_FOLDER\"; exit 0");
        let engine = GalleryDlEngine::new().with_binary(Some(bin));
        let (req, _folder) = request(&dir);
        let error = engine
            .download(&req, &Cancel::default(), &mut |_| {})
            .unwrap_err();
        assert!(matches!(error, CurlError::ToolFailed { .. }), "{error:?}");
    }

    #[test]
    fn a_missing_binary_is_reported() {
        let engine = GalleryDlEngine::new().with_binary(None::<String>);
        let req = GalleryDlRequest::new("https://example.com/post", "/tmp/album");
        let error = engine
            .download(&req, &Cancel::default(), &mut |_| {})
            .unwrap_err();
        assert!(
            matches!(
                error,
                CurlError::ToolMissing {
                    tool: "gallery-dl",
                    ..
                }
            ),
            "{error:?}"
        );
    }

    #[test]
    fn cancel_returns_a_cancelled_outcome() {
        let dir = TempDir::new().unwrap();
        let bin = fake(&dir, "mkdir -p \"$FAKE_FOLDER\"; sleep 30");
        let engine = GalleryDlEngine::new().with_binary(Some(bin));
        let (req, _folder) = request(&dir);
        let cancel = Cancel::default();
        let flag = cancel.clone();
        let killer = std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(150));
            flag.cancel();
        });
        let started = std::time::Instant::now();
        let outcome = engine
            .download(&req, &cancel, &mut |_| {})
            .unwrap_or_else(|e| panic!("{e:?}"));
        killer.join().unwrap();
        assert!(outcome.cancelled, "{outcome:?}");
        assert!(started.elapsed() < Duration::from_secs(10));
    }
}
