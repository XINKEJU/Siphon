//! 可执行入口：解析参数 → 启动后端 Runtime → 打开 GUI。
//!
//! GUI 与无界面宿主共用同一个 `siphon-app::start`：浏览器扩展、CLI、MCP
//! 在 GUI 运行时同样能连上回环控制面，不会出现「开了界面浏览器桥就断了」。

use std::io::Write;

fn main() {
    let argv: Vec<String> = std::env::args().skip(1).collect();
    let base = siphon_app::Options::default();
    let options = match siphon_ui::app::parse_args(&argv, base) {
        Ok(Some(options)) => options,
        Ok(None) => {
            let text = if argv.iter().any(|a| a == "--version" || a == "-V") {
                format!("Siphon UI {}", siphon_core::product::identity::VERSION)
            } else {
                siphon_ui::app::USAGE.to_string()
            };
            let mut stdout = std::io::stdout();
            let _ = writeln!(stdout, "{text}");
            return;
        }
        Err(error) => {
            let mut stderr = std::io::stderr();
            let _ = writeln!(stderr, "error: {error}\n");
            let _ = writeln!(stderr, "{}", siphon_ui::app::USAGE);
            std::process::exit(1);
        }
    };

    if let Err(error) = siphon_ui::launch(options) {
        eprintln!("界面启动失败：{error}");
        std::process::exit(1);
    }
}
