//! 子进程的启动、逐行喂回调、取消与收尾。
//!
//! 抽出来是因为 yt-dlp 与 gallery-dl 的需求完全一致：**边跑边解析 stdout**，
//! 取消要 kill，退出后要留一小段 stderr 供报错。curl 引擎自己有一份更简单的
//! 版本（只等退出、读全文），暂不合并 —— 它的 `--write-out` 语义不需要逐行。
//!
//! # 两条必须记住的约束
//!
//! 1. **取消后不 join 读取线程**。被 kill 的进程可能留下孙进程（ffmpeg 合并、
//!    gallery-dl 的下载器）仍持有管道写端，`join` 会把取消拖到孙进程自然退出。
//!    这与 Swift 版 `ExternalRunner.cancel` 的处理一致。
//! 2. **stderr 只留尾部**。yt-dlp 的报错在最后几行，全留会把几分钟的警告
//!    攒成几十 KB 再塞进任务行。这里保留最近 [`STDERR_TAIL`] 字节。

use std::io::{BufRead, BufReader, Read};
use std::process::{Command, Stdio};
use std::sync::Arc;
use std::thread::{self, JoinHandle};
use std::time::Duration;

use crate::error::CurlError;

use crate::engine::Cancel;

/// 保留的 stderr 尾部字节数。
pub const STDERR_TAIL: usize = 400;

/// 一次子进程运行的结果。
#[derive(Debug, Clone, Default)]
pub struct ChildOutcome {
    /// `None` 表示被信号杀掉（Unix）。
    pub code: Option<i32>,
    pub stderr: String,
    pub cancelled: bool,
}

impl ChildOutcome {
    pub fn succeeded(&self) -> bool {
        !self.cancelled && self.code == Some(0)
    }
}

/// 逐行回调。stdout 的每一行（已去掉行尾）都会原样喂进来。
pub type LineFn = Arc<dyn Fn(&str) + Send + Sync>;

/// 运行一个子进程到结束或取消。
///
/// `on_tick` 在主循环里每次轮询调用一次（用来按目标文件尺寸推进度）。
pub fn run(
    program: &str,
    args: &[String],
    envs: &[(String, String)],
    cancel: &Cancel,
    poll_interval: Duration,
    on_line: LineFn,
    on_tick: &mut dyn FnMut(),
) -> Result<ChildOutcome, CurlError> {
    let mut command = Command::new(program);
    command
        .args(args)
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped());
    for (key, value) in envs {
        command.env(key, value);
    }
    let mut child = command.spawn().map_err(|error| {
        if error.kind() == std::io::ErrorKind::NotFound {
            CurlError::CurlMissing(program.to_string())
        } else {
            CurlError::Io(error)
        }
    })?;

    let stdout = child.stdout.take();
    let stderr = child.stderr.take();
    let stdout_thread: Option<JoinHandle<()>> = stdout.map(|pipe| {
        let on_line = Arc::clone(&on_line);
        thread::spawn(move || {
            let mut reader = BufReader::new(pipe);
            let mut line = String::new();
            loop {
                line.clear();
                match reader.read_line(&mut line) {
                    Ok(0) | Err(_) => break,
                    Ok(_) => on_line(line.trim_end_matches(['\r', '\n'])),
                }
            }
        })
    });
    let stderr_thread: Option<JoinHandle<String>> = stderr.map(|mut pipe| {
        thread::spawn(move || {
            let mut buf = Vec::new();
            let _ = pipe.read_to_end(&mut buf);
            let text = String::from_utf8_lossy(&buf).into_owned();
            let start = text.len().saturating_sub(STDERR_TAIL);
            // 从最近的换行开始，避免把多字节字符或半行切在半截。
            let tail = &text[start..];
            match tail.find('\n') {
                Some(offset) if start > 0 => tail[offset + 1..].to_string(),
                _ => tail.to_string(),
            }
        })
    });

    loop {
        if cancel.is_cancelled() {
            let _ = child.kill();
            let _ = child.wait();
            // 见模块文档：不 join，避免孙进程持有管道时把取消卡住。
            drop(stdout_thread);
            drop(stderr_thread);
            return Ok(ChildOutcome {
                code: None,
                stderr: String::new(),
                cancelled: true,
            });
        }
        match child.try_wait() {
            Ok(Some(status)) => {
                let stderr = stderr_thread
                    .and_then(|h| h.join().ok())
                    .unwrap_or_default();
                if let Some(h) = stdout_thread {
                    let _ = h.join();
                }
                return Ok(ChildOutcome {
                    code: status.code(),
                    stderr,
                    cancelled: false,
                });
            }
            Ok(None) => {
                on_tick();
                thread::sleep(poll_interval);
            }
            Err(error) => {
                let _ = child.kill();
                let _ = child.wait();
                return Err(CurlError::Io(error));
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// 用 `/bin/sh -c` 起子进程 —— 只有 unix 有。
    #[cfg(unix)]
    fn shell(script: &str) -> (&'static str, Vec<String>) {
        ("/bin/sh", vec!["-c".to_string(), script.to_string()])
    }

    #[test]
    #[cfg(unix)]
    fn lines_are_streamed_to_the_callback() {
        let (program, args) = shell("printf 'a\\nb\\n'");
        let seen: Arc<std::sync::Mutex<Vec<String>>> = Arc::default();
        let sink = Arc::clone(&seen);
        let outcome = run(
            program,
            &args,
            &[],
            &Cancel::default(),
            Duration::from_millis(10),
            Arc::new(move |line| sink.lock().unwrap().push(line.to_string())),
            &mut || {},
        )
        .unwrap();
        assert!(outcome.succeeded(), "{outcome:?}");
        assert_eq!(*seen.lock().unwrap(), ["a", "b"]);
    }

    #[test]
    #[cfg(unix)]
    fn stderr_is_kept_as_a_tail_and_exit_code_is_reported() {
        let (program, args) = shell("printf 'no such page' >&2; exit 3");
        let outcome = run(
            program,
            &args,
            &[],
            &Cancel::default(),
            Duration::from_millis(10),
            Arc::new(|_| {}),
            &mut || {},
        )
        .unwrap();
        assert_eq!(outcome.code, Some(3));
        assert_eq!(outcome.stderr.trim(), "no such page");
        assert!(!outcome.succeeded());
    }

    #[test]
    #[cfg(unix)]
    fn cancel_kills_a_long_running_child() {
        let (program, args) = shell("sleep 30");
        let cancel = Cancel::default();
        let flag = cancel.clone();
        // 子进程不打印任何东西，所以取消必须由外部触发。
        let killer = std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(120));
            flag.cancel();
        });
        let started = std::time::Instant::now();
        let outcome = run(
            program,
            &args,
            &[],
            &cancel,
            Duration::from_millis(20),
            Arc::new(|_| {}),
            &mut || {},
        )
        .unwrap();
        killer.join().unwrap();
        assert!(outcome.cancelled, "{outcome:?}");
        assert!(
            started.elapsed() < Duration::from_secs(5),
            "{:?}",
            started.elapsed()
        );
    }

    #[test]
    fn missing_program_is_reported_as_missing() {
        let error = run(
            "/nonexistent/siphon-test-binary",
            &[],
            &[],
            &Cancel::default(),
            Duration::from_millis(10),
            Arc::new(|_| {}),
            &mut || {},
        )
        .unwrap_err();
        assert!(matches!(error, CurlError::CurlMissing(_)), "{error:?}");
    }
}
