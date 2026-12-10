//! SSH 族与 NFS 的「系统工具桥」：`scp` / `rsync` / `mount_nfs`。
//!
//! 移植自 `macos/Sources/Siphon/Engines/External/SystemTransferEngine.swift`。
//!
//! **为什么起子进程而不是内嵌 SSH**：`russh` 会拖进一整套异步栈与加密实现，
//! 而 `scp` / `rsync` 是 macOS 与主流 Linux 都装着的（OpenSSH 自带）。
//! Swift 版同样这么做。Rust 版与 Swift 版的一处差异是 **SFTP**：Swift 靠
//! aria2 的 libssh2，Rust 版没有 aria2，因此 SFTP 走 `sftp` 批处理
//! （[`SystemProtocol::Sftp`]）—— 或者交给 curl 的 sftp 支持（curl 编译带
//! libssh2 时可用，`curl --version` 的 Protocols 里有 `sftp`）。
//!
//! # 三条必须记住的语义
//!
//! 1. **scp 不支持续传**。限速改变时重启它等于从头再传，所以新限速只对下一次
//!    开始生效（rsync 有 `--partial`，重启很便宜）。
//! 2. **完成判定不靠退出码**：scp/rsync 都带 `-q`，拿不到字节数，退出码 0 也
//!    可能什么都没写。至少要有一个**非空普通文件**才算完成。
//! 3. **限速单位各不相同**：rsync 的 `--bwlimit` 是 KiB/s，scp 的 `-l` 是
//!    Kbit/s（字节 × 8 ÷ 1024 ≈ 除以 128），sftp 没有限速参数（如实不承诺）。

use std::fs;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::sync::atomic::AtomicBool;
use std::time::{Duration, Instant};

use siphon_core::throttle::TokenBucket;
use siphon_protocols::uri::Uri;

use crate::child::{self, LineFn};
use crate::engine::{Cancel, Outcome, Progress};
use crate::error::CurlError;
use crate::tools;

/// 本引擎承接的协议族。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SystemProtocol {
    Scp,
    Rsync,
    Sftp,
    Nfs,
    /// 老存档里的 `afp://`：现代 macOS 已移除 AFP，明确让用户改用 smb。
    Afp,
}

impl SystemProtocol {
    pub fn parse(scheme: &str) -> Option<Self> {
        match scheme.to_ascii_lowercase().as_str() {
            "scp" => Some(Self::Scp),
            "rsync" => Some(Self::Rsync),
            "sftp" => Some(Self::Sftp),
            "nfs" => Some(Self::Nfs),
            "afp" => Some(Self::Afp),
            _ => None,
        }
    }
}

/// 一次 SSH 族/NFS 传输。
#[derive(Clone, Debug)]
pub struct SystemRequest {
    pub source: String,
    pub dest: PathBuf,
    pub protocol: SystemProtocol,
    pub speed_limit: Option<i64>,
    pub cancel: Option<Arc<AtomicBool>>,
    /// 子进程环境（代理、测试用的假落点）。
    pub env: Vec<(String, String)>,
    pub poll_interval: Duration,
}

impl SystemRequest {
    pub fn new(
        source: impl Into<String>,
        dest: impl Into<PathBuf>,
        protocol: SystemProtocol,
    ) -> Self {
        Self {
            source: source.into(),
            dest: dest.into(),
            protocol,
            speed_limit: None,
            cancel: None,
            env: Vec::new(),
            poll_interval: Duration::from_millis(250),
        }
    }
}

/// 系统工具桥。
#[derive(Clone, Debug)]
pub struct SystemTransferEngine {
    scp: Option<String>,
    rsync: Option<String>,
    sftp: Option<String>,
    mount_nfs: Option<String>,
    umount: Option<String>,
}

impl Default for SystemTransferEngine {
    fn default() -> Self {
        Self::new()
    }
}

