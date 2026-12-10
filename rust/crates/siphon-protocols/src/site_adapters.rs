//! 站点适配器：把「主机页面 / API」解析成一个或多个可下载文件。
//!
//! 移植自 `macos/Sources/Siphon/SiteAdapters/{SiteAdapterRegistry,SiteAdapters}.swift`。
//!
//! 解析结果是**短命**的（签名 / 会过期的 URL）：原 URL 始终单独保留，
//! 传输失败时可以重新解析。
//!
//! 与 Swift 版的差异：
//! - **不用正则**：Swift 用 `NSRegularExpression` 抓标签；这里用一个手写的标签
//!   扫描器（[`html::iter_tags`]），按「标签名 + 属性表」判定，属性顺序无关，
//!   并且天然大小写不敏感。
//! - 网络访问抽成 [`PageFetcher`] trait，使六个适配器的解析逻辑可完全离线测试。
//! - 未匹配的 host 原样透传（与 Swift 版对未适配 host 的既有行为一致）。
//! - **直链不再抓页面**：同一主机既有文件页面也有直链端点，Swift 版对直链也会
//!   先抓一遍页面（无大小上限，等于把整个文件读进内存）。这里用
//!   [`AdapterId::is_direct_download`] 提前判定，直链直接透传。

use crate::percent;
use crate::uri::Uri;
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;

/// 一条解析结果。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Resolution {
    pub url: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub suggested_name: Option<String>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub headers: BTreeMap<String, String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub size: Option<i64>,
    /// `"algorithm:hex"`（如 `"md5:..."`）；未知时为 `None`。
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub checksum: Option<String>,
}

impl Resolution {
    pub fn new(url: impl Into<String>) -> Self {
        Self {
            url: url.into(),
            suggested_name: None,
            headers: BTreeMap::new(),
            size: None,
            checksum: None,
        }
    }

    pub fn with_name(mut self, name: Option<String>) -> Self {
        self.suggested_name = name.filter(|n| !n.is_empty());
        self
    }

    pub fn with_size(mut self, size: Option<i64>) -> Self {
        self.size = size;
        self
    }

    pub fn with_checksum(mut self, checksum: Option<String>) -> Self {
        self.checksum = checksum;
        self
    }
}

/// 适配器失败原因。
#[derive(Debug, Clone, PartialEq, Eq, thiserror::Error)]
pub enum AdapterError {
    #[error("链接不存在或已被移除：{0}")]
    NotFound(String),
    #[error("无法解析站点页面：{0}")]
    ParseFailed(String),
    #[error("站点返回错误：{0}")]
    Upstream(String),
    #[error("该站点暂不支持：{0}")]
    Unsupported(String),
    #[error("网络请求失败：{0}")]
    Network(String),
}

/// 页面抓取后端。
pub trait PageFetcher {
    /// 取回 `url` 的正文。`headers` 是调用方给的附加头（User-Agent 由实现方
    /// 兜底）。非 2xx/3xx 必须返回 [`AdapterError::Upstream`]。
    fn fetch(&self, url: &str, headers: &[(String, String)]) -> Result<Vec<u8>, AdapterError>;
}

/// 适配器标识（持久化在任务旁，以便短命 URL 过期后从原链接重新解析）。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum AdapterId {
    GoogleDrive,
    MediaFire,
    Rapidgator,
    Lulustream,
    Gofile,
    ArchiveOrg,
}

impl AdapterId {
    /// 注册顺序即匹配顺序：更具体的主机必须排在更宽泛的前面。
    pub const ALL: [Self; 6] = [
        Self::GoogleDrive,
        Self::MediaFire,
        Self::Rapidgator,
        Self::Lulustream,
        Self::Gofile,
        Self::ArchiveOrg,
    ];

    pub const fn id(self) -> &'static str {
        match self {
            Self::GoogleDrive => "google-drive",
            Self::MediaFire => "mediafire",
            Self::Rapidgator => "rapidgator",
            Self::Lulustream => "lulustream",
            Self::Gofile => "gofile",
            Self::ArchiveOrg => "archive.org",
        }
    }

    /// 该适配器认领的主机模式（精确主机或 `*.domain`）。
    pub const fn patterns(self) -> &'static [&'static str] {
        match self {
            Self::GoogleDrive => &[
                "drive.google.com",
                "docs.google.com",
                "drive.usercontent.google.com",
            ],
            Self::MediaFire => &["mediafire.com", "*.mediafire.com"],
            Self::Rapidgator => &["rapidgator.net", "rapidgator.com"],
            Self::Lulustream => &["lulustream.com", "luluvdo.com", "*.lulustream.com"],
            Self::Gofile => &["gofile.io", "gofile.me", "*.gofile.io"],
            Self::ArchiveOrg => &["archive.org", "*.archive.org"],
        }
    }

    pub fn matches(self, url: &Uri) -> bool {
        host_matches(url.host(), self.patterns())
    }

    /// 这个 URL 是否**已经是**直链（因此不该再抓页面解析）。
    ///
    /// 为什么需要：适配器认领的是**主机**，而同一主机既有「文件页面」也有
    /// 「直链端点」。对直链再抓一次页面，会把整个文件读进内存再拿 HTML 解析器
    /// 去啃二进制 —— Swift 版在这里确实会这么做（`SiteAdapterHTTP.fetch` 无
    /// 大小上限）。这里按各站点的直链形状提前判定，交给调用方原样透传。
    ///
    /// 只列「有把握」的形状；判不准的一律返回 `false`（仍走页面解析），
    /// 因为放弃解析的代价是用户拿到一个 HTML 页。
    pub fn is_direct_download(self, url: &Uri) -> bool {
        match self {
            // `drive.usercontent.google.com` 只用于直出文件，没有页面形态。
            Self::GoogleDrive => url
                .host()
                .eq_ignore_ascii_case("drive.usercontent.google.com"),
            // 直链在 `download1234.mediafire.com` 这类子域上；主站是 `www.mediafire.com`。
            Self::MediaFire => url
                .host()
                .split('.')
                .next()
                .is_some_and(|label| label.to_ascii_lowercase().starts_with("download")),
            // `archive.org/download/<id>/<file>` 直接返回文件；
            // `archive.org/details/<id>` 才是条目页面。
            Self::ArchiveOrg => url.path().starts_with("/download/"),
            // 其余站点的直链带一次性 token，无法从形状判定，只能走解析。
            Self::Rapidgator | Self::Lulustream | Self::Gofile => false,
        }
    }
}

