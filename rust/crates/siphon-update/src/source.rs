//! 更新源策略与三种响应体的解析。
//!
//! 这一层只做「把外部字节变成可判定的结构」，不发请求、不碰磁盘，因此每个
//! 分支都能用固定字符串断言。
//!
//! # 威胁模型
//!
//! 更新源地址存在用户可写的配置里（任何本地进程都能改），更新包又要被替换
//! 成可执行文件 —— 这是完整的供应链 RCE 面。所以：
//!
//! 1. **只接受 HTTPS**，且拒绝回环 / 私有 / 链路本地 / CGNAT 地址与带凭据的
//!    URL。`http://` 与 `file://` 会让网络中间人或本机进程直接指定可执行文件。
//! 2. **SHA-256 必填**：缺校验值的包永远进不了安装路径（GitHub 来源退化为
//!    「打开下载页」，自定义源直接报错）。
//! 3. 自定义源的包还必须有内置公钥可验的 Ed25519 签名（见 [`crate::signature`]）。
//!
//! 前两条在这里落地，第三条在下载阶段落地。

use serde_json::Value;

use crate::version::version_from_tag;

/// 通过策略检查的 HTTPS 地址。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct TrustedUrl {
    /// 原始（trim 后）地址，用于请求与签名载荷。
    pub raw: String,
    /// 小写主机名，用于确认对话框展示「从哪来」。
    pub host: String,
}

/// 更新出处。两者的信任锚不同：GitHub 靠资产摘要 + 暂存包校验，自定义源
/// 还必须带签名。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Origin {
    Feed,
    Github,
}

impl Origin {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Feed => "feed",
            Self::Github => "github",
        }
    }
}

/// 一条可用（或仅可提示）的更新信息。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct UpdateInfo {
    pub version: String,
    pub url: String,
    pub sha256: Option<String>,
    pub notes: Option<String>,
    /// Base64 Ed25519 签名，覆盖 `"<version>\n<sha256>\n<url>"`。
    pub signature: Option<String>,
    /// 发布页，供无法自动安装时打开浏览器。
    pub page_url: Option<String>,
    /// 原始 tag（`v0.6.3`），资产列表按它定位。
    pub tag: Option<String>,
    pub origin: Origin,
}

impl UpdateInfo {
    /// 是否具备自动安装的条件：HTTPS 资产地址 + 合法 SHA-256。
    pub fn installable(&self) -> bool {
        trusted_url(&self.url).is_some() && is_valid_sha256(self.sha256.as_deref())
    }

    /// 签名校验用的载荷。字段顺序是契约的一部分，改动即破坏既有签名。
    pub fn signed_payload(&self) -> Option<String> {
        let sha = normalize_sha256(self.sha256.as_deref())?;
        Some(format!("{}\n{}\n{}", self.version, sha, self.url))
    }
}

/// GitHub Release 里的一个资产。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ReleaseAsset {
    pub name: String,
    pub url: String,
    pub sha256: Option<String>,
}

/// 更新源策略：HTTPS、无凭据、非本地/内网。
///
/// 比 Swift 版**更严**的一点：所有 IPv6 字面量一律拒绝。真实的更新源
/// （GitHub / 对象存储）不会用 IP 字面量，而解析 `[::1]` 这类写法换来的只是
/// 绕过私有地址检查的风险。
pub fn trusted_url(raw: &str) -> Option<TrustedUrl> {
    let trimmed = raw.trim();
    if trimmed.len() < 8 || !trimmed[..8].eq_ignore_ascii_case("https://") {
        return None;
    }
    let rest = &trimmed[8..];
    let end = rest.find(['/', '?', '#']).unwrap_or(rest.len());
    let authority = &rest[..end];
    if authority.is_empty() || authority.contains('@') || authority.contains('[') {
        return None;
    }
    let (host, port) = match authority.rsplit_once(':') {
        Some((host, port)) => (host, Some(port)),
        None => (authority, None),
    };
    if let Some(port) = port {
        if port.is_empty() || !port.bytes().all(|b| b.is_ascii_digit()) {
            return None;
        }
        if port.parse::<u16>().ok() != Some(443) {
            return None;
        }
    }
    let host = host.to_ascii_lowercase();
    if host.is_empty() || host == "localhost" || host.ends_with(".localhost") {
        return None;
    }
    if host.ends_with(".local") {
        return None;
    }
    if let Some(ip) = parse_ipv4(&host)
        && is_private_v4(ip)
    {
        return None;
    }
    Some(TrustedUrl {
        raw: trimmed.to_string(),
        host,
    })
}

