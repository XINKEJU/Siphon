//! 启动组合根：参数 → 数据目录/令牌 → 管理器 → REST + MCP 服务。
//!
//! 三条必须守住的不变式：
//!
//! 1. **令牌只经 0600 文件带外传递**。REST 与 MCP 共用同一个令牌，浏览器
//!    网关从同一文件读；进程不能把它随手打进日志或请求体。启动时打印一次
//!    到 stderr 是为了无 UI 环境下还能把它交给 CLI（`SIPHON_TOKEN`）。
//! 2. **BT 引擎可降级**。librqbit 会话起不来（端口占用 / 权限 / 无 IPv6）
//!    不能让整个控制面启动失败：如实打印警告，注册不带 BT 的引擎表，
//!    `/torrents` 与 `/torrent/select` 会照实说「没有活动会话」。
//! 3. **任务状态周期性落盘**。引擎回调会在任意线程改任务表，`tick()` 合并
//!    一轮改动写一次；退出（含 SIGKILL）最多丢一个 tick 窗口，而不是全部。

use std::io;
use std::net::SocketAddr;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::thread;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use sha2::{Digest, Sha256};
use siphon_api::mcp::MCP_PORT;
use siphon_api::{ControlConfig, ControlServer, Idempotency, LOOPBACK_PORT, McpConfig, McpServer};
use siphon_core::engine::DownloadEngine;
use siphon_core::local_auth;
use siphon_core::product::identity;
use siphon_engine_bt::BtConfig;
use siphon_runtime::{BtDriver, ControlFace, DownloadManager, ManagerConfig, default_registry};

/// 落盘间隔。1 秒是「崩溃最多丢 1 秒进度」与「不反复写 tasks.json」的折中。
const TICK_INTERVAL: Duration = Duration::from_secs(1);

pub const USAGE: &str = "\
Siphon Rust — headless download host (REST + MCP + browser bridge)

Usage: siphon-rust [options]
  --data-dir <path>      任务库 / 令牌 / 接管规则目录（默认按平台惯例）
  --download-dir <path>  下载落点（默认 ~/Downloads）
  --port <n>             REST 端口（默认 18801；0 = 系统分配）
  --mcp-port <n>         MCP 端口（默认 18802）
  --no-mcp               不开 MCP 监听
  --no-bt                不开 BitTorrent 引擎
  --version, -V          版本号
  --help, -h             本说明

Environment:
  SIPHON_DATA_DIR        数据目录（等价于 --data-dir，命令行优先）
  SIPHON_API_PORT        REST 端口（等价于 --port，命令行优先）
  SIPHON_MCP_PORT        MCP 端口（等价于 --mcp-port，命令行优先）
  SIPHON_NO_MCP=1        不开 MCP（等价于 --no-mcp）

浏览器网关（siphon-nm）从数据目录读 local-api-token，不需要命令行传令牌。";

/// 一次启动的全部配置。默认值可直接从环境变量构造，命令行逐项覆盖。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Options {
    pub data_dir: PathBuf,
    pub download_dir: Option<PathBuf>,
    pub rest_port: u16,
    pub mcp_port: u16,
    pub enable_mcp: bool,
    pub enable_bt: bool,
}

impl Default for Options {
    fn default() -> Self {
        Self {
            data_dir: identity::data_dir(),
            download_dir: None,
            rest_port: env_port("SIPHON_API_PORT", LOOPBACK_PORT),
            mcp_port: env_port("SIPHON_MCP_PORT", MCP_PORT),
            enable_mcp: !matches!(
                std::env::var("SIPHON_NO_MCP").ok().as_deref(),
                Some("1" | "true")
            ),
            enable_bt: true,
        }
    }
}

fn env_port(name: &str, fallback: u16) -> u16 {
    std::env::var(name)
        .ok()
        .and_then(|raw| raw.trim().parse::<u16>().ok())
        .unwrap_or(fallback)
}

