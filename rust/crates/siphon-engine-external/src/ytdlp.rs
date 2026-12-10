//! yt-dlp 引擎：视频页面 → 媒体文件。
//!
//! 移植自 `macos/Sources/Siphon/Engines/YtDlp/YtDlpEngine.swift`（借鉴 HyperDM
//! 的 `ytdlp_downloader.py`）。
//!
//! 这个引擎**不参与协议路由**：同一段 https 地址可能是网页也可能是视频页，
//! 只有调用方（浏览器扩展的 `{video:true}`、站点规则、用户显式选择）知道该用
//! 哪个。因此 [`YtDlpEngine::supports`] 永远返回 `false`，由上层显式投递。
//!
//! # 关键参数为什么是这样
//!
//! - `--concurrent-fragments 8`：HLS/DASH 分片并发，yt-dlp 默认 1，串行取片
//!   在长视频上慢一个数量级；
//! - `--newline --progress --progress-template SIPHONPROG:…`：默认进度是 `\r`
//!   覆盖同一行，管道里读不到；模板给出**结构化**的已下载/总量/速度，比解析
//!   人类可读行可靠；
//! - `--continue`：续传（含暂停后恢复）。目标已存在时自动加，与 Swift 版一致；
//! - `--merge-output-format`：音视频分离时由 ffmpeg 合并，容器按目标扩展名
//!   选，认不出的扩展名统一给 `mkv`（能装几乎所有编码组合）。
//!
//! # 反爬
//!
//! 403 / 429 / Cloudflare 挑战页不是「等一会儿再试」能解决的，站点要的是
//! 浏览器指纹。首次失败若看起来是被挡，就借 yt-dlp 的 `--impersonate`
//! （走 curl_cffi 的浏览器指纹）**重跑一次**；伪装也失败才把原始 stderr
//! 报上去 —— 不掩盖真正原因，也不无限重试。

use std::fs;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use crate::child::{self, LineFn};
use crate::engine::{Cancel, Outcome, Progress};
use crate::error::CurlError;
use crate::tools;

/// 结构化进度的行内标记。
pub const PROGRESS_PREFIX: &str = "SIPHONPROG:";

/// 默认分片并发数。
pub const DEFAULT_FRAGMENTS: u8 = 8;

/// 合并体默认容器。
pub const DEFAULT_MERGE_FORMAT: &str = "mkv";

/// 能当合并容器的扩展名。
pub const MERGE_FORMATS: [&str; 4] = ["mp4", "mkv", "webm", "mov"];

/// 一次 yt-dlp 下载。
#[derive(Clone, Debug)]
pub struct YtDlpRequest {
    pub source: String,
    pub dest: PathBuf,
    /// 请求头（`--add-header` 逐条附加）。
    pub headers: Vec<(String, String)>,
    /// 字节/秒；`None` 表示不限速。yt-dlp 只在启动时接受，变化需重启进程。
    pub speed_limit: Option<i64>,
    /// 显式续传。目标已存在时也会自动续传。
    pub resume: bool,
    /// `-f` 选择器（`bv*+ba/b`、`bestvideo[height<=1080]+bestaudio`…）。
    pub format: Option<String>,
    /// 分片并发数。
    pub concurrent_fragments: u8,
    /// 额外的进程环境（代理、测试用的假目标路径）。
    pub env: Vec<(String, String)>,
    pub poll_interval: Duration,
}

impl YtDlpRequest {
    pub fn new(source: impl Into<String>, dest: impl Into<PathBuf>) -> Self {
        Self {
            source: source.into(),
            dest: dest.into(),
            headers: Vec::new(),
            speed_limit: None,
            resume: false,
            format: None,
            concurrent_fragments: DEFAULT_FRAGMENTS,
            env: Vec::new(),
            poll_interval: Duration::from_millis(250),
        }
    }
}

/// yt-dlp 引擎。构造时解析可执行文件位置（打包后 PATH 里通常没有）。
pub struct YtDlpEngine {
    binary: Option<String>,
    ffmpeg: Option<String>,
    impersonate: Option<String>,
}

impl Default for YtDlpEngine {
    fn default() -> Self {
        Self::new()
    }
}

