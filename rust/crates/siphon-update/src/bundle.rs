//! 应用包（`.app`）的识别、解包与信任校验。
//!
//! 自动更新唯一会**替换可执行文件**的地方，所以这里不信任「下载下来的包」：
//! 它必须还是同一个应用（bundle id / 可执行名一致）、能通过 `codesign --verify`
//! 且签名身份与当前应用相同。更新源的摘要只能证明「字节没被改」，证明不了
//! 「这个包是谁做的」。
//!
//! 非 macOS 平台：检查更新可用，自动安装不可用（[`BundleError::Unsupported`]）。
//! 明确报「做不到」，而不是悄悄复制到一个看起来像安装的位置。

use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};

#[derive(Debug, thiserror::Error)]
pub enum BundleError {
    #[error("这不是一个应用包：{0}")]
    NotABundle(String),
    #[error("应用包缺少 Info.plist 或关键字段：{0}")]
    MissingField(String),
    #[error("应用标识与当前应用不一致（{incoming} ≠ {installed}）")]
    IdentifierMismatch { incoming: String, installed: String },
    #[error("可执行文件缺失或与当前应用不一致（{0}）")]
    ExecutableMismatch(String),
    #[error("代码签名无效：{0}")]
    InvalidSignature(String),
    #[error("签名身份与当前应用不一致（{incoming} ≠ {installed}）")]
    IdentityMismatch { incoming: String, installed: String },
    #[error("更新包内未找到 .app：{0}")]
    NoAppInside(String),
    #[error("解包失败：{0}")]
    Unpack(String),
    #[error("{0}")]
    Unsupported(&'static str),
    #[error("读写失败：{0}")]
    Io(#[from] std::io::Error),
}

/// 一个 `.app` 的身份事实。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct BundleFacts {
    pub path: PathBuf,
    pub identifier: String,
    pub executable: String,
    pub version: String,
}

/// 从当前进程的可执行文件反推它所在的 `.app`。
///
/// 只有「`…/Foo.app/Contents/MacOS/foo`」这一种布局会被认出来；直接跑
/// `target/release/siphon` 时返回 `None`，此时更新只做检查、不做安装。
pub fn running_bundle() -> Option<PathBuf> {
    let exe = std::env::current_exe().ok()?;
    bundle_of_executable(&exe)
}

/// 纯路径推断，便于测试（不依赖真实进程布局）。
pub fn bundle_of_executable(exe: &Path) -> Option<PathBuf> {
    let macos = exe.parent()?;
    if macos.file_name()? != "MacOS" {
        return None;
    }
    let contents = macos.parent()?;
    if contents.file_name()? != "Contents" {
        return None;
    }
    let app = contents.parent()?;
    if app.extension()? != "app" {
        return None;
    }
    Some(app.to_path_buf())
}

/// 当前运行版本：优先取应用包的 `CFBundleShortVersionString`，否则用编译进
/// 二进制的版本号。两者都读不到时返回 `None`（调用方必须如实报错，不能把
/// 空版本当成「比任何版本都新/旧」）。
pub fn current_version() -> Option<String> {
    if let Some(app) = running_bundle()
        && let Ok(facts) = read_facts(&app)
        && !facts.version.is_empty()
    {
        return Some(facts.version);
    }
    let version = siphon_core::product::identity::VERSION;
    if version.is_empty() {
        None
    } else {
        Some(version.to_string())
    }
}

/// 读取 bundle 的身份字段。
pub fn read_facts(app: &Path) -> Result<BundleFacts, BundleError> {
    if !is_real_directory(app) {
        return Err(BundleError::NotABundle(app.display().to_string()));
    }
    let plist_path = app.join("Contents/Info.plist");
    let plist = read_plist(&plist_path)?;
    let identifier = plist_string(&plist, "CFBundleIdentifier")
        .ok_or_else(|| BundleError::MissingField("CFBundleIdentifier".into()))?;
    let executable = plist_string(&plist, "CFBundleExecutable")
        .ok_or_else(|| BundleError::MissingField("CFBundleExecutable".into()))?;
    let version = plist_string(&plist, "CFBundleShortVersionString").unwrap_or_default();
    Ok(BundleFacts {
        path: app.to_path_buf(),
        identifier,
        executable,
        version,
    })
}

/// 符号链接不算目录：`ditto` 复制来的包不该带一条指向外部路径的链接。
fn is_real_directory(path: &Path) -> bool {
    std::fs::symlink_metadata(path)
        .map(|meta| meta.file_type().is_dir())
        .unwrap_or(false)
}

/// 读 Info.plist。二进制 plist 先交给 `plutil` 转成 XML —— 只支持 XML 会
/// 让「用 Xcode 打出来的包」在更新时莫名其妙被拒。
fn read_plist(path: &Path) -> Result<String, BundleError> {
    let raw = std::fs::read(path)?;
    if !raw.starts_with(b"bplist") {
        return Ok(String::from_utf8_lossy(&raw).into_owned());
    }
    convert_binary_plist(path)
}

#[cfg(target_os = "macos")]
fn convert_binary_plist(path: &Path) -> Result<String, BundleError> {
    let output = Command::new("/usr/bin/plutil")
        .args(["-convert", "xml1", "-o", "-"])
        .arg(path)
        .output()?;
    if !output.status.success() {
        return Err(BundleError::MissingField("Info.plist 无法解析".into()));
    }
    Ok(String::from_utf8_lossy(&output.stdout).into_owned())
}

#[cfg(not(target_os = "macos"))]
fn convert_binary_plist(_path: &Path) -> Result<String, BundleError> {
    Err(BundleError::Unsupported("非 macOS 平台不解析二进制 plist"))
}

/// 从 plist XML 里取某个 `<key>` 的字符串值。
///
/// 刻意不引 plist 解析器：只读三个键，且必须容忍注释与空白。要求 key 与
/// `<string>` 之间不出现另一个 `<key>`，避免把下一个键的值张冠李戴。
fn plist_string(plist: &str, key: &str) -> Option<String> {
    let needle = format!("<key>{key}</key>");
    let mut cursor = 0usize;
    while let Some(offset) = plist[cursor..].find(&needle) {
        let after_key = cursor + offset + needle.len();
        let rest = &plist[after_key..];
        let next_key = rest.find("<key>").map(|index| index + after_key);
        let limit = next_key.unwrap_or(plist.len());
        let region = &plist[after_key..limit];
        if let Some(open) = region.find("<string>") {
            let value_start = after_key + open + "<string>".len();
            if let Some(close) = plist[value_start..limit].find("</string>") {
                let value = &plist[value_start..value_start + close];
                return Some(xml_unescape(value).trim().to_string());
            }
        }
        cursor = after_key;
    }
    None
}

fn xml_unescape(value: &str) -> String {
    let mut out = value.to_string();
    for (entity, replacement) in [
        ("&lt;", "<"),
        ("&gt;", ">"),
        ("&quot;", "\""),
        ("&apos;", "'"),
        ("&amp;", "&"),
    ] {
        out = out.replace(entity, replacement);
    }
    out
}

/// `codesign -dv --verbose=4` 的身份：有 TeamIdentifier 用 `team:<id>`，
/// adhoc 用 `adhoc`，其余（含未签名）返回 `None`。
pub fn signing_identity(app: &Path) -> Option<String> {
    let output = Command::new("/usr/bin/codesign")
        .args(["-dv", "--verbose=4"])
        .arg(app)
        .stdout(Stdio::null())
        .stderr(Stdio::piped())
        .output()
        .ok()?;
    if !output.status.success() {
        return None;
    }
    let text = String::from_utf8_lossy(&output.stderr);
    for line in text.lines() {
        if let Some(team) = line.strip_prefix("TeamIdentifier=") {
            let team = team.trim();
            if !team.is_empty() && team != "not set" {
                return Some(format!("team:{team}"));
            }
        }
    }
    text.contains("Signature=adhoc")
        .then(|| "adhoc".to_string())
}

/// `codesign --verify --deep --strict`。
pub fn verify_code_signature(app: &Path) -> Result<(), BundleError> {
    let output = Command::new("/usr/bin/codesign")
        .args(["--verify", "--deep", "--strict", "--verbose=1"])
        .arg(app)
        .stdout(Stdio::null())
        .stderr(Stdio::piped())
        .output()
        .map_err(|error| BundleError::InvalidSignature(error.to_string()))?;
    if output.status.success() {
        return Ok(());
    }
    let log = String::from_utf8_lossy(&output.stderr);
    let brief: String = log.trim().chars().take(160).collect();
    Err(BundleError::InvalidSignature(brief))
}

/// 暂存包的全部检查：还是同一个应用、签名有效、签名身份一致。
pub fn verify_staged(staged: &Path, installed: &BundleFacts) -> Result<BundleFacts, BundleError> {
    let incoming = read_facts(staged)?;
    if incoming.identifier != installed.identifier {
        return Err(BundleError::IdentifierMismatch {
            incoming: incoming.identifier,
            installed: installed.identifier.clone(),
        });
    }
    if incoming.executable != installed.executable {
        return Err(BundleError::ExecutableMismatch(format!(
            "{} ≠ {}",
            incoming.executable, installed.executable
        )));
    }
    let exe = staged.join("Contents/MacOS").join(&incoming.executable);
    if !is_executable(&exe) {
        return Err(BundleError::ExecutableMismatch(format!(
            "{} 不可执行",
            exe.display()
        )));
    }
    verify_code_signature(staged)?;
    let incoming_identity = signing_identity(staged);
    let installed_identity = signing_identity(&installed.path);
    if incoming_identity.is_none() || incoming_identity != installed_identity {
        return Err(BundleError::IdentityMismatch {
            incoming: incoming_identity.unwrap_or_else(|| "未签名".into()),
            installed: installed_identity.unwrap_or_else(|| "未签名".into()),
        });
    }
    Ok(incoming)
}

#[cfg(unix)]
fn is_executable(path: &Path) -> bool {
    use std::os::unix::fs::PermissionsExt;
    std::fs::metadata(path)
        .map(|meta| meta.is_file() && meta.permissions().mode() & 0o111 != 0)
        .unwrap_or(false)
}

#[cfg(not(unix))]
fn is_executable(path: &Path) -> bool {
    path.is_file()
}

/// 解开更新包，返回其中的 `.app`。
pub fn unpack(package: &Path, workdir: &Path) -> Result<PathBuf, BundleError> {
    let extension = package
        .extension()
        .and_then(|ext| ext.to_str())
        .unwrap_or_default()
        .to_ascii_lowercase();
    match extension.as_str() {
        "dmg" => unpack_dmg(package, workdir),
        _ => unpack_zip(package, workdir),
    }
}

fn unpack_zip(package: &Path, workdir: &Path) -> Result<PathBuf, BundleError> {
    std::fs::create_dir_all(workdir)?;
    let status = Command::new("/usr/bin/ditto")
        .args(["-x", "-k"])
        .arg(package)
        .arg(workdir)
        .status()
        .map_err(|error| BundleError::Unpack(error.to_string()))?;
    if !status.success() {
        return Err(BundleError::Unpack("ditto 解压失败".into()));
    }
    app_inside(workdir).ok_or_else(|| BundleError::NoAppInside(workdir.display().to_string()))
}

fn unpack_dmg(package: &Path, workdir: &Path) -> Result<PathBuf, BundleError> {
    std::fs::create_dir_all(workdir)?;
    let mount = workdir.join("mnt");
    std::fs::create_dir_all(&mount)?;
    let attached = Command::new("/usr/bin/hdiutil")
        .args([
            "attach",
            "-nobrowse",
            "-readonly",
            "-noverify",
            "-mountpoint",
        ])
        .arg(&mount)
        .arg(package)
        .stdout(Stdio::null())
        .status()
        .map_err(|error| BundleError::Unpack(error.to_string()))?;
    if !attached.success() {
        return Err(BundleError::Unpack("hdiutil attach 失败".into()));
    }
    let inner = app_inside(&mount);
    let copied = inner.map(|inner| {
        let target = workdir.join("Siphon.app");
        let _ = std::fs::remove_dir_all(&target);
        Command::new("/usr/bin/ditto")
            .arg(&inner)
            .arg(&target)
            .status()
            .map(|status| status.success())
            .unwrap_or(false)
            .then_some(target)
    });
    // 挂载点会随镜像一起消失，必须先拷出来再 detach。
    let _ = Command::new("/usr/bin/hdiutil")
        .args(["detach", "-quiet", "-force"])
        .arg(&mount)
        .stdout(Stdio::null())
        .status();
    match copied {
        Some(Some(target)) => Ok(target),
        _ => Err(BundleError::NoAppInside(mount.display().to_string())),
    }
}

/// 在目录下（最多下探两层）找第一个 `.app`。
pub fn app_inside(dir: &Path) -> Option<PathBuf> {
    find_app(dir, 0)
}

fn find_app(dir: &Path, depth: usize) -> Option<PathBuf> {
    let entries = std::fs::read_dir(dir).ok()?;
    let mut subdirs = Vec::new();
    for entry in entries.flatten() {
        let path = entry.path();
        let Ok(meta) = entry.metadata() else { continue };
        if meta.is_dir() {
            if path.extension().and_then(|ext| ext.to_str()) == Some("app") {
                return Some(path);
            }
            if depth < 2 {
                subdirs.push(path);
            }
        }
    }
    subdirs
        .into_iter()
        .find_map(|dir| find_app(&dir, depth + 1))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn bundle_path_is_derived_from_executable_layout() {
        let app = bundle_of_executable(Path::new(
            "/Applications/Siphon Rust.app/Contents/MacOS/Siphon",
        ));
        assert_eq!(app.unwrap(), PathBuf::from("/Applications/Siphon Rust.app"));
        assert!(bundle_of_executable(Path::new("/tmp/target/release/siphon")).is_none());
        assert!(
            bundle_of_executable(Path::new("/Applications/X.app/Contents/Frameworks/f")).is_none()
        );
        assert!(bundle_of_executable(Path::new("/Applications/X/Contents/MacOS/x")).is_none());
    }

    #[test]
    fn plist_values_are_scoped_to_their_key() {
        let plist = r#"<?xml version="1.0"?>
        <dict>
            <key>CFBundleIdentifier</key>
            <string>com.xinkeju.siphon.rust</string>
            <key>CFBundleExecutable</key>
            <string>Siphon</string>
            <key>Empty</key>
            <string></string>
        </dict>"#;
        assert_eq!(
            plist_string(plist, "CFBundleIdentifier").as_deref(),
            Some("com.xinkeju.siphon.rust")
        );
        assert_eq!(
            plist_string(plist, "CFBundleExecutable").as_deref(),
            Some("Siphon")
        );
        assert_eq!(plist_string(plist, "Empty").as_deref(), Some(""));
        assert!(plist_string(plist, "Missing").is_none());
    }

    #[test]
    fn plist_key_without_string_does_not_steal_next_value() {
        // `CFBundleIconFile` 是 <string>AppIcon</string>，但若它是 <true/>，
        // 不能把下个键的值当成它的值。
        let plist = r#"<dict><key>A</key><true/><key>B</key><string>right</string></dict>"#;
        assert!(plist_string(plist, "A").is_none());
        assert_eq!(plist_string(plist, "B").as_deref(), Some("right"));
    }

    #[test]
    fn xml_entities_are_decoded() {
        let plist = "<key>K</key><string>a &amp; b &lt;c&gt;</string>";
        assert_eq!(plist_string(plist, "K").as_deref(), Some("a & b <c>"));
    }

    #[test]
    fn non_directory_is_not_a_bundle() {
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("fake.app");
        std::fs::write(&file, b"x").unwrap();
        assert!(matches!(read_facts(&file), Err(BundleError::NotABundle(_))));
    }

    #[test]
    fn bundle_without_plist_reports_missing_field() {
        let dir = tempfile::tempdir().unwrap();
        let app = dir.path().join("X.app");
        std::fs::create_dir_all(app.join("Contents")).unwrap();
        assert!(matches!(read_facts(&app), Err(BundleError::Io(_))));
    }

    #[test]
    fn staged_bundle_must_keep_identifier() {
        let dir = tempfile::tempdir().unwrap();
        let installed = make_app(
            &dir.path().join("Old.app"),
            "com.example.one",
            "Siphon",
            "1.0",
        );
        let staged = make_app(
            &dir.path().join("New.app"),
            "com.example.two",
            "Siphon",
            "2.0",
        );
        let verdict = verify_staged(&staged.path, &installed);
        assert!(matches!(
            verdict,
            Err(BundleError::IdentifierMismatch { .. })
        ));
    }

    #[test]
    fn staged_bundle_must_keep_executable_name() {
        let dir = tempfile::tempdir().unwrap();
        let installed = make_app(
            &dir.path().join("Old.app"),
            "com.example.one",
            "Siphon",
            "1.0",
        );
        let staged = make_app(
            &dir.path().join("New.app"),
            "com.example.one",
            "Other",
            "2.0",
        );
        let verdict = verify_staged(&staged.path, &installed);
        assert!(matches!(verdict, Err(BundleError::ExecutableMismatch(_))));
    }

    #[test]
    fn app_inside_finds_nested_bundle() {
        let dir = tempfile::tempdir().unwrap();
        let nested = dir.path().join("wrapper/Siphon.app");
        std::fs::create_dir_all(&nested).unwrap();
        assert_eq!(app_inside(dir.path()).unwrap(), nested);
        assert!(app_inside(&dir.path().join("wrapper/none")).is_none());
    }

    /// 造一个最小可签名的 `.app`。macOS 上顺带 adhoc 签名，让 `codesign`
    /// 相关分支也能被真实执行到。
    fn make_app(path: &Path, id: &str, exe: &str, version: &str) -> BundleFacts {
        std::fs::create_dir_all(path.join("Contents/MacOS")).unwrap();
        let plist = format!(
            r#"<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict>
<key>CFBundleIdentifier</key><string>{id}</string>
<key>CFBundleExecutable</key><string>{exe}</string>
<key>CFBundleShortVersionString</key><string>{version}</string>
<key>CFBundlePackageType</key><string>APPL</string>
</dict></plist>"#
        );
        std::fs::write(path.join("Contents/Info.plist"), plist).unwrap();
        let binary = path.join("Contents/MacOS").join(exe);
        std::fs::write(&binary, b"#!/bin/sh\nexit 0\n").unwrap();
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            std::fs::set_permissions(&binary, std::fs::Permissions::from_mode(0o755)).unwrap();
        }
        #[cfg(target_os = "macos")]
        {
            let _ = Command::new("/usr/bin/codesign")
                .args(["--force", "--sign", "-"])
                .arg(path)
                .status();
        }
        read_facts(path).unwrap()
    }

