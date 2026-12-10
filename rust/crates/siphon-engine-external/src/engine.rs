//! curl 子进程的启动、进度轮询与完成判定。

use std::fs;
use std::io::Read;
use std::path::PathBuf;
use std::process::{Command, Stdio};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::thread;
use std::time::{Duration, Instant};

use siphon_engine_http::completion::failure_at;

use crate::error::CurlError;

/// 取消令牌。
#[derive(Clone, Default)]
pub struct Cancel(Arc<AtomicBool>);

impl Cancel {
    /// 复用外部标志（统一引擎抽象层用）。
    pub fn from_flag(flag: Arc<AtomicBool>) -> Self {
        Self(flag)
    }

    /// 取出内部标志。
    pub fn flag(&self) -> Arc<AtomicBool> {
        Arc::clone(&self.0)
    }

    pub fn cancel(&self) {
        self.0.store(true, Ordering::SeqCst);
    }

    pub fn is_cancelled(&self) -> bool {
        self.0.load(Ordering::SeqCst)
    }
}

/// 一次 curl 下载。
#[derive(Clone, Debug)]
pub struct CurlRequest {
    pub source: String,
    pub dest: PathBuf,
    pub headers: Vec<(String, String)>,
    /// 字节/秒；`None` 表示不限速。
    pub speed_limit: Option<i64>,
    /// 显式续传。目标文件已存在时也会自动续传（与 Swift 版一致）。
    pub resume: bool,
    /// 轮询进度的间隔。
    pub poll_interval: Duration,
    /// 额外的进程环境（代理等）。
    pub env: Vec<(String, String)>,
}

impl CurlRequest {
    pub fn new(source: impl Into<String>, dest: impl Into<PathBuf>) -> Self {
        Self {
            source: source.into(),
            dest: dest.into(),
            headers: Vec::new(),
            speed_limit: None,
            resume: false,
            poll_interval: Duration::from_millis(250),
            env: Vec::new(),
        }
    }
}

/// 进度快照。`total` 一般未知（curl 不提供可靠总量）。
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Progress {
    pub downloaded: i64,
    pub total: Option<i64>,
    pub speed: i64,
}

/// 下载结果。
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Outcome {
    pub bytes: i64,
    /// 续传起点（续传前的文件字节数）。
    pub resumed_from: i64,
    pub cancelled: bool,
}

/// curl 引擎。`curl_path` 默认 `curl`（走 PATH，Windows 10+ 自带 `curl.exe`）。
pub struct CurlEngine {
    curl_path: String,
}

impl Default for CurlEngine {
    fn default() -> Self {
        Self::new()
    }
}

impl CurlEngine {
    pub fn new() -> Self {
        Self {
            curl_path: "curl".into(),
        }
    }

    pub fn with_path(path: impl Into<String>) -> Self {
        Self {
            curl_path: path.into(),
        }
    }