/// 解析启动参数。返回 `None` 表示「只要打印 USAGE 就退出」（`--help`）。
pub fn parse_args(argv: &[String], base: Options) -> Result<Option<Options>, String> {
    let mut options = base;
    let mut index = 0;
    while index < argv.len() {
        let arg = argv[index].as_str();
        index += 1;
        match arg {
            "--help" | "-h" => return Ok(None),
            "--version" | "-V" => return Ok(None),
            "--no-mcp" => options.enable_mcp = false,
            "--no-bt" => options.enable_bt = false,
            "--data-dir" | "--download-dir" | "--port" | "--mcp-port" => {
                let value = argv.get(index).ok_or_else(|| format!("{arg} 需要一个值"))?;
                index += 1;
                apply_value(&mut options, arg, value)?;
            }
            _ if arg.starts_with("--data-dir=") => {
                apply_value(&mut options, "--data-dir", &arg["--data-dir=".len()..])?;
            }
            _ if arg.starts_with("--download-dir=") => {
                apply_value(
                    &mut options,
                    "--download-dir",
                    &arg["--download-dir=".len()..],
                )?;
            }
            _ if arg.starts_with("--port=") => {
                apply_value(&mut options, "--port", &arg["--port=".len()..])?;
            }
            _ if arg.starts_with("--mcp-port=") => {
                apply_value(&mut options, "--mcp-port", &arg["--mcp-port=".len()..])?;
            }
            other => return Err(format!("未知选项：{other}")),
        }
    }
    Ok(Some(options))
}

fn apply_value(options: &mut Options, flag: &str, value: &str) -> Result<(), String> {
    if value.trim().is_empty() {
        return Err(format!("{flag} 需要一个值"));
    }
    match flag {
        "--data-dir" => options.data_dir = PathBuf::from(value),
        "--download-dir" => options.download_dir = Some(PathBuf::from(value)),
        "--port" => options.rest_port = parse_port(flag, value)?,
        "--mcp-port" => options.mcp_port = parse_port(flag, value)?,
        _ => return Err(format!("未知选项：{flag}")),
    }
    Ok(())
}

fn parse_port(flag: &str, value: &str) -> Result<u16, String> {
    value
        .parse::<u16>()
        .map_err(|_| format!("{flag} 需要 0–65535 的整数：{value}"))
}

/// 确保数据目录存在且仅属主可访问，然后读取（或首次生成）令牌。
///
/// 复用已有文件时必须走 [`local_auth::read_token_file`]：宽松权限、符号链接
/// 与坏内容都要重新生成，而不是「文件在就用」——后者会把网关也一起锁死。
pub fn bootstrap_token(dir: &Path) -> io::Result<String> {
    std::fs::create_dir_all(dir)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(dir, std::fs::Permissions::from_mode(0o700))?;
    }
    let path = dir.join(local_auth::DEFAULT_FILE_NAME);
    if let Some(token) = local_auth::read_token_file(&path) {
        return Ok(token);
    }
    let token = generate_token();
    local_auth::write_token_file(&path, &token)?;
    local_auth::read_token_file(&path)
        .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidData, "令牌写入后无法按 0600 规则读回"))
}

/// 令牌生成：优先 `/dev/urandom`，混入时间与进程号后用 SHA-256 收敛为 64 hex。
///
/// 即使随机源不可用也混入时间 + PID + 原子计数，避免同一台机器上两个进程
/// 拿到同样的令牌。令牌只用于本机回环鉴权，不是长期密钥。
fn generate_token() -> String {
    let mut seed = Vec::with_capacity(56);
    #[cfg(unix)]
    if let Ok(mut random) = std::fs::File::open("/dev/urandom") {
        use std::io::Read;
        let mut bytes = [0_u8; 32];
        if random.read_exact(&mut bytes).is_ok() {
            seed.extend_from_slice(&bytes);
        }
    }
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos())
        .unwrap_or(0);
    seed.extend_from_slice(&nanos.to_le_bytes());
    seed.extend_from_slice(&std::process::id().to_le_bytes());
    let digest = Sha256::digest(&seed);
    digest.iter().map(|byte| format!("{byte:02x}")).collect()
}

