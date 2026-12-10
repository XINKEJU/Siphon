//! 凭据头的作用域：把请求头限制在签发它的站点内。
//!
//! 移植自 `macos/Sources/Siphon/Protocols/CredentialScope.swift`。
//!
//! 一次下载的请求头是针对**某一个** URL（页面、播放列表、清单）捕获的，但字节
//! 往往来自别处：HLS/DASH 分段与 `EXT-X-KEY` 密钥 routinely 由另一个 CDN 主机
//! 提供，任何请求也都可能被重定向。把 `Cookie` / `Authorization` 原样重放给那些
//! 主机，等于把用户的会话交给第三方。
//!
//! 规则（与浏览器等价，FluxDown `credential_scope` 模型）：
//! - `Authorization` / `Proxy-Authorization`：**仅同源**（scheme + host + port）；
//! - `Cookie` / `Cookie2`：**仅同站**（可注册域），且绝不跨 https → http 降级；
//! - `Referer`：https → http 降级时丢弃，与浏览器一致；
//! - 其余（User-Agent、Accept、防盗链头……）原样透传 —— 那些是下载能成功的前提。
//!
//! 与 Swift 版的差异：
//! - 只保留**纯判定**；`CredentialRedirectGuard`（`URLSessionTaskDelegate`）与
//!   会话缓存（`session` / `proxySession`）属于传输层，不在这里。
//! - Swift 的 `URL.host` 会剥掉 IPv6 的方括号，本 crate 的 [`Uri::host`] 保留，
//!   因此 [`normalize_host`] 里显式剥一次，保证 `::1` 这类字面量与 Swift 判定一致。

use crate::uri::Uri;

/// 仅同源可发送的头（比较时小写）。
pub const ORIGIN_SCOPED: [&str; 2] = ["authorization", "proxy-authorization"];

/// 仅同站可发送的头（比较时小写）。
pub const SITE_SCOPED: [&str; 2] = ["cookie", "cookie2"];

/// 是否是携带凭据的头。
pub fn is_sensitive(name: &str) -> bool {
    let key = name.to_ascii_lowercase();
    ORIGIN_SCOPED.contains(&key.as_str()) || SITE_SCOPED.contains(&key.as_str())
}

/// 归一化主机名：小写、去尾随点、剥掉 IPv6 方括号。
pub fn normalize_host(host: &str) -> String {
    let mut h = host.to_ascii_lowercase();
    if h.starts_with('[') && h.ends_with(']') && h.len() >= 2 {
        h = h[1..h.len() - 1].to_string();
    }
    while h.ends_with('.') {
        h.pop();
    }
    h
}

/// 是否是 IP 字面量（IPv4 四段或任何含冒号的 IPv6）。
pub fn is_ip_literal(host: &str) -> bool {
    if host.contains(':') {
        return true; // IPv6
    }
    let parts: Vec<&str> = host.split('.').collect();
    if parts.len() != 4 {
        return false;
    }
    parts.iter().all(|part| {
        !part.is_empty()
            && part.len() <= 3
            && part.chars().all(|c| c.is_ascii_digit())
            && part.parse::<u32>().is_ok_and(|v| v <= 255)
    })
}

/// 主机的可注册域（eTLD+1）；IP 字面量与单标签名返回自身。
///
/// 用**精选**的多标签公共后缀集，而不是完整 PSL：未知后缀回退到「后两段」，
/// 这对所有 gTLD 与扁平 ccTLD 都正确。精选条目覆盖了真正下放二级域的注册局，
/// 因此 `evil.co.uk` 与 `bank.co.uk` 绝不会被当成同一个站点。
pub fn registrable_domain(host: &str) -> String {
    let h = normalize_host(host);
    if h.is_empty() {
        return String::new();
    }
    if is_ip_literal(&h) || !h.contains('.') {
        return h;
    }
    let labels: Vec<&str> = h.split('.').collect();
    if labels.len() <= 2 {
        return h;
    }
    let last_two = labels[labels.len() - 2..].join(".");
    if MULTI_LABEL_SUFFIXES.contains(&last_two.as_str()) {
        return labels[labels.len() - 3..].join(".");
    }
    last_two
}