/// 匹配主机。模式可以是精确主机或 `*.example.com`；比较大小写不敏感，
/// 且两边都忽略前导 `www.`。
///
/// 通配符按**标签边界**匹配：`*.mediafire.com` 命中 `mediafire.com` 与
/// `app.mediafire.com`，但不命中 `notmediafire.com`。
pub fn host_matches(host: &str, patterns: &[&str]) -> bool {
    let host_lower = host.to_ascii_lowercase();
    let h = strip_www(&host_lower);
    patterns.iter().any(|p| {
        let pat_lower = p.to_ascii_lowercase();
        let pat = strip_www(&pat_lower);
        match pat.strip_prefix("*.") {
            Some(domain) => {
                h == domain
                    || (h.len() > domain.len() && h.ends_with(domain) && {
                        let cut = h.len() - domain.len();
                        h.as_bytes()[cut - 1] == b'.'
                    })
            }
            None => h == pat,
        }
    })
}

fn strip_www(s: &str) -> &str {
    s.strip_prefix("www.").unwrap_or(s)
}

/// 第一个认领该 URL 的适配器。
pub fn adapter_for(url: &Uri) -> Option<AdapterId> {
    AdapterId::ALL.into_iter().find(|a| a.matches(url))
}

/// 是否有适配器认领该主机（UI 用它显示「站点适配器」徽标，不发网络请求）。
pub fn is_known_site(url: &Uri) -> bool {
    adapter_for(url).is_some()
}

/// 用适配器解析一个 URL。
///
/// 没有适配器认领时返回 `Ok(None)`（调用方回退到普通请求）；认领但解析失败时
/// 返回真实错误，让调用方把失败原因呈现出来，而不是排一个注定失败的任务。
pub fn resolve(
    fetcher: &dyn PageFetcher,
    url: &str,
    options: &[(String, String)],
) -> Result<Option<Vec<Resolution>>, AdapterError> {
    let Some(parsed) = Uri::parse_opt(url) else {
        return Ok(None);
    };
    let Some(adapter) = adapter_for(&parsed) else {
        return Ok(None);
    };
    // 已经是直链：交给调用方透传，不要为解析而下载整个文件。
    if adapter.is_direct_download(&parsed) {
        return Ok(None);
    }
    let body = fetcher.fetch(url, options)?;
    let html = String::from_utf8_lossy(&body).into_owned();
    let out = match adapter {
        AdapterId::GoogleDrive => vec![google_drive::parse(&html, &parsed)?],
        AdapterId::MediaFire => vec![mediafire::parse(&html, &parsed)?],
        AdapterId::Rapidgator => vec![rapidgator::parse(&html, &parsed)?],
        AdapterId::Lulustream => vec![lulustream::parse(&html, &parsed)?],
        AdapterId::Gofile => {
            let cid = gofile::content_id(&parsed)?;
            gofile::parse(&body, &cid)?
        }
        AdapterId::ArchiveOrg => {
            let identifier = archive_org::identifier(&parsed)
                .ok_or_else(|| AdapterError::ParseFailed("未找到 archive.org 标识符".into()))?;
            // archive.org 走元数据 API，需要再抓一次。
            let api = format!("https://archive.org/metadata/{identifier}");
            let data = fetcher.fetch(&api, options)?;
            archive_org::parse(&data, &identifier)?
        }
    };
    Ok(Some(out))
}

/// 最多产出的文件数。
pub const MAX_RESOLUTIONS: usize = 200;

// ---------------------------------------------------------------- HTML 工具

pub mod html {
    /// 一个解析出来的标签：名字（小写）与属性表（键小写、值原样）。
    #[derive(Debug, Clone, PartialEq, Eq)]
    pub struct Tag {
        pub name: String,
        pub attrs: Vec<(String, String)>,
    }

    impl Tag {
        pub fn attr(&self, name: &str) -> Option<&str> {
            self.attrs
                .iter()
                .find(|(k, _)| k.eq_ignore_ascii_case(name))
                .map(|(_, v)| v.as_str())
        }
    }