    /// 运行一次 curl。取消返回 `Ok(Outcome { cancelled: true, .. })`，
    /// 非零退出与完成尺寸不符返回 `Err`。
    pub fn download(
        &self,
        req: &CurlRequest,
        cancel: &Cancel,
        progress: &mut dyn FnMut(Progress),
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

        let args = self.arguments(req, will_resume);
        let mut command = Command::new(&self.curl_path);
        command.args(&args);
        for (key, value) in &req.env {
            command.env(key, value);
        }
        let mut child = command
            .stdin(Stdio::null())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .spawn()
            .map_err(|e| {
                if e.kind() == std::io::ErrorKind::NotFound {
                    CurlError::CurlMissing(self.curl_path.clone())
                } else {
                    CurlError::Io(e)
                }
            })?;

        let mut stdout = child.stdout.take();
        let mut stderr = child.stderr.take();
        let stdout_thread = stdout.take().map(|mut pipe| {
            thread::spawn(move || {
                let mut out = String::new();
                let _ = pipe.read_to_string(&mut out);
                out
            })
        });
        let stderr_thread = stderr.take().map(|mut pipe| {
            thread::spawn(move || {
                let mut out = String::new();
                let _ = pipe.read_to_string(&mut out);
                out
            })
        });

        let started = Instant::now();
        let mut last_bytes = start_bytes;
        let mut last_time = started;
        loop {
            if cancel.is_cancelled() {
                let _ = child.kill();
                let _ = child.wait();
                // 不 join 读取线程：被杀进程的孙进程可能仍持有管道写端，
                // join 会把取消拖到孙进程自然退出（Swift 版同样直接 cancel）。
                drop(stdout_thread);
                drop(stderr_thread);
                return Ok(Outcome {
                    bytes: fs::metadata(&req.dest)
                        .map(|m| m.len() as i64)
                        .unwrap_or(start_bytes),
                    resumed_from: start_bytes,
                    cancelled: true,
                });
            }
            match child.try_wait()? {
                Some(_) => break,
                None => {
                    let now = Instant::now();
                    let downloaded = fs::metadata(&req.dest)
                        .map(|m| m.len() as i64)
                        .unwrap_or(start_bytes);
                    let dt = now.duration_since(last_time).as_secs_f64();
                    let speed = if dt > 0.0 {
                        ((downloaded - last_bytes) as f64 / dt) as i64
                    } else {
                        0
                    };
                    if downloaded != last_bytes {
                        progress(Progress {
                            downloaded,
                            total: None,
                            speed,
                        });
                        last_bytes = downloaded;
                        last_time = now;
                    }
                    thread::sleep(req.poll_interval);
                }
            }
        }

        let status = child.wait()?;
        let stdout = join(stdout_thread).unwrap_or_default();
        let stderr = join(stderr_thread).unwrap_or_default();
        if !status.success() {
            let msg = stderr.trim();
            return Err(CurlError::TransferFailed(if msg.is_empty() {
                format!("curl 退出码 {:?}", status.code())
            } else {
                msg.to_string()
            }));
        }

        let reported = stdout.trim().parse::<i64>().ok();
        let expected = reported.map(|bytes| start_bytes + bytes);
        if let Some(reason) = failure_at(&req.dest, reported, expected, true) {
            return Err(CurlError::TransferFailed(reason));
        }
        let actual = fs::metadata(&req.dest).map(|m| m.len() as i64).unwrap_or(0);
        progress(Progress {
            downloaded: actual,
            total: Some(actual),
            speed: 0,
        });
        Ok(Outcome {
            bytes: actual,
            resumed_from: start_bytes,
            cancelled: false,
        })
    }

    /// 组装 curl 参数（顺序与 Swift 版一致，便于对照）。
    fn arguments(&self, req: &CurlRequest, will_resume: bool) -> Vec<String> {
        let mut args: Vec<String> = vec![
            "--globoff".into(),
            "--location".into(),
            "--fail".into(),
            "--silent".into(),
            "--show-error".into(),
            "--no-progress-meter".into(),
            "--output".into(),
            req.dest.to_string_lossy().into_owned(),
            "--write-out".into(),
            "%{size_download}".into(),
        ];
        if will_resume {
            args.push("--continue-at".into());
            args.push("-".into());
        }
        if let Some(limit) = req.speed_limit
            && limit > 0
        {
            args.push("--limit-rate".into());
            args.push(limit.to_string());
        }
        if !source_has_credentials(&req.source) && netrc_exists() {
            args.push("--netrc".into());
        }
        for (key, value) in &req.headers {
            if matches!(key.to_ascii_lowercase().as_str(), "dir" | "out") {
                continue;
            }
            args.push("--header".into());
            args.push(format!("{key}: {value}"));
        }
        args.push(req.source.clone());
        args
    }
}

fn source_has_credentials(source: &str) -> bool {
    source
        .split_once("://")
        .and_then(|(_, rest)| rest.split('/').next())
        .is_some_and(|authority| authority.contains('@'))
}

fn netrc_exists() -> bool {
    std::env::var_os("HOME")
        .map(|home| PathBuf::from(home).join(".netrc").is_file())
        .unwrap_or(false)
}

fn join(handle: Option<thread::JoinHandle<String>>) -> Option<String> {
    handle.and_then(|h| h.join().ok())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn credentials_detection() {
        assert!(source_has_credentials("ftp://user:pass@host/a"));
        assert!(source_has_credentials("ftps://user@host/a"));
        assert!(!source_has_credentials("ftp://host/a"));
        assert!(!source_has_credentials("smb://host/share@name"));
    }

    #[test]
    fn arguments_skip_internal_options_and_apply_caps() {
        let req = CurlRequest {
            source: "ftp://host/f".into(),
            dest: PathBuf::from("/tmp/f"),
            headers: vec![
                ("dir".into(), "/tmp".into()),
                ("User-Agent".into(), "Siphon".into()),
            ],
            speed_limit: Some(1024),
            resume: true,
            poll_interval: Duration::from_millis(10),
            env: Vec::new(),
        };
        let args = CurlEngine::new().arguments(&req, true);
        assert!(args.contains(&"--continue-at".to_string()));
        assert!(args.contains(&"--limit-rate".to_string()));
        assert!(args.contains(&"--header".to_string()));
        assert!(!args.iter().any(|a| a.starts_with("dir:")));
        assert!(args.iter().any(|a| a == "User-Agent: Siphon"));
    }
}
