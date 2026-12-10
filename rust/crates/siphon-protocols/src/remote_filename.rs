//! 远程文件名发现：路径里没有可用名字时（`/download?id=123`、`/file/`）的兜底。
//!
//! 移植自 `macos/Sources/Siphon/Protocols/RemoteFilenameResolver.swift`。
//!
//! 策略：先 HEAD，拿不到就发一个 1 字节的 Range GET（有些服务器拒绝 HEAD），
//! 然后读 `Content-Disposition`（RFC 6266）。
//!
//! 与 Swift 版的差异：网络访问抽成 [`RangeProbe`] trait，因此「先 HEAD 再 GET」
//! 的顺序与请求头白名单可以离线测试；真正的 HTTP 由上层实现。

use crate::content_disposition;
use crate::uri::Uri;

/// 值得转发给探测请求的头。
///
/// 引擎选项里还有 aria2 的内部键（`dir`、`out`……），它们不是合法的 HTTP 头。
pub const FORWARDED_HEADERS: [&str; 6] = [
    "user-agent",
    "referer",
    "cookie",
    "authorization",
    "accept",
    "accept-language",
];

/// 把引擎选项过滤成可以安全附加到探测请求上的头。
pub fn forwarded_headers(options: &[(String, String)]) -> Vec<(String, String)> {
    options
        .iter()
        .filter(|(k, _)| FORWARDED_HEADERS.contains(&k.to_ascii_lowercase().as_str()))
        .cloned()
        .collect()
}

/// 一次探测的结果。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ProbeResponse {
    pub status: u16,
    /// 响应头里的大小写不敏感查找由实现方保证；这里只关心
    /// `Content-Disposition`。
    pub content_disposition: Option<String>,
}

/// 探测后端。
pub trait RangeProbe {
    /// 发一次探测请求。`range` 为 `Some("bytes=0-0")` 时是 GET 兜底。
    fn probe(
        &self,
        url: &str,
        method: &str,
        range: Option<&str>,
        headers: &[(String, String)],
    ) -> Option<ProbeResponse>;
}

/// 探测计划：先 HEAD，再 GET + `Range: bytes=0-0`。
pub const PROBE_PLAN: [(&str, Option<&str>); 2] = [("HEAD", None), ("GET", Some("bytes=0-0"))];

/// 路径里点名不出来的时候才值得探测的末段（小写比较）。
///
/// 这些名字看着像文件名（有扩展名或干脆没有点），但实际上是端点而非资源名：
/// `/download.php`、`/get`、`/stream` 之类。移植自 Swift 版
/// `DownloadStore+Destination.swift::needsServerFilename` 的同一张表。
const GENERIC_SEGMENTS: [&str; 15] = [
    "download",
    "downloads",
    "file",
    "files",
    "get",
    "index",
    "redirect",
    "attachment",
    "data",
    "binary",
    "stream",
    "file.php",
    "download.php",
    "downloadfile",
    "getfile",
];

/// 该 URL 是否**值得**为文件名发一次探测请求。
///
/// 只在两种情况下返回 `true`：路径末段为空（`/`、`/file/`），或末段没有点、
/// 或末段就是 [`GENERIC_SEGMENTS`] 里的端点名。正常链接 `…/report.pdf` 返回
/// `false` —— 每加一个任务都多一次往返是不能接受的。
pub fn needs_probe(url: &str) -> bool {
    let Some(parsed) = Uri::parse_opt(url) else {
        return false;
    };
    let scheme = parsed.scheme().to_ascii_lowercase();
    if scheme != "http" && scheme != "https" {
        return false;
    }
    let last = parsed.last_path_component();
    if last.is_empty() || last == "/" {
        return true;
    }
    let lower = last.to_ascii_lowercase();
    if !lower.contains('.') {
        return true;
    }
    GENERIC_SEGMENTS.contains(&lower.as_str())
}