fn parse_ipv4(host: &str) -> Option<[u8; 4]> {
    let parts: Vec<&str> = host.split('.').collect();
    if parts.len() != 4 {
        return None;
    }
    let mut octets = [0u8; 4];
    for (i, part) in parts.iter().enumerate() {
        let value: u8 = part.parse().ok()?;
        octets[i] = value;
    }
    Some(octets)
}

fn is_private_v4(ip: [u8; 4]) -> bool {
    match ip[0] {
        0 | 10 | 127 => true,
        169 if ip[1] == 254 => true,
        172 if (16..=31).contains(&ip[1]) => true,
        192 if ip[1] == 168 => true,
        100 if (64..=127).contains(&ip[1]) => true,
        _ => false,
    }
}

/// 64 位十六进制（大小写均可，允许首尾空白）。
pub fn is_valid_sha256(value: Option<&str>) -> bool {
    normalize_sha256(value).is_some()
}

/// 归一化成小写 hex；不合法返回 `None`（而不是"空串"——两者含义不同）。
pub fn normalize_sha256(value: Option<&str>) -> Option<String> {
    let value = value?.trim();
    if value.len() != 64 || !value.bytes().all(|b| b.is_ascii_hexdigit()) {
        return None;
    }
    Some(value.to_ascii_lowercase())
}

/// `"sha256:abc…"` → `"abc…"`；`sha512:` 或垃圾一律 `None`。
///
/// GitHub 的 `assets[].digest` 形如 `sha256:<hex>`，不带该字段的老资产会给出
/// `null`，此时必须退化为「打开发布页」而不是无校验安装。
pub fn sha256_digest(digest: Option<&str>) -> Option<String> {
    let digest = digest?;
    let (kind, hex) = digest.split_once(':')?;
    if !kind.eq_ignore_ascii_case("sha256") {
        return None;
    }
    normalize_sha256(Some(hex))
}

/// 解析自定义更新源。接受裸对象或 `{"update": {...}}` 包装。
pub fn parse_feed(body: &str) -> Option<UpdateInfo> {
    let root: Value = serde_json::from_str(body).ok()?;
    let payload = root.get("update").unwrap_or(&root);
    let version = payload.get("version")?.as_str()?.trim().to_string();
    let url = payload.get("url")?.as_str()?.trim().to_string();
    if version.is_empty() || url.is_empty() {
        return None;
    }
    let signature = payload
        .get("signature")
        .and_then(Value::as_str)
        .or_else(|| payload.get("sig").and_then(Value::as_str))
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty());
    Some(UpdateInfo {
        version,
        url,
        sha256: payload
            .get("sha256")
            .and_then(Value::as_str)
            .and_then(|s| normalize_sha256(Some(s))),
        notes: payload
            .get("notes")
            .and_then(Value::as_str)
            .map(str::to_string),
        signature,
        page_url: None,
        tag: None,
        origin: Origin::Feed,
    })
}

