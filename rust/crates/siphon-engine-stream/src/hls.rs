//! HLS 播放列表解析。
//!
//! 移植自 `macos/Sources/Siphon/Engines/HLS/HLSParser.swift`，行为与其中的
//! 解析向量逐条对齐（见本文件末尾的测试）。
//!
//! 覆盖：主播放列表（变体 + 带宽 + AUDIO 组）、媒体播放列表（分片、
//! `EXT-X-BYTERANGE` 隐式续接、`EXT-X-MAP` fMP4 初始化段、`EXT-X-KEY` IV）、
//! 独立音频 rendition（`EXT-X-MEDIA:TYPE=AUDIO`）。
//!
//! 与 Swift 版的两处刻意差异（均为修补而非改变语义）：
//! 1. 额外记录 `METHOD` / `KEYFORMAT`，供引擎拒绝 `SAMPLE-AES` 与 FairPlay 等
//!    DRM（Swift 版在别处拒绝，本 crate 不依赖平台，只能在这里暴露）。
//! 2. `#EXT-X-MAP` 的隐式偏移按 RFC 8216 独立推导，不再沿用分片的
//!    `lastByteRangeEnd`（fMP4 的 init 段与媒体分片通常各自从 0 开始）。

use std::collections::BTreeMap;

use siphon_protocols::uri::Uri;

/// 一个字节区间，`end` 为闭区间（与 HTTP `Range` 的 `offset+length-1` 对应）。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct ByteRange {
    pub length: u64,
    pub offset: u64,
}

/// 媒体分片（可能带字节区间）。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Segment {
    pub uri: Uri,
    pub byte_range: Option<ByteRange>,
}

/// 主播放列表里 `#EXT-X-MEDIA:TYPE=AUDIO` 声明的独立音轨。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct AudioRendition {
    pub group_id: String,
    pub uri: Uri,
    pub is_default: bool,
}

/// 主播放列表里的一个变体流。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Variant {
    pub uri: Uri,
    pub bandwidth: u64,
}

/// 解析后的 HLS 播放列表：主播放列表带变体，媒体播放列表带分片。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Playlist {
    pub is_master: bool,
    pub variants: Vec<Variant>,
    pub segments: Vec<Segment>,
    pub key_uri: Option<Uri>,
    /// `#EXT-X-KEY:IV=0x…` 显式给出的 16 字节 IV。
    pub key_iv: Option<[u8; 16]>,
    pub media_sequence: i64,
    /// `EXT-X-MAP` 的初始化段（存在即为 fMP4/CMAF）。
    pub map_uri: Option<Uri>,
    pub map_byte_range: Option<ByteRange>,
    pub audio_renditions: Vec<AudioRendition>,
    /// 变体 URI → 它引用的 AUDIO 组 id。
    pub variant_audio_group: Vec<(Uri, String)>,
    /// `#EXT-X-KEY` 的 `METHOD`（大写，原文）。`None` 表示播放列表未声明加密。
    pub method: Option<String>,
    /// `#EXT-X-KEY` 的 `KEYFORMAT`（原文）。DRM 通常在这里暴露。
    pub key_format: Option<String>,
}

impl Playlist {
    pub fn is_fmp4(&self) -> bool {
        self.map_uri.is_some()
    }

    /// 某个变体引用的 AUDIO 组 id。
    pub fn audio_group(&self, variant: &Uri) -> Option<&str> {
        self.variant_audio_group
            .iter()
            .find(|(uri, _)| uri == variant)
            .map(|(_, group)| group.as_str())
    }

    /// 该组里默认的音轨；没有 `DEFAULT=YES` 时退回组内第一条。
    pub fn default_audio(&self, group: &str) -> Option<&AudioRendition> {
        self.audio_renditions
            .iter()
            .find(|a| a.group_id == group && a.is_default)
            .or_else(|| self.audio_renditions.iter().find(|a| a.group_id == group))
    }

