//! 可执行入口：只做「读环境 → 跑一遍 → 按退出码退场」。
//!
//! 所有逻辑都在库里，因为输出必须能被断言（见 `lib.rs`）。

use std::io::Write;

fn main() {
    let argv: Vec<String> = std::env::args().skip(1).collect();
    let transport = siphon_cli::client::HttpTransport::from_env();
    let mut stdout = std::io::stdout();
    let mut stderr = std::io::stderr();
    let code = siphon_cli::run(&argv, &transport, &mut stdout, &mut stderr);
    // 管道被下游关掉（`siphon list | head -1`）不算错误：刷一下就走。
    let _ = stdout.flush();
    let _ = stderr.flush();
    std::process::exit(code);
}
