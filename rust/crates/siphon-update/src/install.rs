//! 替换应用包并重启：唯一会改动磁盘上既有 application bundle 的步骤。
//!
//! # 为什么要一个外部脚本
//!
//! 正在运行的进程不能把自己所在的 bundle 换掉：`mv` 之后运行中的映像指向
//! 一个已被移除的路径，再 `open` 同一个路径只会**重新激活旧进程**。所以真正
//! 的交换交给一个脱离当前进程的 helper：它等本进程退出，再把新包 `ditto` 到
//! 旁边的临时名、把旧包挪开、换上新包；任何一步失败都回滚，最后重新打开应用。
//!
//! `ditto` + `mv` 而不是 `cp -R`：后者会丢签名相关元数据，换完的包会被系统
//! 拒绝启动。

use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};

use crate::bundle::BundleError;

/// 暂存与日志目录：数据目录下的 `Updates/`。
///
/// 不放 `/tmp`：系统清理临时目录的时机不受我们控制，而 helper 是在本进程
/// 退出后才动手的。
pub fn staging_dir(data_dir: &Path) -> PathBuf {
    data_dir.join("Updates")
}

/// installer 的日志。安装失败时用户与支持人员唯一能看到的东西。
pub fn installer_log(data_dir: &Path) -> PathBuf {
    staging_dir(data_dir).join("install.log")
}

/// 启动安装 helper。返回即表示 helper 已经在跑，调用方随后应退出进程。
pub fn launch_installer(
    app: &Path,
    staged: &Path,
    data_dir: &Path,
) -> Result<PathBuf, BundleError> {
    let dir = staging_dir(data_dir);
    std::fs::create_dir_all(&dir)?;
    let log = installer_log(data_dir);
    let script_path = dir.join(format!("install-{}.sh", std::process::id()));
    std::fs::write(&script_path, INSTALLER)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(&script_path, std::fs::Permissions::from_mode(0o700))?;
    }
    let pid = std::process::id();
    let child = Command::new("/bin/bash")
        .arg(&script_path)
        .arg(app)
        .arg(staged)
        .arg(pid.to_string())
        .arg(&log)
        // 生产路径用系统 `open`；测试可覆盖成 `/usr/bin/true`，避免真的拉起应用。
        .arg(open_command())
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .spawn()
        .map_err(BundleError::Io)?;
    // 不 wait：helper 的职责就是比本进程活得久。
    drop(child);
    Ok(log)
}

fn open_command() -> String {
    std::env::var("SIPHON_INSTALLER_OPEN").unwrap_or_else(|_| "/usr/bin/open".to_string())
}

/// 清理上一次更新的残留：`<App>.old` 与 `Updates/` 里的孤儿目录。
///
/// 这两类残留只在「上一次安装没走完」时存在，留着既占空间，也会让下一次
/// 安装的 `rm -rf` 目标不干净。**只在启动时调用**：正在安装的 helper 会自己
/// 收拾它创建的东西。
pub fn cleanup_stale(app: Option<&Path>, data_dir: &Path) -> Vec<String> {
    let mut removed = Vec::new();
    if let Some(app) = app {
        let backup = PathBuf::from(format!("{}.old", app.display()));
        if backup.exists() && std::fs::remove_dir_all(&backup).is_ok() {
            removed.push(backup.display().to_string());
        }
    }
    let dir = staging_dir(data_dir);
    let Ok(entries) = std::fs::read_dir(&dir) else {
        return removed;
    };
    for entry in entries.flatten() {
        let path = entry.path();
        // 日志保留：它记录的是上一次安装为什么没成功。
        if path.extension().and_then(|ext| ext.to_str()) == Some("log") {
            continue;
        }
        if std::fs::remove_dir_all(&path)
            .or_else(|_| std::fs::remove_file(&path))
            .is_ok()
        {
            removed.push(path.display().to_string());
        }
    }
    removed
}

/// helper 脚本。固定内容，路径全部走参数 —— 不把外部字符串拼进脚本。
///
/// 退出码约定：0 = 已替换（或已回滚且旧应用仍在）、2 = 复制失败且未动旧包。
const INSTALLER: &str = r#"#!/bin/bash
# Siphon 自更新 helper：等调用方退出 → 暂存到新名 → 换包 → 失败回滚 → 重开。
# 参数：APP STAGED PID LOG OPEN
set -u
APP="$1"
STAGED="$2"
PID="$3"
LOG="$4"
OPEN="${5:-/usr/bin/open}"

exec >>"$LOG" 2>&1
echo "== $(date '+%F %T') 更新开始：$APP"
echo "   暂存包：$STAGED"

waited=0
while kill -0 "$PID" 2>/dev/null; do
    sleep 0.1
    waited=$((waited + 1))
    if [ "$waited" -ge 1800 ]; then
        echo "!! 等待进程退出超时（180s），放弃安装；当前应用未被修改"
        rm -rf "$STAGED"
        exit 2
    fi
done
# 进程刚退出时 bundle 上的文件可能还被 Spotlight / mds 短暂占用。
sleep 0.3

NEW="$APP.new.$$"
rm -rf "$NEW"
if ! /usr/bin/ditto "$STAGED" "$NEW"; then
    echo "!! 复制新包失败；当前应用未被修改"
    rm -rf "$NEW"
    rm -rf "$STAGED"
    exit 2
fi

rm -rf "$APP.old"
if mv "$APP" "$APP.old" && mv "$NEW" "$APP"; then
    echo "== 替换完成，旧包已移除"
    rm -rf "$APP.old"
