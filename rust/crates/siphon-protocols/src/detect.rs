//! 协议探测与 scheme 白名单。
//!
//! 移植自 `macos/Sources/Siphon/Models/Protocols.swift`（`DownloadProtocol.detect`
//! 与 `URISchemes`）。这里是**唯一**的 scheme 表：剪贴板监听、探测、UI 帮助文案
//! 都从这里取，避免各处各写一份而漂移。
//!
//! # 与 Swift 版的三处刻意差异
//!
//! 1. **探测输入是 [`Uri`] 而非 `URL`** —— Rust 侧不引入 `url` crate（见 `uri.rs`）。
//! 2. **不再有 aria2 scheme 表** —— Rust 版不带 aria2c（`docs/DEVELOPMENT.md` §1.5.4）。
//!    `aria2` 原表里的 scheme 全部已被其他表覆盖（http/https/ftp → 原生，
//!    sftp → russh，magnet → librqbit，ed2k → 原生，file/data → 本地），
//!    因此合并进 [`all`] 后语义不变。
//! 3. **`registered` 不含 `siphon`** —— Rust 版 Bundle ID 是
//!    `com.xinkeju.siphon.rust`，自有 scheme 改为 `siphon-rust`，避免与
//!    已安装的 Swift 版抢同一个 URL handler。

use crate::uri::Uri;
use siphon_core::DownloadProtocol;

/// 被 `normalizer` 包成 HTTP(S) 后交给原生引擎的 URI 前端。
pub const FRONT_ENDS: [&str; 8] = [
    "thunder", "flashget", "qqdl", "webdav", "webdavs", "s3", "ipfs", "ipns",
];

/// 由系统 libcurl 承接的 scheme。
///
/// 比 Swift 版多 `ldap` / `ldaps`：它们出现在 Swift 版的 `registered`（声明能从浏览器
/// 接收）却不在其 `libcurlOnly`（承认能处理）里，是个空洞 —— 链接能递进来，
/// 探测却落到 `.https`。这里补齐。
pub const LIBCURL_ONLY: [&str; 17] = [
    "ftps", "smb", "smbs", "tftp", "gopher", "gophers", "rtsp", "dict", "imap", "imaps", "pop3",
    "pop3s", "smtp", "smtps", "ldap", "ldaps", "mqtt",
];

/// 由 OpenSSH / rsync / 平台挂载助手承接的 scheme。
pub const SYSTEM_TOOLS: [&str; 4] = ["scp", "rsync", "nfs", "afp"];

/// 额外被承认的 scheme（Swift 版的 `aria2` 表，Rust 版已无 aria2）。
pub const NATIVE_EXTRA: [&str; 6] = ["http", "https", "ftp", "sftp", "magnet", "ed2k"];

/// 另有两个由本项目自己处理的 scheme，不属于上面任何一类。
const LOCAL_SCHEMES: [&str; 2] = ["file", "data"];

/// 探测到未知 scheme 时是否走 libcurl 兜底。
pub fn is_known_scheme(scheme: &str) -> bool {
    FRONT_ENDS.contains(&scheme)
        || LIBCURL_ONLY.contains(&scheme)
        || SYSTEM_TOOLS.contains(&scheme)
        || NATIVE_EXTRA.contains(&scheme)
        || LOCAL_SCHEMES.contains(&scheme)
}

/// 需要注册为 URL handler 的 scheme（对应 Swift 版 `URISchemes.registered`）。
///
/// 与 Swift 版的唯一差异：自有 scheme 由 `siphon` 改为 `siphon-rust`（Bundle ID
/// `com.xinkeju.siphon.rust`），避免与已安装的 Swift 版抢同一个 handler。数量同为 33。
///
/// 刻意**不含** `http` / `https` / `ftp` / `file` / `data`：这些由浏览器与系统
/// 直接处理，注册它们只会让本应用抢走普通网页链接。
pub const REGISTERED: [&str; 33] = [
    "siphon-rust",
    "magnet",
    "ed2k",
    "thunder",
    "flashget",
    "qqdl",
    "sftp",
    "scp",
    "rsync",
    "webdav",
    "webdavs",
    "smb",
    "smbs",
    "nfs",
    "afp",
    "ipfs",
    "ipns",
    "s3",
    "ftps",
    "tftp",
    "gopher",
    "gophers",
    "rtsp",
    "dict",
    "imap",
    "imaps",
    "pop3",
    "pop3s",
    "smtp",
    "smtps",
    "ldap",
    "ldaps",
    "mqtt",
];

