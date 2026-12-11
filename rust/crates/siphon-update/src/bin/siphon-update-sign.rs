//! 发布侧签名工具：生成密钥对、给更新包签名、生成 `latest.json`。
//!
//! 只有**发布者**需要它，所以挂在 `sign` feature 后面，正式构建不会包含：
//!
//! ```text
//! # 一次性：生成密钥对（公钥提交进仓库，私钥留在本机）
//! cargo run -p siphon-update --features sign --bin siphon-update-sign -- keygen
//!
//! # 每次发版：算摘要 → 签名 → 生成 feed
//! cargo run -p siphon-update --features sign --bin siphon-update-sign -- feed \
//!     --key ~/.siphon-update-key \
//!     --version 0.2.0 \
//!     --url https://github.com/XINKEJU/Siphon/releases/download/v0.2.0/Siphon-Rust-0.2.0.zip
//! ```
//!
//! 签名覆盖 `"<version>\n<sha256>\n<url>"`，与 [`siphon_update::UpdateInfo::signed_payload`]
//! 逐字节一致 —— 两边任何一处改动都会让既有签名失效。

use std::path::{Path, PathBuf};

use ed25519_dalek::{Signer, SigningKey};
use siphon_update::digest;
use siphon_update::source::{is_valid_sha256, normalize_sha256};

const USAGE: &str = "\
siphon-update-sign — 发布侧签名工具

用法：
  siphon-update-sign keygen [--out PATH] [--force]
  siphon-update-sign sign  --key PATH (--sha256 HEX | --file PATH) --version V --url U
  siphon-update-sign feed  --key PATH (--sha256 HEX | --file PATH) --version V --url U [--notes TEXT]
  siphon-update-sign verify (--file PATH | 直接给 --version/--sha256/--url/--signature) [--pubkey B64]

说明：
  keygen 把私钥写成 32 字节 seed 的 hex（权限 0600），并把 base64 公钥打到 stdout；
  公钥要提交到 rust/keys/update-public-key.txt，私钥绝不入库。
";

fn main() {
    let argv: Vec<String> = std::env::args().skip(1).collect();
    if let Err(error) = run(&argv) {
        eprintln!("错误：{error}");
        std::process::exit(1);
    }
}

fn run(argv: &[String]) -> Result<(), String> {
    let Some(command) = argv.first().map(String::as_str) else {
        return Err(USAGE.trim_end().to_string());
    };
    match command {
        "-h" | "--help" | "help" => {
            println!("{}", USAGE.trim_end());
            Ok(())
        }
        "keygen" => keygen(&argv[1..]),
        "sign" => sign(&argv[1..], false),
        "feed" => sign(&argv[1..], true),
        "verify" => verify(&argv[1..]),
        other => Err(format!("未知子命令 {other}\n\n{}", USAGE.trim_end())),
    }
}

fn keygen(args: &[String]) -> Result<(), String> {
    let mut out: Option<PathBuf> = None;
    let mut force = false;
    let mut cursor = args.iter();
    while let Some(arg) = cursor.next() {
        match arg.as_str() {
            "--out" => out = Some(PathBuf::from(next(&mut cursor, "--out")?)),
            "--force" => force = true,
            other => return Err(format!("未知参数 {other}")),
        }
    }
    let path = out.unwrap_or_else(default_key_path);
    if path.exists() && !force && !confirm_overwrite(&path)? {
        return Err("已取消（未覆盖既有私钥）".to_string());
    }
    let key = SigningKey::generate(&mut rand_core::OsRng);
    write_secret(&path, &key)?;
    println!("{}", base64(key.verifying_key().as_bytes()));
    eprintln!();
    eprintln!("私钥已写入：{}（权限 0600）", path.display());
    eprintln!("请把上面这一行（公钥）保存到 rust/keys/update-public-key.txt，并提交。");
    eprintln!("私钥不要进版本库、不要上传。丢失私钥只影响后续签名，已发布的签名仍然有效。");
    Ok(())
}