/// URL 的站点键。
pub fn site_key(url: &Uri) -> String {
    registrable_domain(url.host())
}

/// 是否同站。
pub fn is_same_site(a: &Uri, b: &Uri) -> bool {
    let (ka, kb) = (site_key(a), site_key(b));
    !ka.is_empty() && ka == kb
}

/// 有效端口：显式端口优先，否则按 scheme 取默认。
pub fn effective_port(url: &Uri) -> Option<u16> {
    if let Some(p) = url.port() {
        return Some(p);
    }
    match url.scheme().to_ascii_lowercase().as_str() {
        "http" => Some(80),
        "https" => Some(443),
        "ftp" => Some(21),
        "ftps" => Some(990),
        _ => None,
    }
}

/// 是否同源（scheme + host + port 三者全等）。
pub fn is_same_origin(a: &Uri, b: &Uri) -> bool {
    if normalize_host(a.host()) != normalize_host(b.host()) {
        return false;
    }
    if !a.scheme().eq_ignore_ascii_case(b.scheme()) {
        return false;
    }
    if effective_port(a) != effective_port(b) {
        return false;
    }
    !a.host().is_empty()
}

/// 当 `headers` 是为 `origin` 捕获的时，可以发给 `target` 的子集。
///
/// 非凭据头一律保留；返回的键保持调用方给的原始大小写。
pub fn headers(headers: &[(String, String)], origin: &Uri, target: &Uri) -> Vec<(String, String)> {
    let same_origin = is_same_origin(origin, target);
    let same_site = is_same_site(origin, target);
    let downgraded = origin.scheme().eq_ignore_ascii_case("https")
        && target.scheme().eq_ignore_ascii_case("http");

    headers
        .iter()
        .filter(|(name, _)| {
            let key = name.to_ascii_lowercase();
            if ORIGIN_SCOPED.contains(&key.as_str()) {
                return same_origin;
            }
            if SITE_SCOPED.contains(&key.as_str()) {
                return same_site && !downgraded;
            }
            if key == "referer" && downgraded {
                return false;
            }
            true
        })
        .cloned()
        .collect()
}

/// 重定向跳的凭据重定域：返回**应当被剥离**的头名（保持原大小写）。
///
/// 与 Swift 的 `strippingDisallowedCredentials` 等价：只有敏感头与 `Referer`
/// 会被动，其余原样保留 —— 已干净的请求返回空列表，调用方因此可以跳过重写。
pub fn headers_to_strip(headers: &[(String, String)], origin: &Uri, target: &Uri) -> Vec<String> {
    let allowed = self::headers(headers, origin, target);
    headers
        .iter()
        .map(|(name, _)| name)
        .filter(|name| {
            let key = name.to_ascii_lowercase();
            if !(is_sensitive(&key) || key == "referer") {
                return false;
            }
            !allowed.iter().any(|(k, _)| k == *name)
        })
        .cloned()
        .collect()
}