    /// 播放列表声明的加密是否是明确拒绝的 DRM。
    ///
    /// `SAMPLE-AES`（含 `SAMPLE-AES-CTR`）与任何非 `identity` 的 `KEYFORMAT`
    /// （FairPlay `com.apple.streamingkeydelivery`、Widevine `urn:uuid:…`）
    /// 都无法在纯 Rust 侧解密，必须显式拒绝而不是产出损坏文件。
    pub fn drm_scheme(&self) -> Option<String> {
        let method = self.method.as_deref()?.to_ascii_uppercase();
        if method == "SAMPLE-AES" || method == "SAMPLE-AES-CTR" {
            return Some(method);
        }
        match self.key_format.as_deref() {
            Some(f) if !f.eq_ignore_ascii_case("identity") => Some(f.to_string()),
            _ => None,
        }
    }
}

/// 解析播放列表文本。`base` 是播放列表自身的 URL，用于解析相对引用。
pub fn parse(text: &str, base: &Uri) -> Playlist {
    #[derive(Clone)]
    enum Awaiting {
        None,
        Variant {
            bandwidth: u64,
            audio_group: Option<String>,
        },
        Segment,
    }

    let mut pl = Playlist::default();
    let mut awaiting = Awaiting::None;
    let mut pending_range: Option<ByteRange> = None;
    let mut pending_range_has_offset = false;
    let mut last_range_end: Option<u64> = None;
    let mut pending_key_uri: Option<String> = None;
    let mut pending_key_iv: Option<[u8; 16]> = None;
    let mut pending_method: Option<String> = None;
    let mut pending_key_format: Option<String> = None;

    for raw in text.lines() {
        let line = raw.trim();
        if line.is_empty() {
            continue;
        }

        if line.starts_with("#EXT-X-STREAM-INF") {
            let attrs = parse_attributes(attribute_body(line, "#EXT-X-STREAM-INF"));
            awaiting = Awaiting::Variant {
                bandwidth: attrs
                    .get("BANDWIDTH")
                    .and_then(|v| v.parse().ok())
                    .unwrap_or(0),
                audio_group: attrs.get("AUDIO").cloned(),
            };
            continue;
        }
        // 必须带冒号，否则会把 #EXT-X-MEDIA-SEQUENCE 也当成 rendition。
        if line.starts_with("#EXT-X-MEDIA:") {
            let attrs = parse_attributes(attribute_body(line, "#EXT-X-MEDIA"));
            if attrs
                .get("TYPE")
                .is_some_and(|t| t.eq_ignore_ascii_case("AUDIO"))
                && let (Some(group), Some(uri)) = (attrs.get("GROUP-ID"), attrs.get("URI"))
            {
                pl.audio_renditions.push(AudioRendition {
                    group_id: group.clone(),
                    uri: resolve(uri, base),
                    is_default: attrs
                        .get("DEFAULT")
                        .is_some_and(|v| v.eq_ignore_ascii_case("YES")),
                });
            }
            continue;
        }
        if line.starts_with("#EXT-X-KEY") {
            let attrs = parse_attributes(attribute_body(line, "#EXT-X-KEY"));
            pending_method = attrs.get("METHOD").map(|m| m.to_ascii_uppercase());
            pending_key_format = attrs.get("KEYFORMAT").cloned();
            pending_key_uri = attrs.get("URI").map(|u| u.trim_matches('"').to_string());
            pending_key_iv = attrs.get("IV").and_then(|iv| parse_iv(iv));
            continue;
        }
        if let Some(body) = line.strip_prefix("#EXT-X-MEDIA-SEQUENCE:") {
            pl.media_sequence = body.trim().parse().unwrap_or(0);
            continue;
        }
        if line.starts_with("#EXTINF") {
            awaiting = Awaiting::Segment;
            continue;
        }
        if let Some(body) = line.strip_prefix("#EXT-X-BYTERANGE:") {
            pending_range = parse_byte_range(body);
            pending_range_has_offset = body.contains('@');
            continue;
        }
        if line.starts_with("#EXT-X-MAP") {
            let attrs = parse_attributes(attribute_body(line, "#EXT-X-MAP"));
            if let Some(uri) = attrs.get("URI") {
                pl.map_uri = Some(resolve(uri.trim_matches('"'), base));
            }
            if let Some(br) = attrs.get("BYTERANGE") {
                let has_offset = br.contains('@');
                let mut parsed = parse_byte_range(br);
                if let Some(p) = parsed.as_mut()
                    && !has_offset
                {
                    p.offset = 0;
                }
                pl.map_byte_range = parsed;
            }
            continue;
        }
        if line.starts_with('#') {
            continue;
        }

        match awaiting.clone() {
            Awaiting::Variant {
                bandwidth,
                audio_group,
            } => {
                let uri = resolve(line, base);
                if let Some(group) = audio_group {
                    pl.variant_audio_group.push((uri.clone(), group));
                }
                pl.variants.push(Variant { uri, bandwidth });
                awaiting = Awaiting::None;
            }
            Awaiting::Segment => {
                let mut range = pending_range;
                if let Some(r) = range.as_mut() {
                    if !pending_range_has_offset {
                        // RFC 8216：未写 @offset 时从上一段区间末尾续接。
                        r.offset = last_range_end.unwrap_or(0);
                    }
                    last_range_end = Some(r.offset + r.length);
                }
                pl.segments.push(Segment {
                    uri: resolve(line, base),
                    byte_range: range,
                });
                pending_range = None;
                pending_range_has_offset = false;
                awaiting = Awaiting::None;
            }
            Awaiting::None => {}
        }
    }

    if !pl.variants.is_empty() {
        pl.is_master = true;
    } else {
        pl.key_uri = pending_key_uri.as_deref().map(|u| resolve(u, base));
        pl.key_iv = pending_key_iv;
        pl.method = pending_method;
        pl.key_format = pending_key_format;
    }
    pl
}

