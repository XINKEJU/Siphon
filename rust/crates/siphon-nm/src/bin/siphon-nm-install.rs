//! `siphon-nm-install`：宿主清单的手工入口（安装 / 卸载 / 查看状态）。
//!
//! 浏览器拨号的是 `siphon-nm`，调用时不带任何子命令；因此安装动作单独做成
//! 一个二进制，既不会和网关的参数约定打架，也方便在打包脚本里调用。
//!
//! ```text
//! siphon-nm-install install [--all] [--gateway PATH] [--extension-id ID] [--json]
//! siphon-nm-install uninstall [--json]
//! siphon-nm-install status [--extension-id ID] [--json]
//! ```
//!
//! 默认只处理**已安装**的浏览器（与 macOS 的启动自愈一致）；`--all` 覆盖全部
//! 12 个受支持浏览器，适合先写好清单再装浏览器的场景。

use std::path::PathBuf;
use std::process::ExitCode;

use serde_json::json;
use siphon_nm::install::{
    BrowserFilter, CHROMIUM_EXTENSION_ID, HOST_NAME, Installer, is_valid_chromium_id,
};

const USAGE: &str = "\
用法：
  siphon-nm-install install   [--all] [--gateway PATH] [--extension-id ID] [--json]
  siphon-nm-install uninstall [--json]
  siphon-nm-install status    [--extension-id ID] [--json]

说明：
  install    给浏览器写 Native Messaging 宿主清单（幂等，内容一致不落盘）
  uninstall  删除所有受支持浏览器的清单与注册表键
  status     列出已存在清单及其当前指向的网关（默认动作）

  --all            连未检测到安装的浏览器一起写
  --gateway PATH   指定网关可执行文件（默认取同目录的 siphon-nm）
  --extension-id   覆盖 Chromium 扩展 ID（默认固定为扩展 manifest 的 key）
  --json           以 JSON 输出，便于脚本消费
";

enum Action {
    Install(BrowserFilter),
    Uninstall,
    Status,
}

fn main() -> ExitCode {
    match run() {
        Ok(code) => code,
        Err(message) => {
            eprintln!("siphon-nm-install: {message}");
            ExitCode::FAILURE
        }
    }
}

fn run() -> Result<ExitCode, String> {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let mut command = "status".to_owned();
    let mut filter = BrowserFilter::Installed;
    let mut gateway: Option<PathBuf> = None;
    let mut extension_id = CHROMIUM_EXTENSION_ID.to_owned();
    let mut as_json = false;

    let mut index = 0;
    while index < args.len() {
        let arg = args[index].as_str();
        match arg {
            "-h" | "--help" => {
                print!("{USAGE}");
                return Ok(ExitCode::SUCCESS);
            }
            "--all" => filter = BrowserFilter::All,
            "--json" => as_json = true,
            "--gateway" => {
                index += 1;
                let value = args.get(index).ok_or("--gateway 缺少路径")?;
                gateway = Some(PathBuf::from(value));
            }
            "--extension-id" => {
                index += 1;
                let value = args.get(index).ok_or("--extension-id 缺少 ID")?;
                extension_id = value.clone();
            }
            "install" | "uninstall" | "status" => command = arg.to_owned(),
            other => return Err(format!("未知参数 `{other}`\n\n{USAGE}")),
        }
        index += 1;
    }

    let action = match command.as_str() {
        "install" => Action::Install(filter),
        "uninstall" => Action::Uninstall,
        _ => Action::Status,
    };

    if !is_valid_chromium_id(&extension_id) {
        return Err(format!(
            "扩展 ID 格式无效：应为 32 位 a-p 字母，收到 {extension_id}"
        ));
    }

    // status 只读，网关不存在也要能看。
    if matches!(action, Action::Status) {
        let installer = Installer::from_env_without_check(gateway).map_err(|e| e.0)?;
        return print_status(&installer, &extension_id, as_json);
    }

    let installer = Installer::from_env(gateway).map_err(|e| e.0)?;
    match action {
        Action::Install(filter) => print_install(&installer, filter, &extension_id, as_json),
        Action::Uninstall => print_uninstall(&installer, as_json),
        Action::Status => unreachable!("上面已单独处理"),
    }
}

fn print_install(
    installer: &Installer,
    filter: BrowserFilter,
    extension_id: &str,
    as_json: bool,
) -> Result<ExitCode, String> {
    let registrations = installer.install(filter, extension_id).map_err(|e| e.0)?;
    if as_json {
        let rows: Vec<_> = registrations
            .iter()
            .map(|r| {
                json!({
                    "browser": r.browser,
                    "manifest": r.manifest.to_string_lossy(),
                    "registryKeys": r.registry_keys,
                    "changed": r.changed,
                })
            })
            .collect();
        println!(
            "{}",
            serde_json::to_string_pretty(&json!({
                "host": HOST_NAME,
                "gateway": installer.gateway().to_string_lossy(),
                "registrations": rows,
            }))
            .map_err(|e| e.to_string())?
        );
        return Ok(ExitCode::SUCCESS);
    }

    let changed = registrations.iter().filter(|r| r.changed).count();
    println!(
        "宿主 {HOST_NAME} → {}（更新 {changed} 个，已是当前 {} 个）",
        installer.gateway().display(),
        registrations.len() - changed
    );
    for row in &registrations {
        let mark = if row.changed { "写入" } else { "跳过" };
        println!("  {mark}  {:<20} {}", row.browser, row.manifest.display());
    }
    if registrations.is_empty() {
        println!("未检测到已安装的浏览器。用 --all 可先写好清单，装完浏览器直接生效。");
    }
    Ok(ExitCode::SUCCESS)
}

fn print_uninstall(installer: &Installer, as_json: bool) -> Result<ExitCode, String> {
    let removed = installer.uninstall().map_err(|e| e.0)?;
    if as_json {
        println!(
            "{}",
            serde_json::to_string_pretty(&json!({
                "removed": removed.iter().map(|p| p.to_string_lossy()).collect::<Vec<_>>(),
            }))
            .map_err(|e| e.to_string())?
        );
    } else if removed.is_empty() {
        println!("没有需要删除的清单。");
    } else {
        println!("删除 {} 个清单：", removed.len());
        for path in &removed {
            println!("  {}", path.display());
        }
    }
    Ok(ExitCode::SUCCESS)
}

fn print_status(
    installer: &Installer,
    extension_id: &str,
    as_json: bool,
) -> Result<ExitCode, String> {
    let entries = installer.status(extension_id);
    if as_json {
        let rows: Vec<_> = entries
            .iter()
            .map(|e| {
                json!({
                    "browser": e.browser,
                    "manifest": e.manifest.to_string_lossy(),
                    "allowed": e.allowed,
                    "gateway": e.gateway,
                    "current": e.current,
                })
            })
            .collect();
        println!(
            "{}",
            serde_json::to_string_pretty(&json!({ "entries": rows })).map_err(|e| e.to_string())?
        );
        return Ok(ExitCode::SUCCESS);
    }

    if entries.is_empty() {
        println!("未检测到已注册的宿主清单。运行 `siphon-nm-install install` 写入。");
        return Ok(ExitCode::SUCCESS);
    }
    println!("已注册 {} 个宿主清单：", entries.len());
    for entry in &entries {
        let state = if entry.current {
            "当前"
        } else {
            "指向其它网关"
        };
        println!(
            "  {:<20} {:<7} {}\n      → {}",
            entry.browser,
            state,
            entry.allowed,
            entry.gateway.as_deref().unwrap_or("（读不到 path）")
        );
    }
    Ok(ExitCode::SUCCESS)
}