    #[cfg(target_os = "macos")]
    #[test]
    fn adhoc_bundles_pass_full_verification() {
        let dir = tempfile::tempdir().unwrap();
        let installed = make_app(
            &dir.path().join("Old.app"),
            "com.example.one",
            "Siphon",
            "1.0",
        );
        let staged = make_app(
            &dir.path().join("New.app"),
            "com.example.one",
            "Siphon",
            "2.0",
        );
        let facts = verify_staged(&staged.path, &installed).expect("adhoc 同身份应通过");
        assert_eq!(facts.version, "2.0");
    }

    #[cfg(target_os = "macos")]
    #[test]
    fn unsigned_staged_bundle_is_rejected() {
        let dir = tempfile::tempdir().unwrap();
        let installed = make_app(
            &dir.path().join("Old.app"),
            "com.example.one",
            "Siphon",
            "1.0",
        );
        let staged = make_app(
            &dir.path().join("New.app"),
            "com.example.one",
            "Siphon",
            "2.0",
        );
        // 破坏签名：改内容后不重签。
        std::fs::write(
            staged.path.join("Contents/MacOS/Siphon"),
            b"#!/bin/sh\nexit 9\n",
        )
        .unwrap();
        assert!(verify_staged(&staged.path, &installed).is_err());
    }

    #[cfg(target_os = "macos")]
    #[test]
    fn zip_round_trip_yields_the_same_bundle() {
        let dir = tempfile::tempdir().unwrap();
        let source = make_app(
            &dir.path().join("Src.app"),
            "com.example.one",
            "Siphon",
            "3.0",
        );
        let zip = dir.path().join("update.zip");
        // `--keepParent` 让 zip 里带上 .app 目录本身，与发布脚本一致。
        let status = Command::new("/usr/bin/ditto")
            .args(["-c", "-k", "--keepParent"])
            .arg(&source.path)
            .arg(&zip)
            .status()
            .unwrap();
        assert!(status.success());
        let out = dir.path().join("out");
        let app = unpack(&zip, &out).unwrap();
        let facts = read_facts(&app).unwrap();
        assert_eq!(facts.identifier, "com.example.one");
        assert_eq!(facts.version, "3.0");
    }
}