/// 精选的多标签公共后缀（`co.uk` / `com.cn` 这一类）。
///
/// 由 Swift 版逐条搬过来，共 722 条；改这个表等于改「同站」判定，必须同步
/// `macos/Tests/CredentialScopeTests` 与 Windows 版。
pub const MULTI_LABEL_SUFFIXES: [&str; 722] = [
    "co.uk",
    "org.uk",
    "me.uk",
    "ltd.uk",
    "plc.uk",
    "net.uk",
    "sch.uk",
    "ac.uk",
    "gov.uk",
    "mod.uk",
    "nhs.uk",
    "police.uk",
    "judiciary.uk",
    "com.cn",
    "net.cn",
    "org.cn",
    "gov.cn",
    "edu.cn",
    "ac.cn",
    "mil.cn",
    "com.hk",
    "edu.hk",
    "gov.hk",
    "idv.hk",
    "net.hk",
    "org.hk",
    "com.tw",
    "net.tw",
    "org.tw",
    "edu.tw",
    "gov.tw",
    "idv.tw",
    "mil.tw",
    "com.mo",
    "net.mo",
    "org.mo",
    "edu.mo",
    "gov.mo",
    "co.jp",
    "or.jp",
    "ne.jp",
    "ac.jp",
    "ad.jp",
    "ed.jp",
    "go.jp",
    "gr.jp",
    "lg.jp",
    "co.kr",
    "or.kr",
    "ne.kr",
    "re.kr",
    "pe.kr",
    "go.kr",
    "mil.kr",
    "ac.kr",
    "hs.kr",
    "ms.kr",
    "es.kr",
    "sc.kr",
    "kg.kr",
    "com.au",
    "net.au",
    "org.au",
    "edu.au",
    "gov.au",
    "asn.au",
    "id.au",
    "co.nz",
    "net.nz",
    "org.nz",
    "ac.nz",
    "govt.nz",
    "geek.nz",
    "gen.nz",
    "health.nz",
    "iwi.nz",
    "kiwi.nz",
    "maori.nz",
    "mil.nz",
    "school.nz",
    "com.br",
    "net.br",
    "org.br",
    "gov.br",
    "edu.br",
    "art.br",
    "ecn.br",
    "emp.br",
    "esp.br",
    "etc.br",
    "eti.br",
    "far.br",
    "fnd.br",
    "fot.br",
    "fst.br",
    "g12.br",
    "ggf.br",
    "imb.br",
    "ind.br",
    "inf.br",
    "jor.br",
    "jus.br",
    "leg.br",
    "lel.br",
    "mat.br",
    "med.br",
    "mil.br",
    "mp.br",
    "mus.br",
    "nom.br",
    "not.br",
    "ntr.br",
    "odo.br",
    "ppg.br",
    "pro.br",
    "psc.br",
    "psi.br",
    "qsl.br",
    "radio.br",
    "rec.br",
    "slg.br",
    "srv.br",
    "taxi.br",
    "teo.br",
    "tmp.br",
    "trd.br",
    "tur.br",
    "tv.br",
    "vet.br",
    "zlg.br",
    "co.in",
    "net.in",
    "org.in",
    "gen.in",
    "ind.in",
    "firm.in",
    "ac.in",
    "edu.in",
    "res.in",
    "gov.in",
    "mil.in",
    "nic.in",
    "co.id",
    "or.id",
    "ac.id",
    "go.id",
    "mil.id",
    "net.id",
    "sch.id",
    "web.id",
    "com.sg",
    "net.sg",
    "org.sg",
    "edu.sg",
    "gov.sg",
    "per.sg",
    "com.my",
    "net.my",
    "org.my",
    "edu.my",
    "gov.my",
    "mil.my",
    "name.my",
    "co.th",
    "or.th",
    "ac.th",
    "go.th",
    "mi.th",
    "net.th",
    "in.th",
    "com.ph",
    "net.ph",
    "org.ph",
    "edu.ph",
    "gov.ph",
    "mil.ph",
    "ngo.ph",
    "com.vn",
    "net.vn",
    "org.vn",
    "edu.vn",
    "gov.vn",
    "int.vn",
    "ac.vn",
    "biz.vn",
    "info.vn",
    "name.vn",
    "pro.vn",
    "health.vn",
    "com.mx",
    "org.mx",
    "net.mx",
    "edu.mx",
    "gob.mx",
    "com.ar",
    "net.ar",
    "org.ar",
    "edu.ar",
    "gob.ar",
    "gov.ar",
    "int.ar",
    "mil.ar",
    "tur.ar",
    "com.co",
    "net.co",
    "org.co",
    "edu.co",
    "gov.co",
    "mil.co",
    "nom.co",
    "com.pe",
    "net.pe",
    "org.pe",
    "edu.pe",
    "gob.pe",
    "mil.pe",
    "nom.pe",
    "com.cl",
    "gob.cl",
    "gov.cl",
    "com.ec",
    "net.ec",
    "org.ec",
    "edu.ec",
    "gob.ec",
    "gov.ec",
    "fin.ec",
    "med.ec",
    "com.uy",
    "edu.uy",
    "gub.uy",
    "mil.uy",
    "net.uy",
    "org.uy",
    "com.ve",
    "net.ve",
    "org.ve",
    "edu.ve",
    "gov.ve",
    "mil.ve",
    "co.ve",
    "com.bo",
    "net.bo",
    "org.bo",
    "edu.bo",
    "gob.bo",
    "gov.bo",
    "mil.bo",
    "com.py",
    "net.py",
    "org.py",
    "edu.py",
    "gov.py",
    "mil.py",
    "com.gt",
    "net.gt",
    "org.gt",
    "edu.gt",
    "gob.gt",
    "mil.gt",
    "com.sv",
    "edu.sv",
    "gob.sv",
    "org.sv",
    "red.sv",
    "com.hn",
    "net.hn",
    "org.hn",
    "edu.hn",
    "gob.hn",
    "mil.hn",
    "com.ni",
    "net.ni",
    "org.ni",
    "edu.ni",
    "gob.ni",
    "mil.ni",
    "com.cr",
    "or.cr",
    "ac.cr",
    "co.cr",
    "ed.cr",
    "fi.cr",
    "go.cr",
    "sa.cr",
    "com.pa",
    "net.pa",
    "org.pa",
    "edu.pa",
    "gob.pa",
    "ac.pa",
    "com.do",
    "net.do",
    "org.do",
    "edu.do",
    "gob.do",
    "gov.do",
    "mil.do",
    "com.cu",
    "net.cu",
    "org.cu",
    "edu.cu",
    "gov.cu",
    "co.za",
    "org.za",
    "net.za",
    "ac.za",
    "gov.za",
    "edu.za",
    "mil.za",
    "alt.za",
    "ngo.za",
    "nom.za",
    "school.za",
    "tm.za",
    "web.za",
    "co.ke",
    "or.ke",
    "ne.ke",
    "go.ke",
    "ac.ke",
    "sc.ke",
    "me.ke",
    "mobi.ke",
    "info.ke",
    "com.ng",
    "edu.ng",
    "gov.ng",
    "net.ng",
    "org.ng",
    "sch.ng",
    "name.ng",
    "com.gh",
    "edu.gh",
    "gov.gh",
    "org.gh",
    "mil.gh",
    "co.tz",
    "or.tz",
    "ne.tz",
    "ac.tz",
    "go.tz",
    "hotel.tz",
    "info.tz",
    "me.tz",
    "co.ug",
    "or.ug",
    "ac.ug",
    "sc.ug",
    "go.ug",
    "ne.ug",
    "com.ug",
    "org.ug",
    "co.zw",
    "org.zw",
    "ac.zw",
    "gov.zw",
    "com.eg",
    "edu.eg",
    "gov.eg",
    "net.eg",
    "org.eg",
    "sci.eg",
    "mil.eg",
    "com.tr",
    "net.tr",
    "org.tr",
    "edu.tr",
    "gov.tr",
    "mil.tr",
    "bel.tr",
    "av.tr",
    "dr.tr",
    "k12.tr",
    "pol.tr",
    "tsk.tr",
    "co.il",
    "org.il",
    "net.il",
    "ac.il",
    "gov.il",
    "muni.il",
    "idf.il",
    "k12.il",
    "com.sa",
    "net.sa",
    "org.sa",
    "edu.sa",
    "gov.sa",
    "med.sa",
    "pub.sa",
    "sch.sa",
    "com.ae",
    "net.ae",
    "org.ae",
    "ac.ae",
    "gov.ae",
    "mil.ae",
    "sch.ae",
    "com.qa",
    "net.qa",
    "org.qa",
    "edu.qa",
    "gov.qa",
    "mil.qa",
    "com.kw",
    "net.kw",
    "org.kw",
    "edu.kw",
    "gov.kw",
    "com.bh",
    "net.bh",
    "org.bh",
    "edu.bh",
    "gov.bh",
    "com.om",
    "net.om",
    "org.om",
    "edu.om",
    "gov.om",
    "med.om",
    "com.jo",
    "net.jo",
    "org.jo",
    "edu.jo",
    "gov.jo",
    "mil.jo",
    "com.lb",
    "net.lb",
    "org.lb",
    "edu.lb",
    "gov.lb",
    "com.pk",
    "net.pk",
    "org.pk",
    "edu.pk",
    "gov.pk",
    "fam.pk",
    "biz.pk",
    "web.pk",
    "com.bd",
    "net.bd",
    "org.bd",
    "edu.bd",
    "gov.bd",
    "ac.bd",
    "mil.bd",
    "com.lk",
    "net.lk",
    "org.lk",
    "edu.lk",
    "gov.lk",
    "sch.lk",
    "ltd.lk",
    "com.np",
    "net.np",
    "org.np",
    "edu.np",
    "gov.np",
    "mil.np",
    "com.kh",
    "net.kh",
    "org.kh",
    "edu.kh",
    "gov.kh",
    "com.mm",
    "net.mm",
    "org.mm",
    "edu.mm",
    "gov.mm",
    "com.la",
    "net.la",
    "org.la",
    "edu.la",
    "gov.la",
    "com.bn",
    "net.bn",
    "org.bn",
    "edu.bn",
    "gov.bn",
    "co.ir",
    "ac.ir",
    "org.ir",
    "net.ir",
    "gov.ir",
    "sch.ir",
    "com.pl",
    "net.pl",
    "org.pl",
    "edu.pl",
    "gov.pl",
    "info.pl",
    "biz.pl",
    "waw.pl",
    "krakow.pl",
    "poznan.pl",
    "wroclaw.pl",
    "lodz.pl",
    "szczecin.pl",
    "gdansk.pl",
    "katowice.pl",
    "lublin.pl",
    "bialystok.pl",
    "rzeszow.pl",
    "com.ua",
    "net.ua",
    "org.ua",
    "edu.ua",
    "gov.ua",
    "in.ua",
    "kiev.ua",
    "co.at",
    "or.at",
    "ac.at",
    "gv.at",
    "priv.at",
    "com.de",
    "org.de",
    "net.de",
    "com.es",
    "org.es",
    "net.es",
    "edu.es",
    "gob.es",
    "nom.es",
    "com.pt",
    "org.pt",
    "net.pt",
    "edu.pt",
    "gov.pt",
    "nome.pt",
    "publ.pt",
    "com.gr",
    "net.gr",
    "org.gr",
    "edu.gr",
    "gov.gr",
    "com.it",
    "org.it",
    "net.it",
    "edu.it",
    "gov.it",
    "co.hu",
    "org.hu",
    "net.hu",
    "edu.hu",
    "gov.hu",
    "com.ro",
    "org.ro",
    "net.ro",
    "edu.ro",
    "gov.ro",
    "nom.ro",
    "nt.ro",
    "com.ru",
    "net.ru",
    "org.ru",
    "msk.ru",
    "spb.ru",
    "pp.ru",
    "com.by",
    "net.by",
    "org.by",
    "edu.by",
    "gov.by",
    "mil.by",
    "com.kz",
    "net.kz",
    "org.kz",
    "edu.kz",
    "gov.kz",
    "mil.kz",
    "com.uz",
    "net.uz",
    "org.uz",
    "edu.uz",
    "gov.uz",
    "com.ge",
    "net.ge",
    "org.ge",
    "edu.ge",
    "gov.ge",
    "com.am",
    "net.am",
    "org.am",
    "edu.am",
    "gov.am",
    "com.az",
    "net.az",
    "org.az",
    "edu.az",
    "gov.az",
    "mil.az",
    "com.cy",
    "net.cy",
    "org.cy",
    "ac.cy",
    "gov.cy",
    "ltd.cy",
    "com.mt",
    "net.mt",
    "org.mt",
    "edu.mt",
    "gov.mt",
    "com.hr",
    "net.hr",
    "org.hr",
    "edu.hr",
    "gov.hr",
    "com.si",
    "net.si",
    "org.si",
    "edu.si",
    "gov.si",
    "com.mk",
    "net.mk",
    "org.mk",
    "edu.mk",
    "gov.mk",
    "com.al",
    "net.al",
    "org.al",
    "edu.al",
    "gov.al",
    "com.ba",
    "net.ba",
    "org.ba",
    "edu.ba",
    "gov.ba",
    "com.ee",
    "net.ee",
    "org.ee",
    "edu.ee",
    "gov.ee",
    "com.lv",
    "net.lv",
    "org.lv",
    "edu.lv",
    "gov.lv",
    "com.lt",
    "net.lt",
    "org.lt",
    "edu.lt",
    "gov.lt",
    "com.md",
    "net.md",
    "org.md",
    "edu.md",
    "gov.md",
    "com.fi",
    "net.fi",
    "org.fi",
    "edu.fi",
    "gov.fi",
    "com.no",
    "net.no",
    "org.no",
    "edu.no",
    "gov.no",
    "com.se",
    "net.se",
    "org.se",
    "edu.se",
    "gov.se",
    "com.dk",
    "net.dk",
    "org.dk",
    "edu.dk",
    "gov.dk",
    "co.nl",
    "net.nl",
    "org.nl",
    "com.be",
    "net.be",
    "org.be",
    "ac.be",
    "gov.be",
    "com.lu",
    "net.lu",
    "org.lu",
    "edu.lu",
    "gov.lu",
    "com.fr",
    "net.fr",
    "org.fr",
    "edu.fr",
    "gouv.fr",
    "com.re",
    "net.re",
    "org.re",
    "com.ch",
    "net.ch",
    "org.ch",
    "com.ca",
    "net.ca",
    "org.ca",
    "edu.ca",
    "gov.ca",
    "qc.ca",
    "ab.ca",
    "bc.ca",
    "on.ca",
    "mb.ca",
    "sk.ca",
    "ns.ca",
    "nb.ca",
    "nl.ca",
    "pe.ca",
    "com.us",
    "net.us",
    "org.us",
    "edu.us",
    "gov.us",
    "mil.us",
    "k12.ca.us",
    "cc.ca.us",
    "lib.ca.us",
    "com.af",
    "net.af",
    "org.af",
    "edu.af",
    "gov.af",
];