else
    echo "!! 替换失败，正在回滚"
    [ -e "$APP" ] || mv "$APP.old" "$APP"
    rm -rf "$NEW"
fi

rm -rf "$STAGED"
rm -f "$0"
if "$OPEN" "$APP"; then
    echo "== 已重新打开应用"
else
    echo "!! 重新打开失败，请手动启动：$APP"
fi
"#;

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn staging_and_log_live_under_data_dir() {
        let dir = Path::new("/tmp/siphon-data");
        assert_eq!(staging_dir(dir), PathBuf::from("/tmp/siphon-data/Updates"));
        assert_eq!(
            installer_log(dir),
            PathBuf::from("/tmp/siphon-data/Updates/install.log")
        );
    }

    #[test]
    fn installer_script_is_fixed_content() {
        // 断言关键步骤都在：等退出、ditto、换位、回滚、清理、重开。
        for needle in [
            "kill -0 \"$PID\"",
            "/usr/bin/ditto",
            "mv \"$APP\" \"$APP.old\"",
            "mv \"$NEW\" \"$APP\"",
            "回滚",
            "rm -rf \"$STAGED\"",
            "\"$OPEN\" \"$APP\"",
        ] {
            assert!(INSTALLER.contains(needle), "缺少：{needle}");
        }
        // 路径必须来自参数，不能被拼进脚本。
        assert!(!INSTALLER.contains("Siphon Rust.app"));
    }

    #[test]
    fn cleanup_removes_backup_and_orphans_but_keeps_log() {
        let dir = tempfile::tempdir().unwrap();
        let data = dir.path().join("data");
        let updates = super::staging_dir(&data);
        std::fs::create_dir_all(updates.join("leftover.app")).unwrap();
        std::fs::write(updates.join("install.log"), b"old log").unwrap();
        let app = dir.path().join("Siphon.app");
        std::fs::create_dir_all(&app).unwrap();
        let backup = PathBuf::from(format!("{}.old", app.display()));
        std::fs::create_dir_all(&backup).unwrap();

        let removed = cleanup_stale(Some(&app), &data);
        assert_eq!(removed.len(), 2, "{removed:?}");
        assert!(!backup.exists());
        assert!(!updates.join("leftover.app").exists());
        assert!(updates.join("install.log").exists(), "日志要保留诊断线索");
    }

    #[cfg(target_os = "macos")]
    #[test]
    fn helper_actually_swaps_bundles_and_relaunches() {
        let dir = tempfile::tempdir().unwrap();
        let app = dir.path().join("Siphon Rust.app");
        let staged = dir.path().join("staged.app");
        write_app(&app, "1.0.0");
        write_app(&staged, "2.0.0");

        // 用一个已经退出的 pid：helper 的等待循环立刻结束。
        let mut dead = Command::new("/usr/bin/true").spawn().unwrap();
        let dead_pid = dead.id();
        dead.wait().unwrap();

        let script = dir.path().join("installer.sh");
        std::fs::write(&script, INSTALLER).unwrap();
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            std::fs::set_permissions(&script, std::fs::Permissions::from_mode(0o700)).unwrap();
        }
        let log = dir.path().join("install.log");
        let status = Command::new("/bin/bash")
            .arg(&script)
            .arg(&app)
            .arg(&staged)
            .arg(dead_pid.to_string())
            .arg(&log)
            .args(["/usr/bin/true"])
            .status()
            .unwrap();
        assert!(status.success(), "helper 应成功退出");

        let plist = std::fs::read_to_string(app.join("Contents/Info.plist")).unwrap();
        assert!(plist.contains("2.0.0"), "应用包应已被替换：{plist}");
        assert!(!staged.exists(), "暂存包应被清理");
        assert!(!PathBuf::from(format!("{}.old", app.display())).exists());
        let log_text = std::fs::read_to_string(&log).unwrap();
        assert!(log_text.contains("替换完成"), "{log_text}");
        assert!(log_text.contains("已重新打开应用"), "{log_text}");
    }

    #[cfg(target_os = "macos")]
    #[test]
    fn helper_rolls_back_when_the_new_bundle_cannot_be_staged() {
        let dir = tempfile::tempdir().unwrap();
        let app = dir.path().join("Siphon Rust.app");
        write_app(&app, "1.0.0");
        // 不存在的暂存包 → ditto 失败 → 旧包必须原封不动。
        let staged = dir.path().join("missing.app");
        let mut dead = Command::new("/usr/bin/true").spawn().unwrap();
        let pid = dead.id();
        dead.wait().unwrap();

        let log = dir.path().join("install.log");
        let script_path = dir.path().join("installer.sh");
        std::fs::write(&script_path, INSTALLER).unwrap();
        let status = Command::new("/bin/bash")
            .arg(&script_path)
            .arg(&app)
            .arg(&staged)
            .arg(pid.to_string())
            .arg(&log)
            .args(["/usr/bin/true"])
            .status()
            .unwrap();
        assert_eq!(status.code(), Some(2));
        let plist = std::fs::read_to_string(app.join("Contents/Info.plist")).unwrap();
        assert!(plist.contains("1.0.0"), "失败时不能动旧包");
    }

    #[cfg(target_os = "macos")]
    fn write_app(app: &Path, version: &str) {
        std::fs::create_dir_all(app.join("Contents/MacOS")).unwrap();
        std::fs::write(
            app.join("Contents/Info.plist"),
            format!(
                "<plist><dict><key>CFBundleShortVersionString</key><string>{version}</string></dict></plist>"
            ),
        )
        .unwrap();
        std::fs::write(app.join("Contents/MacOS/Siphon"), b"#!/bin/sh\n").unwrap();
    }
}