/// 解析 `GET /repos/{repo}/releases/latest`。
///
/// draft / prerelease 一律忽略：自动更新只跟随正式发布。没有任何可下载资产
/// 的发布仍返回一条信息（version + page_url），这样「只发说明」的版本不会被
/// 静默吞掉，用户点按钮会打开发布页。
pub fn parse_github_release(body: &str) -> Option<UpdateInfo> {
    let root: Value = serde_json::from_str(body).ok()?;
    if root.get("draft").and_then(Value::as_bool).unwrap_or(false) {
        return None;
    }
    if root
        .get("prerelease")
        .and_then(Value::as_bool)
        .unwrap_or(false)
    {
        return None;
    }
    let tag = root.get("tag_name")?.as_str()?.trim().to_string();
    let version = version_from_tag(&tag)?;
    let page = root
        .get("html_url")
        .and_then(Value::as_str)
        .unwrap_or_default()
        .to_string();
    let notes = root.get("body").and_then(Value::as_str).map(str::to_string);
    let assets: Vec<&Value> = root
        .get("assets")
        .and_then(Value::as_array)
        .map(|list| list.iter().collect())
        .unwrap_or_default();
    let picked = assets
        .iter()
        .filter_map(|asset| {
            let name = asset.get("name").and_then(Value::as_str)?;
            let url = asset.get("browser_download_url").and_then(Value::as_str)?;
            if url.is_empty() {
                return None;
            }
            Some(ReleaseAsset {
                name: name.to_string(),
                url: url.to_string(),
                sha256: sha256_digest(asset.get("digest").and_then(Value::as_str)),
            })
        })
        .collect::<Vec<ReleaseAsset>>();
    let asset = preferred_asset(&picked);
    match asset {
        Some(asset) => Some(UpdateInfo {
            version,
            url: asset.url.clone(),
            sha256: asset.sha256.clone(),
            notes,
            signature: None,
            page_url: if page.is_empty() { None } else { Some(page) },
            tag: Some(tag),
            origin: Origin::Github,
        }),
        None => {
            if page.is_empty() {
                return None;
            }
            Some(UpdateInfo {
                version,
                url: page.clone(),
                sha256: None,
                notes,
                signature: None,
                page_url: Some(page),
                tag: Some(tag),
                origin: Origin::Github,
            })
        }
    }
}

/// 解析 `releases.atom`，用于 REST 被限流时的降级路径。
///
/// API 的匿名配额是**每 IP 每小时 60 次**，一台共享出口的机器很容易在
/// Siphon 自己没发请求的情况下就先耗尽。Atom 没有配额，代价只是拿不到资产
/// 列表 —— 那一步由 [`parse_expanded_assets`] 补。
///
/// feed 里既有正式发布也有裸 tag，而且只承诺「新的在前」，所以第一个 entry
/// **不是**最新的版本：整串 entry 逐个走，第一个 tag 通过
/// [`version_from_tag`](./fn.version_from_tag.html) 的才是答案（这个闸挡掉的
/// 就是 `archive/windows-native` 那类分支归档 tag）。
pub fn parse_github_atom(body: &str, repo: &str) -> Option<UpdateInfo> {
    for entry in atom_entries(body) {
        let Some(tag) = atom_tag(entry) else { continue };
        let Some(version) = version_from_tag(&tag) else {
            continue;
        };
        let page = format!("https://github.com/{repo}/releases/tag/{tag}");
        return Some(UpdateInfo {
            version,
            url: page.clone(),
            sha256: None,
            notes: atom_notes(entry),
            signature: None,
            page_url: Some(page),
            tag: Some(tag),
            origin: Origin::Github,
        });
    }
    None
}

/// feed 里的 `<entry>` 片段；没有包一层 `<entry>` 时把整段当一条（测试夹具、
/// 单条 feed）。
fn atom_entries(body: &str) -> Vec<&str> {
    let mut entries = Vec::new();
    let mut rest = body;
    while let Some(open) = rest.find("<entry>") {
        let after = &rest[open + "<entry>".len()..];
        let Some(close) = after.find("</entry>") else {
            break;
        };
        entries.push(&after[..close]);
        rest = &after[close + "</entry>".len()..];
    }
    if entries.is_empty() {
        entries.push(body);
    }
    entries
}

/// 一条 entry 指向的 release tag（取 `/releases/tag/` 链接）。只认链接里的
/// tag，避免 release 说明正文提到别的 tag 时把版本带偏。
fn atom_tag(entry: &str) -> Option<String> {
    const MARKER: &str = "/releases/tag/";
    let mut search = entry;
    while let Some(hit) = search.find(MARKER) {
        let rest = &search[hit + MARKER.len()..];
        let tag: String = rest
            .chars()
            .take_while(|c| !matches!(c, '"' | '\'' | '<' | '>' | '/' | '?' | '#' | '&'))
            .collect::<String>()
            .trim()
            .to_string();
        if !tag.is_empty() {
            return Some(tag);
        }
        search = rest;
    }
    None
}

/// 从一条 entry 的 `<content>` 里抽发布说明。
pub fn atom_notes(body: &str) -> Option<String> {
    let open = body.find("<content")?;
    let gt = body[open..].find('>')? + open;
    let close = body[gt..].find("</content>")? + gt;
    let raw = &body[gt + 1..close];
    let text = strip_html(&decode_html_entities(raw));
    if text.is_empty() {
        return None;
    }
    let limited: String = text.chars().take(4000).collect();
    Some(limited)
}