/// 交互式确认：只有终端里才问；非交互（脚本/CI）下直接拒绝覆盖。
fn confirm_overwrite(path: &Path) -> Result<bool, String> {
    use std::io::{IsTerminal, Write};
    if !std::io::stdin().is_terminal() {
        return Ok(false);
    }
    eprint!(
        "{} 已存在，覆盖会让既有发布签名永久无法再生成。继续？[y/N] ",
        path.display()
    );
    std::io::stderr()
        .flush()
        .map_err(|error| error.to_string())?;
    let mut answer = String::new();
    std::io::stdin()
        .read_line(&mut answer)
        .map_err(|error| error.to_string())?;
    Ok(matches!(answer.trim(), "y" | "Y" | "yes"))
}

fn sign(args: &[String], as_feed: bool) -> Result<(), String> {
    let mut key_path: Option<PathBuf> = None;
    let mut version: Option<String> = None;
    let mut url: Option<String> = None;
    let mut sha256: Option<String> = None;
    let mut file: Option<PathBuf> = None;
    let mut notes: Option<String> = None;
    let mut cursor = args.iter();
    while let Some(arg) = cursor.next() {
        match arg.as_str() {
            "--key" => key_path = Some(PathBuf::from(next(&mut cursor, "--key")?)),
            "--version" => version = Some(next(&mut cursor, "--version")?.to_string()),
            "--url" => url = Some(next(&mut cursor, "--url")?.to_string()),
            "--sha256" => sha256 = Some(next(&mut cursor, "--sha256")?.to_string()),
            "--file" => file = Some(PathBuf::from(next(&mut cursor, "--file")?)),
            "--notes" => notes = Some(next(&mut cursor, "--notes")?.to_string()),
            other => return Err(format!("未知参数 {other}")),
        }
    }
    let key_path = key_path.ok_or("缺少 --key（私钥路径）")?;
    let version = version.ok_or("缺少 --version")?.trim().to_string();
    let url = url
        .ok_or("缺少 --url（更新包下载地址）")?
        .trim()
        .to_string();
    if version.is_empty() || url.is_empty() {
        return Err("--version 与 --url 都不能为空".to_string());
    }
    let sha = match (sha256, file) {
        (Some(_), Some(_)) => return Err("--sha256 与 --file 只能给一个".to_string()),
        (Some(hex), None) => hex,
        (None, Some(path)) => digest::of_file(&path).map_err(|error| error.to_string())?,
        (None, None) => return Err("缺少 --sha256 或 --file".to_string()),
    };
    let sha = normalize_sha256(Some(&sha))
        .ok_or("摘要必须是 64 位十六进制（可直接解压后的 zip 计算）")?;
    debug_assert!(is_valid_sha256(Some(&sha)));

    let key = read_secret(&key_path)?;
    let payload = format!("{version}\n{sha}\n{url}");
    let signature = key.sign(payload.as_bytes());
    let signature = base64(&signature.to_bytes());

    if as_feed {
        let mut object = serde_json::json!({
            "version": version,
            "url": url,
            "sha256": sha,
            "signature": signature,
        });
        if let Some(notes) = notes {
            object["notes"] = serde_json::Value::String(notes);
        }
        println!(
            "{}",
            serde_json::to_string_pretty(&object).map_err(|error| error.to_string())?
        );
        eprintln!("已生成 feed；把这段 JSON 放到 HTTPS 上（或作为 GitHub Release 资产）。");
    } else {
        println!("{signature}");
    }
    Ok(())
}