impl SystemTransferEngine {
    pub fn new() -> Self {
        Self {
            scp: tools::resolve("SIPHON_SCP_PATH", "scp", &["/usr/bin/scp", "/bin/scp"]),
            rsync: tools::resolve(
                "SIPHON_RSYNC_PATH",
                "rsync",
                &["/usr/bin/rsync", "/bin/rsync"],
            ),
            sftp: tools::resolve("SIPHON_SFTP_PATH", "sftp", &["/usr/bin/sftp", "/bin/sftp"]),
            mount_nfs: tools::resolve(
                "SIPHON_MOUNT_NFS_PATH",
                "mount_nfs",
                &["/sbin/mount_nfs", "/usr/sbin/mount_nfs"],
            ),
            umount: tools::resolve(
                "SIPHON_UMOUNT_PATH",
                "umount",
                &["/sbin/umount", "/usr/bin/umount"],
            ),
        }
    }

    /// 测试/自定义路径用。
    pub fn with_tools(
        mut self,
        scp: Option<impl Into<String>>,
        rsync: Option<impl Into<String>>,
        sftp: Option<impl Into<String>>,
    ) -> Self {
        self.scp = scp.map(Into::into);
        self.rsync = rsync.map(Into::into);
        self.sftp = sftp.map(Into::into);
        self
    }

    /// NFS 的两个工具单独注入：测试里只有它们需要冒充（其余三个也是假的，
    /// 但 NFS 路径走的是 `mount -o ro` + 卸载，与 SSH 族是两套参数）。
    pub fn with_mount_tools(
        mut self,
        mount_nfs: Option<impl Into<String>>,
        umount: Option<impl Into<String>>,
    ) -> Self {
        self.mount_nfs = mount_nfs.map(Into::into);
        self.umount = umount.map(Into::into);
        self
    }

    /// 该协议在本机有没有可用的承接工具。
    pub fn available(&self, protocol: SystemProtocol) -> bool {
        match protocol {
            SystemProtocol::Scp => self.scp.is_some(),
            SystemProtocol::Rsync => self.rsync.is_some(),
            SystemProtocol::Sftp => self.sftp.is_some(),
            SystemProtocol::Nfs => self.mount_nfs.is_some() && self.umount.is_some(),
            // AFP 永远不可用：现代 macOS 移除了 mount_afp。
            SystemProtocol::Afp => false,
        }
    }

    /// 跑一次传输。
    pub fn transfer(
        &self,
        req: &SystemRequest,
        cancel: &Cancel,
        progress: &mut dyn FnMut(Progress),
    ) -> Result<Outcome, CurlError> {
        match req.protocol {
            SystemProtocol::Afp => Err(CurlError::ToolFailed {
                tool: "afp",
                message: "AFP 已被现代 macOS 移除，请改用 smb:// 链接（会自动转换）".into(),
            }),
            SystemProtocol::Nfs => self.mount_and_copy(req, cancel, progress),
            SystemProtocol::Sftp => self.run_sftp(req, cancel, progress),
            SystemProtocol::Scp | SystemProtocol::Rsync => self.run_ssh(req, cancel, progress),
        }
    }