/// 选最高带宽的变体。
pub fn best_variant(pl: &Playlist) -> Option<&Variant> {
    pl.variants.iter().max_by_key(|v| v.bandwidth)
}

/// 按目标带宽挑变体；没有精确值时选最接近的一档。`None` = 最高画质。
pub fn variant(pl: &Playlist, bandwidth: Option<u64>) -> Option<&Variant> {
    let target = bandwidth?;
    pl.variants
        .iter()
        .min_by_key(|v| v.bandwidth.abs_diff(target))
}

// ---------------------------------------------------------------- 内部

fn resolve(reference: &str, base: &Uri) -> Uri {
    Uri::join(base, reference).unwrap_or_else(|_| base.clone())
}

fn attribute_body<'a>(line: &'a str, prefix: &str) -> &'a str {
    let body = line.strip_prefix(prefix).unwrap_or(line);
    body.strip_prefix(':').unwrap_or(body)
}

/// 解析 `key="value",key2=value2`（引号内的逗号不作分隔）。
fn parse_attributes(s: &str) -> BTreeMap<String, String> {
    let mut out = BTreeMap::new();
    let bytes = s.as_bytes();
    let mut i = 0;
    while i < bytes.len() {
        let key_start = i;
        while i < bytes.len() && bytes[i] != b'=' {
            i += 1;
        }
        if i >= bytes.len() {
            break;
        }
        let key = s[key_start..i].trim().to_string();
        i += 1; // '='
        let mut value = String::new();
        if i < bytes.len() && bytes[i] == b'"' {
            i += 1;
            while i < bytes.len() && bytes[i] != b'"' {
                value.push(bytes[i] as char);
                i += 1;
            }
            i += 1; // 关闭引号
        } else {
            while i < bytes.len() && bytes[i] != b',' {
                value.push(bytes[i] as char);
                i += 1;
            }
        }
        if i < bytes.len() && bytes[i] == b',' {
            i += 1;
        }
        if !key.is_empty() {
            out.insert(key, value);
        }
    }
    out
}