/// 建议的文件名；拿不到返回 `None`。
pub fn suggested_name(
    probe: &dyn RangeProbe,
    url: &str,
    options: &[(String, String)],
) -> Option<String> {
    let parsed = Uri::parse_opt(url)?;
    let scheme = parsed.scheme().to_ascii_lowercase();
    if scheme != "http" && scheme != "https" {
        return None;
    }
    let headers = forwarded_headers(options);
    for (method, range) in PROBE_PLAN {
        let Some(resp) = probe.probe(url, method, range, &headers) else {
            continue;
        };
        if !(200..400).contains(&resp.status) {
            continue;
        }
        if let Some(name) = resp
            .content_disposition
            .as_deref()
            .and_then(|cd| content_disposition::filename(Some(cd)))
            .filter(|n| !n.is_empty())
        {
            return Some(name);
        }
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::RefCell;

    struct Recorder {
        responses: Vec<Option<ProbeResponse>>,
        calls: RefCell<Vec<(String, Option<String>)>>,
    }

    impl RangeProbe for Recorder {
        fn probe(
            &self,
            _url: &str,
            method: &str,
            range: Option<&str>,
            _headers: &[(String, String)],
        ) -> Option<ProbeResponse> {
            self.calls
                .borrow_mut()
                .push((method.to_string(), range.map(str::to_string)));
            self.responses
                .get(self.calls.borrow().len() - 1)
                .cloned()
                .flatten()
        }
    }

    fn ok(cd: Option<&str>) -> Option<ProbeResponse> {
        Some(ProbeResponse {
            status: 200,
            content_disposition: cd.map(str::to_string),
        })
    }

    #[test]
    fn head_is_tried_first() {
        let rec = Recorder {
            responses: vec![ok(Some("attachment; filename=\"a.zip\""))],
            calls: RefCell::new(Vec::new()),
        };
        let name = suggested_name(&rec, "https://x/download?id=1", &[]);
        assert_eq!(name.as_deref(), Some("a.zip"));
        assert_eq!(rec.calls.borrow()[0], ("HEAD".to_string(), None));
    }

    #[test]
    fn falls_back_to_ranged_get_when_head_yields_nothing() {
        let rec = Recorder {
            responses: vec![None, ok(Some("attachment; filename=\"b.bin\""))],
            calls: RefCell::new(Vec::new()),
        };
        let name = suggested_name(&rec, "https://x/file/", &[]);
        assert_eq!(name.as_deref(), Some("b.bin"));
        let calls = rec.calls.borrow();
        assert_eq!(calls[0], ("HEAD".to_string(), None));
        assert_eq!(calls[1], ("GET".to_string(), Some("bytes=0-0".to_string())));
    }

    #[test]
    fn non_http_schemes_are_refused_without_probing() {
        let rec = Recorder {
            responses: vec![],
            calls: RefCell::new(Vec::new()),
        };
        assert!(suggested_name(&rec, "ftp://x/file", &[]).is_none());
        assert!(suggested_name(&rec, "not a url", &[]).is_none());
        assert!(rec.calls.borrow().is_empty());
    }

    #[test]
    fn error_statuses_and_missing_headers_yield_none() {
        let rec = Recorder {
            responses: vec![
                Some(ProbeResponse {
                    status: 404,
                    content_disposition: Some("attachment; filename=\"c\"".into()),
                }),
                ok(None),
            ],
            calls: RefCell::new(Vec::new()),
        };
        assert!(suggested_name(&rec, "https://x/f", &[]).is_none());
    }

    #[test]
    fn only_whitelisted_options_are_forwarded() {
        let opts = vec![
            ("User-Agent".to_string(), "UA".to_string()),
            ("dir".to_string(), "/downloads".to_string()),
            ("out".to_string(), "x.zip".to_string()),
            ("COOKIE".to_string(), "a=b".to_string()),
            ("X-Other".to_string(), "1".to_string()),
        ];
        let forwarded = forwarded_headers(&opts);
        assert_eq!(forwarded.len(), 2);
        assert!(forwarded.iter().any(|(k, _)| k == "User-Agent"));
        assert!(forwarded.iter().any(|(k, _)| k == "COOKIE"));
    }

    #[test]
    fn probes_only_when_the_path_cannot_name_the_file() {
        // 端点形态：值得问一次 Content-Disposition。
        assert!(needs_probe("https://x/download?id=123"));
        assert!(needs_probe("https://x/file/"));
        assert!(needs_probe("https://x"));
        assert!(needs_probe("https://x/download.php?id=7"));
        assert!(needs_probe("https://x/DOWNLOAD"));
        // 正常链接：不再多发一次往返。
        assert!(!needs_probe("https://x/report.pdf"));
        assert!(!needs_probe("https://x/a/b/archive.tar.gz"));
        // 非 HTTP 一律不探测（探也没用，探测器只支持 HTTP）。
        assert!(!needs_probe("ftp://x/download"));
        assert!(!needs_probe("magnet:?xt=urn:btih:abc"));
        assert!(!needs_probe("not a url"));
    }
}