/// 由 URI 探测协议族。
///
/// 规则与 Swift 版逐条对齐：先按 scheme 分派，HTTP(S) 再按路径后缀细分，
/// `file:` 按扩展名细分，未知 scheme 落到 libcurl 兜底（`.curl`），
/// 完全不认识的 scheme 仍按 `.https` 处理（与 Swift 版一致 —— 交给引擎去失败）。
pub fn detect(uri: &Uri) -> DownloadProtocol {
    match uri.scheme() {
        "http" | "https" => classify_http(uri),
        "ftp" => DownloadProtocol::Ftp,
        "ftps" => DownloadProtocol::Ftps,
        "sftp" => DownloadProtocol::Sftp,
        "scp" => DownloadProtocol::Scp,
        "rsync" => DownloadProtocol::Rsync,
        "magnet" => DownloadProtocol::Magnet,
        "ed2k" => DownloadProtocol::Ed2k,
        "thunder" => DownloadProtocol::Thunder,
        "flashget" => DownloadProtocol::Flashget,
        "qqdl" => DownloadProtocol::Qqdl,
        "webdav" => DownloadProtocol::Webdav,
        "webdavs" => DownloadProtocol::Webdavs,
        "smb" => DownloadProtocol::Smb,
        "smbs" => DownloadProtocol::Smbs,
        "nfs" => DownloadProtocol::Nfs,
        "afp" => DownloadProtocol::Afp,
        "ipfs" => DownloadProtocol::Ipfs,
        "ipns" => DownloadProtocol::Ipns,
        "s3" => DownloadProtocol::S3,
        "file" => classify_local_file(uri),
        "data" => DownloadProtocol::Data,
        other => {
            if is_known_scheme(other) {
                DownloadProtocol::Curl
            } else {
                DownloadProtocol::Https
            }
        }
    }
}

/// HTTP(S) 按路径后缀细分。
///
/// 用**整个 URI 去掉查询串**（而非仅 path）做 `contains`，与 Swift 版一致：
/// 实践中 `.m3u8` 出现在 path 里，但 CDN 也会把它放在 path 之外的奇怪位置，
/// 宽松匹配比漏判好。
fn classify_http(uri: &Uri) -> DownloadProtocol {
    let full = uri.to_string().to_ascii_lowercase();
    let path = full.split('?').next().unwrap_or(&full);
    if path.contains(".m3u8") {
        return DownloadProtocol::Hls;
    }
    if path.contains(".mpd") {
        return DownloadProtocol::Dash;
    }
    if path.ends_with(".torrent") {
        return DownloadProtocol::Bittorrent;
    }
    if path.ends_with(".metalink") || path.ends_with(".meta4") {
        return DownloadProtocol::Metalink;
    }
    if [".m3u", ".pls", ".asx", ".wpl", ".lst"]
        .iter()
        .any(|ext| path.ends_with(ext))
    {
        return DownloadProtocol::Playlist;
    }
    if uri.scheme() == "http" {
        DownloadProtocol::Http
    } else {
        DownloadProtocol::Https
    }
}

