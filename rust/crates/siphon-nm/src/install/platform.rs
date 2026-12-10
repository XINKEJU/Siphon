//! 平台差异：目标布局（Flavor）、注册表写入（Registry）与安装检测上下文（Detect）。
//!
//! 三者都做成可注入的，因此 macOS 宿主上也能测 Linux 的 XDG 布局与 Windows 的
//! 注册表键集合——否则三套路径规则只有各自平台上才能验证，必然腐烂。

use std::env;
use std::io;
use std::path::{Path, PathBuf};
use std::sync::Mutex;

use super::HOME_ENV;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Flavor {
    MacOs,
    Linux,
    Windows,
}

impl Flavor {
    pub fn current() -> Self {
        #[cfg(target_os = "macos")]
        {
            Flavor::MacOs
        }
        #[cfg(target_os = "windows")]
        {
            Flavor::Windows
        }
        #[cfg(not(any(target_os = "macos", target_os = "windows")))]
        {
            Flavor::Linux
        }
    }
}

pub trait Registry: Send + Sync {
    fn set(&self, key: &str, value: &Path) -> io::Result<()>;
    fn clear(&self, key: &str) -> io::Result<()>;
    /// 读回当前值；无法读取（键不存在、平台不支持）时返回 `None`。
    /// 安装器靠它判断「注册表是否已经是这条路径」，避免每次启动都重写。
    fn get(&self, key: &str) -> io::Result<Option<PathBuf>> {
        let _ = key;
        Ok(None)
    }
}

/// 内存注册表：非 Windows 平台的占位实现，也是测试用的记录器。
#[derive(Debug, Default)]
pub struct InMemoryRegistry {
    entries: Mutex<std::collections::BTreeMap<String, PathBuf>>,
}

impl InMemoryRegistry {
    pub fn keys(&self) -> Vec<String> {
        self.entries
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .keys()
            .cloned()
            .collect()
    }

    pub fn get(&self, key: &str) -> Option<PathBuf> {
        self.entries
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .get(key)
            .cloned()
    }
}

impl Registry for InMemoryRegistry {
    fn set(&self, key: &str, value: &Path) -> io::Result<()> {
        self.entries
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .insert(key.to_owned(), value.to_path_buf());
        Ok(())
    }

    fn clear(&self, key: &str) -> io::Result<()> {
        self.entries
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .remove(key);
        Ok(())
    }

    fn get(&self, key: &str) -> io::Result<Option<PathBuf>> {
        Ok(self
            .entries
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .get(key)
            .cloned())
    }
}

/// 让测试能在把 `Arc` 交给安装器之后继续读回记录。
impl Registry for std::sync::Arc<InMemoryRegistry> {
    fn set(&self, key: &str, value: &Path) -> io::Result<()> {
        (**self).set(key, value)
    }

    fn clear(&self, key: &str) -> io::Result<()> {
        (**self).clear(key)
    }

    fn get(&self, key: &str) -> io::Result<Option<PathBuf>> {
        Registry::get(&**self, key)
    }
}

/// `reg.exe` 驱动的 HKCU 注册（无需管理员）。只有 Windows 上可用。
#[derive(Debug, Default)]
pub struct RegExeRegistry;

impl Registry for RegExeRegistry {
    fn set(&self, key: &str, value: &Path) -> io::Result<()> {
        #[cfg(windows)]
        {
            use std::process::Command;
            let path = value.to_string_lossy().to_string();
            let status = Command::new("reg")
                .args([
                    "add",
                    &format!(r"HKCU\{key}"),
                    "/ve",
                    "/t",
                    "REG_SZ",
                    "/d",
                    &path,
                    "/f",
                ])
                .status()?;
            if status.success() {
                Ok(())
            } else {
                Err(io::Error::other(format!("reg add 失败：{key}")))
            }
        }
        #[cfg(not(windows))]
        {
            let _ = (key, value);
            Err(io::Error::new(
                io::ErrorKind::Unsupported,
                "注册表只在 Windows 上可用",
            ))
        }
    }

    fn clear(&self, key: &str) -> io::Result<()> {
        #[cfg(windows)]
        {
            use std::process::Command;
            let _ = Command::new("reg")
                .args(["delete", &format!(r"HKCU\{key}"), "/f"])
                .status()?;
            Ok(())
        }
        #[cfg(not(windows))]
        {
            let _ = key;
            Err(io::Error::new(
                io::ErrorKind::Unsupported,
                "注册表只在 Windows 上可用",
            ))
        }
    }

