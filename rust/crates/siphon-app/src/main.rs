//! 可执行入口：解析参数 → 启动宿主。所有可测逻辑都在 `boot` 里。

use std::io::Write;

fn main() {
    let argv: Vec<String> = std::env::args().skip(1).collect();
    let options = match siphon_app::boot::parse_args(&argv, siphon_app::Options::default()) {
        Ok(Some(options)) => options,
        Ok(None) => {
            let text = if argv.iter().any(|a| a == "--version" || a == "-V") {
                format!("Siphon Rust {}", siphon_core::product::identity::VERSION)
            } else {
                siphon_app::boot::USAGE.to_string()
            };
            let mut stdout = std::io::stdout();
            let _ = writeln!(stdout, "{text}");
            return;
        }
        Err(error) => {
            let mut stderr = std::io::stderr();
            let _ = writeln!(stderr, "error: {error}\n");
            let _ = writeln!(stderr, "{}", siphon_app::boot::USAGE);
            std::process::exit(1);
        }
    };
    if let Err(error) = siphon_app::run(options) {
        eprintln!("启动失败：{error}");
        std::process::exit(1);
    }
}
