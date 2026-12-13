//! SSH 族（scp / rsync / sftp）与 NFS 在管理器里的端到端行为。
//!
//! 全部用 `/bin/sh` 脚本冒充系统工具，因此这些测试**不联网、不挂载、不需要
//! ssh 凭据**。脚本从 argv 推出落点（scp/rsync/sftp 的最后一个参数分别是
//! `dest`、`dest`、`host`；sftp 的落点在批处理文件里），因此不需要给子进程
//! 注入环境变量。
//!
//! 这里验证的是四条最容易退化的语义：
//! 1. `scp` 退出码 0 但没写文件 → 任务必须是 `error`（完成判定不看退出码）；
//! 2. `sftp` 必须真的走 `-b` 批处理，且批处理文件跑完要删掉；
//! 3. NFS 是「挂载 → 拷贝 → 卸载」，卸载无论成败都要发生；
//! 4. `system` 必须排在 `curl` 之前 —— curl 也认 `scp://` / `sftp://`，
//!    但它是子进程实现、没有进度回调，只能杀进程取消。

#![cfg(unix)]

use std::fs;
use std::os::unix::fs::PermissionsExt;
use std::sync::Arc;
use std::time::{Duration, Instant};

use siphon_core::engine::EngineRegistry;
use siphon_core::model::{DownloadProtocol, TaskRecord};
use siphon_runtime::{
    DownloadManager, ManagerConfig, curl_driver, system_driver_with, system_driver_with_tools,
};
use tempfile::TempDir;

fn fake_binary(dir: &TempDir, name: &str, body: &str) -> String {
    let path = dir.path().join(name);
    fs::write(&path, format!("#!/bin/sh\n{body}\n")).unwrap();
    fs::set_permissions(&path, fs::Permissions::from_mode(0o755)).unwrap();
    path.to_string_lossy().into_owned()
}

fn manager_with(registry: EngineRegistry) -> (Arc<DownloadManager>, TempDir) {
    let store = TempDir::new().unwrap();
    let mut config = ManagerConfig::new(store.path());
    config.download_dir = store.path().join("downloads");
    fs::create_dir_all(&config.download_dir).unwrap();
    let (manager, _report) =
        DownloadManager::open_with(config, registry, Arc::new(siphon_protocols::NoFetcher))
            .unwrap();
    (manager, store)
}

fn wait_state(manager: &Arc<DownloadManager>, id: &str) -> String {
    let deadline = Instant::now() + Duration::from_secs(10);
    loop {
        let state = manager.get(id).map(|r| r.state).unwrap_or_default();
        if state == "completed" || state == "error" {
            return state;
        }
        if Instant::now() > deadline {
            panic!("任务停在 {state}（超时）");
        }
        std::thread::sleep(Duration::from_millis(10));
    }
}

fn add(manager: &Arc<DownloadManager>, id: &str, url: &str, proto: DownloadProtocol) -> String {
    let dest = manager.download_dir().join(format!("{id}.bin"));
    let record = TaskRecord::new(id, format!("{id}.bin"), url, dest.to_string_lossy(), proto);
    manager.add(record).unwrap();
    dest.to_string_lossy().into_owned()
}

/// 最后一个参数就是落点（scp/rsync 的参数尾巴都是 `[选项…] remote dest`）。
const SCP_SCRIPT: &str = r#"
for a in "$@"; do dest="$a"; done
printf 'scp-bytes' > "$dest"
"#;

#[test]
fn scp_writes_the_destination_and_completes() {
    let tools = TempDir::new().unwrap();
    let registry = EngineRegistry::new(vec![Arc::new(system_driver_with(
        Some(fake_binary(&tools, "scp", SCP_SCRIPT)),
        None::<String>,
        None::<String>,
    ))]);
    let (manager, _store) = manager_with(registry);
    let dest = add(
        &manager,
        "t-scp",
        "scp://user@host:2222/srv/a.bin",
        DownloadProtocol::Scp,
    );

    assert_eq!(wait_state(&manager, "t-scp"), "completed");
    assert_eq!(fs::read(&dest).unwrap(), b"scp-bytes");
    let record = manager.get("t-scp").unwrap();
    assert_eq!(record.total, 9);
    assert_eq!(record.downloaded, 9);
}