    /// 扫描所有开始标签。注释、DOCTYPE 与结束标签被跳过。
    pub fn iter_tags(html: &str) -> Vec<Tag> {
        let bytes = html.as_bytes();
        let mut out = Vec::new();
        let mut i = 0;
        while i < bytes.len() {
            if bytes[i] != b'<' {
                i += 1;
                continue;
            }
            // 注释 / CDATA / 结束标签 / 声明：整体跳过。
            if html[i..].starts_with("<!--") {
                i = html[i..].find("-->").map_or(bytes.len(), |p| i + p + 3);
                continue;
            }
            if html[i..].starts_with("<!")
                || html[i..].starts_with("</")
                || html[i..].starts_with("<?")
            {
                i = html[i..].find('>').map_or(bytes.len(), |p| i + p + 1);
                continue;
            }
            // 标签名。
            let mut j = i + 1;
            while j < bytes.len() && (bytes[j].is_ascii_alphanumeric() || bytes[j] == b'-') {
                j += 1;
            }
            if j == i + 1 {
                i += 1;
                continue;
            }
            let name = html[i + 1..j].to_ascii_lowercase();
            let mut attrs = Vec::new();
            // 属性。
            while j < bytes.len() {
                while j < bytes.len() && bytes[j].is_ascii_whitespace() {
                    j += 1;
                }
                if j >= bytes.len() || bytes[j] == b'>' {
                    break;
                }
                if bytes[j] == b'/' {
                    j += 1;
                    continue;
                }
                let key_start = j;
                while j < bytes.len()
                    && !bytes[j].is_ascii_whitespace()
                    && bytes[j] != b'='
                    && bytes[j] != b'>'
                {
                    j += 1;
                }
                let key = html[key_start..j].to_ascii_lowercase();
                while j < bytes.len() && bytes[j].is_ascii_whitespace() {
                    j += 1;
                }
                let mut value = String::new();
                if j < bytes.len() && bytes[j] == b'=' {
                    j += 1;
                    while j < bytes.len() && bytes[j].is_ascii_whitespace() {
                        j += 1;
                    }
                    if j < bytes.len() && (bytes[j] == b'"' || bytes[j] == b'\'') {
                        let quote = bytes[j];
                        j += 1;
                        let vstart = j;
                        while j < bytes.len() && bytes[j] != quote {
                            j += 1;
                        }
                        value = html[vstart..j.min(bytes.len())].to_string();
                        if j < bytes.len() {
                            j += 1;
                        }
                    } else {
                        let vstart = j;
                        while j < bytes.len() && !bytes[j].is_ascii_whitespace() && bytes[j] != b'>'
                        {
                            j += 1;
                        }
                        value = html[vstart..j].to_string();
                    }
                }
                if !key.is_empty() {
                    attrs.push((key, value));
                }
            }
            out.push(Tag { name, attrs });
            i = html[j..].find('>').map_or(bytes.len(), |p| j + p + 1);
        }
        out
    }

    /// `<title>…</title>`（第一次出现），去标签、解实体、trim。
    pub fn title(html: &str) -> Option<String> {
        let lower = html.to_ascii_lowercase();
        let open = lower.find("<title")?;
        let gt = lower[open..].find('>')? + open;
        let close = lower[gt..].find("</title>")? + gt;
        let inner = &html[gt + 1..close];
        non_empty(decode(&strip_tags(inner)))
    }

    /// `<meta property="…" content="…">` 或 `name=…`。
    pub fn meta(html: &str, property: Option<&str>, name: Option<&str>) -> Option<String> {
        let key = property
            .map(|p| ("property", p))
            .or(name.map(|n| ("name", n)))?;
        for tag in iter_tags(html) {
            if tag.name != "meta" {
                continue;
            }
            if tag.attr(key.0) == Some(key.1)
                && let Some(content) = tag.attr("content")
            {
                return non_empty(decode(content));
            }
        }
        None
    }

    /// `<input name="…" value="…">`（属性顺序无关）。
    pub fn input_value(html: &str, name: &str) -> Option<String> {
        for tag in iter_tags(html) {
            if tag.name == "input"
                && tag.attr("name") == Some(name)
                && let Some(v) = tag.attr("value")
            {
                return non_empty(decode(v));
            }
        }
        None
    }

    /// 带 `id="…"` 的元素上的某个属性值（属性顺序无关）。
    pub fn attribute_by_id(html: &str, element_id: &str, attr: &str) -> Option<String> {
        iter_tags(html)
            .into_iter()
            .find(|t| t.attr("id") == Some(element_id))
            .and_then(|t| t.attr(attr).map(decode))
            .and_then(non_empty)
    }

    /// 第一个 `<tag … attr="…">` 的属性值。
    pub fn attribute_by_tag(html: &str, tag_name: &str, attr: &str) -> Option<String> {
        iter_tags(html)
            .into_iter()
            .find(|t| t.name == tag_name)
            .and_then(|t| t.attr(attr).map(decode))
            .and_then(non_empty)
    }

    /// 所有 `href` / `src` 属性值里包含 `needle` 的。
    pub fn links(html: &str, containing: &str, attr: &str) -> Vec<String> {
        iter_tags(html)
            .into_iter()
            .filter_map(|t| t.attr(attr).map(decode))
            .filter(|v| v.contains(containing))
            .collect()
    }

    /// 去掉所有标签。
    pub fn strip_tags(s: &str) -> String {
        let mut out = String::with_capacity(s.len());
        let mut depth = false;
        for ch in s.chars() {
            match ch {
                '<' => depth = true,
                '>' => depth = false,
                _ if !depth => out.push(ch),
                _ => {}
            }
        }
        out
    }