/// HTML 实体反转义。`&amp;` 放最后：`&amp;lt;` 必须留在 `&lt;`，不能被二次解码成 `<`。
fn decode_html_entities(value: &str) -> String {
    let mut out = value.to_string();
    for (entity, replacement) in [
        ("&lt;", "<"),
        ("&gt;", ">"),
        ("&quot;", "\""),
        ("&#39;", "'"),
        ("&apos;", "'"),
        ("&nbsp;", " "),
        ("&amp;", "&"),
    ] {
        out = out.replace(entity, replacement);
    }
    out
}

/// 块级标签换行 → 丢掉全部标签 → 去掉空行。
fn strip_html(html: &str) -> String {
    let mut text = html.to_string();
    for tag in [
        "</li>", "</p>", "</h1>", "</h2>", "</h3>", "</ul>", "</ol>", "<br>", "<br/>", "<br />",
    ] {
        text = text.replace(tag, "\n");
    }
    let mut out = String::with_capacity(text.len());
    let mut in_tag = false;
    for ch in text.chars() {
        match ch {
            '<' => in_tag = true,
            '>' => in_tag = false,
            _ if !in_tag => out.push(ch),
            _ => {}
        }
    }
    out.lines()
        .map(str::trim)
        .filter(|line| !line.is_empty())
        .collect::<Vec<_>>()
        .join("\n")
}

/// `https://github.com/{repo}/releases/expanded_assets/{tag}` —— GitHub 自己
/// 发布页加载的资产片段：没有配额，且每行都印着该资产的 `sha256:`。
pub fn expanded_assets_url(tag: &str, repo: &str) -> Option<TrustedUrl> {
    let escaped = percent_encode_segment(tag);
    trusted_url(&format!(
        "https://github.com/{repo}/releases/expanded_assets/{escaped}"
    ))
}

/// 只保留 URL 路径段安全的字符，其余按 UTF-8 字节百分号编码。
fn percent_encode_segment(value: &str) -> String {
    let mut out = String::with_capacity(value.len());
    for byte in value.as_bytes() {
        match byte {
            b'A'..=b'Z' | b'a'..=b'z' | b'0'..=b'9' | b'-' | b'.' | b'_' | b'~' => {
                out.push(*byte as char);
            }
            _ => out.push_str(&format!("%{byte:02X}")),
        }
    }
    out
}

/// 从资产列表 HTML 里抽 `{name, url, sha256}`。
///
/// 片段是一个平铺列表：每个资产贡献一个 `/releases/download/{tag}/{name}` 链接，
/// 摘要（若有）落在同一行，也就是「这个链接」到「下一个链接」之间。按行边界
/// 切分而不建 DOM，既零依赖，也不怕 GitHub 改 class 名。
pub fn parse_expanded_assets(html: &str, tag: &str, repo: &str) -> Vec<ReleaseAsset> {
    let marker = format!("/releases/download/{tag}/");
    let mut assets = Vec::new();
    let mut cursor = 0usize;
    while let Some(offset) = html[cursor..].find(&marker) {
        let name_start = cursor + offset + marker.len();
        let tail = &html[name_start..];
        let name_len = tail.find(['"', '<', '?', '#']).unwrap_or(tail.len());
        let raw_name = &tail[..name_len];
        let next = if name_len < tail.len() {
            let after = name_start + name_len;
            match html[after..].find(&marker) {
                Some(next_offset) => after + next_offset,
                None => html.len(),
            }
        } else {
            html.len()
        };
        if !raw_name.is_empty() {
            let row = &html[name_start + name_len..next];
            assets.push(ReleaseAsset {
                name: decode_html_entities(raw_name),
                url: format!("https://github.com/{repo}{marker}{raw_name}"),
                sha256: first_sha256(row),
            });
        }
        cursor = next;
        if cursor >= html.len() {
            break;
        }
    }
    assets
}