    fn run_ssh(
        &self,
        req: &SystemRequest,
        cancel: &Cancel,
        progress: &mut dyn FnMut(Progress),
    ) -> Result<Outcome, CurlError> {
        let (program, args) = match req.protocol {
            SystemProtocol::Rsync => (
                self.rsync.clone().ok_or(CurlError::ToolMissing {
                    tool: "rsync",
                    path: "RSYNC".into(),
                })?,
                rsync_arguments(req)?,
            ),
            _ => (
                self.scp.clone().ok_or(CurlError::ToolMissing {
                    tool: "scp",
                    path: "SCP".into(),
                })?,
                scp_arguments(req)?,
            ),
        };
        if let Some(parent) = req.dest.parent()
            && !parent.as_os_str().is_empty()
        {
            fs::create_dir_all(parent)?;
        }
        let start_bytes = fs::metadata(&req.dest).map(|m| m.len() as i64).unwrap_or(0);
        let no_lines: LineFn = Arc::new(|_| {});
        let mut last_bytes = start_bytes;
        let mut last_time = Instant::now();
        let mut on_tick = || {
            let actual = fs::metadata(&req.dest).map(|m| m.len() as i64).unwrap_or(0);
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
            &program,
            &args,
            &req.env,
            cancel,
            req.poll_interval,
            no_lines,
            &mut on_tick,
        )?;
        if outcome.cancelled {
            return Ok(Outcome {
                bytes: fs::metadata(&req.dest).map(|m| m.len() as i64).unwrap_or(0),
                resumed_from: start_bytes,
                cancelled: true,
            });
        }
        if !outcome.succeeded() {
            return Err(CurlError::ToolFailed {
                tool: if req.protocol == SystemProtocol::Rsync {
                    "rsync"
                } else {
                    "scp"
                },
                message: if outcome.stderr.trim().is_empty() {
                    format!("退出码 {:?}", outcome.code)
                } else {
                    outcome.stderr.trim().to_string()
                },
            });
        }
        // scp/rsync 都带 `-q`，退出码 0 也可能什么都没写。
        let bytes = regular_file_len(&req.dest)?;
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

    fn run_sftp(
        &self,
        req: &SystemRequest,
        cancel: &Cancel,
        progress: &mut dyn FnMut(Progress),
    ) -> Result<Outcome, CurlError> {
        let program = self.sftp.clone().ok_or(CurlError::ToolMissing {
            tool: "sftp",
            path: "SFTP".into(),
        })?;
        if let Some(parent) = req.dest.parent()
            && !parent.as_os_str().is_empty()
        {
            fs::create_dir_all(parent)?;
        }
        let plan = sftp_plan(req)?;
        let start_bytes = fs::metadata(&req.dest).map(|m| m.len() as i64).unwrap_or(0);
        let no_lines: LineFn = Arc::new(|_| {});
        let mut last_bytes = start_bytes;
        let mut on_tick = || {
            let actual = fs::metadata(&req.dest).map(|m| m.len() as i64).unwrap_or(0);
            if actual != last_bytes {
                progress(Progress {
                    downloaded: actual,
                    total: None,
                    speed: 0,
                });
                last_bytes = actual;
            }
        };
        let outcome = child::run(
            &program,
            &plan.args,
            &req.env,
            cancel,
            req.poll_interval,
            no_lines,
            &mut on_tick,
        );
        plan.cleanup();
        let outcome = outcome?;
        if outcome.cancelled {
            return Ok(Outcome {
                bytes: fs::metadata(&req.dest).map(|m| m.len() as i64).unwrap_or(0),
                resumed_from: start_bytes,
                cancelled: true,
            });
        }
        if !outcome.succeeded() {
            return Err(CurlError::ToolFailed {
                tool: "sftp",
                message: if outcome.stderr.trim().is_empty() {
                    format!("退出码 {:?}", outcome.code)
                } else {
                    outcome.stderr.trim().to_string()
                },
            });
        }
        let bytes = regular_file_len(&req.dest)?;
        Ok(Outcome {
            bytes,
            resumed_from: start_bytes,
            cancelled: false,
        })
    }

    /// NFS：挂载只读 → 分块拷贝（令牌桶即时生效）→ 卸载。
    ///
    /// 不用 `fs::copy`：那是一次不可打断的内核拷贝，限速器没有介入点。
    fn mount_and_copy(
        &self,
        req: &SystemRequest,
        cancel: &Cancel,
        progress: &mut dyn FnMut(Progress),
    ) -> Result<Outcome, CurlError> {
        let (mount_tool, umount_tool) = match (&self.mount_nfs, &self.umount) {
            (Some(m), Some(u)) => (m.clone(), u.clone()),
            _ => {
                return Err(CurlError::ToolMissing {
                    tool: "mount_nfs",
                    path: "MOUNT_NFS".into(),
                });
            }
        };
        static SEQ: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(1);
        let mount_point = std::env::temp_dir().join(format!(
            "siphon-mount-{}-{}",
            std::process::id(),
            SEQ.fetch_add(1, std::sync::atomic::Ordering::Relaxed)
        ));
        fs::create_dir_all(&mount_point)?;
        let spec = nfs_specifier(&req.source)?;
        let args = vec![
            "-o".to_string(),
            "ro".to_string(),
            spec,
            mount_point.to_string_lossy().into_owned(),
        ];
        let no_lines: LineFn = Arc::new(|_| {});
        let mounted = child::run(
            &mount_tool,
            &args,
            &req.env,
            cancel,
            req.poll_interval,
            no_lines,
            &mut || {},
        )?;
        if !mounted.succeeded() {
            let _ = fs::remove_dir_all(&mount_point);
            return Err(CurlError::ToolFailed {
                tool: "mount_nfs",
                message: format!("mount 失败（需要本机挂载权限）：{}", mounted.stderr.trim()),
            });
        }
        let result = copy_mounted(req, &mount_point, cancel, progress);
        // 无论成败都卸载：留着挂载点会让下次同名挂载失败。
        let _ = child::run(
            &umount_tool,
            &[mount_point.to_string_lossy().into_owned()],
            &[],
            &Cancel::default(),
            req.poll_interval,
            Arc::new(|_| {}),
            &mut || {},
        );
        let _ = fs::remove_dir_all(&mount_point);
        result
    }
}

fn regular_file_len(path: &Path) -> Result<i64, CurlError> {
    match fs::metadata(path) {
        Ok(meta) if meta.is_file() && meta.len() > 0 => Ok(meta.len() as i64),
        Ok(_) => Err(CurlError::ToolFailed {
            tool: "ssh",
            message: format!("已退出，但目标不是非空普通文件：{}", path.display()),
        }),
        Err(error) => Err(CurlError::ToolFailed {
            tool: "ssh",
            message: format!("已退出，但目标文件不存在（{error}）：{}", path.display()),
        }),
    }
}

fn copy_mounted(
    req: &SystemRequest,
    mount_point: &Path,
    cancel: &Cancel,
    progress: &mut dyn FnMut(Progress),
) -> Result<Outcome, CurlError> {
    let source = mounted_source(mount_point, &req.source)?;
    let total = fs::metadata(&source).map(|m| m.len() as i64).unwrap_or(0);
    if let Some(parent) = req.dest.parent()
        && !parent.as_os_str().is_empty()
    {
        fs::create_dir_all(parent)?;
    }
    let _ = fs::remove_file(&req.dest);
    let mut input = fs::File::open(&source)?;
    let mut output = fs::File::create(&req.dest)?;
    let bucket = TokenBucket::new(req.speed_limit, Instant::now());
    let mut buffer = vec![0u8; 1 << 20];
    let mut written = 0i64;
    loop {
        if cancel.is_cancelled() {
            return Ok(Outcome {
                bytes: written,
                resumed_from: 0,
                cancelled: true,
            });
        }
        let read = std::io::Read::read(&mut input, &mut buffer)?;
        if read == 0 {
            break;
        }
        std::io::Write::write_all(&mut output, &buffer[..read])?;
        written += read as i64;
        bucket.consume(read as u64);
        progress(Progress {
            downloaded: written,
            total: (total > 0).then_some(total),
            speed: 0,
        });
    }
    std::io::Write::flush(&mut output)?;
    Ok(Outcome {
        bytes: written,
        resumed_from: 0,
        cancelled: false,
    })
}

/// 挂载点里找源：先按 URL 末段，找不到就取第一个条目（与 Swift 版一致）。
fn mounted_source(mount_point: &Path, source: &str) -> Result<PathBuf, CurlError> {
    let wanted = Uri::parse_opt(source)
        .map(|u| u.last_path_component())
        .unwrap_or_default();
    if !wanted.is_empty() {
        let candidate = mount_point.join(&wanted);
        if candidate.exists() {
            return Ok(candidate);
        }
    }
    let mut entries: Vec<PathBuf> = fs::read_dir(mount_point)
        .map_err(CurlError::Io)?
        .flatten()
        .map(|entry| entry.path())
        .collect();
    entries.sort();
    entries.into_iter().next().ok_or(CurlError::ToolFailed {
        tool: "nfs",
        message: "挂载点为空".into(),
    })
}

/// 远程路径：`Uri::path()` 是**百分号编码原文**，而 scp/sftp 要的是真空格。
///
/// 不解码就会去传一个名叫 `a%20b.bin` 的文件（远端没有这个文件）。
fn remote_path(uri: &Uri) -> String {
    if uri.path().is_empty() {
        "/".to_string()
    } else {
        siphon_protocols::percent::decode_lossy(uri.path())
    }
}

/// `scp://user@host:2222/path` → `user@host:/path`。
pub fn remote_specifier(source: &str) -> Result<String, CurlError> {
    let uri = Uri::parse(source).map_err(|error| CurlError::ToolFailed {
        tool: "scp",
        message: format!("URL 无法解析：{error}"),
    })?;
    let host = match uri.userinfo() {
        Some(user) if !user.is_empty() => format!("{user}@{}", uri.host()),
        _ => uri.host().to_string(),
    };
    if host.is_empty() {
        return Err(CurlError::ToolFailed {
            tool: "scp",
            message: "URL 缺少主机名".into(),
        });
    }
    Ok(format!("{host}:{}", remote_path(&uri)))
}

/// `nfs://host/export` → `host:/export`。
pub fn nfs_specifier(source: &str) -> Result<String, CurlError> {
    remote_specifier(source).map_err(|_| CurlError::ToolFailed {
        tool: "nfs",
        message: format!("NFS 地址无法解析：{source}"),
    })
}

/// rsync 参数。`--bwlimit` 是 **KiB/s**。
pub fn rsync_arguments(req: &SystemRequest) -> Result<Vec<String>, CurlError> {
    let remote = remote_specifier(&req.source)?;
    let mut args: Vec<String> = vec!["-q".into(), "--partial".into(), "--protect-args".into()];
    if let Some(limit) = req.speed_limit
        && limit > 0
    {
        args.push("--bwlimit".into());
        args.push((limit / 1024).max(1).to_string());
    }
    args.push(remote);
    args.push(req.dest.to_string_lossy().into_owned());
    Ok(args)
}

/// scp 参数。`-l` 是 **Kbit/s**（字节 × 8 ÷ 1024 ≈ ÷128）。
pub fn scp_arguments(req: &SystemRequest) -> Result<Vec<String>, CurlError> {
    let remote = remote_specifier(&req.source)?;
    let uri = Uri::parse(&req.source).ok();
    let mut args: Vec<String> = vec![
        "-q".into(),
        "-o".into(),
        "BatchMode=yes".into(),
        "-o".into(),
        "StrictHostKeyChecking=accept-new".into(),
        "-o".into(),
        "ConnectTimeout=15".into(),
    ];
    if let Some(port) = uri.as_ref().and_then(|u| u.port()) {
        args.push("-P".into());
        args.push(port.to_string());
    }
    if let Some(limit) = req.speed_limit
        && limit > 0
    {
        args.push("-l".into());
        args.push((limit / 128).max(1).to_string());
    }
    args.push(remote);
    args.push(req.dest.to_string_lossy().into_owned());
    Ok(args)
}

/// sftp 的执行计划：一个批处理文件 + 参数。
///
/// 注意 `-c` 在 OpenSSH `sftp` 里是 **cipher**，不是命令；批处理只能走
/// `-b <file>`。因此这里先把 `get` 写进临时文件，结束后删掉。
pub struct SftpPlan {
    pub args: Vec<String>,
    pub batch: PathBuf,
}

impl SftpPlan {
    /// 清理临时批处理文件。
    pub fn cleanup(&self) {
        let _ = fs::remove_file(&self.batch);
    }
}

pub fn sftp_plan(req: &SystemRequest) -> Result<SftpPlan, CurlError> {
    let uri = Uri::parse(&req.source).map_err(|error| CurlError::ToolFailed {
        tool: "sftp",
        message: format!("URL 无法解析：{error}"),
    })?;
    let host = match uri.userinfo() {
        Some(user) if !user.is_empty() => format!("{user}@{}", uri.host()),
        _ => uri.host().to_string(),
    };
    if host.is_empty() {
        return Err(CurlError::ToolFailed {
            tool: "sftp",
            message: "URL 缺少主机名".into(),
        });
    }
    let remote = remote_path(&uri);
    static SEQ: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(1);
    let batch = std::env::temp_dir().join(format!(
        "siphon-sftp-{}-{}.batch",
        std::process::id(),
        SEQ.fetch_add(1, std::sync::atomic::Ordering::Relaxed)
    ));
    // 批处理里路径含空格要加引号；`get` 是 sftp 的内建命令。
    fs::write(
        &batch,
        format!(
            "get {} {}\n",
            quote_sftp(&remote),
            quote_sftp(&req.dest.to_string_lossy())
        ),
    )?;
    let mut args: Vec<String> = vec![
        "-q".into(),
        "-b".into(),
        batch.to_string_lossy().into_owned(),
        "-o".into(),
        "BatchMode=yes".into(),
        "-o".into(),
        "StrictHostKeyChecking=accept-new".into(),
        "-o".into(),
        "ConnectTimeout=15".into(),
    ];
    if let Some(port) = uri.port() {
        args.push("-P".into());
        args.push(port.to_string());
    }
    args.push(host);
    Ok(SftpPlan { args, batch })
}

fn quote_sftp(text: &str) -> String {
    if text.contains(char::is_whitespace) {
        format!("\"{}\"", text.replace('"', "\\\""))
    } else {
        text.to_string()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn request(source: &str, protocol: SystemProtocol) -> SystemRequest {
        SystemRequest::new(source, "/tmp/out.bin", protocol)
    }

    #[test]
    fn scp_urls_become_remote_specifiers() {
        assert_eq!(
            remote_specifier("scp://user@host:2222/srv/a.bin").unwrap(),
            "user@host:/srv/a.bin"
        );
        assert_eq!(remote_specifier("scp://user@host").unwrap(), "user@host:/");
        assert_eq!(
            remote_specifier("rsync://backup@nas/data/a.bin").unwrap(),
            "backup@nas:/data/a.bin"
        );
        // 没有主机名时不编一个出来。
        assert!(remote_specifier("scp:///path").is_err());
    }

    #[test]
    fn rsync_bwlimit_is_kib_and_scp_l_is_kbit() {
        let mut rsync = request("rsync://host/a", SystemProtocol::Rsync);
        rsync.speed_limit = Some(500 * 1024);
        let args = rsync_arguments(&rsync).unwrap();
        let at = args.iter().position(|a| a == "--bwlimit").unwrap();
        assert_eq!(args[at + 1], "500");

        // 不足 1 KiB 也要给 1（0 在 rsync 里是「不限速」）。
        rsync.speed_limit = Some(10);
        let args = rsync_arguments(&rsync).unwrap();
        let at = args.iter().position(|a| a == "--bwlimit").unwrap();
        assert_eq!(args[at + 1], "1");

        let mut scp = request("scp://host/a", SystemProtocol::Scp);
        scp.speed_limit = Some(1280); // 1280 B/s ≈ 10 Kbit/s
        let args = scp_arguments(&scp).unwrap();
        let at = args.iter().position(|a| a == "-l").unwrap();
        assert_eq!(args[at + 1], "10");
    }

    #[test]
    fn scp_forwards_the_port_and_never_asks_for_a_password() {
        let req = request("scp://user@host:2222/a", SystemProtocol::Scp);
        let args = scp_arguments(&req).unwrap();
        let at = args.iter().position(|a| a == "-P").unwrap();
        assert_eq!(args[at + 1], "2222");
        assert!(args.iter().any(|a| a == "BatchMode=yes"), "{args:?}");
        assert!(args.iter().any(|a| a == "StrictHostKeyChecking=accept-new"));
        assert_eq!(args.last().unwrap(), "/tmp/out.bin");
    }

    #[test]
    fn sftp_uses_a_batch_file_because_dash_c_is_the_cipher() {
        // URL 里的空格写成 `%20`；交给 sftp 的必须是解码后的真空格路径。
        let req = request("sftp://user@host:2222/srv/a%20b.bin", SystemProtocol::Sftp);
        let plan = sftp_plan(&req).unwrap();
        let args = plan.args.join(" ");
        assert!(args.contains("-b "), "{args}");
        assert!(
            !args.contains(" -c "),
            "sftp 的 -c 是 cipher，不能当命令：{args}"
        );
        assert!(args.contains("-P 2222"), "{args}");
        assert_eq!(plan.args.last().unwrap(), "user@host");
        let batch = fs::read_to_string(&plan.batch).unwrap();
        assert!(batch.starts_with("get "), "{batch}");
        // 含空格的路径要引起来，否则 sftp 会把后半段当成第二个参数；
        // 而且必须是解码后的 `a b.bin`，不能是 `a%20b.bin`。
        assert!(
            batch.contains("/srv/a b.bin") && batch.contains('"'),
            "{batch}"
        );
        plan.cleanup();
        assert!(!plan.batch.exists());
    }

    #[test]
    fn availability_reflects_the_injected_tools() {
        let none =
            SystemTransferEngine::new().with_tools(None::<String>, None::<String>, None::<String>);
        for protocol in [
            SystemProtocol::Scp,
            SystemProtocol::Rsync,
            SystemProtocol::Sftp,
            SystemProtocol::Nfs,
        ] {
            // 构造时可能从 PATH 里找到真工具，所以这里只断言注入后为 None 的项。
            if matches!(protocol, SystemProtocol::Nfs) {
                continue;
            }
            assert!(!none.available(protocol), "{protocol:?}");
        }
        assert!(!none.available(SystemProtocol::Afp), "AFP 永远不可用");
    }

    #[test]
    fn afp_points_the_user_at_smb() {
        let engine = SystemTransferEngine::new();
        let req = request("afp://nas/share/a.bin", SystemProtocol::Afp);
        let error = engine
            .transfer(&req, &Cancel::default(), &mut |_| {})
            .unwrap_err();
        let text = error.to_string();
        assert!(text.contains("smb://"), "{text}");
    }

    #[test]
    fn protocol_parsing_covers_the_ssh_family() {
        assert_eq!(SystemProtocol::parse("SCP"), Some(SystemProtocol::Scp));
        assert_eq!(SystemProtocol::parse("rsync"), Some(SystemProtocol::Rsync));
        assert_eq!(SystemProtocol::parse("nfs"), Some(SystemProtocol::Nfs));
        assert_eq!(SystemProtocol::parse("http"), None);
    }
}

/// 真起子进程的用例：用 `/bin/sh` 脚本冒充 scp / rsync / sftp / mount_nfs。
#[cfg(all(test, unix))]
mod process_tests {
    use super::*;
    use std::os::unix::fs::PermissionsExt;
    use tempfile::TempDir;

    fn fake(dir: &TempDir, name: &str, script: &str) -> String {
        let path = dir.path().join(name);
        fs::write(&path, format!("#!/bin/sh\n{script}\n")).unwrap();
        fs::set_permissions(&path, fs::Permissions::from_mode(0o755)).unwrap();
        path.to_string_lossy().into_owned()
    }

    fn request(dir: &TempDir, protocol: SystemProtocol) -> SystemRequest {
        let dest = dir.path().join("pulled.bin");
        let mut req = SystemRequest::new("scp://user@host/srv/a.bin", &dest, protocol);
        req.poll_interval = Duration::from_millis(20);
        req.env = vec![("FAKE_DEST".to_string(), dest.to_string_lossy().into_owned())];
        req
    }

    #[test]
    fn scp_success_requires_a_non_empty_file() {
        let dir = TempDir::new().unwrap();
        let bin = fake(&dir, "scp", "printf 'payload' > \"$FAKE_DEST\"");
        let engine =
            SystemTransferEngine::new().with_tools(Some(bin), None::<String>, None::<String>);
        let req = request(&dir, SystemProtocol::Scp);
        let mut seen = Vec::new();
        let outcome = engine
            .transfer(&req, &Cancel::default(), &mut |p| seen.push(p))
            .unwrap();
        assert_eq!(outcome.bytes, 7);
        assert_eq!(fs::read(&req.dest).unwrap(), b"payload");
        assert_eq!(seen.last().unwrap().total, Some(7));
    }

    #[test]
    fn scp_exit_zero_without_a_file_is_an_error() {
        let dir = TempDir::new().unwrap();
        let bin = fake(&dir, "scp", "exit 0");
        let engine =
            SystemTransferEngine::new().with_tools(Some(bin), None::<String>, None::<String>);
        let req = request(&dir, SystemProtocol::Scp);
        let error = engine
            .transfer(&req, &Cancel::default(), &mut |_| {})
            .unwrap_err();
        // 两种情况都是「退出码 0 但没东西可交」：文件根本不存在，或存在但不是
        // 非空普通文件（目录、空文件）。
        let message = error.to_string();
        assert!(
            message.contains("非空普通文件") || message.contains("目标文件不存在"),
            "{message}"
        );
    }

    #[test]
    fn non_zero_exit_carries_the_stderr_tail() {
        let dir = TempDir::new().unwrap();
        let bin = fake(&dir, "scp", "printf 'Permission denied\\n' >&2; exit 1");
        let engine =
            SystemTransferEngine::new().with_tools(Some(bin), None::<String>, None::<String>);
        let req = request(&dir, SystemProtocol::Scp);
        let error = engine
            .transfer(&req, &Cancel::default(), &mut |_| {})
            .unwrap_err();
        assert!(error.to_string().contains("Permission denied"), "{error}");
    }

    #[test]
    fn cancel_returns_a_cancelled_outcome() {
        let dir = TempDir::new().unwrap();
        let bin = fake(&dir, "scp", "sleep 30");
        let engine =
            SystemTransferEngine::new().with_tools(Some(bin), None::<String>, None::<String>);
        let req = request(&dir, SystemProtocol::Scp);
        let cancel = Cancel::default();
        let flag = cancel.clone();
        let killer = std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(150));
            flag.cancel();
        });
        let outcome = engine
            .transfer(&req, &cancel, &mut |_| {})
            .unwrap_or_else(|e| panic!("{e:?}"));
        killer.join().unwrap();
        assert!(outcome.cancelled, "{outcome:?}");
    }

    #[test]
    fn sftp_batch_file_is_actually_used_by_the_process() {
        let dir = TempDir::new().unwrap();
        // 假 sftp：从 `-b` 指向的批处理文件里读 `get <remote> <local>`，
        // 把内容写到 local，从而证明批处理内容的格式是对的。
        let bin = fake(
            &dir,
            "sftp",
            r#"prev=''
batch=''
for a in "$@"; do
  if [ "$prev" = "-b" ]; then batch="$a"; fi
  prev="$a"
done
set -- $(cat "$batch")
printf 'from-batch' > "$3""#,
        );
        let engine =
            SystemTransferEngine::new().with_tools(None::<String>, None::<String>, Some(bin));
        let req = request(&dir, SystemProtocol::Sftp);
        let outcome = engine
            .transfer(&req, &Cancel::default(), &mut |_| {})
            .unwrap();
        assert_eq!(outcome.bytes, 10);
        assert_eq!(fs::read(&req.dest).unwrap(), b"from-batch");
        // 批处理文件跑完就删，别在 temp 里堆垃圾。
        assert!(
            !std::env::temp_dir()
                .read_dir()
                .unwrap()
                .flatten()
                .any(|e| e.file_name().to_string_lossy().starts_with("siphon-sftp-"))
        );
    }

    #[test]
    fn nfs_mounts_copies_and_unmounts() {
        let dir = TempDir::new().unwrap();
        // 假 mount_nfs：参数是 `-o ro <spec> <mountpoint>`，往挂载点写一个文件。
        let mount = fake(
            &dir,
            "mount_nfs",
            r#"set -- "$@"
printf 'nfs-bytes' > "$4/a.bin""#,
        );
        let umount = fake(&dir, "umount", "exit 0");
        let mut engine =
            SystemTransferEngine::new().with_tools(None::<String>, None::<String>, None::<String>);
        engine.mount_nfs = Some(mount);
        engine.umount = Some(umount);

        let mut req = SystemRequest::new(
            "nfs://nas/export/a.bin",
            dir.path().join("got.bin"),
            SystemProtocol::Nfs,
        );
        req.poll_interval = Duration::from_millis(20);
        let outcome = engine
            .transfer(&req, &Cancel::default(), &mut |_| {})
            .unwrap();
        assert_eq!(outcome.bytes, 9);
        assert_eq!(fs::read(&req.dest).unwrap(), b"nfs-bytes");
    }
}