    /// 页面标题里常见的那几个实体。
    pub fn decode(s: &str) -> String {
        const ENTITIES: [(&str, &str); 10] = [
            ("&amp;", "&"),
            ("&quot;", "\""),
            ("&#34;", "\""),
            ("&apos;", "'"),
            ("&#39;", "'"),
            ("&lt;", "<"),
            ("&gt;", ">"),
            ("&nbsp;", " "),
            ("&#32;", " "),
            ("&nbsp", " "),
        ];
        let mut out = s.to_string();
        for (k, v) in ENTITIES {
            out = out.replace(k, v);
        }
        out.trim().to_string()
    }

    fn non_empty(s: String) -> Option<String> {
        (!s.is_empty()).then_some(s)
    }

    /// 去掉尾部的站点后缀，如 `" - Google Drive"` / `" | MediaFire"`。
    pub fn removing_trailing_site_suffixes(s: &str, suffixes: &[&str]) -> String {
        let mut out = s.to_string();
        for suf in suffixes {
            let lower = out.to_ascii_lowercase();
            let needle = suf.to_ascii_lowercase();
            if let Some(pos) = lower.rfind(&needle) {
                out.truncate(pos);
            }
        }
        out.trim().to_string()
    }
}

// ---------------------------------------------------------------- 各适配器

pub mod google_drive {
    use super::*;

    const TITLE_SUFFIXES: [&str; 5] = [
        " - Google Drive",
        " - Google Docs",
        " - Google Sheets",
        " - Google Slides",
        " - Google 云端硬盘",
    ];

    pub fn parse(page: &str, url: &Uri) -> Result<Resolution, AdapterError> {
        let file_id = file_id_from_url(url)
            .or_else(|| file_id_from_html(page))
            .ok_or_else(|| AdapterError::ParseFailed("未找到文件 ID".into()))?;
        let raw_title = html::meta(page, Some("og:title"), None)
            .or_else(|| html::title(page))
            .unwrap_or_default();
        let name = html::removing_trailing_site_suffixes(&raw_title, &TITLE_SUFFIXES);
        let confirm = html::input_value(page, "confirm").unwrap_or_else(|| "t".to_string());
        let final_url = format!(
            "https://drive.usercontent.google.com/download?id={file_id}&export=download&confirm={confirm}"
        );
        let mut res = Resolution::new(final_url).with_name(Some(name));
        res.headers.insert(
            "Referer".to_string(),
            "https://drive.google.com/".to_string(),
        );
        Ok(res)
    }

    fn file_id_from_url(url: &Uri) -> Option<String> {
        if let Some(id) = url
            .query_pairs()
            .into_iter()
            .find(|(k, _)| k == "id")
            .map(|(_, v)| v)
            .filter(|v| !v.is_empty())
        {
            return Some(id);
        }
        let parts: Vec<&str> = url.path().split('/').filter(|s| !s.is_empty()).collect();
        if let Some(i) = parts.iter().position(|p| *p == "d")
            && i + 1 < parts.len()
        {
            let candidate = parts[i + 1];
            if candidate != "view" && candidate != "edit" && !candidate.is_empty() {
                return Some(candidate.to_string());
            }
        }
        // `/file/<id>` 形状（没有 /d/ 段）。
        if parts.len() > 2 && parts[0] == "file" {
            return Some(parts[1].to_string());
        }
        None
    }

    /// 页面里任意位置出现的 `drive.google.com/file/d/<ID>/`。
    fn file_id_from_html(page: &str) -> Option<String> {
        let needle = "drive.google.com/file/d/";
        let start = page.find(needle)? + needle.len();
        let id: String = page[start..]
            .chars()
            .take_while(|c| c.is_ascii_alphanumeric() || *c == '_' || *c == '-')
            .collect();
        (!id.is_empty()).then_some(id)
    }
}

pub mod mediafire {
    use super::*;

    const TITLE_SUFFIXES: [&str; 2] = [" | MediaFire", " - MediaFire"];

    pub fn parse(page: &str, _url: &Uri) -> Result<Resolution, AdapterError> {
        let direct = html::attribute_by_id(page, "downloadButton", "href")
            .or_else(|| {
                html::links(page, ".mediafire.com", "href")
                    .into_iter()
                    .next()
            })
            .or_else(|| html::links(page, "/download/", "href").into_iter().next())
            .ok_or_else(|| {
                AdapterError::Upstream("未找到下载链接（可能需要登录或文件已删除）".into())
            })?;
        let name = html::meta(page, Some("og:title"), None)
            .or_else(|| html::title(page))
            .unwrap_or_default();
        let name = html::removing_trailing_site_suffixes(&name, &TITLE_SUFFIXES);
        Ok(Resolution::new(direct).with_name(Some(name)))
    }
}

pub mod rapidgator {
    use super::*;

    const TITLE_SUFFIXES: [&str; 3] = [" - Rapidgator", " - rapidgator.net", " | Rapidgator"];

    pub fn parse(page: &str, url: &Uri) -> Result<Resolution, AdapterError> {
        let candidate = html::attribute_by_id(page, "dl_link", "href")
            .or_else(|| html::links(page, "/files/", "href").into_iter().next())
            .or_else(|| html::links(page, "/download/", "href").into_iter().next())
            .ok_or_else(|| {
                AdapterError::Upstream(
                    "未解析到下载链接（免费下载可能需要等待或验证码，付费链接请登录账号）".into(),
                )
            })?;
        let absolute = Uri::join(url, &candidate)
            .map(|u| u.to_string())
            .unwrap_or(candidate);
        let name = html::title(page).unwrap_or_default();
        let name = html::removing_trailing_site_suffixes(&name, &TITLE_SUFFIXES);
        Ok(Resolution::new(absolute).with_name(Some(name)))
    }
}