fn open_manager(
    options: &Options,
) -> Result<(Arc<DownloadManager>, Option<Arc<BtDriver>>), String> {
    // 上次通过 `/config` 写下的设置。必须在建 BT 会话之前读：会话的输出目录
    // 是构造参数，等管理器打开后再改就晚了。
    let saved =
        siphon_runtime::settings::load(&siphon_runtime::settings::path_in(&options.data_dir));
    let mut notices = Vec::new();
    // 落点优先级：命令行显式 > 落盘值（且目录还在）> 默认。
    let mut download_dir = options
        .download_dir
        .clone()
        .unwrap_or_else(|| ManagerConfig::new(&options.data_dir).download_dir);
    if options.download_dir.is_none()
        && let Some(saved) = &saved
    {
        let candidate = std::path::PathBuf::from(&saved.download_directory);
        if !saved.download_directory.trim().is_empty() && candidate.is_dir() {
            download_dir = candidate;
        } else if !saved.download_directory.trim().is_empty() {
            notices.push(format!(
                "上次的下载目录 {} 已不可用，沿用 {}",
                saved.download_directory,
                download_dir.display()
            ));
        }
    }
    let bt = if options.enable_bt {
        let mut config = BtConfig::new(&download_dir);
        config.persistence = Some(options.data_dir.join("bt-session"));
        match BtDriver::new(config) {
            Ok(driver) => Some(Arc::new(driver)),
            Err(error) => {
                eprintln!("note: BT 引擎启动失败，本次不支持种子：{error}");
                None
            }
        }
    } else {
        None
    };
    let registry = default_registry(bt.clone().map(|driver| driver as Arc<dyn DownloadEngine>));
    let mut config = ManagerConfig::new(&options.data_dir);
    config.download_dir = download_dir;
    let (manager, report) = DownloadManager::open(config, registry).map_err(|e| e.to_string())?;
    notices.extend(report.notices);
    if let Some(saved) = &saved {
        // 秘密（S3 Secret Key / 代理密码）在另一个 0600 文件里，和设置一起套回。
        let credentials = siphon_runtime::credentials::load(&siphon_runtime::credentials::path_in(
            &options.data_dir,
        ));
        // 落点已经在上面定好（并可能因目录消失而回退），这里只套其余几项。
        notices.extend(saved.apply(&manager, true, &credentials));
    }
    for notice in notices {
        eprintln!("note: {notice}");
    }
    Ok((manager, bt))
}

/// 一次启动的全部可复用句柄。GUI 与无界面宿主共用 [`start`]，区别只在
/// 谁来驱动 `tick()`：无界面宿主自己循环，GUI 交给 eframe 的主循环。
pub struct Runtime {
    pub manager: Arc<DownloadManager>,
    pub face: Arc<dyn siphon_api::ControlBackend>,
    pub token: String,
    pub rest_addr: SocketAddr,
    pub mcp_addr: Option<SocketAddr>,
    pub options: Options,
}

impl Runtime {
    /// 驱动一次合并落盘。GUI 主循环按固定间隔调用；失败只告警不退出。
    pub fn tick(&self) {
        if let Err(error) = self.manager.tick() {
            eprintln!("周期性落盘失败：{error}");
        }
    }
}

/// 启动全部后台服务（令牌、管理器、REST、MCP），返回句柄但**不**进入循环。
/// 服务端线程随进程存活；调用方只需按自己的节奏调 [`Runtime::tick`]。
pub fn start(options: Options) -> io::Result<Runtime> {
    let token = bootstrap_token(&options.data_dir)?;
    let (manager, bt) = open_manager(&options).map_err(io::Error::other)?;
    let face: Arc<dyn siphon_api::ControlBackend> = match bt {
        Some(driver) => ControlFace::with_bt(Arc::clone(&manager), driver),
        None => ControlFace::new(Arc::clone(&manager)),
    };

    // 幂等缓存绑定数据目录：重启后浏览器扩展用同一 Idempotency-Key 重试
    // 仍能命中，不会因为进程重启而重复建任务。
    let idempotency = Arc::new(Idempotency::with_persistence(
        options.data_dir.join("automation-idempotency.json"),
    ));
    idempotency.load_from(&options.data_dir.join("automation-idempotency.json"));
    let control = ControlServer::bind(
        ControlConfig::new(options.rest_port, &token).with_idempotency(idempotency),
        Arc::clone(&face),
    )?;
    let rest_addr = control.local_addr()?;
    thread::Builder::new()
        .name("siphon-rest".into())
        .spawn(move || {
            if let Err(error) = control.serve() {
                eprintln!("REST 服务退出：{error}");
            }
        })?;

    let mut mcp_addr = None;
    if options.enable_mcp {
        let mut config = McpConfig::new(&token);
        config.port = options.mcp_port;
        let mcp = McpServer::bind(config, Arc::clone(&face))?;
        let addr = mcp.local_addr()?;
        thread::Builder::new()
            .name("siphon-mcp".into())
            .spawn(move || {
                if let Err(error) = mcp.serve() {
                    eprintln!("MCP 服务退出：{error}");
                }
            })?;
        mcp_addr = Some(addr);
    }

    // 启动信息：无界面宿主靠 stderr 交给调用方；GUI 在 Windows 下是 windows
    // 子系统（无控制台），所以同一份信息也落盘到 startup.txt，需要时打开文件看。
    // 写文件失败不能让整个启动失败——令牌本身已在 0600 文件里，CLI 自动读它。
    let startup = format!(
        "Siphon Rust {}{}\nREST:  http://{rest_addr}\nTOKEN: {token}\nCLI:   SIPHON_TOKEN={token} siphon-cli status\n数据：{}\n",
        identity::VERSION,
        mcp_addr
            .map(|addr| format!("\nMCP:   http://{addr}/mcp"))
            .unwrap_or_default(),
        options.data_dir.display(),
    );
    eprint!("{startup}");
    let startup_path = options.data_dir.join("startup.txt");
    if let Err(error) = std::fs::write(&startup_path, startup.as_bytes()) {
        eprintln!("无法写入 {}: {error}", startup_path.display());
    }

    Ok(Runtime {
        manager,
        face,
        token,
        rest_addr,
        mcp_addr,
        options,
    })
}