/// `"<length>@<offset>"`；省略 offset 时按 0 返回，调用方决定是否续接。
fn parse_byte_range(body: &str) -> Option<ByteRange> {
    let body = body.trim().trim_matches('"').trim();
    let mut parts = body.split('@');
    let length: u64 = parts.next()?.trim().parse().ok()?;
    let offset = parts
        .next()
        .and_then(|o| o.trim().parse().ok())
        .unwrap_or(0);
    Some(ByteRange { length, offset })
}

/// `0x1A2B…` → 16 字节；长度不对返回 `None`（与 Swift 版一致）。
fn parse_iv(hex: &str) -> Option<[u8; 16]> {
    let h = hex
        .trim()
        .trim_matches('"')
        .trim_start_matches("0x")
        .trim_start_matches("0X");
    let mut out = [0u8; 16];
    if h.len() != 32 {
        return None;
    }
    for (i, chunk) in h.as_bytes().chunks(2).enumerate() {
        let s = std::str::from_utf8(chunk).ok()?;
        out[i] = u8::from_str_radix(s, 16).ok()?;
    }
    Some(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn url(s: &str) -> Uri {
        Uri::parse(s).expect("绝对 URL")
    }

    #[test]
    fn master_playlist_variants() {
        let master = "\
#EXTM3U
#EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360
low/index.m3u8
#EXT-X-STREAM-INF:BANDWIDTH=2400000,RESOLUTION=1920x1080
high/index.m3u8
";
        let m = parse(master, &url("https://cdn.example.com/master.m3u8"));
        assert!(m.is_master);
        assert_eq!(m.variants.len(), 2);
        assert_eq!(m.variants[0].bandwidth, 800_000);
        assert_eq!(m.variants[1].bandwidth, 2_400_000);
        assert_eq!(
            best_variant(&m).unwrap().uri.to_string(),
            "https://cdn.example.com/high/index.m3u8"
        );
        assert_eq!(
            variant(&m, Some(900_000)).unwrap().uri.to_string(),
            "https://cdn.example.com/low/index.m3u8"
        );
    }

    #[test]
    fn media_playlist_with_byte_range_and_key() {
        let media = "\
#EXTM3U
#EXT-X-VERSION:3
#EXT-X-MEDIA-SEQUENCE:7
#EXT-X-TARGETDURATION:10
#EXT-X-KEY:METHOD=AES-128,URI=\"https://cdn.example.com/key.bin\",IV=0x00000000000000000000000000000001
#EXTINF:10.0,
#EXT-X-BYTERANGE:1000@200
seg7.ts
#EXTINF:10.0,
seg8.ts
#EXT-X-ENDLIST
";
        let p = parse(media, &url("https://cdn.example.com/high/index.m3u8"));
        assert!(!p.is_master);
        assert_eq!(p.segments.len(), 2);
        assert_eq!(p.media_sequence, 7);
        assert_eq!(
            p.segments[0].byte_range,
            Some(ByteRange {
                length: 1000,
                offset: 200
            })
        );
        assert_eq!(p.segments[1].byte_range, None);
        assert_eq!(
            p.key_uri.as_ref().unwrap().to_string(),
            "https://cdn.example.com/key.bin"
        );
        assert_eq!(p.key_iv.unwrap()[15], 1);
        assert_eq!(
            p.segments[0].uri.to_string(),
            "https://cdn.example.com/high/seg7.ts"
        );
    }

    #[test]
    fn audio_renditions_and_variant_group() {
        let master = "\
#EXTM3U
#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"aud\",NAME=\"English\",DEFAULT=YES,URI=\"audio/en.m3u8\"
#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"aud\",NAME=\"French\",DEFAULT=NO,URI=\"audio/fr.m3u8\"
#EXT-X-STREAM-INF:BANDWIDTH=900000,AUDIO=\"aud\"
high/index.m3u8
";
        let m = parse(master, &url("https://cdn.example.com/master.m3u8"));
        assert_eq!(m.audio_renditions.len(), 2);
        assert!(m.audio_renditions[0].is_default);
        assert_eq!(m.audio_renditions[0].group_id, "aud");
        assert_eq!(
            m.audio_renditions[0].uri.to_string(),
            "https://cdn.example.com/audio/en.m3u8"
        );
        assert_eq!(
            m.audio_group(&m.variants[0].uri),
            Some("aud"),
            "变体必须关联到 AUDIO 组"
        );
        assert_eq!(
            m.default_audio("aud").unwrap().uri.to_string(),
            "https://cdn.example.com/audio/en.m3u8"
        );
    }

    #[test]
    fn implicit_byte_range_continues_from_previous_end() {
        let implicit = "\
#EXTM3U
#EXT-X-BYTERANGE:1000000
#EXTINF:4.0,
seg.ts
#EXT-X-BYTERANGE:1000000
#EXTINF:4.0,
seg.ts
";
        let p = parse(implicit, &url("https://cdn.example.com/h.m3u8"));
        assert_eq!(
            p.segments[0].byte_range,
            Some(ByteRange {
                length: 1_000_000,
                offset: 0
            })
        );
        assert_eq!(
            p.segments[1].byte_range,
            Some(ByteRange {
                length: 1_000_000,
                offset: 1_000_000
            })
        );
    }

    #[test]
    fn fmp4_init_segment() {
        let fmp4 = "\
#EXTM3U
#EXT-X-VERSION:7
#EXT-X-MAP:URI=\"init.mp4\",BYTERANGE=\"720@0\"
#EXT-X-MEDIA-SEQUENCE:0
#EXTINF:4.0,
seg1.m4s
#EXTINF:4.0,
seg2.m4s
";
        let p = parse(fmp4, &url("https://a.example/hls/stream.m3u8"));
        assert!(p.is_fmp4());
        assert_eq!(
            p.map_uri.as_ref().unwrap().to_string(),
            "https://a.example/hls/init.mp4"
        );
        assert_eq!(
            p.map_byte_range,
            Some(ByteRange {
                length: 720,
                offset: 0
            })
        );
        assert_eq!(p.segments.len(), 2);
        assert_eq!(
            p.segments[0].uri.to_string(),
            "https://a.example/hls/seg1.m4s"
        );

        let ts = parse(
            "#EXTM3U\n#EXTINF:4.0,\na.ts\n",
            &url("https://a.example/x.m3u8"),
        );
        assert!(!ts.is_fmp4());
    }

    #[test]
    fn drm_schemes_are_reported() {
        let sample_aes = parse(
            "#EXTM3U\n#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"skd://key\"\n#EXTINF:4,\na.ts\n",
            &url("https://a.example/x.m3u8"),
        );
        assert_eq!(sample_aes.drm_scheme().as_deref(), Some("SAMPLE-AES"));

        let fairplay = parse(
            "#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"skd://key\",KEYFORMAT=\"com.apple.streamingkeydelivery\"\n#EXTINF:4,\na.ts\n",
            &url("https://a.example/x.m3u8"),
        );
        assert_eq!(
            fairplay.drm_scheme().as_deref(),
            Some("com.apple.streamingkeydelivery")
        );

        let plain = parse(
            "#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"k\"\n#EXTINF:4,\na.ts\n",
            &url("https://a.example/x.m3u8"),
        );
        assert_eq!(plain.drm_scheme(), None);
    }

    #[test]
    fn iv_is_optional() {
        let p = parse(
            "#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"k\"\n#EXTINF:4,\na.ts\n",
            &url("https://a.example/x.m3u8"),
        );
        assert_eq!(p.key_iv, None);
    }
}