/// 行内第一个完整的 `sha256:<64 hex>`。
fn first_sha256(text: &str) -> Option<String> {
    let lower = text.to_ascii_lowercase();
    let mut cursor = 0usize;
    while let Some(offset) = lower[cursor..].find("sha256:") {
        let start = cursor + offset + "sha256:".len();
        let hex: String = text[start..]
            .chars()
            .take_while(|c| c.is_ascii_hexdigit())
            .take(64)
            .collect();
        if hex.len() == 64 {
            return Some(hex.to_ascii_lowercase());
        }
        cursor = start;
    }
    None
}

/// 资产排序：`.zip`（`ditto` 解包）优先于 `.dmg`（挂载后拷出）；同一后缀内
/// 「名字含 rust」优先于「含 siphon」，再是任意包 —— 同一个仓库里可能同时有
/// Swift 版与 Rust 版的资产，选错包虽然会在暂存校验被拦下，但让用户白等一次
/// 下载没有意义。
fn rank(asset: &ReleaseAsset) -> Option<u8> {
    let name = asset.name.to_ascii_lowercase();
    let rust = name.contains("rust");
    let siphon = name.contains("siphon");
    if name.ends_with(".zip") {
        Some(if rust {
            0
        } else if siphon {
            1
        } else {
            2
        })
    } else if name.ends_with(".dmg") {
        Some(if rust {
            3
        } else if siphon {
            4
        } else {
            5
        })
    } else {
        None
    }
}

/// 最合适的安装包（不加构建标记约束）。
pub fn preferred_asset(assets: &[ReleaseAsset]) -> Option<&ReleaseAsset> {
    assets
        .iter()
        .filter_map(|asset| rank(asset).map(|rank| (asset, rank)))
        .min_by_key(|(_, rank)| *rank)
        .map(|(asset, _)| asset)
}