impl YtDlpEngine {
    pub fn new() -> Self {
        Self {
            binary: tools::resolve(
                "SIPHON_YTDLP_PATH",
                "yt-dlp",
                &[
                    "/opt/homebrew/bin/yt-dlp",
                    "/usr/local/bin/yt-dlp",
                    "/usr/bin/yt-dlp",
                    "/opt/local/bin/yt-dlp",
                ],
            ),
            ffmpeg: resolve_ffmpeg(),
            impersonate: None,
        }
    }

    /// 指定可执行文件（测试与「用户自选路径」用）。`None` 表示视为缺失。
    pub fn with_binary(mut self, path: Option<impl Into<String>>) -> Self {
        self.binary = path.map(Into::into);
        self
    }

    /// 指定 `--impersonate` 目标（如 `chrome-131`）。`None` 表示不重试伪装。
    pub fn with_impersonation(mut self, target: Option<impl Into<String>>) -> Self {
        self.impersonate = target.map(Into::into);
        self
    }

    pub fn with_ffmpeg(mut self, path: Option<impl Into<String>>) -> Self {
        self.ffmpeg = path.map(Into::into);
        self
    }

    pub fn available(&self) -> bool {
        self.binary.is_some()
    }

    /// 跑一次下载。取消返回 `Ok(Outcome { cancelled: true, .. })`。
    pub fn download(
        &self,
        req: &YtDlpRequest,
        cancel: &Cancel,
        progress: &mut dyn FnMut(Progress),
    ) -> Result<Outcome, CurlError> {
        let binary = self.binary.clone().ok_or(CurlError::ToolMissing {
            tool: "yt-dlp",
            path: "YTDLP".into(),
        })?;
        let first = self.attempt(&binary, req, cancel, progress, false);
        // 被反爬挡了才用伪装重跑一次；其余错误原样上报。
        if let Err(CurlError::ToolFailed { message, .. }) = &first
            && looks_blocked(message)
            && self.impersonate.is_some()
        {
            return self.attempt(&binary, req, cancel, progress, true);
        }
        first
    }