#[test]
fn a_zero_exit_without_a_file_is_an_error() {
    let tools = TempDir::new().unwrap();
    let registry = EngineRegistry::new(vec![Arc::new(system_driver_with(
        Some(fake_binary(&tools, "scp", "exit 0")),
        None::<String>,
        None::<String>,
    ))]);
    let (manager, _store) = manager_with(registry);
    add(
        &manager,
        "t-quiet",
        "scp://host/a.bin",
        DownloadProtocol::Scp,
    );

    assert_eq!(wait_state(&manager, "t-quiet"), "error");
    let message = manager.get("t-quiet").unwrap().error.unwrap_or_default();
    assert!(message.contains("目标文件不存在"), "{message}");
}

#[test]
fn a_failing_tool_reports_its_stderr() {
    let tools = TempDir::new().unwrap();
    let registry = EngineRegistry::new(vec![Arc::new(system_driver_with(
        Some(fake_binary(
            &tools,
            "scp",
            "echo 'Permission denied' >&2\nexit 1",
        )),
        None::<String>,
        None::<String>,
    ))]);
    let (manager, _store) = manager_with(registry);
    add(
        &manager,
        "t-deny",
        "scp://host/a.bin",
        DownloadProtocol::Scp,
    );

    assert_eq!(wait_state(&manager, "t-deny"), "error");
    let message = manager.get("t-deny").unwrap().error.unwrap_or_default();
    assert!(message.contains("Permission denied"), "{message}");
}

/// sftp 的落点写在批处理文件里（`get <remote> <dest>`），脚本从 `-b` 取它。
const SFTP_SCRIPT: &str = r#"
prev=''
batch=''
for a in "$@"; do
  if [ "$prev" = "-b" ]; then batch="$a"; fi
  prev="$a"
done
[ -s "$batch" ] || { echo 'batch missing' >&2; exit 2; }
# 批处理第一行是 `get <remote> <dest>`：第三个词就是落点。
set -- $(head -n 1 "$batch")
printf 'sftp-bytes' > "$3"
"#;

#[test]
fn sftp_runs_through_a_batch_file_and_cleans_it_up() {
    let tools = TempDir::new().unwrap();
    let registry = EngineRegistry::new(vec![Arc::new(system_driver_with(
        None::<String>,
        None::<String>,
        Some(fake_binary(&tools, "sftp", SFTP_SCRIPT)),
    ))]);
    let (manager, _store) = manager_with(registry);
    let dest = add(
        &manager,
        "t-sftp",
        "sftp://user@host/srv/a.bin",
        DownloadProtocol::Sftp,
    );

    assert_eq!(wait_state(&manager, "t-sftp"), "completed");
    assert_eq!(fs::read(&dest).unwrap(), b"sftp-bytes");
    // `-b` 的批处理文件是临时文件，跑完必须消失：留着会随每次任务堆在 /tmp。
    let leftovers: Vec<_> = fs::read_dir(std::env::temp_dir())
        .unwrap()
        .flatten()
        .filter(|e| {
            let name = e.file_name().to_string_lossy().into_owned();
            name.starts_with("siphon-sftp-") && name.ends_with(".batch")
        })
        .collect();
    assert!(leftovers.is_empty(), "{leftovers:?}");
}

#[test]
fn a_missing_sftp_tool_disables_the_protocol() {
    // 只装了 scp：`sftp://` 必须被如实拒绝，而不是落到 curl 去猜。
    let tools = TempDir::new().unwrap();
    let registry = EngineRegistry::new(vec![
        Arc::new(system_driver_with(
            Some(fake_binary(&tools, "scp", SCP_SCRIPT)),
            None::<String>,
            None::<String>,
        )),
        Arc::new(curl_driver()),
    ]);
    assert!(registry.can_accept(DownloadProtocol::Scp));
    assert!(!registry.can_accept(DownloadProtocol::Sftp));
}

