//! Siphon 命令行客户端。
//!
//! 与 Swift 的 `SiphonCLI` 同一个契约：命令表、退出码（`0/1/2/3/4`）、
//! `list` 的行格式都对得上，所以同一个脚本在两边都能跑。
//!
//! # 结构性差别（都是在修 Swift 版的坑）
//!
//! | 项 | Swift | 这里 |
//! |----|-------|------|
//! | 端点 | 硬编码 `127.0.0.1:17801` | 默认 `18801`（+1000 错位），`SIPHON_API_ENDPOINT` 可覆盖 |
//! | 缺值选项 | `removeFirst()` 崩 | 用法错误，退出 1 |
//! | 未知选项 | 静默忽略（`add`） | 用法错误，退出 1 |
//! | `ok:false` | 只看状态码，当成功 | 当失败，退出 3 |
//! | `list` 过滤 | 发给服务端后**被忽略** | 客户端自己筛 |
//!
//! # 为什么 `run` 收 `&mut dyn Write`
//!
//! 输出必须可断言。测试用 `Vec<u8>` 当 stdout/stderr，就能逐字比对整段输出，
//! 包括「note 走 stderr、结果走 stdout」这一条。

pub mod args;
pub mod client;
pub mod commands;
pub mod format;
pub mod update;

use std::io::Write;

use client::Transport;
use commands::Body;

/// 跑一次命令行。返回进程退出码（调用方负责 `exit`）。
pub fn run(
    argv: &[String],
    transport: &dyn Transport,
    out: &mut dyn Write,
    err: &mut dyn Write,
) -> i32 {
    let command = match args::parse(argv) {
        Ok(command) => command,
        Err(error) => {
            // 用法错误：先说哪里错，再给全表。只说「用法错误」没用，
            // 说全表又太长 —— 两段一起给。
            let _ = writeln!(err, "error: {error}");
            let _ = writeln!(err);
            let _ = writeln!(err, "{}", args::USAGE);
            return 1;
        }
    };

    let output = match commands::execute(&command, transport) {
        Ok(output) => output,
        Err(error) => {
            let _ = writeln!(err, "error: {}", error.message());
            return error.exit_code();
        }
    };

    // notes 先写：它们解释下面这段结果为什么和用户要求的不完全一样。
    for note in &output.notes {
        let _ = writeln!(err, "note: {note}");
    }
    match output.body {
        Body::Text(text) => {
            let _ = writeln!(out, "{text}");
        }
        Body::Json(value) => {
            // pretty 打印：这些命令的输出是给人看的，脚本要紧凑形态自己
            // `jq -c`。与 Swift 的 `.prettyPrinted | .sortedKeys` 对齐（serde
            // 的 Map 本身就是 BTreeMap，键序天然稳定）。
            match serde_json::to_string_pretty(&value) {
                Ok(text) => {
                    let _ = writeln!(out, "{text}");
                }
                Err(_) => {
                    let _ = writeln!(err, "error: invalid response");
                    return 3;
                }
            }
        }
    }

    // `siphon` 不带参数：打印用法并退出 1（与 Swift 一致，脚本靠非零判断「用错了」）。
    if matches!(command, args::Command::Usage) {
        return 1;
    }
    0
}

#[cfg(test)]
mod tests {
    use super::*;
    use client::CliError;
    use serde_json::{Value, json};
    use std::cell::RefCell;

    struct Fake {
        answer: RefCell<Result<Value, CliError>>,
    }

    impl Fake {
        fn new(answer: Result<Value, CliError>) -> Self {
            Self {
                answer: RefCell::new(answer),
            }
        }
    }

    impl Transport for Fake {
        fn get(&self, _path: &str) -> Result<Value, CliError> {
            self.answer.borrow().clone()
        }

        fn post(&self, _path: &str, _body: &Value) -> Result<Value, CliError> {
            self.answer.borrow().clone()
        }
    }

    fn run_line(line: &str, answer: Result<Value, CliError>) -> (i32, String, String) {
        let argv: Vec<String> = line.split_whitespace().map(str::to_string).collect();
        let mut out = Vec::new();
        let mut err = Vec::new();
        let code = run(&argv, &Fake::new(answer), &mut out, &mut err);
        (
            code,
            String::from_utf8(out).unwrap(),
            String::from_utf8(err).unwrap(),
        )
    }

    #[test]
    fn no_arguments_prints_usage_and_exits_one() {
        let (code, out, err) = run_line("", Ok(json!({"ok": true})));
        assert_eq!(code, 1);
        assert!(out.contains("Usage: siphon-cli"), "{out}");
        assert!(err.is_empty(), "{err}");
    }

    #[test]
    fn usage_errors_go_to_stderr_with_the_table() {
        let (code, out, err) = run_line("teleport now", Ok(json!({"ok": true})));
        assert_eq!(code, 1);
        assert!(out.is_empty(), "{out}");
        assert!(err.contains("未知命令"), "{err}");
        // 报错要带上全表：用户刚打错一个词，最需要的就是命令清单。
        assert!(err.contains("Commands:"), "{err}");
    }

    #[test]
    fn successful_output_is_text_on_stdout() {
        let (code, out, err) = run_line(
            "status",
            Ok(json!({"ok": true, "tasks": [{"id": "a", "state": "active", "total": 1024}]})),
        );
        assert_eq!(code, 0);
        assert!(out.starts_with("app: Siphon"), "{out}");
        assert!(out.contains("tasks: 1  total: 1.0 KB"), "{out}");
        assert!(err.is_empty(), "{err}");
    }

    #[test]
    fn json_commands_are_pretty_printed() {
        let (code, out, _) = run_line("queues", Ok(json!({"ok": true, "queues": []})));
        assert_eq!(code, 0);
        // pretty 打印意味着有换行与缩进，而不是一行紧凑 JSON。
        assert!(out.starts_with("{\n"), "{out}");
        assert!(out.contains("\"queues\""), "{out}");
    }

    #[test]
    fn each_failure_class_maps_to_its_exit_code() {
        let (code, out, err) = run_line("api-status", Err(CliError::Connection));
        assert_eq!(code, 2);
        assert!(out.is_empty());
        assert!(err.contains("cannot connect"), "{err}");

        let (code, _, err) = run_line("api-status", Err(CliError::Auth));
        assert_eq!(code, 4);
        assert!(err.contains("unauthorized"), "{err}");

        let (code, _, err) = run_line("api-status", Err(CliError::Api("boom".into())));
        assert_eq!(code, 3);
        assert!(err.contains("error: boom"), "{err}");
    }

    #[test]
    fn notes_go_to_stderr_while_the_result_stays_on_stdout() {
        let (code, out, err) = run_line(
            "config-set --conflict-policy skip",
            Ok(json!({"ok": true, "config": {"conflictPolicy": "rename"},
                      "notes": ["conflictPolicy=skip 未生效"]})),
        );
        assert_eq!(code, 0);
        assert!(out.contains("\"conflictPolicy\""), "{out}");
        assert!(err.contains("note: conflictPolicy=skip"), "{err}");
        // 结果里不该混进 note 文案，否则管道下游会读到告警。
        assert!(!out.contains("note:"), "{out}");
    }
}