    fn get(&self, key: &str) -> io::Result<Option<PathBuf>> {
        #[cfg(windows)]
        {
            use std::process::Command;
            let output = Command::new("reg")
                .args(["query", &format!(r"HKCU\{key}"), "/ve"])
                .output()?;
            if !output.status.success() {
                return Ok(None);
            }
            let text = String::from_utf8_lossy(&output.stdout);
            // 行形如 `    (默认)    REG_SZ    C:\path\to\manifest.json`；
            // 路径可能含空格，因此按 REG_SZ 之后整段取值，不做分词。
            let Some(rest) = text.split("REG_SZ").nth(1) else {
                return Ok(None);
            };
            let value = rest.trim();
            if value.is_empty() {
                Ok(None)
            } else {
                Ok(Some(PathBuf::from(value)))
            }
        }
        #[cfg(not(windows))]
        {
            let _ = key;
            Ok(None)
        }
    }
}

/// 浏览器安装检测所需的上下文。可注入，便于在任意宿主上测三端布局。
#[derive(Debug, Clone)]

pub struct Detect {
    pub home: PathBuf,
    pub config_root: PathBuf,
    pub path_dirs: Vec<PathBuf>,
    env: Vec<(String, String)>,
}

impl Detect {
    pub fn from_env() -> Self {
        let env: Vec<(String, String)> = env::vars().collect();
        let lookup = |name: &str| {
            env.iter()
                .find(|(k, _)| k.eq_ignore_ascii_case(name))
                .map(|(_, v)| v.clone())
        };
        let home_override = lookup(HOME_ENV).filter(|s| !s.is_empty());
        let home = home_override
            .map(PathBuf::from)
            .or_else(|| lookup("HOME").map(PathBuf::from))
            .or_else(|| lookup("USERPROFILE").map(PathBuf::from))
            .unwrap_or_else(|| PathBuf::from("/"));
        let config_root = lookup("XDG_CONFIG_HOME")
            .filter(|s| !s.is_empty())
            .map(PathBuf::from)
            .unwrap_or_else(|| home.join(".config"));
        let path_dirs = env::var_os("PATH")
            .map(|p| env::split_paths(&p).collect())
            .unwrap_or_default();
        Self {
            home,
            config_root,
            path_dirs,
            env,
        }
    }

    /// 测试用：给定 home 与空环境，默认视为「什么都没装」。
    pub fn synthetic(home: impl Into<PathBuf>) -> Self {
        let home = home.into();
        Self {
            config_root: home.join(".config"),
            home,
            path_dirs: Vec::new(),
            env: Vec::new(),
        }
    }

    /// 测试用：注入环境变量（Windows 安装标记需要 `%VAR%` 展开）。
    pub fn with_env(mut self, pairs: &[(&str, &str)]) -> Self {
        self.env = pairs
            .iter()
            .map(|(k, v)| ((*k).to_owned(), (*v).to_owned()))
            .collect();
        self
    }

    /// 测试用：注入 PATH 中的目录（Linux 二进制探测）。
    pub fn with_path_dirs(mut self, dirs: &[&Path]) -> Self {
        self.path_dirs = dirs.iter().map(|p| p.to_path_buf()).collect();
        self
    }

    /// 展开 `%VAR%` 后判断路径是否存在；未定义的变量视为不存在。
    pub fn marker_exists(&self, raw: &str) -> bool {
        let mut expanded = String::with_capacity(raw.len());
        let mut rest = raw;
        while let Some(start) = rest.find('%') {
            expanded.push_str(&rest[..start]);
            let tail = &rest[start + 1..];
            let Some(end) = tail.find('%') else {
                return false;
            };
            let name = &tail[..end];
            let Some((_, value)) = self.env.iter().find(|(k, _)| k.eq_ignore_ascii_case(name))
            else {
                return false;
            };
            expanded.push_str(value);
            rest = &tail[end + 1..];
        }
        expanded.push_str(rest);
        // Windows 表里的标记用反斜杠；在别的宿主上跑测试时按当前分隔符解释，
        // 否则 `%LOCALAPPDATA%\Google\Chrome\User Data` 永远查不到。
        #[cfg(windows)]
        let candidate = PathBuf::from(&expanded);
        #[cfg(not(windows))]
        let candidate = PathBuf::from(expanded.replace('\\', "/"));
        candidate.exists()
    }
}
