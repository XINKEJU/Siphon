//! 调用系统外壳：在文件管理器里定位、打开目录、打开链接。
//!
//! 平台差异集中在这里，界面层只说「在访达中显示」，不关心 macOS 用
//! `open -R`、Windows 用 `explorer /select,`、Linux 用 `xdg-open`。
//! 所有失败都返回可读原因 —— 静默失败会让用户以为「按钮坏了」。

use std::path::Path;
use std::process::Command;

/// 在系统文件管理器里选中某个路径。
pub fn reveal(path: &Path) -> Result<(), String> {
    if path.as_os_str().is_empty() {
        return Err("没有可显示的路径".to_string());
    }
    #[cfg(target_os = "macos")]
    let mut command = {
        let mut command = Command::new("/usr/bin/open");
        command.arg("-R").arg(path);
        command
    };
    #[cfg(target_os = "windows")]
    let mut command = {
        let mut command = Command::new("explorer");
        // `/select,` 与路径之间不能有空格，这是 explorer 的怪癖。
        command.arg(format!("/select,{}", path.display()));
        command
    };
    #[cfg(all(unix, not(target_os = "macos")))]
    let mut command = {
        // 大多数 Linux 文件管理器没有「选中」参数，退化成打开父目录。
        let parent = path.parent().unwrap_or(path);
        let mut command = Command::new("xdg-open");
        command.arg(parent);
        command
    };
    run(&mut command, "打开文件管理器")
}

/// 用系统默认程序打开路径（目录会打开文件管理器）。
pub fn open_path(path: &Path) -> Result<(), String> {
    if path.as_os_str().is_empty() {
        return Err("没有可打开的路径".to_string());
    }
    #[cfg(target_os = "macos")]
    let mut command = {
        let mut command = Command::new("/usr/bin/open");
        command.arg(path);
        command
    };
    #[cfg(target_os = "windows")]
    let mut command = {
        let mut command = Command::new("explorer");
        command.arg(path);
        command
    };
    #[cfg(all(unix, not(target_os = "macos")))]
    let mut command = {
        let mut command = Command::new("xdg-open");
        command.arg(path);
        command
    };
    run(&mut command, "打开路径")
}

/// 用默认浏览器打开链接。
pub fn open_url(url: &str) -> Result<(), String> {
    if !(url.starts_with("https://") || url.starts_with("http://")) {
        return Err(format!("只允许打开 http(s) 链接：{url}"));
    }
    #[cfg(target_os = "macos")]
    let mut command = {
        let mut command = Command::new("/usr/bin/open");
        command.arg(url);
        command
    };
    #[cfg(target_os = "windows")]
    let mut command = {
        let mut command = Command::new("cmd");
        command.args(["/C", "start", "", url]);
        command
    };
    #[cfg(all(unix, not(target_os = "macos")))]
    let mut command = {
        let mut command = Command::new("xdg-open");
        command.arg(url);
        command
    };
    run(&mut command, "打开链接")
}

fn run(command: &mut Command, what: &str) -> Result<(), String> {
    match command.status() {
        Ok(status) if status.success() => Ok(()),
        Ok(status) => Err(format!("{what}失败（退出码 {:?}）", status.code())),
        Err(error) => Err(format!("{what}失败：{error}")),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn empty_paths_are_rejected_before_spawning() {
        assert!(reveal(Path::new("")).is_err());
        assert!(open_path(Path::new("")).is_err());
    }

    #[test]
    fn only_http_urls_can_be_opened() {
        // 这条守的是「别把 file:// 或 javascript: 交给系统外壳」。
        assert!(open_url("file:///etc/passwd").is_err());
        assert!(open_url("javascript:alert(1)").is_err());
        assert!(open_url("").is_err());
    }
}