pub mod lulustream {
    use super::*;

    const TITLE_SUFFIXES: [&str; 3] = [" - Lulustream", " - Watch online", " | Lulustream"];

    pub fn parse(page: &str, url: &Uri) -> Result<Resolution, AdapterError> {
        let raw = video_source(page).ok_or_else(|| {
            AdapterError::ParseFailed("未找到视频源（可能需要登录或已移除）".into())
        })?;
        let absolute = Uri::join(url, &raw).map(|u| u.to_string()).unwrap_or(raw);
        let name = html::meta(page, Some("og:title"), None)
            .or_else(|| html::title(page))
            .unwrap_or_default();
        let name = html::removing_trailing_site_suffixes(&name, &TITLE_SUFFIXES);
        Ok(Resolution::new(absolute).with_name(Some(name)))
    }

    fn video_source(page: &str) -> Option<String> {
        if let Some(src) = html::attribute_by_tag(page, "source", "src") {
            return Some(src);
        }
        // 播放器配置里的 `"file":"https://….mp4"` 或 `file: '…'`。
        for quote in ['"', '\''] {
            if let Some(v) = scan_file_value(page, quote) {
                return Some(v);
            }
        }
        None
    }

    fn scan_file_value(page: &str, quote: char) -> Option<String> {
        let lower = page.to_ascii_lowercase();
        let mut from = 0;
        while let Some(pos) = lower[from..].find("file") {
            let at = from + pos;
            from = at + 4;
            let mut j = from;
            let bytes = page.as_bytes();
            while j < bytes.len() && bytes[j].is_ascii_whitespace() {
                j += 1;
            }
            // JSON 键带引号：`"file":"…"`。裸键：`file: '…'`。
            if j < bytes.len() && (bytes[j] == b'"' || bytes[j] == b'\'') {
                j += 1;
                while j < bytes.len() && bytes[j].is_ascii_whitespace() {
                    j += 1;
                }
            }
            if j >= bytes.len() || bytes[j] != b':' {
                continue;
            }
            j += 1;
            while j < bytes.len() && bytes[j].is_ascii_whitespace() {
                j += 1;
            }
            if j >= bytes.len() || bytes[j] as char != quote {
                continue;
            }
            j += 1;
            let start = j;
            while j < bytes.len() && bytes[j] as char != quote {
                j += 1;
            }
            let value = &page[start..j.min(page.len())];
            let lower_value = value.to_ascii_lowercase();
            if (lower_value.starts_with("http://") || lower_value.starts_with("https://"))
                && [".mp4", ".m3u8", ".webm", ".flv"]
                    .iter()
                    .any(|ext| lower_value.contains(ext))
            {
                return Some(value.to_string());
            }
        }
        None
    }
}

pub mod gofile {
    use super::*;
    use serde_json::Value;

    /// 从 URL 里取内容 ID。
    pub fn content_id(url: &Uri) -> Result<String, AdapterError> {
        let parts: Vec<&str> = url.path().split('/').filter(|s| !s.is_empty()).collect();
        if let Some(i) = parts.iter().position(|p| *p == "d" || *p == "downloads")
            && i + 1 < parts.len()
        {
            return Ok(parts[i + 1].to_string());
        }
        // `gofile.io/d/<id>` 带尾斜杠时最后一段可能为空。
        if parts.len() > 2 {
            return Ok(parts[parts.len() - 1].to_string());
        }
        Err(AdapterError::ParseFailed("未找到 Gofile 内容 ID".into()))
    }

    /// API 地址。
    pub fn api_url(content_id: &str) -> String {
        format!("https://api.gofile.io/getContent?contentId={content_id}")
    }

    pub fn parse(data: &[u8], content_id: &str) -> Result<Vec<Resolution>, AdapterError> {
        let root: Value = serde_json::from_slice(data).map_err(|_| {
            AdapterError::ParseFailed(
                "Gofile API 响应无法解析（可能是私有内容或需要 Token）".into(),
            )
        })?;
        let contents = root
            .get("data")
            .and_then(|d| d.get("contents"))
            .and_then(|c| c.as_object())
            .ok_or_else(|| {
                AdapterError::ParseFailed(
                    "Gofile API 响应无法解析（可能是私有内容或需要 Token）".into(),
                )
            })?;
        let mut out = Vec::new();
        for (_, file) in contents {
            if file.get("type").and_then(Value::as_str) != Some("file") {
                continue;
            }
            let Some(link) = file.get("link").and_then(Value::as_str) else {
                continue;
            };
            let name = file.get("name").and_then(Value::as_str).map(str::to_string);
            let size = file.get("size").and_then(Value::as_i64);
            let checksum = file
                .get("md5")
                .and_then(Value::as_str)
                .map(|m| format!("md5:{m}"));
            out.push(
                Resolution::new(link)
                    .with_name(name)
                    .with_size(size)
                    .with_checksum(checksum),
            );
            if out.len() >= MAX_RESOLUTIONS {
                break;
            }
        }
        if out.is_empty() {
            return Err(AdapterError::NotFound(format!(
                "Gofile 内容为空或已删除：{content_id}"
            )));
        }
        Ok(out)
    }
}

pub mod archive_org {
    use super::*;
    use serde_json::Value;

    const PATH_KEYS: [&str; 3] = ["details", "download", "stream"];

