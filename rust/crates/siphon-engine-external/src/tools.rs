//! 外部工具的可执行文件定位。
//!
//! 顺序与 Swift 版 `YtDlpResolver.binaryPath()` / `GalleryDlResolver.binaryPath()`
//! 一致：**显式环境变量 → PATH → 常见安装位置**。显式变量放最前，是因为打包后
//! 的应用从不继承用户 shell 的 PATH（launchd 给的 PATH 只有
//! `/usr/bin:/bin:/usr/sbin:/sbin`），Homebrew 装的工具在那里根本找不到。

use std::path::{Path, PathBuf};

/// 在给定目录里找 `name`。
///
/// 只接受**普通文件**，不做「能不能执行」的额外探测：Windows 上可执行位无意义，
/// 而真正的「跑不起来」会在 `spawn` 时给出明确错误。
pub fn find_in(dirs: &[PathBuf], name: &str) -> Option<PathBuf> {
    for dir in dirs {
        let candidate = dir.join(name);
        if candidate.is_file() {
            return Some(candidate);
        }
    }
    None
}

/// `PATH` 里的目录。
pub fn path_dirs() -> Vec<PathBuf> {
    std::env::var_os("PATH")
        .map(|value| {
            std::env::split_paths(&value)
                .filter(|p| !p.as_os_str().is_empty())
                .collect()
        })
        .unwrap_or_default()
}

/// 完整解析：`env_var` 指向的文件必须存在，否则忽略（配置写错不该让工具消失）。
pub fn resolve(env_var: &str, name: &str, candidates: &[&str]) -> Option<String> {
    if let Some(explicit) = std::env::var_os(env_var) {
        let path = PathBuf::from(explicit);
        if path.is_file() {
            return Some(path.to_string_lossy().into_owned());
        }
    }
    let mut dirs = path_dirs();
    for candidate in candidates {
        if let Some(parent) = Path::new(candidate).parent() {
            dirs.push(parent.to_path_buf());
        }
    }
    if let Some(found) = find_in(&dirs, name) {
        return Some(found.to_string_lossy().into_owned());
    }
    // `candidates` 里可能给的是完整路径（例如 `/opt/homebrew/bin/yt-dlp`）。
    candidates
        .iter()
        .map(PathBuf::from)
        .find(|p| p.is_file())
        .map(|p| p.to_string_lossy().into_owned())
}

#[cfg(test)]
mod tests {
    use super::*;
    use tempfile::TempDir;

    #[test]
    fn finds_an_existing_file_in_the_first_matching_dir() {
        let a = TempDir::new().unwrap();
        let b = TempDir::new().unwrap();
        std::fs::write(b.path().join("tool"), b"#!/bin/sh\n").unwrap();
        let found = find_in(&[a.path().to_path_buf(), b.path().to_path_buf()], "tool");
        assert_eq!(found, Some(b.path().join("tool")));
        assert!(find_in(&[a.path().to_path_buf()], "tool").is_none());
    }

    #[test]
    fn absolute_candidates_are_used_as_is() {
        let dir = TempDir::new().unwrap();
        let path = dir.path().join("yt-dlp");
        std::fs::write(&path, b"x").unwrap();
        let resolved = resolve(
            "SIPHON_TEST_MISSING_ENV_VAR",
            "definitely-not-on-path-siphon",
            &[path.to_str().unwrap()],
        );
        assert_eq!(resolved.as_deref(), path.to_str());
    }

    #[test]
    fn a_bad_env_var_falls_through_instead_of_returning_nothing() {
        // 环境变量指向不存在的文件时不能「因为设了变量就放弃」，要继续找。
        let dir = TempDir::new().unwrap();
        let path = dir.path().join("tool");
        std::fs::write(&path, b"x").unwrap();
        let resolved = resolve(
            "SIPHON_TEST_DEFINITELY_UNSET_VAR",
            "tool",
            &[path.to_str().unwrap()],
        );
        assert_eq!(resolved.as_deref(), path.to_str());
    }
}