/// `mount_nfs -o ro <spec> <mountpoint>`：脚本在挂载点里造一个 `a.bin`，
/// 并把调用记到预先烘进脚本文本的标记文件里。
fn mount_script(dir: &TempDir, marker: &std::path::Path) -> String {
    fake_binary(
        dir,
        "mount_nfs",
        &format!(
            r#"for a in "$@"; do mount="$a"; done
printf 'mounted\n' >> '{}'
mkdir -p "$mount"
printf 'nfs-bytes' > "$mount/a.bin"
"#,
            marker.display()
        ),
    )
}

const UMOUNT_SCRIPT_TEMPLATE: &str = r#"printf 'umounted\n' >> '{}'"#;

#[test]
fn nfs_mounts_copies_and_always_unmounts() {
    let tools = TempDir::new().unwrap();
    let marker = tools.path().join("calls.log");
    let umount_marker = tools.path().join("umount.log");
    fs::write(&marker, b"").unwrap();
    fs::write(&umount_marker, b"").unwrap();
    let registry = EngineRegistry::new(vec![Arc::new(system_driver_with_tools(
        None::<String>,
        None::<String>,
        None::<String>,
        Some(mount_script(&tools, &marker)),
        Some(fake_binary(
            &tools,
            "umount",
            &UMOUNT_SCRIPT_TEMPLATE.replace("{}", &umount_marker.to_string_lossy()),
        )),
    ))]);
    let (manager, _store) = manager_with(registry);
    let dest = add(
        &manager,
        "t-nfs",
        "nfs://nas/export/a.bin",
        DownloadProtocol::Nfs,
    );

    assert_eq!(wait_state(&manager, "t-nfs"), "completed");
    assert_eq!(fs::read(&dest).unwrap(), b"nfs-bytes");
    assert!(fs::read_to_string(&marker).unwrap().contains("mounted"));
    // 卸载必须发生：留着挂载点会让下一次同名挂载直接失败。
    assert!(
        fs::read_to_string(&umount_marker)
            .unwrap()
            .contains("umounted")
    );
}

#[test]
fn nfs_unmounts_even_when_the_copy_finds_nothing() {
    let tools = TempDir::new().unwrap();
    let marker = tools.path().join("calls.log");
    let umount_marker = tools.path().join("umount.log");
    fs::write(&marker, b"").unwrap();
    fs::write(&umount_marker, b"").unwrap();
    // 挂载成功但挂载点是空的：拷贝必然失败，卸载仍要跑。
    let empty_mount = fake_binary(
        &tools,
        "mount_nfs",
        &format!(
            r#"for a in "$@"; do mount="$a"; done
printf 'mounted\n' >> '{}'
mkdir -p "$mount"
"#,
            marker.display()
        ),
    );
    let registry = EngineRegistry::new(vec![Arc::new(system_driver_with_tools(
        None::<String>,
        None::<String>,
        None::<String>,
        Some(empty_mount),
        Some(fake_binary(
            &tools,
            "umount",
            &UMOUNT_SCRIPT_TEMPLATE.replace("{}", &umount_marker.to_string_lossy()),
        )),
    ))]);
    let (manager, _store) = manager_with(registry);
    add(
        &manager,
        "t-nfs-empty",
        "nfs://nas/export",
        DownloadProtocol::Nfs,
    );

    assert_eq!(wait_state(&manager, "t-nfs-empty"), "error");
    assert!(
        fs::read_to_string(&umount_marker)
            .unwrap()
            .contains("umounted")
    );
}

#[test]
fn the_default_registry_prefers_system_over_curl() {
    // curl 也认 `scp://` / `sftp://`：顺序错了就会被它抢走，代价是没有进度
    // 回调、取消只能杀进程。
    let registry = siphon_runtime::default_registry(None);
    if registry.can_accept(DownloadProtocol::Scp) {
        let engine = registry.engine_for(DownloadProtocol::Scp).unwrap();
        assert_ne!(engine.name(), "curl");
    }
    // curl 必须排在「参与协议路由」的最后一名：它什么都认，排前面就没人能轮到。
    // 后面两个（yt-dlp / gallery-dl）不参与协议路由，`supports()` 恒为 false。
    let names = registry.names();
    let curl_at = names.iter().position(|n| *n == "curl").unwrap();
    assert_eq!(curl_at, names.len() - 3, "{names:?}");
}