    pub fn identifier(url: &Uri) -> Option<String> {
        let parts: Vec<&str> = url.path().split('/').filter(|s| !s.is_empty()).collect();
        let i = parts.iter().position(|p| PATH_KEYS.contains(p))?;
        let next = parts.get(i + 1)?;
        (!next.is_empty()).then(|| next.to_string())
    }

    pub fn api_url(identifier: &str) -> String {
        format!("https://archive.org/metadata/{identifier}")
    }

    pub fn parse(data: &[u8], identifier: &str) -> Result<Vec<Resolution>, AdapterError> {
        let root: Value = serde_json::from_slice(data)
            .map_err(|_| AdapterError::ParseFailed("archive.org 元数据无法解析".into()))?;
        let files = root
            .get("files")
            .and_then(Value::as_array)
            .ok_or_else(|| AdapterError::ParseFailed("archive.org 元数据无法解析".into()))?;
        let mut out = Vec::new();
        for file in files {
            let name = file.get("name").and_then(Value::as_str).unwrap_or("");
            if name.is_empty() {
                continue;
            }
            let source = file.get("source").and_then(Value::as_str).unwrap_or("");
            // 只有 original 是面向用户的下载；派生文件（缩略图、派生文本/zip、
            // 元数据、生成的 torrent）跳过。完全缺 `source` 的条目保留，
            // 这样不完整的元数据记录仍能产出文件。
            if source != "original" && !source.is_empty() {
                continue;
            }
            if name.ends_with("_thumb.jpg") || name.ends_with("_itemimage.jpg") {
                continue;
            }
            let encoded = percent::encode_path(name);
            let url = format!("https://archive.org/download/{identifier}/{encoded}");
            let size = file
                .get("size")
                .and_then(|v| v.as_i64().or_else(|| v.as_str()?.parse().ok()));
            let checksum = file
                .get("sha1")
                .and_then(Value::as_str)
                .map(|s| format!("sha1:{s}"))
                .or_else(|| {
                    file.get("md5")
                        .and_then(Value::as_str)
                        .map(|m| format!("md5:{m}"))
                });
            out.push(
                Resolution::new(url)
                    .with_name(Some(name.to_string()))
                    .with_size(size)
                    .with_checksum(checksum),
            );
            if out.len() >= MAX_RESOLUTIONS {
                break;
            }
        }
        if out.is_empty() {
            return Err(AdapterError::NotFound(format!(
                "archive.org 条目无可下载文件：{identifier}"
            )));
        }
        Ok(out)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::RefCell;

    fn u(s: &str) -> Uri {
        Uri::parse(s).unwrap()
    }

    struct Fixed {
        body: &'static str,
        calls: RefCell<Vec<String>>,
    }

    impl PageFetcher for Fixed {
        fn fetch(&self, url: &str, _headers: &[(String, String)]) -> Result<Vec<u8>, AdapterError> {
            self.calls.borrow_mut().push(url.to_string());
            Ok(self.body.as_bytes().to_vec())
        }
    }

    #[test]
    fn host_matching_ignores_case_and_www() {
        assert!(host_matches(
            "drive.google.com",
            AdapterId::GoogleDrive.patterns()
        ));
        assert!(host_matches(
            "WWW.MediaFire.com",
            AdapterId::MediaFire.patterns()
        ));
        assert!(host_matches(
            "sub.mediafire.com",
            AdapterId::MediaFire.patterns()
        ));
        assert!(!host_matches(
            "notmediafire.com",
            AdapterId::MediaFire.patterns()
        ));
        assert!(host_matches(
            "rapidgator.net",
            AdapterId::Rapidgator.patterns()
        ));
        assert!(host_matches(
            "luluvdo.com",
            AdapterId::Lulustream.patterns()
        ));
        assert!(host_matches(
            "sub.archive.org",
            AdapterId::ArchiveOrg.patterns()
        ));
        assert!(!host_matches(
            "example.com",
            AdapterId::ArchiveOrg.patterns()
        ));
    }

    #[test]
    fn direct_link_shapes_are_recognised_per_adapter() {
        // 直链：不该再抓页面（否则会把整个文件读进内存）。
        assert!(AdapterId::GoogleDrive.is_direct_download(&u(
            "https://drive.usercontent.google.com/download?id=A&export=download"
        )));
        assert!(
            AdapterId::MediaFire
                .is_direct_download(&u("https://download1234.mediafire.com/x/y/report.pdf"))
        );
        assert!(
            AdapterId::ArchiveOrg
                .is_direct_download(&u("https://archive.org/download/item/file.zip"))
        );
        // 页面：仍需解析。
        assert!(
            !AdapterId::GoogleDrive
                .is_direct_download(&u("https://drive.google.com/file/d/A/view"))
        );
        assert!(
            !AdapterId::MediaFire
                .is_direct_download(&u("https://www.mediafire.com/file/abc/report.pdf/file"))
        );
        assert!(!AdapterId::ArchiveOrg.is_direct_download(&u("https://archive.org/details/item")));
        // 带一次性 token 的直链判不出来，宁可继续解析。
        assert!(
            !AdapterId::Gofile
                .is_direct_download(&u("https://store1.gofile.io/download/abc/report.pdf"))
        );
    }

    #[test]
    fn direct_links_are_returned_as_none_without_fetching() {
        /// 被调用即 panics：证明「直链不抓页面」不是靠错误吞掉实现的。
        struct Panic;
        impl PageFetcher for Panic {
            fn fetch(
                &self,
                _url: &str,
                _headers: &[(String, String)],
            ) -> Result<Vec<u8>, AdapterError> {
                panic!("直链不应触发页面抓取");
            }
        }
        assert_eq!(
            resolve(
                &Panic,
                "https://download1234.mediafire.com/x/y/report.pdf",
                &[]
            ),
            Ok(None)
        );
        assert_eq!(
            resolve(&Panic, "https://archive.org/download/item/file.zip", &[]),
            Ok(None)
        );
    }

    #[test]
    fn registry_order_and_unknown_hosts() {
        assert_eq!(
            adapter_for(&u("https://drive.google.com/file/d/abc/view"))
                .unwrap()
                .id(),
            "google-drive"
        );
        assert_eq!(
            adapter_for(&u("https://mediafire.com/x")).unwrap().id(),
            "mediafire"
        );
        assert_eq!(
            adapter_for(&u("https://gofile.io/d/abc")).unwrap().id(),
            "gofile"
        );
        assert!(adapter_for(&u("https://example.com/x")).is_none());
        assert!(!is_known_site(&u("https://example.com/x")));
    }

    #[test]
    fn html_tag_scanner_handles_quotes_and_case() {
        let html = r#"<DIV ID="a" data-x='1' class=plain><input name="confirm" value="t"></DIV>"#;
        let tags = html::iter_tags(html);
        assert_eq!(tags.len(), 2);
        assert_eq!(tags[0].name, "div");
        assert_eq!(tags[0].attr("id"), Some("a"));
        assert_eq!(tags[0].attr("data-x"), Some("1"));
        assert_eq!(tags[0].attr("class"), Some("plain"));
        assert_eq!(html::input_value(html, "confirm").as_deref(), Some("t"));
    }

    #[test]
    fn html_title_meta_and_entities() {
        let html = r#"<html><head><title> Foo &amp; Bar </title>
            <meta property="og:title" content="Real &quot;Title&quot;"></head></html>"#;
        assert_eq!(html::title(html).as_deref(), Some("Foo & Bar"));
        assert_eq!(
            html::meta(html, Some("og:title"), None).as_deref(),
            Some("Real \"Title\"")
        );
        assert_eq!(html::meta(html, None, Some("missing")), None);
    }

    #[test]
    fn html_attribute_by_id_is_order_agnostic() {
        let a = r#"<a href="https://x/1" id="downloadButton">dl</a>"#;
        let b = r#"<a id="downloadButton" href="https://x/1">dl</a>"#;
        assert_eq!(
            html::attribute_by_id(a, "downloadButton", "href").as_deref(),
            Some("https://x/1")
        );
        assert_eq!(
            html::attribute_by_id(b, "downloadButton", "href").as_deref(),
            Some("https://x/1")
        );
    }

    #[test]
    fn google_drive_uses_query_id_and_confirm_token() {
        let page = r#"<html><head><title>report.pdf - Google Drive</title></head>
            <body><form><input name="confirm" value="abc"></form></body></html>"#;
        let res = google_drive::parse(
            page,
            &u("https://drive.google.com/uc?id=FILEID&export=download"),
        )
        .unwrap();
        assert_eq!(
            res.url,
            "https://drive.usercontent.google.com/download?id=FILEID&export=download&confirm=abc"
        );
        assert_eq!(res.suggested_name.as_deref(), Some("report.pdf"));
        assert_eq!(
            res.headers.get("Referer").map(String::as_str),
            Some("https://drive.google.com/")
        );
    }

    #[test]
    fn google_drive_falls_back_to_path_and_embedded_id() {
        // /file/d/<id>/view
        let res =
            google_drive::parse("", &u("https://drive.google.com/file/d/ABC123/view")).unwrap();
        assert!(res.url.contains("id=ABC123"));
        // 页面里嵌的链接
        let page = "see https://drive.google.com/file/d/XYZ_-9/ for details";
        let res = google_drive::parse(page, &u("https://drive.google.com/uc")).unwrap();
        assert!(res.url.contains("id=XYZ_-9"));
        // 都没有 → 报错。
        assert!(google_drive::parse("", &u("https://drive.google.com/uc")).is_err());
    }

    #[test]
    fn mediafire_prefers_download_button() {
        let page = r#"<html><head><title>pack.zip | MediaFire</title></head>
            <body><a id="downloadButton" href="https://download1.mediafire.com/x/pack.zip">Download</a></body></html>"#;
        let res =
            mediafire::parse(page, &u("https://www.mediafire.com/file/abc/pack.zip")).unwrap();
        assert_eq!(res.url, "https://download1.mediafire.com/x/pack.zip");
        assert_eq!(res.suggested_name.as_deref(), Some("pack.zip"));
    }

    #[test]
    fn mediafire_missing_link_is_an_upstream_error() {
        let err = mediafire::parse("<html></html>", &u("https://mediafire.com/x")).unwrap_err();
        assert!(matches!(err, AdapterError::Upstream(_)));
    }

    #[test]
    fn rapidgator_resolves_relative_links() {
        let page = r#"<html><head><title>movie.mkv - Rapidgator</title></head>
            <body><a href="/files/abc/movie.mkv">dl</a></body></html>"#;
        let res = rapidgator::parse(page, &u("https://rapidgator.net/file/abc")).unwrap();
        assert_eq!(res.url, "https://rapidgator.net/files/abc/movie.mkv");
        assert_eq!(res.suggested_name.as_deref(), Some("movie.mkv"));
    }

    #[test]
    fn lulustream_finds_source_tag_and_player_config() {
        let page = r#"<html><head><title>Clip - Lulustream</title></head>
            <body><video><source src="https://cdn.example/v.mp4"></video></body></html>"#;
        let res = lulustream::parse(page, &u("https://lulustream.com/e/abc")).unwrap();
        assert_eq!(res.url, "https://cdn.example/v.mp4");
        assert_eq!(res.suggested_name.as_deref(), Some("Clip"));

        let cfg =
            r#"<script>var cfg = {"file":"https://cdn.example/master.m3u8?token=1"};</script>"#;
        let res = lulustream::parse(cfg, &u("https://lulustream.com/e/abc")).unwrap();
        assert_eq!(res.url, "https://cdn.example/master.m3u8?token=1");

        let single = "<script>var p = {file: 'https://cdn.example/a.webm'};</script>";
        let res = lulustream::parse(single, &u("https://luluvdo.com/e/x")).unwrap();
        assert_eq!(res.url, "https://cdn.example/a.webm");

        assert!(lulustream::parse("<html></html>", &u("https://lulustream.com/e/x")).is_err());
    }

    #[test]
    fn gofile_content_id_and_parse() {
        assert_eq!(
            gofile::content_id(&u("https://gofile.io/d/ABC123")).unwrap(),
            "ABC123"
        );
        assert_eq!(
            gofile::content_id(&u("https://gofile.io/downloads/DEF")).unwrap(),
            "DEF"
        );
        assert!(gofile::content_id(&u("https://gofile.io/")).is_err());

        let json = br#"{"status":"ok","data":{"contents":{
            "1":{"type":"file","link":"https://store.gofile.io/a","name":"a.txt","size":10,"md5":"deadbeef"},
            "2":{"type":"folder","name":"sub"},
            "3":{"type":"file","link":"https://store.gofile.io/b","name":"b.txt","size":"20"}
        }}}"#;
        let out = gofile::parse(json, "ABC").unwrap();
        assert_eq!(out.len(), 2);
        let a = out
            .iter()
            .find(|r| r.suggested_name.as_deref() == Some("a.txt"))
            .unwrap();
        assert_eq!(a.size, Some(10));
        assert_eq!(a.checksum.as_deref(), Some("md5:deadbeef"));

        assert!(matches!(
            gofile::parse(br#"{"status":"error"}"#, "ABC"),
            Err(AdapterError::ParseFailed(_))
        ));
        assert!(matches!(
            gofile::parse(br#"{"data":{"contents":{}}}"#, "ABC"),
            Err(AdapterError::NotFound(_))
        ));
    }

    #[test]
    fn archive_org_identifier_and_filtering() {
        assert_eq!(
            archive_org::identifier(&u("https://archive.org/details/SomeItem")).as_deref(),
            Some("SomeItem")
        );
        assert_eq!(
            archive_org::identifier(&u("https://archive.org/download/Other")).as_deref(),
            Some("Other")
        );
        assert!(archive_org::identifier(&u("https://archive.org/")).is_none());

        let json = br#"{"files":[
            {"name":"a.txt","source":"original","size":"100","sha1":"abc","md5":"def"},
            {"name":"a_thumb.jpg","source":"original"},
            {"name":"a_itemimage.jpg","source":"original"},
            {"name":"a.pdf","source":"derivative"},
            {"name":"b.bin","size":2048,"md5":"beef"},
            {"name":"","source":"original"}
        ]}"#;
        let out = archive_org::parse(json, "SomeItem").unwrap();
        let names: Vec<&str> = out
            .iter()
            .filter_map(|r| r.suggested_name.as_deref())
            .collect();
        assert_eq!(names, vec!["a.txt", "b.bin"]);
        assert_eq!(out[0].checksum.as_deref(), Some("sha1:abc"));
        assert_eq!(out[0].size, Some(100));
        assert_eq!(out[1].checksum.as_deref(), Some("md5:beef"));
        assert_eq!(out[1].size, Some(2048));
        // 路径被百分号编码。
        assert!(
            out[0]
                .url
                .starts_with("https://archive.org/download/SomeItem/")
        );

        assert!(matches!(
            archive_org::parse(br#"{"files":[]}"#, "X"),
            Err(AdapterError::NotFound(_))
        ));
    }

    #[test]
    fn resolve_returns_none_for_unknown_hosts() {
        let f = Fixed {
            body: "",
            calls: RefCell::new(Vec::new()),
        };
        assert!(resolve(&f, "https://example.com/x", &[]).unwrap().is_none());
        assert!(f.calls.borrow().is_empty());
    }

    #[test]
    fn resolve_routes_to_the_matching_adapter() {
        let f = Fixed {
            body: r#"<a id="downloadButton" href="https://dl.example/pack.zip"></a>"#,
            calls: RefCell::new(Vec::new()),
        };
        let out = resolve(&f, "https://www.mediafire.com/file/x/pack.zip", &[])
            .unwrap()
            .unwrap();
        assert_eq!(out.len(), 1);
        assert_eq!(out[0].url, "https://dl.example/pack.zip");
        assert_eq!(f.calls.borrow().len(), 1);
    }

    #[test]
    fn resolutions_round_trip_through_json() {
        let mut r = Resolution::new("https://x/y").with_name(Some("y".into()));
        r.headers.insert("Referer".into(), "https://x/".into());
        let json = serde_json::to_string(&r).unwrap();
        assert!(json.contains("\"suggestedName\""));
        assert_eq!(serde_json::from_str::<Resolution>(&json).unwrap(), r);
    }
}