/// 只考虑名字带 `hint` 的资产（例如 Rust 构建只认 `…Rust….zip`）。
///
/// `hint` 为 `None` / 空时等同 [`preferred_asset`]。**找不到就返回 `None`**，
/// 绝不回退到「随便一个 zip」—— 那会把同仓库另一条产品线的包当成更新。
pub fn pick_asset<'a>(assets: &'a [ReleaseAsset], hint: Option<&str>) -> Option<&'a ReleaseAsset> {
    let hint = hint
        .map(str::trim)
        .filter(|hint| !hint.is_empty())
        .map(str::to_ascii_lowercase);
    let Some(hint) = hint else {
        return preferred_asset(assets);
    };
    assets
        .iter()
        .filter(|asset| asset.name.to_ascii_lowercase().contains(&hint))
        .filter_map(|asset| rank(asset).map(|rank| (asset, rank)))
        .min_by_key(|(_, rank)| *rank)
        .map(|(asset, _)| asset)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn https_is_required() {
        assert!(trusted_url("https://github.com/x/y").is_some());
        assert!(trusted_url("  HTTPS://api.github.com/repos  ").is_some());
        assert!(trusted_url("http://github.com/x/y").is_none());
        assert!(trusted_url("file:///tmp/a.app.zip").is_none());
        assert!(trusted_url("ftp://example.com/a.zip").is_none());
        assert!(trusted_url("https://").is_none());
        assert!(trusted_url("github.com/a.zip").is_none());
        assert!(trusted_url("").is_none());
    }

    #[test]
    fn credentials_and_odd_ports_are_rejected() {
        // `user@host` 让真实主机藏在凭据后面，是典型的钓鱼/绕过写法。
        assert!(trusted_url("https://user:pass@github.com/a").is_none());
        assert!(trusted_url("https://github.com:8443/a").is_none());
        assert!(trusted_url("https://github.com:443/a").is_some());
        assert!(trusted_url("https://github.com:abc/a").is_none());
    }

    #[test]
    fn local_and_private_hosts_are_rejected() {
        for raw in [
            "https://localhost/a",
            "https://api.localhost/a",
            "https://printer.local/a",
            "https://127.0.0.1/a",
            "https://10.1.2.3/a",
            "https://192.168.1.1/a",
            "https://172.20.0.1/a",
            "https://169.254.1.1/a",
            "https://100.64.0.1/a",
            "https://0.0.0.0/a",
            "https://[::1]/a",
            "https://[fe80::1]/a",
        ] {
            assert!(trusted_url(raw).is_none(), "{raw} 不应通过");
        }
        // 公网 IP 与普通域名可以通过。
        assert!(trusted_url("https://8.8.8.8/a").is_some());
        assert!(trusted_url("https://objects.githubusercontent.com/a").is_some());
    }

    #[test]
    fn host_is_lowercased_for_display() {
        let url = trusted_url("https://API.GitHub.COM/repos/x").unwrap();
        assert_eq!(url.host, "api.github.com");
        assert_eq!(url.raw, "https://API.GitHub.COM/repos/x");
    }

    #[test]
    fn sha256_must_be_exactly_64_hex() {
        let good = "a".repeat(64);
        assert!(is_valid_sha256(Some(&good)));
        assert!(is_valid_sha256(Some(&good.to_uppercase())));
        assert!(!is_valid_sha256(Some(&"a".repeat(63))));
        assert!(!is_valid_sha256(Some(&"g".repeat(64))));
        assert!(!is_valid_sha256(Some("")));
        assert!(!is_valid_sha256(None));
        assert_eq!(normalize_sha256(Some(&good.to_uppercase())).unwrap(), good);
    }

    #[test]
    fn github_digest_is_normalised_or_dropped() {
        let hex = "b".repeat(64);
        assert_eq!(
            sha256_digest(Some(&format!("sha256:{hex}"))).unwrap(),
            hex.to_string()
        );
        assert_eq!(sha256_digest(Some(&format!("SHA256:{hex}"))).unwrap(), hex);
        // sha512 与垃圾摘要都不能当 sha256 用。
        assert!(sha256_digest(Some(&format!("sha512:{hex}"))).is_none());
        assert!(sha256_digest(Some("deadbeef")).is_none());
        assert!(sha256_digest(None).is_none());
    }

    #[test]
    fn feed_accepts_both_shapes() {
        let bare = r#"{"version":"0.2.0","url":"https://example.com/a.zip","sha256":"AA"}"#;
        let wrapped =
            r#"{"update":{"version":"0.2.0","url":"https://example.com/a.zip","sig":"abc"}}"#;
        assert_eq!(parse_feed(bare).unwrap().version, "0.2.0");
        // 非 64 位摘要视为未提供，而不是"有值但错"。
        assert!(parse_feed(bare).unwrap().sha256.is_none());
        let info = parse_feed(wrapped).unwrap();
        assert_eq!(info.signature.as_deref(), Some("abc"));
        assert_eq!(info.origin, Origin::Feed);
        assert!(parse_feed("{}").is_none());
        assert!(parse_feed(r#"{"version":"1.0"}"#).is_none());
        assert!(parse_feed("not json").is_none());
    }

    #[test]
    fn feed_signature_alias_is_read() {
        let body = r#"{"version":"1.0","url":"https://e.com/a.zip","signature":"  xyz  "}"#;
        assert_eq!(parse_feed(body).unwrap().signature.as_deref(), Some("xyz"));
    }

    #[test]
    fn github_release_picks_named_zip_and_digest() {
        let body = r#"{
            "tag_name": "v0.6.3",
            "html_url": "https://github.com/XINKEJU/Siphon/releases/tag/v0.6.3",
            "body": "notes",
            "draft": false,
            "prerelease": false,
            "assets": [
                {"name":"checksums.txt","browser_download_url":"https://x/checksums.txt","digest":"sha256:1111111111111111111111111111111111111111111111111111111111111111"},
                {"name":"something.zip","browser_download_url":"https://x/something.zip"},
                {"name":"Siphon-0.6.3.zip","browser_download_url":"https://x/Siphon-0.6.3.zip","digest":"sha256:ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef0123456789"}
            ]
        }"#;
        let info = parse_github_release(body).unwrap();
        assert_eq!(info.version, "0.6.3");
        assert_eq!(info.url, "https://x/Siphon-0.6.3.zip");
        assert_eq!(
            info.sha256.as_deref(),
            Some("abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789")
        );
        assert_eq!(info.tag.as_deref(), Some("v0.6.3"));
        assert_eq!(info.origin, Origin::Github);
        assert!(info.installable());
    }

    #[test]
    fn github_release_without_assets_still_announces() {
        let body = r#"{"tag_name":"v0.7.0","html_url":"https://github.com/x/y/releases/tag/v0.7.0","assets":[]}"#;
        let info = parse_github_release(body).unwrap();
        assert_eq!(info.version, "0.7.0");
        // 没有资产 → 不可自动安装，但有发布页可打开。
        assert!(!info.installable());
        assert_eq!(
            info.page_url.as_deref(),
            Some("https://github.com/x/y/releases/tag/v0.7.0")
        );
    }

    #[test]
    fn drafts_and_prereleases_are_ignored() {
        assert!(parse_github_release(r#"{"tag_name":"v1.0","draft":true,"assets":[]}"#).is_none());
        assert!(
            parse_github_release(r#"{"tag_name":"v1.0","prerelease":true,"assets":[]}"#).is_none()
        );
    }

    #[test]
    fn atom_yields_tag_notes_and_page() {
        let body = r#"<?xml version="1.0"?><feed><entry><title>v0.8.0</title>
        <link href="https://github.com/XINKEJU/Siphon/releases/tag/v0.8.0"/>
        <content type="html">&lt;ul&gt;&lt;li&gt;修复 A&lt;/li&gt;&lt;li&gt;新增 &amp;amp; B&lt;/li&gt;&lt;/ul&gt;</content>
        </entry></feed>"#;
        let info = parse_github_atom(body, "XINKEJU/Siphon").unwrap();
        assert_eq!(info.version, "0.8.0");
        assert_eq!(info.tag.as_deref(), Some("v0.8.0"));
        let notes = info.notes.unwrap();
        assert!(notes.contains("修复 A"), "{notes}");
        // 只解一层实体（与 Swift 同序）：XML 层把 `&amp;amp;` 解成 `&amp;`，
        // 不再二次解成 `&` —— 否则笔记里原本写的 `&amp;` 会被错误还原。
        assert!(notes.contains("新增 &amp; B"), "{notes}");
    }

    #[test]
    fn atom_without_tag_is_rejected() {
        assert!(parse_github_atom("<feed></feed>", "a/b").is_none());
        assert!(parse_github_atom("nonsense", "a/b").is_none());
    }

    /// feed 按 ref 创建时间排序且带裸 tag，所以第一篇可能不是版本。旧实现取
    /// 第一个 `/releases/tag/` 命中，于是 `archive/windows-native` 被当成
    /// macOS 的新版本（显示 `新版本 archive%2Fwindows-native`）。
    #[test]
    fn atom_skips_a_branch_tag_and_finds_the_version() {
        let body = r#"<feed>
        <entry><id>tag:github.com,2008:Repository/1/archive/windows-native</id>
            <link rel="alternate" href="https://github.com/XINKEJU/Siphon/releases/tag/archive%2Fwindows-native"/>
            <title>archive/windows-native</title>
            <content type="html">&lt;p&gt;归档：老结构分支&lt;/p&gt;</content></entry>
        <entry><link href="https://github.com/XINKEJU/Siphon/releases/tag/v0.6.4"/>
            <title>Siphon 0.6.4</title>
            <content type="html">&lt;p&gt;真正的新版本&lt;/p&gt;</content></entry>
        </feed>"#;
        let info = parse_github_atom(body, "XINKEJU/Siphon").unwrap();
        assert_eq!(info.version, "0.6.4");
        assert_eq!(info.tag.as_deref(), Some("v0.6.4"));
        // 说明必须取自被选中的那条 entry，而不是第一条。
        assert_eq!(info.notes.as_deref(), Some("真正的新版本"));
        assert!(!crate::version::is_newer(&info.version, "0.6.4"));
    }

    #[test]
    fn atom_with_only_branch_tags_reports_nothing() {
        let body = r#"<feed>
        <entry><link href="https://github.com/XINKEJU/Siphon/releases/tag/archive%2Fwindows-native"/></entry>
        <entry><link href="https://github.com/XINKEJU/Siphon/releases/tag/archive%2Fmacos-native"/></entry>
        </feed>"#;
        assert!(parse_github_atom(body, "XINKEJU/Siphon").is_none());
    }

    #[test]
    fn expanded_assets_carry_name_url_and_digest() {
        let hex = "c".repeat(64);
        let html = format!(
            "<div><a href=\"/XINKEJU/Siphon/releases/download/v0.9.0/Siphon-0.9.0.zip\">\
             Siphon-0.9.0.zip</a><span>sha256:{hex}</span></div>\
             <div><a href=\"/XINKEJU/Siphon/releases/download/v0.9.0/checksums.txt\">\
             checksums.txt</a></div>"
        );
        let assets = parse_expanded_assets(&html, "v0.9.0", "XINKEJU/Siphon");
        assert_eq!(assets.len(), 2);
        assert_eq!(assets[0].name, "Siphon-0.9.0.zip");
        assert_eq!(
            assets[0].url,
            "https://github.com/XINKEJU/Siphon/releases/download/v0.9.0/Siphon-0.9.0.zip"
        );
        assert_eq!(assets[0].sha256.as_deref(), Some(hex.as_str()));
        assert!(assets[1].sha256.is_none());
        assert_eq!(preferred_asset(&assets).unwrap().name, "Siphon-0.9.0.zip");
    }

    #[test]
    fn expanded_assets_ignore_incomplete_digest() {
        let html = "<a href=\"/r/releases/download/v1/a.zip\">a.zip</a>sha256:abc";
        let assets = parse_expanded_assets(html, "v1", "r");
        assert_eq!(assets.len(), 1);
        assert!(assets[0].sha256.is_none());
    }

    #[test]
    fn asset_hint_rejects_other_product_lines() {
        let asset = |name: &str| ReleaseAsset {
            name: name.to_string(),
            url: format!("https://x/{name}"),
            sha256: None,
        };
        let mixed = vec![asset("Siphon-0.6.4.zip"), asset("Siphon-Rust-0.1.0.zip")];
        // 带 hint 时选中 Rust 资产，而不是版本更高的 Swift 包。
        assert_eq!(
            pick_asset(&mixed, Some("rust")).unwrap().name,
            "Siphon-Rust-0.1.0.zip"
        );
        // 只有 Swift 资产 → 没有适用包，绝不回退。
        let swift_only = vec![asset("Siphon-0.6.4.zip")];
        assert!(pick_asset(&swift_only, Some("rust")).is_none());
        // 无 hint 时保持通用偏好。
        assert_eq!(
            pick_asset(&mixed, None).unwrap().name,
            "Siphon-Rust-0.1.0.zip"
        );
        // hint 为空串等同未设置。
        assert!(pick_asset(&swift_only, Some("  ")).is_some());
    }

    #[test]
    fn asset_preference_orders_zip_before_dmg() {
        let asset = |name: &str| ReleaseAsset {
            name: name.to_string(),
            url: format!("https://x/{name}"),
            sha256: None,
        };
        let list = vec![
            asset("Tool-1.dmg"),
            asset("Siphon-1.dmg"),
            asset("other.zip"),
            asset("Siphon-1.zip"),
        ];
        assert_eq!(preferred_asset(&list).unwrap().name, "Siphon-1.zip");
        let only_dmg = vec![asset("other.dmg"), asset("Siphon-1.dmg")];
        assert_eq!(preferred_asset(&only_dmg).unwrap().name, "Siphon-1.dmg");
        assert!(preferred_asset(&[asset("checksums.txt")]).is_none());
        assert!(preferred_asset(&[]).is_none());
    }

    #[test]
    fn tag_is_percent_encoded_in_asset_url() {
        let url = expanded_assets_url("v1.0+beta/2", "a/b").unwrap();
        assert!(url.raw.ends_with("/v1.0%2Bbeta%2F2"), "{}", url.raw);
    }

    #[test]
    fn signed_payload_uses_normalised_digest() {
        let info = UpdateInfo {
            version: "1.2.3".into(),
            url: "https://e.com/a.zip".into(),
            sha256: Some("D".repeat(64)),
            notes: None,
            signature: None,
            page_url: None,
            tag: None,
            origin: Origin::Feed,
        };
        assert_eq!(
            info.signed_payload().unwrap(),
            format!("1.2.3\n{}\nhttps://e.com/a.zip", "d".repeat(64))
        );
        let mut broken = info;
        broken.sha256 = None;
        assert!(broken.signed_payload().is_none());
    }

    #[test]
    fn html_entity_decoding_is_not_double_applied() {
        assert_eq!(decode_html_entities("&amp;lt;"), "&lt;");
        assert_eq!(
            decode_html_entities("a &lt; b &amp;&amp; c &gt; d"),
            "a < b && c > d"
        );
    }
}