/// 用内置公钥（或 `--pubkey` 指定）验证一份 feed，方便发布后自检。
fn verify(args: &[String]) -> Result<(), String> {
    let mut file: Option<PathBuf> = None;
    let mut pubkey: Option<String> = None;
    let mut version: Option<String> = None;
    let mut url: Option<String> = None;
    let mut sha256: Option<String> = None;
    let mut signature: Option<String> = None;
    let mut cursor = args.iter();
    while let Some(arg) = cursor.next() {
        match arg.as_str() {
            "--file" => file = Some(PathBuf::from(next(&mut cursor, "--file")?)),
            "--pubkey" => pubkey = Some(next(&mut cursor, "--pubkey")?.to_string()),
            "--version" => version = Some(next(&mut cursor, "--version")?.to_string()),
            "--url" => url = Some(next(&mut cursor, "--url")?.to_string()),
            "--sha256" => sha256 = Some(next(&mut cursor, "--sha256")?.to_string()),
            "--signature" => signature = Some(next(&mut cursor, "--signature")?.to_string()),
            other => return Err(format!("未知参数 {other}")),
        }
    }
    let info = match file {
        Some(path) => {
            let body = std::fs::read_to_string(&path)
                .map_err(|error| format!("读取 {} 失败：{error}", path.display()))?;
            siphon_update::source::parse_feed(&body).ok_or("feed 格式无法识别")?
        }
        None => siphon_update::UpdateInfo {
            version: version.ok_or("缺少 --version 或 --file")?,
            url: url.ok_or("缺少 --url 或 --file")?,
            sha256: sha256,
            notes: None,
            signature: signature,
            page_url: None,
            tag: None,
            origin: siphon_update::Origin::Feed,
        },
    };
    let key = match pubkey {
        Some(raw) => siphon_update::signature::decode_public_key(Some(&raw)),
        None => siphon_update::config::baked_public_key(),
    };
    let key = key.ok_or("没有可用的公钥：给出 --pubkey，或用打包时内置公钥的构建")?;
    let payload = info
        .signed_payload()
        .ok_or("feed 里的 sha256 不是 64 位 hex")?;
    let verdict = siphon_update::signature::verify(info.signature.as_deref(), &payload, Some(&key));
    println!("{verdict}");
    if verdict == siphon_update::Verdict::Valid {
        return Ok(());
    }
    Err("签名未通过".to_string())
}

fn read_secret(path: &Path) -> Result<SigningKey, String> {
    let text = std::fs::read_to_string(path)
        .map_err(|error| format!("读取私钥 {} 失败：{error}", path.display()))?;
    let seed = hex_decode(text.trim()).ok_or("私钥文件不是合法的 64 位 hex")?;
    let seed: [u8; 32] = seed.try_into().map_err(|_| "私钥必须是 32 字节")?;
    Ok(SigningKey::from_bytes(&seed))
}

fn write_secret(path: &Path, key: &SigningKey) -> Result<(), String> {
    if let Some(dir) = path.parent()
        && !dir.as_os_str().is_empty()
    {
        std::fs::create_dir_all(dir).map_err(|error| error.to_string())?;
    }
    let hex = hex_encode(&key.to_bytes());
    std::fs::write(path, hex).map_err(|error| error.to_string())?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(path, std::fs::Permissions::from_mode(0o600))
            .map_err(|error| error.to_string())?;
    }
    Ok(())
}

fn default_key_path() -> PathBuf {
    std::env::var_os("HOME")
        .map(PathBuf::from)
        .unwrap_or_else(|| PathBuf::from("."))
        .join(".siphon-update-key")
}

fn next<'a>(cursor: &mut std::slice::Iter<'a, String>, flag: &str) -> Result<&'a str, String> {
    cursor
        .next()
        .map(String::as_str)
        .ok_or_else(|| format!("{flag} 缺少取值"))
}

fn hex_encode(bytes: &[u8]) -> String {
    let mut out = String::with_capacity(bytes.len() * 2);
    for byte in bytes {
        out.push_str(&format!("{byte:02x}"));
    }
    out
}

fn hex_decode(text: &str) -> Option<Vec<u8>> {
    if text.len() % 2 != 0 || !text.bytes().all(|b| b.is_ascii_hexdigit()) {
        return None;
    }
    (0..text.len())
        .step_by(2)
        .map(|i| u8::from_str_radix(&text[i..i + 2], 16).ok())
        .collect()
}

fn base64(bytes: &[u8]) -> String {
    const TABLE: &[u8] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let mut out = String::with_capacity(bytes.len().div_ceil(3) * 4);
    for chunk in bytes.chunks(3) {
        let b = [
            chunk[0],
            chunk.get(1).copied().unwrap_or(0),
            chunk.get(2).copied().unwrap_or(0),
        ];
        let n = (u32::from(b[0]) << 16) | (u32::from(b[1]) << 8) | u32::from(b[2]);
        out.push(TABLE[(n >> 18) as usize & 63] as char);
        out.push(TABLE[(n >> 12) as usize & 63] as char);
        out.push(if chunk.len() > 1 {
            TABLE[(n >> 6) as usize & 63] as char
        } else {
            '='
        });
        out.push(if chunk.len() > 2 {
            TABLE[n as usize & 63] as char
        } else {
            '='
        });
    }
    out
}