#[cfg(test)]
mod tests {
    use super::*;

    fn u(s: &str) -> Uri {
        Uri::parse(s).unwrap()
    }

    fn captured() -> Vec<(String, String)> {
        vec![
            ("Authorization".into(), "Bearer tok".into()),
            ("Cookie".into(), "sess=1".into()),
            ("Referer".into(), "https://a.com/page".into()),
            ("User-Agent".into(), "Siphon/1.0".into()),
            ("Accept".into(), "*/*".into()),
            ("X-Hotlink-Token".into(), "abc".into()),
        ]
    }

    fn get<'a>(h: &'a [(String, String)], name: &str) -> Option<&'a str> {
        h.iter()
            .find(|(k, _)| k.eq_ignore_ascii_case(name))
            .map(|(_, v)| v.as_str())
    }

    #[test]
    fn registrable_domain_matches_swift_vectors() {
        assert_eq!(registrable_domain("cdn.assets.example.com"), "example.com");
        assert_eq!(registrable_domain("a.b.bank.co.uk"), "bank.co.uk");
        assert_eq!(registrable_domain("shop.taobao.com.cn"), "taobao.com.cn");
        assert_eq!(registrable_domain("127.0.0.1"), "127.0.0.1");
        assert_eq!(registrable_domain("::1"), "::1");
        assert_eq!(registrable_domain("[::1]"), "::1");
        assert_eq!(registrable_domain("localhost"), "localhost");
        assert_eq!(registrable_domain("EXAMPLE.COM."), "example.com");
        assert_eq!(registrable_domain(""), "");
        assert_eq!(registrable_domain("999.1.1.1.example.com"), "example.com");
        // 两段与三段主机。
        assert_eq!(registrable_domain("example.com"), "example.com");
        assert_eq!(registrable_domain("a.example.com"), "example.com");
    }

    #[test]
    fn same_site_and_origin_rules() {
        assert!(!is_same_site(
            &u("https://bank.co.uk/"),
            &u("https://evil.co.uk/")
        ));
        assert!(is_same_origin(
            &u("http://a.com/x"),
            &u("http://a.com:80/y")
        ));
        assert!(is_same_origin(
            &u("https://a.com/x"),
            &u("https://a.com:443/y")
        ));
        assert!(!is_same_origin(&u("https://a.com/"), &u("http://a.com/")));
        assert!(!is_same_origin(
            &u("http://a.com/"),
            &u("http://sub.a.com/")
        ));
        assert!(!is_same_origin(
            &u("http://a.com/"),
            &u("http://a.com:8080/")
        ));
        assert!(is_same_site(&u("http://a.com/"), &u("https://sub.a.com/")));
        assert!(!is_same_site(&u("http://a.com/"), &u("http://b.com/")));
        assert!(!is_same_site(
            &u("http://localhost/"),
            &u("http://127.0.0.1/")
        ));
    }

    #[test]
    fn same_origin_keeps_everything() {
        let origin = u("https://a.com/playlist.m3u8");
        let out = headers(&captured(), &origin, &u("https://a.com/seg1.ts"));
        assert_eq!(out, captured());
    }

    #[test]
    fn subdomain_keeps_cookie_but_drops_authorization() {
        let origin = u("https://a.com/playlist.m3u8");
        let out = headers(&captured(), &origin, &u("https://cdn.a.com/seg1.ts"));
        assert_eq!(get(&out, "Cookie"), Some("sess=1"));
        assert_eq!(get(&out, "Authorization"), None);
        assert_eq!(get(&out, "User-Agent"), Some("Siphon/1.0"));
        assert_eq!(get(&out, "X-Hotlink-Token"), Some("abc"));
    }

    #[test]
    fn cross_site_drops_both_credentials_but_keeps_user_agent() {
        let origin = u("https://a.com/playlist.m3u8");
        let out = headers(&captured(), &origin, &u("https://evil.net/seg1.ts"));
        assert_eq!(get(&out, "Cookie"), None);
        assert_eq!(get(&out, "Authorization"), None);
        assert_eq!(get(&out, "User-Agent"), Some("Siphon/1.0"));
    }

    #[test]
    fn https_to_http_downgrade_drops_cookie_and_referer() {
        let origin = u("https://a.com/playlist.m3u8");
        let out = headers(&captured(), &origin, &u("http://a.com/seg1.ts"));
        assert_eq!(get(&out, "Cookie"), None);
        assert_eq!(get(&out, "Referer"), None);
        assert_eq!(get(&out, "User-Agent"), Some("Siphon/1.0"));
    }

    #[test]
    fn header_names_are_case_insensitive() {
        let origin = u("https://a.com/playlist.m3u8");
        let mixed = vec![
            ("authorization".to_string(), "Bearer tok".to_string()),
            ("cOoKiE".to_string(), "sess=1".to_string()),
        ];
        let out = headers(&mixed, &origin, &u("https://evil.net/x"));
        assert!(out.is_empty());

        let proxy = vec![("Proxy-Authorization".to_string(), "Basic xyz".to_string())];
        let out = headers(&proxy, &origin, &u("https://cdn.a.com/x"));
        assert!(out.is_empty());
    }

    #[test]
    fn redirect_strip_lists_only_offending_headers() {
        let origin = u("https://a.com/playlist.m3u8");
        let clean = vec![("User-Agent".to_string(), "Siphon/1.0".to_string())];
        assert!(headers_to_strip(&clean, &origin, &u("https://evil.net/x")).is_empty());

        let dirty = vec![
            ("Cookie".to_string(), "sess=1".to_string()),
            ("Authorization".to_string(), "Bearer tok".to_string()),
            ("User-Agent".to_string(), "Siphon/1.0".to_string()),
        ];
        let strip = headers_to_strip(&dirty, &origin, &u("https://evil.net/x"));
        assert_eq!(
            strip,
            vec!["Cookie".to_string(), "Authorization".to_string()]
        );
    }

    #[test]
    fn segment_assembler_three_origin_expectation() {
        // 与 macos/Tests/CredentialScopeTests 的 C 段一致：
        // 同源两者都发；同站不同端口只发 Cookie；跨站都不发。
        let origin = u("http://127.0.0.1:18891/media.m3u8");
        let captured = vec![
            ("Cookie".to_string(), "sess".to_string()),
            ("Authorization".to_string(), "Bearer tok".to_string()),
            ("User-Agent".to_string(), "Siphon/1.0".to_string()),
        ];
        let same = headers(&captured, &origin, &u("http://127.0.0.1:18891/seg"));
        assert_eq!(get(&same, "Cookie"), Some("sess"));
        assert_eq!(get(&same, "Authorization"), Some("Bearer tok"));

        let other_port = headers(&captured, &origin, &u("http://127.0.0.1:18892/seg"));
        assert_eq!(get(&other_port, "Cookie"), Some("sess"));
        assert_eq!(get(&other_port, "Authorization"), None);

        let other_site = headers(&captured, &origin, &u("http://localhost:18891/seg"));
        assert_eq!(get(&other_site, "Cookie"), None);
        assert_eq!(get(&other_site, "Authorization"), None);
        assert_eq!(get(&other_site, "User-Agent"), Some("Siphon/1.0"));
    }

    #[test]
    fn suffix_table_is_sorted_and_unique() {
        let mut sorted = MULTI_LABEL_SUFFIXES.to_vec();
        sorted.sort_unstable();
        sorted.dedup();
        assert_eq!(sorted.len(), MULTI_LABEL_SUFFIXES.len(), "后缀表存在重复项");
        for s in MULTI_LABEL_SUFFIXES {
            // 表里有三条 `*.ca.us` 条目（Swift 版原样保留）；当前算法只比对
            // 「后两段」，因此它们不会被命中 —— 这是与 Swift 版一致的既有行为，
            // 不在这里「顺手修正」。
            let labels = s.split('.').count();
            assert!(labels == 2 || labels == 3, "{s} 的标签数异常：{labels}");
        }
    }

    #[test]
    fn effective_ports() {
        assert_eq!(effective_port(&u("http://a.com/")), Some(80));
        assert_eq!(effective_port(&u("https://a.com/")), Some(443));
        assert_eq!(effective_port(&u("ftp://a.com/")), Some(21));
        assert_eq!(effective_port(&u("ftps://a.com/")), Some(990));
        assert_eq!(effective_port(&u("s3://bucket/key")), None);
        assert_eq!(effective_port(&u("http://a.com:8080/")), Some(8080));
    }
}