    fn attempt(
        &self,
        binary: &str,
        req: &YtDlpRequest,
        cancel: &Cancel,
        progress: &mut dyn FnMut(Progress),
        impersonate: bool,
    ) -> Result<Outcome, CurlError> {
        if let Some(parent) = req.dest.parent()
            && !parent.as_os_str().is_empty()
        {
            fs::create_dir_all(parent)?;
        }
        let will_resume = req.resume || req.dest.exists();
        let start_bytes = if will_resume {
            fs::metadata(&req.dest).map(|m| m.len() as i64).unwrap_or(0)
        } else {
            0
        };
        let args = arguments(&Arguments {
            req,
            resume: will_resume,
            impersonate: impersonate.then(|| self.impersonate.clone()).flatten(),
            ffmpeg: self.ffmpeg.clone(),
        });

        // 结构化进度来自 stdout 线程；主循环每轮取走最新一条。
        let pending: Arc<Mutex<Vec<Progress>>> = Arc::default();
        let seen_structured = Arc::new(AtomicBool::new(false));
        let on_line: LineFn = {
            let pending = Arc::clone(&pending);
            let seen_structured = Arc::clone(&seen_structured);
            Arc::new(move |line: &str| {
                if let Some(p) = parse_progress(line) {
                    seen_structured.store(true, Ordering::Relaxed);
                    pending.lock().unwrap_or_else(|e| e.into_inner()).push(p);
                }
            })
        };

        let mut last_bytes = start_bytes;
        let mut last_time = Instant::now();
        let mut on_tick = || {
            let mut drained = {
                let mut guard = pending.lock().unwrap_or_else(|e| e.into_inner());
                std::mem::take(&mut *guard)
            };
            if let Some(latest) = drained.pop() {
                progress(latest);
                last_bytes = latest.downloaded;
                last_time = Instant::now();
                return;
            }
            let actual = fs::metadata(&req.dest)
                .map(|m| m.len() as i64)
                .unwrap_or(start_bytes);
            if actual != last_bytes {
                let now = Instant::now();
                let dt = now.duration_since(last_time).as_secs_f64();
                progress(Progress {
                    downloaded: actual,
                    total: None,
                    speed: if dt > 0.0 {
                        ((actual - last_bytes) as f64 / dt) as i64
                    } else {
                        0
                    },
                });
                last_bytes = actual;
                last_time = now;
            }
        };

        let outcome = child::run(
            binary,
            &args,
            &req.env,
            cancel,
            req.poll_interval,
            on_line,
            &mut on_tick,
        )?;

        // 子进程可能在第一次轮询前就跑完：退出后补一次，把 stdout 线程里
        // 攒下的结构化进度交出去（否则快任务只剩最后一条「完成」）。
        if !outcome.cancelled && outcome.succeeded() {
            on_tick();
        }

        if outcome.cancelled {
            return Ok(Outcome {
                bytes: fs::metadata(&req.dest)
                    .map(|m| m.len() as i64)
                    .unwrap_or(start_bytes),
                resumed_from: start_bytes,
                cancelled: true,
            });
        }
        if !outcome.succeeded() {
            return Err(CurlError::ToolFailed {
                tool: "yt-dlp",
                message: failure_message(&outcome),
            });
        }
        // 退出码 0 不等于有文件：合并失败、选择器没命中都会「成功退出」。
        let bytes = fs::metadata(&req.dest).map(|m| m.len() as i64).unwrap_or(0);
        if bytes <= 0 {
            return Err(CurlError::ToolFailed {
                tool: "yt-dlp",
                message: if outcome.stderr.is_empty() {
                    "yt-dlp 已退出，但目标文件不存在".to_string()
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
            resumed_from: start_bytes,
            cancelled: false,
        })
    }
}

/// 组装参数所需的、与 `YtDlpRequest` 分开的几项运行时决定。
struct Arguments<'a> {
    req: &'a YtDlpRequest,
    resume: bool,
    impersonate: Option<String>,
    ffmpeg: Option<String>,
}

/// 参数表。纯函数，便于逐条对照 Swift 版。
fn arguments(input: &Arguments<'_>) -> Vec<String> {
    let req = input.req;
    let mut args: Vec<String> = vec![
        "--no-warnings".into(),
        "--newline".into(),
        "--no-playlist".into(),
        "--concurrent-fragments".into(),
        req.concurrent_fragments.max(1).to_string(),
        "--progress".into(),
        "--progress-template".into(),
        progress_template(),
        "-f".into(),
        req.format.clone().unwrap_or_else(default_format),
        "--merge-output-format".into(),
        merge_format(&req.dest),
        "-o".into(),
        req.dest.to_string_lossy().into_owned(),
    ];
    if input.resume {
        args.push("--continue".into());
    }
    if let Some(limit) = req.speed_limit
        && limit > 0
    {
        args.push("--limit-rate".into());
        args.push(limit.to_string());
    }
    if let Some(target) = &input.impersonate {
        args.push("--impersonate".into());
        args.push(target.clone());
    }
    if let Some(ffmpeg) = &input.ffmpeg {
        args.push("--ffmpeg-location".into());
        args.push(ffmpeg.clone());
    }
    for (key, value) in &req.headers {
        // `dir` / `out` 是 aria2 风格的内部键，不是 HTTP 头。
        if matches!(key.to_ascii_lowercase().as_str(), "dir" | "out") {
            continue;
        }
        args.push("--add-header".into());
        args.push(format!("{key}: {value}"));
    }
    args.push(req.source.clone());
    args
}

/// 默认选择器：优先「最佳视频+最佳音频」，合并失败退到单体最佳。
pub fn default_format() -> String {
    "bv*+ba/b".to_string()
}

/// 结构化进度模板（输出一行 `SIPHONPROG:d|t|e|speed`）。
pub fn progress_template() -> String {
    format!(
        "{PROGRESS_PREFIX}%(progress.downloaded_bytes)s|%(progress.total_bytes)s|\
         %(progress.total_bytes_estimate)s|%(progress.speed)s"
    )
}

/// 目标扩展名 → 合并容器；认不出给 [`DEFAULT_MERGE_FORMAT`]。
pub fn merge_format(dest: &std::path::Path) -> String {
    let ext = dest
        .extension()
        .map(|e| e.to_string_lossy().to_ascii_lowercase())
        .unwrap_or_default();
    if MERGE_FORMATS.contains(&ext.as_str()) {
        ext
    } else {
        DEFAULT_MERGE_FORMAT.to_string()
    }
}

/// 失败文案：有 stderr 用 stderr，没有就说退出码。
fn failure_message(outcome: &child::ChildOutcome) -> String {
    if outcome.stderr.trim().is_empty() {
        format!("yt-dlp 退出码 {:?}", outcome.code)
    } else {
        outcome.stderr.trim().to_string()
    }
}

/// 解析 `SIPHONPROG:downloaded|total|estimate|speed`（整行里查找标记，
/// yt-dlp 可能在模板行前加 `[download] `）。
pub fn parse_progress(text: &str) -> Option<Progress> {
    let mark = text.rfind(PROGRESS_PREFIX)?;
    let fields: Vec<&str> = text[mark + PROGRESS_PREFIX.len()..]
        .split('|')
        .map(str::trim)
        .collect();
    if fields.len() < 3 {
        return None;
    }
    let number = |index: usize| -> i64 {
        fields
            .get(index)
            .filter(|raw| !raw.is_empty() && **raw != "NA")
            .and_then(|raw| raw.parse::<f64>().ok())
            .unwrap_or(0.0) as i64
    };
    let downloaded = number(0).max(0);
    let total = number(1).max(number(2)).max(0);
    if downloaded == 0 && total == 0 {
        return None;
    }
    Some(Progress {
        downloaded,
        total: (total > 0).then_some(total),
        speed: number(3).max(0),
    })
}

/// 失败是否属于「站点要浏览器指纹」，而不是地址/参数不对。
pub fn looks_blocked(stderr: &str) -> bool {
    let lower = stderr.to_ascii_lowercase();
    [
        "403",
        "429",
        "cloudflare",
        "captcha",
        "just a moment",
        "access denied",
        "challenge",
        "bot verification",
    ]
    .iter()
    .any(|needle| lower.contains(needle))
}

fn resolve_ffmpeg() -> Option<String> {
    tools::resolve(
        "SIPHON_FFMPEG_PATH",
        "ffmpeg",
        &[
            "/opt/homebrew/bin/ffmpeg",
            "/usr/local/bin/ffmpeg",
            "/usr/bin/ffmpeg",
            "/opt/local/bin/ffmpeg",
        ],
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn progress_template_is_structured() {
        let template = progress_template();
        assert!(template.starts_with(PROGRESS_PREFIX), "{template}");
        for field in [
            "%(progress.downloaded_bytes)s",
            "%(progress.total_bytes)s",
            "%(progress.total_bytes_estimate)s",
            "%(progress.speed)s",
        ] {
            assert!(template.contains(field), "{template}");
        }
        // 模板里不能混进格式化留下的空白（yt-dlp 会按字面写进输出）。
        assert!(!template.contains("  "), "{template}");
    }

    #[test]
    fn progress_lines_are_parsed_with_na_and_prefixes() {
        let p = parse_progress("[download] SIPHONPROG:1024|2048|NA|512").unwrap();
        assert_eq!(p.downloaded, 1024);
        assert_eq!(p.total, Some(2048));
        assert_eq!(p.speed, 512);

        // 总量未知但有估算：取两者较大值。
        let p = parse_progress("SIPHONPROG:10|NA|999|0").unwrap();
        assert_eq!(p.total, Some(999));

        // 全零不算进度（yt-dlp 起步时会打一行全 NA）。
        assert!(parse_progress("SIPHONPROG:NA|NA|NA|NA").is_none());
        assert!(parse_progress("no marker here").is_none());
        // 字段不足。
        assert!(parse_progress("SIPHONPROG:1|2").is_none());
    }

    #[test]
    fn blocked_failures_are_recognised() {
        assert!(looks_blocked("ERROR: HTTP Error 403: Forbidden"));
        assert!(looks_blocked("429 Too Many Requests"));
        assert!(looks_blocked(
            "Checking if the site connection is secure... Cloudflare"
        ));
        assert!(!looks_blocked("ERROR: Unsupported URL"));
    }

    #[test]
    fn merge_format_follows_the_destination_extension() {
        assert_eq!(merge_format(std::path::Path::new("/x/a.mp4")), "mp4");
        assert_eq!(merge_format(std::path::Path::new("/x/a.MKV")), "mkv");
        assert_eq!(
            merge_format(std::path::Path::new("/x/a.flv")),
            DEFAULT_MERGE_FORMAT
        );
        assert_eq!(
            merge_format(std::path::Path::new("/x/a")),
            DEFAULT_MERGE_FORMAT
        );
    }

    fn arguments_for(req: &YtDlpRequest, resume: bool, impersonate: Option<&str>) -> Vec<String> {
        arguments(&Arguments {
            req,
            resume,
            impersonate: impersonate.map(str::to_string),
            ffmpeg: None,
        })
    }

    #[test]
    fn arguments_cover_continuation_caps_headers_and_internal_keys() {
        let mut req = YtDlpRequest::new("https://example.com/v", "/tmp/out.mp4");
        req.speed_limit = Some(2048);
        req.headers = vec![
            ("dir".into(), "/tmp".into()),
            ("out".into(), "x".into()),
            ("User-Agent".into(), "Siphon".into()),
            ("Cookie".into(), "a=b".into()),
        ];
        let args = arguments_for(&req, true, Some("chrome-131"));
        let joined = args.join(" ");
        assert!(joined.contains("--continue"), "{joined}");
        assert!(joined.contains("--limit-rate 2048"), "{joined}");
        assert!(joined.contains("--impersonate chrome-131"), "{joined}");
        assert!(
            joined.contains("--add-header User-Agent: Siphon"),
            "{joined}"
        );
        assert!(!joined.contains("dir: /tmp"), "{joined}");
        assert!(!joined.contains("out: x"), "{joined}");
        assert_eq!(args.last().unwrap(), "https://example.com/v");
        // 目标路径跟着 -o，不能被引号或额外参数拆开。
        let out_at = args.iter().position(|a| a == "-o").unwrap();
        assert_eq!(args[out_at + 1], "/tmp/out.mp4");
    }

    #[test]
    fn a_missing_binary_is_reported_not_silently_ignored() {
        let engine = YtDlpEngine::new().with_binary(None::<String>);
        assert!(!engine.available());
        let req = YtDlpRequest::new("https://example.com/v", "/tmp/out.mp4");
        let error = engine
            .download(&req, &Cancel::default(), &mut |_| {})
            .unwrap_err();
        assert!(
            matches!(error, CurlError::ToolMissing { tool: "yt-dlp", .. }),
            "{error:?}"
        );
    }
}

/// 真起子进程的用例：用 `/bin/sh` 脚本冒充 yt-dlp，验证参数、进度解析、
/// 失败文案与伪装重试的**交互**（纯函数测试无法覆盖的部分）。
#[cfg(all(test, unix))]
mod process_tests {
    use super::*;
    use std::os::unix::fs::PermissionsExt;
    use tempfile::TempDir;

    fn fake(dir: &TempDir, script: &str) -> String {
        let path = dir.path().join("yt-dlp");
        std::fs::write(&path, format!("#!/bin/sh\n{script}\n")).unwrap();
        std::fs::set_permissions(&path, std::fs::Permissions::from_mode(0o755)).unwrap();
        path.to_string_lossy().into_owned()
    }

    fn request(dir: &TempDir) -> (YtDlpRequest, std::path::PathBuf) {
        let dest = dir.path().join("video.mp4");
        let mut req = YtDlpRequest::new("https://example.com/v", &dest);
        req.poll_interval = std::time::Duration::from_millis(20);
        req.env = vec![("FAKE_DEST".to_string(), dest.to_string_lossy().into_owned())];
        (req, dest)
    }

    #[test]
    fn successful_run_reports_progress_and_final_size() {
        let dir = TempDir::new().unwrap();
        let bin = fake(
            &dir,
            "printf 'SIPHONPROG:100|300|300|50\\n'\n\
             printf '[download] SIPHONPROG:250|300|300|70\\n'\n\
             printf 'payload' > \"$FAKE_DEST\"",
        );
        let engine = YtDlpEngine::new().with_binary(Some(bin));
        let (req, dest) = request(&dir);
        let mut seen = Vec::new();
        let outcome = engine
            .download(&req, &Cancel::default(), &mut |p| seen.push(p))
            .unwrap();
        assert_eq!(outcome.bytes, 7);
        assert!(!outcome.cancelled);
        assert_eq!(std::fs::read(&dest).unwrap(), b"payload");
        assert!(seen.iter().any(|p| p.total == Some(300)), "{seen:?}");
        assert_eq!(seen.last().unwrap().total, Some(7));
    }

    #[test]
    fn non_zero_exit_carries_the_stderr_tail() {
        let dir = TempDir::new().unwrap();
        let bin = fake(&dir, "printf 'ERROR: Unsupported URL\\n' >&2; exit 2");
        let engine = YtDlpEngine::new().with_binary(Some(bin));
        let (req, _dest) = request(&dir);
        let error = engine
            .download(&req, &Cancel::default(), &mut |_| {})
            .unwrap_err();
        match error {
            CurlError::ToolFailed { tool, message } => {
                assert_eq!(tool, "yt-dlp");
                assert!(message.contains("Unsupported URL"), "{message}");
            }
            other => panic!("{other:?}"),
        }
    }

    #[test]
    fn a_blocked_failure_is_retried_once_with_impersonation() {
        let dir = TempDir::new().unwrap();
        let bin = fake(
            &dir,
            "case \"$*\" in\n\
               *--impersonate*) printf 'ok' > \"$FAKE_DEST\"; exit 0 ;;\n\
               *) printf 'ERROR: HTTP Error 403: Forbidden\\n' >&2; exit 1 ;;\n\
             esac",
        );
        let (req, dest) = request(&dir);

        // 没有伪装目标：一次失败即上报。
        let plain = YtDlpEngine::new().with_binary(Some(bin.clone()));
        assert!(
            plain
                .download(&req, &Cancel::default(), &mut |_| {})
                .is_err()
        );

        // 有伪装目标：重跑一次并成功。
        let with_retry = YtDlpEngine::new()
            .with_binary(Some(bin))
            .with_impersonation(Some("chrome-131"));
        let outcome = with_retry
            .download(&req, &Cancel::default(), &mut |_| {})
            .unwrap();
        assert_eq!(outcome.bytes, 2);
        assert_eq!(std::fs::read(&dest).unwrap(), b"ok");
    }

    #[test]
    fn success_without_a_destination_file_is_an_error() {
        let dir = TempDir::new().unwrap();
        let bin = fake(&dir, "printf 'SIPHONPROG:1|1|1|0\\n'; exit 0");
        let engine = YtDlpEngine::new().with_binary(Some(bin));
        let (req, _dest) = request(&dir);
        let error = engine
            .download(&req, &Cancel::default(), &mut |_| {})
            .unwrap_err();
        assert!(matches!(error, CurlError::ToolFailed { .. }), "{error:?}");
    }

    #[test]
    fn cancel_returns_a_cancelled_outcome_quickly() {
        let dir = TempDir::new().unwrap();
        let bin = fake(&dir, "sleep 30");
        let engine = YtDlpEngine::new().with_binary(Some(bin));
        let (req, _dest) = request(&dir);
        let cancel = Cancel::default();
        let flag = cancel.clone();
        let killer = std::thread::spawn(move || {
            std::thread::sleep(std::time::Duration::from_millis(150));
            flag.cancel();
        });
        let started = std::time::Instant::now();
        let outcome = engine
            .download(&req, &cancel, &mut |_| {})
            .unwrap_or_else(|e| panic!("{e:?}"));
        killer.join().unwrap();
        assert!(outcome.cancelled, "{outcome:?}");
        assert!(
            started.elapsed() < std::time::Duration::from_secs(10),
            "{:?}",
            started.elapsed()
        );
    }
}