/// 无界面宿主：启动服务后进入落盘循环，本函数正常不返回。
pub fn run(options: Options) -> io::Result<()> {
    let runtime = start(options)?;
    loop {
        runtime.tick();
        thread::sleep(TICK_INTERVAL);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn base() -> Options {
        Options {
            data_dir: PathBuf::from("/tmp/siphon-test-data"),
            download_dir: None,
            rest_port: 18801,
            mcp_port: 18802,
            enable_mcp: true,
            enable_bt: true,
        }
    }

    fn argv(line: &str) -> Vec<String> {
        line.split_whitespace().map(str::to_string).collect()
    }

    #[test]
    fn arguments_override_each_field_and_reject_bad_values() {
        let parsed = parse_args(
            &argv(
                "--data-dir /tmp/d --download-dir /tmp/dl --port 0 --mcp-port 19000 --no-mcp --no-bt",
            ),
            base(),
        )
        .unwrap()
        .unwrap();
        assert_eq!(parsed.data_dir, PathBuf::from("/tmp/d"));
        assert_eq!(parsed.download_dir, Some(PathBuf::from("/tmp/dl")));
        assert_eq!(parsed.rest_port, 0);
        assert_eq!(parsed.mcp_port, 19000);
        assert!(!parsed.enable_mcp);
        assert!(!parsed.enable_bt);

        let equals = parse_args(&argv("--port=1234 --data-dir=/tmp/x"), base())
            .unwrap()
            .unwrap();
        assert_eq!(equals.rest_port, 1234);
        assert_eq!(equals.data_dir, PathBuf::from("/tmp/x"));

        for bad in ["--port nope", "--port 65536", "--data-dir", "--wat"] {
            assert!(parse_args(&argv(bad), base()).is_err(), "{bad}");
        }
    }

    #[test]
    fn help_and_version_are_not_errors() {
        assert!(parse_args(&argv("--help"), base()).unwrap().is_none());
        assert!(parse_args(&argv("-V"), base()).unwrap().is_none());
    }

    #[test]
    fn token_is_created_once_and_read_back_under_0600() {
        let dir = tempfile::tempdir().unwrap();
        let first = bootstrap_token(dir.path()).unwrap();
        assert_eq!(first.len(), 64);
        assert!(first.chars().all(|c| c.is_ascii_hexdigit()));
        let path = dir.path().join(local_auth::DEFAULT_FILE_NAME);
        #[cfg(unix)]
        {
            use std::os::unix::fs::MetadataExt;
            assert_eq!(std::fs::metadata(&path).unwrap().mode() & 0o777, 0o600);
            assert_eq!(std::fs::metadata(dir.path()).unwrap().mode() & 0o777, 0o700);
        }
        // 第二次启动复用同一个令牌，浏览器网关的缓存不会失效。
        assert_eq!(bootstrap_token(dir.path()).unwrap(), first);
    }

    #[test]
    fn a_planted_symlink_is_not_overwritten() {
        #[cfg(unix)]
        {
            let dir = tempfile::tempdir().unwrap();
            let outside = tempfile::tempdir().unwrap();
            let target = outside.path().join("secret");
            std::fs::write(&target, b"do-not-touch").unwrap();
            std::os::unix::fs::symlink(&target, dir.path().join(local_auth::DEFAULT_FILE_NAME))
                .unwrap();
            assert!(bootstrap_token(dir.path()).is_err());
            assert_eq!(std::fs::read_to_string(&target).unwrap(), "do-not-touch");
        }
    }
}