fn classify_local_file(uri: &Uri) -> DownloadProtocol {
    match uri.path_extension().as_str() {
        "torrent" => DownloadProtocol::Bittorrent,
        "metalink" | "meta4" => DownloadProtocol::Metalink,
        "m3u8" => DownloadProtocol::Hls,
        "mpd" => DownloadProtocol::Dash,
        "m3u" | "pls" | "asx" | "wpl" | "lst" | "txt" | "nzb" => DownloadProtocol::Playlist,
        _ => DownloadProtocol::File,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn d(raw: &str) -> DownloadProtocol {
        detect(&Uri::parse(raw).unwrap())
    }

    #[test]
    fn matches_swift_detection_vectors() {
        // 逐条取自 macos/Tests/ProtocolTests/main.swift §1。
        let cases: [(&str, DownloadProtocol); 31] = [
            ("https://example.com/a.zip", DownloadProtocol::Https),
            ("http://example.com/a.zip", DownloadProtocol::Http),
            ("ftp://example.com/a.zip", DownloadProtocol::Ftp),
            ("ftps://example.com/a.zip", DownloadProtocol::Ftps),
            ("sftp://user@host/a.zip", DownloadProtocol::Sftp),
            ("scp://user@host/a.zip", DownloadProtocol::Scp),
            ("rsync://host/mod/a.zip", DownloadProtocol::Rsync),
            ("magnet:?xt=urn:btih:ABCD", DownloadProtocol::Magnet),
            (
                "ed2k://%7Cfile%7Ca.zip%7C1%7CABC%7C/",
                DownloadProtocol::Ed2k,
            ),
            (
                "thunder://QUFodHRwOi8vZXhhbXBsZS5jb20vYS56aXBaWg==",
                DownloadProtocol::Thunder,
            ),
            (
                "flashget://W0ZMQVNIR0VUXWh0dHA6Ly9leGFtcGxlLmNvbS9hLnppcFtGTEFTSEdFVF0=",
                DownloadProtocol::Flashget,
            ),
            (
                "qqdl://aHR0cDovL2V4YW1wbGUuY29tL2Euemlw",
                DownloadProtocol::Qqdl,
            ),
            ("webdav://host/dav/a.zip", DownloadProtocol::Webdav),
            ("webdavs://host/dav/a.zip", DownloadProtocol::Webdavs),
            ("smb://host/share/a.zip", DownloadProtocol::Smb),
            ("smbs://host/share/a.zip", DownloadProtocol::Smbs),
            ("nfs://host/export/a.zip", DownloadProtocol::Nfs),
            ("afp://host/share/a.zip", DownloadProtocol::Afp),
            ("ipfs://bafybeigdyrztabc/a.bin", DownloadProtocol::Ipfs),
            ("ipns://example.eth/a.bin", DownloadProtocol::Ipns),
            ("s3://bucket/a.bin", DownloadProtocol::S3),
            ("tftp://host/a.bin", DownloadProtocol::Curl),
            ("gopher://host/1/a", DownloadProtocol::Curl),
            ("rtsp://host/stream", DownloadProtocol::Curl),
            ("https://host/master.m3u8", DownloadProtocol::Hls),
            ("https://host/manifest.mpd", DownloadProtocol::Dash),
            ("https://host/a.torrent", DownloadProtocol::Bittorrent),
            ("https://host/a.meta4", DownloadProtocol::Metalink),
            ("https://host/list.m3u", DownloadProtocol::Playlist),
            ("file:///tmp/a.zip", DownloadProtocol::File),
            ("data:text/plain;base64,SGlwaG9u", DownloadProtocol::Data),
        ];
        for (raw, want) in cases {
            assert_eq!(d(raw), want, "{raw}");
        }
    }

    #[test]
    fn unknown_scheme_falls_back_to_https() {
        assert_eq!(d("weird://host/x"), DownloadProtocol::Https);
    }

    #[test]
    fn http_suffix_matching_ignores_query() {
        assert_eq!(d("https://h/a.m3u8?token=1"), DownloadProtocol::Hls);
        assert_eq!(d("https://h/a.torrent?x=1"), DownloadProtocol::Bittorrent);
    }

    #[test]
    fn local_file_uses_extension() {
        assert_eq!(d("file:///tmp/a.torrent"), DownloadProtocol::Bittorrent);
        assert_eq!(d("file:///tmp/a.meta4"), DownloadProtocol::Metalink);
        assert_eq!(d("file:///tmp/a.m3u8"), DownloadProtocol::Hls);
        assert_eq!(d("file:///tmp/a.mpd"), DownloadProtocol::Dash);
        assert_eq!(d("file:///tmp/a.m3u"), DownloadProtocol::Playlist);
        assert_eq!(d("file:///tmp/a.bin"), DownloadProtocol::File);
    }

    #[test]
    fn registered_schemes_are_all_recognised() {
        for s in REGISTERED {
            if s == "siphon-rust" {
                continue; // 自有 scheme，不是下载协议
            }
            assert!(is_known_scheme(s), "registered scheme {s} 未被承认");
        }
    }

    #[test]
    fn registered_schemes_are_unique() {
        let mut seen = std::collections::BTreeSet::new();
        for s in REGISTERED {
            assert!(seen.insert(s), "重复的 registered scheme {s}");
        }
    }

    #[test]
    fn ldap_is_recognised_as_libcurl() {
        assert_eq!(d("ldap://host/dc=x"), DownloadProtocol::Curl);
        assert_eq!(d("ldaps://host/dc=x"), DownloadProtocol::Curl);
    }
}
