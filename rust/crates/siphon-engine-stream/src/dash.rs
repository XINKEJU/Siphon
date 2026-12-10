//! MPEG-DASH MPD 解析。
//!
//! 移植自 `macos/Sources/Siphon/Engines/DASH/DASHMPDParser.swift`，覆盖
//! `SegmentTemplate`（`$Number$` 定长与 `SegmentTimeline`）与 `SegmentList`
//! 两种常见布局，并识别 AdaptationSet / ContentComponent / Representation 上的
//! 音视频类型，供引擎把分离音轨一起下载。
//!
//! 与 Swift 版的三处刻意差异（均为补齐而非改变语义）：
//! 1. 支持 MPD / Period / Representation 三级 `BaseURL` 继承（Swift 只读
//!    Representation 级）。
//! 2. 支持 AdaptationSet 级 `SegmentTemplate` 继承（Swift 在进入 Representation
//!    时清空，导致继承模板丢失）。
//! 3. 展开 `$Time$` / `$Bandwidth$`（Swift 只替换 `$Number$` /
//!    `$RepresentationID$`，带 `$Time$` 的模板会产出同一个 URL 重复下载）。
//!
//! 为了不引入 `quick-xml`（体积，见 `docs/DEVELOPMENT.md` §4），XML 扫描是手写的：
//! 只处理标签、属性与文本，不构建 DOM。

use siphon_protocols::uri::Uri;

/// 轨道的媒体类型。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum TrackKind {
    Video,
    Audio,
    #[default]
    Unknown,
}

/// 一个媒体分片 URL。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Segment {
    pub uri: Uri,
}

/// 一个 Representation 的完整下载计划：初始化段 + 有序分片。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Stream {
    pub bandwidth: u64,
    pub init_uri: Option<Uri>,
    pub segments: Vec<Segment>,
    pub kind: TrackKind,
}

/// 解析 MPD 文档。`base` 是 MPD 自身的 URL。
pub fn parse(xml: &str, base: &Uri) -> Vec<Stream> {
    let mut streams = Vec::new();

    let mut mpd_duration: Option<f64> = None;
    let mut mpd_base: Option<String> = None;
    let mut period_base: Option<String> = None;
    let mut adaptation_base: Option<String> = None;
    let mut text_target: Option<TextTarget> = None;

    let mut in_period = false;
    let mut in_adaptation = false;
    let mut adaptation_kind = TrackKind::Unknown;
    let mut adaptation_template: Option<Template> = None;

    let mut in_rep = false;
    let mut rep: Option<RepBuilder> = None;

    for event in events(xml) {
        match event {
            Event::Start(tag) => match tag.name {
                "MPD" => {
                    if let Some(v) = tag.attr("mediaPresentationDuration") {
                        mpd_duration = parse_duration(v);
                    }
                }
                "BaseURL" => {
                    text_target = Some(if in_rep {
                        TextTarget::Representation
                    } else if in_adaptation {
                        TextTarget::Adaptation
                    } else if in_period {
                        TextTarget::Period
                    } else {
                        TextTarget::Mpd
                    });
                }
                "Period" => {
                    in_period = true;
                    period_base = None;
                }
                "AdaptationSet" => {
                    in_adaptation = true;
                    adaptation_kind = kind_of(tag.attr("contentType"), tag.attr("mimeType"));
                    adaptation_template = None;
                    adaptation_base = None;
                }
                "ContentComponent" => {
                    if adaptation_kind == TrackKind::Unknown {
                        adaptation_kind = kind_of(tag.attr("contentType"), None);
                    }
                }
                "Representation" => {
                    in_rep = true;
                    let builder = RepBuilder {
                        kind: kind_of(None, tag.attr("mimeType")),
                        bandwidth: tag
                            .attr("bandwidth")
                            .and_then(|v| v.parse().ok())
                            .unwrap_or(0),
                        id: tag.attr("id").unwrap_or("").to_string(),
                        ..RepBuilder::default()
                    };
                    rep = Some(builder);
                }
                "Initialization" => {
                    if let Some(src) = tag.attr("sourceURL")
                        && let Some(r) = rep.as_mut()
                    {
                        r.init_source = Some(src.to_string());
                    }
                }
                "SegmentTemplate" => {
                    let template = Template {
                        initialization: tag.attr("initialization").map(str::to_string),
                        media: tag.attr("media").map(str::to_string),
                        timescale: tag.attr("timescale").and_then(|v| v.parse().ok()),
                        duration: tag.attr("duration").and_then(|v| v.parse().ok()),
                        start_number: tag
                            .attr("startNumber")
                            .and_then(|v| v.parse().ok())
                            .unwrap_or(1),
                    };
                    if in_rep {
                        if let Some(r) = rep.as_mut() {
                            r.template = Some(template);
                        }
                    } else if in_adaptation {
                        adaptation_template = Some(template);
                    }
                }
                "SegmentTimeline" => {
                    if let Some(r) = rep.as_mut() {
                        r.timeline.clear();
                    }
                }
                "S" => {
                    if let Some(r) = rep.as_mut() {
                        let d = tag.attr("d").and_then(|v| v.parse().ok()).unwrap_or(0);
                        let repeat = tag
                            .attr("r")
                            .and_then(|v| v.parse::<u64>().ok())
                            .unwrap_or(0)
                            + 1;
                        let t = tag.attr("t").and_then(|v| v.parse().ok());
                        r.timeline.push((d, repeat, t));
                    }
                }
                "SegmentURL" => {
                    if let (Some(media), Some(r)) = (tag.attr("media"), rep.as_mut()) {
                        r.segment_list.push(media.to_string());
                    }
                }
                _ => {}
            },
            Event::Text(text) => {
                let t = text.trim();
                if !t.is_empty() {
                    match text_target {
                        Some(TextTarget::Mpd) if mpd_base.is_none() => {
                            mpd_base = Some(t.to_string());
                        }
                        Some(TextTarget::Period) if period_base.is_none() => {
                            period_base = Some(t.to_string());
                        }
                        Some(TextTarget::Adaptation) => {
                            if adaptation_base.is_none() {
                                adaptation_base = Some(t.to_string());
                            }
                        }
                        Some(TextTarget::Representation) => {
                            if let Some(r) = rep.as_mut()
                                && r.base_text.is_none()
                            {
                                r.base_text = Some(t.to_string());
                            }
                        }
                        _ => {}
                    }
                }
            }
            Event::End(name) => match name {
                "BaseURL" => text_target = None,
                "Representation" => {
                    in_rep = false;
                    if let Some(builder) = rep.take() {
                        let kind = if builder.kind != TrackKind::Unknown {
                            builder.kind
                        } else {
                            adaptation_kind
                        };
                        // BaseURL 逐级继承：MPD → Period → AdaptationSet → Representation。
                        let mut inherited = base.clone();
                        for b in [&mpd_base, &period_base, &adaptation_base]
                            .into_iter()
                            .flatten()
                        {
                            inherited = resolve(b, &inherited);
                        }
                        let rep_base = match &builder.base_text {
                            Some(b) => resolve(b, &inherited),
                            None => inherited,
                        };
                        let template = builder
                            .template
                            .clone()
                            .or_else(|| adaptation_template.clone());

                        let init_uri = builder
                            .init_source
                            .clone()
                            .or_else(|| template.as_ref().and_then(|t| t.initialization.clone()));
                        let init_uri = init_uri.map(|t| {
                            resolve(
                                &substitute_number(&t, &builder.id, builder.bandwidth, 1, 0),
                                &rep_base,
                            )
                        });

                        let mut segments = Vec::new();
                        if !builder.segment_list.is_empty() {
                            segments = builder
                                .segment_list
                                .iter()
                                .map(|s| Segment {
                                    uri: resolve(s, &rep_base),
                                })
                                .collect();
                        } else if let (Some(t), Some(media)) =
                            (&template, template.as_ref().and_then(|t| t.media.clone()))
                        {
                            for uri in build_template(
                                t,
                                &media,
                                &rep_base,
                                &builder.id,
                                builder.bandwidth,
                                mpd_duration,
                                &builder.timeline,
                            ) {
                                segments.push(Segment { uri });
                            }
                        }

                        streams.push(Stream {
                            bandwidth: builder.bandwidth,
                            init_uri,
                            segments,
                            kind,
                        });
                    }
                }
                "AdaptationSet" => {
                    in_adaptation = false;
                    adaptation_kind = TrackKind::Unknown;
                    adaptation_template = None;
                    adaptation_base = None;
                }
                "Period" => {
                    in_period = false;
                    period_base = None;
                }
                _ => {}
            },
        }
    }

    streams
}

/// 解析 ISO-8601 duration，如 `PT1H2M3S` / `PT30.5S` / `P1DT2H` → 秒。
pub fn parse_duration(s: &str) -> Option<f64> {
    let s = s.trim();
    let body = s.strip_prefix('P')?.strip_prefix('T').unwrap_or_else(|| {
        // P…D 形式：先取 D，再处理可选的 T 段。
        s.strip_prefix('P').unwrap_or("")
    });
    if body.is_empty() {
        return None;
    }
    let mut total = 0.0;
    let mut num = String::new();
    for ch in body.chars() {
        if ch.is_ascii_digit() || ch == '.' {
            num.push(ch);
        } else if ch == 'T' {
            // 已在剥离时处理；出现第二个 T 视为非法。
            if !num.is_empty() {
                return None;
            }
        } else {
            let v: f64 = num.parse().ok()?;
            num.clear();
            total += match ch {
                'D' => v * 86_400.0,
                'H' => v * 3_600.0,
                'M' => v * 60.0,
                'S' => v,
                _ => return None,
            };
        }
    }
    Some(total)
}

// ---------------------------------------------------------------- 内部

#[derive(Clone, Default)]
struct Template {
    initialization: Option<String>,
    media: Option<String>,
    timescale: Option<u64>,
    duration: Option<u64>,
    start_number: u64,
}

#[derive(Default)]
struct RepBuilder {
    id: String,
    bandwidth: u64,
    kind: TrackKind,
    base_text: Option<String>,
    init_source: Option<String>,
    template: Option<Template>,
    timeline: Vec<(u64, u64, Option<u64>)>,
    segment_list: Vec<String>,
}

#[derive(Clone, Copy)]
enum TextTarget {
    Mpd,
    Period,
    Adaptation,
    Representation,
}

fn kind_of(content_type: Option<&str>, mime_type: Option<&str>) -> TrackKind {
    if let Some(c) = content_type {
        if c.eq_ignore_ascii_case("audio") {
            return TrackKind::Audio;
        }
        if c.eq_ignore_ascii_case("video") {
            return TrackKind::Video;
        }
    }
    if let Some(m) = mime_type {
        if m.to_ascii_lowercase().starts_with("audio/") {
            return TrackKind::Audio;
        }
        if m.to_ascii_lowercase().starts_with("video/") {
            return TrackKind::Video;
        }
    }
    TrackKind::Unknown
}

fn resolve(reference: &str, base: &Uri) -> Uri {
    Uri::join(base, reference).unwrap_or_else(|_| base.clone())
}

fn build_template(
    t: &Template,
    media: &str,
    base: &Uri,
    rep_id: &str,
    bandwidth: u64,
    mpd_duration: Option<f64>,
    timeline: &[(u64, u64, Option<u64>)],
) -> Vec<Uri> {
    let mut out = Vec::new();
    let start = t.start_number.max(1);
    if !timeline.is_empty() {
        let mut number = start;
        let mut time = timeline.first().and_then(|(_, _, t)| *t).unwrap_or(0);
        for (d, repeat, explicit_t) in timeline {
            if let Some(t0) = explicit_t {
                time = *t0;
            }
            for _ in 0..*repeat {
                out.push(resolve(
                    &substitute_number(media, rep_id, bandwidth, number, time),
                    base,
                ));
                number += 1;
                time = time.saturating_add(*d);
            }
        }
    } else if let (Some(dur), Some(ts), Some(total)) = (t.duration, t.timescale, mpd_duration)
        && dur > 0
        && ts > 0
    {
        let seg_dur = dur as f64 / ts as f64;
        let count = ((total / seg_dur).ceil() as u64).max(1);
        for n in 0..count {
            out.push(resolve(
                &substitute_number(media, rep_id, bandwidth, start + n, 0),
                base,
            ));
        }
    }
    out
}

fn substitute_number(media: &str, rep_id: &str, bandwidth: u64, number: u64, time: u64) -> String {
    let mut out = media.replace("$$", "\u{0}");
    out = out
        .replace("$RepresentationID$", rep_id)
        .replace("$Bandwidth$", &bandwidth.to_string())
        .replace("$Number$", &number.to_string())
        .replace("$Time$", &time.to_string());
    out.replace('\u{0}', "$")
}

// ---------------------------------------------------------------- 极简 XML 扫描

struct Tag<'a> {
    name: &'a str,
    attrs: Vec<(&'a str, &'a str)>,
}

impl Tag<'_> {
    fn attr(&self, name: &str) -> Option<&str> {
        self.attrs.iter().find(|(k, _)| *k == name).map(|(_, v)| *v)
    }
}

enum Event<'a> {
    Start(Tag<'a>),
    End(&'a str),
    Text(&'a str),
}

fn events(xml: &str) -> Vec<Event<'_>> {
    let mut out = Vec::new();
    let b = xml.as_bytes();
    let mut i = 0;
    while i < b.len() {
        if b[i] != b'<' {
            let start = i;
            while i < b.len() && b[i] != b'<' {
                i += 1;
            }
            out.push(Event::Text(&xml[start..i]));
            continue;
        }
        if xml[i..].starts_with("<!--") {
            i = xml[i..].find("-->").map(|p| i + p + 3).unwrap_or(b.len());
            continue;
        }
        if xml[i..].starts_with("<?") || xml[i..].starts_with("<!") {
            i = xml[i..].find('>').map(|p| i + p + 1).unwrap_or(b.len());
            continue;
        }
        // 找标签结尾，跳过引号内的 '>'。
        let tag_start = i + 1;
        let mut j = tag_start;
        let mut quote: Option<u8> = None;
        while j < b.len() {
            match b[j] {
                b'"' | b'\'' => {
                    if quote == Some(b[j]) {
                        quote = None;
                    } else if quote.is_none() {
                        quote = Some(b[j]);
                    }
                }
                b'>' if quote.is_none() => break,
                _ => {}
            }
            j += 1;
        }
        if j >= b.len() {
            break;
        }
        let inner = &xml[tag_start..j];
        i = j + 1;
        if let Some(name) = inner.strip_prefix('/') {
            out.push(Event::End(local_name(name.trim())));
            continue;
        }
        if inner.ends_with('/') {
            let tag = parse_tag(inner.trim_end_matches('/'));
            let name = tag.name;
            out.push(Event::Start(tag));
            out.push(Event::End(name));
            continue;
        }
        out.push(Event::Start(parse_tag(inner)));
    }
    out
}

fn local_name(name: &str) -> &str {
    name.rsplit(':').next().unwrap_or(name).trim()
}

fn parse_tag(inner: &str) -> Tag<'_> {
    let inner = inner.trim();
    let name_end = inner
        .find(|c: char| c.is_whitespace())
        .unwrap_or(inner.len());
    let name = local_name(&inner[..name_end]);
    Tag {
        name,
        attrs: parse_attrs(&inner[name_end..]),
    }
}

fn parse_attrs(s: &str) -> Vec<(&str, &str)> {
    let mut out = Vec::new();
    let b = s.as_bytes();
    let mut i = 0;
    while i < b.len() {
        while i < b.len() && b[i].is_ascii_whitespace() {
            i += 1;
        }
        let key_start = i;
        while i < b.len() && b[i] != b'=' && !b[i].is_ascii_whitespace() {
            i += 1;
        }
        if i >= b.len() || b[i] != b'=' {
            // 没有 '=' 的属性跳过。
            while i < b.len() && b[i] != b'=' {
                i += 1;
            }
            if i >= b.len() {
                break;
            }
        }
        let key = &s[key_start..i];
        i += 1;
        while i < b.len() && b[i].is_ascii_whitespace() {
            i += 1;
        }
        let (value, next) = if i < b.len() && (b[i] == b'"' || b[i] == b'\'') {
            let quote = b[i];
            let start = i + 1;
            let mut k = start;
            while k < b.len() && b[k] != quote {
                k += 1;
            }
            (&s[start..k.min(b.len())], (k + 1).min(b.len()))
        } else {
            let start = i;
            while i < b.len() && !b[i].is_ascii_whitespace() {
                i += 1;
            }
            (&s[start..i], i)
        };
        if !key.is_empty() {
            out.push((local_name(key), value));
        }
        i = next;
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    fn url(s: &str) -> Uri {
        Uri::parse(s).expect("绝对 URL")
    }

    const MPD: &str = r#"<?xml version="1.0"?>
<MPD mediaPresentationDuration="PT30S" xmlns="urn:mpeg:dash:schema:mpd:2011">
 <Period>
  <AdaptationSet mimeType="video/mp4">
   <Representation id="v1" bandwidth="500000">
    <BaseURL>video/</BaseURL>
    <SegmentTemplate timescale="1000" duration="10000" startNumber="1"
                     initialization="init_$RepresentationID$.mp4"
                     media="seg_$Number$_$RepresentationID$.m4s"/>
   </Representation>
   <Representation id="v2" bandwidth="2000000">
    <SegmentTemplate timescale="1000" duration="10000" startNumber="1"
                     initialization="init.mp4" media="seg_$Number$.m4s">
     <SegmentTimeline><S d="10000" r="2"/></SegmentTimeline>
    </SegmentTemplate>
   </Representation>
  </AdaptationSet>
 </Period>
</MPD>
"#;

    #[test]
    fn template_and_timeline() {
        let s = parse(MPD, &url("https://cdn.example.com/manifest.mpd"));
        assert_eq!(s.len(), 2);
        assert_eq!(s[0].bandwidth, 500_000);
        assert_eq!(s[1].bandwidth, 2_000_000);
        assert_eq!(
            s[0].init_uri.as_ref().unwrap().to_string(),
            "https://cdn.example.com/video/init_v1.mp4"
        );
        assert_eq!(
            s[0].segments[0].uri.to_string(),
            "https://cdn.example.com/video/seg_1_v1.m4s"
        );
        assert_eq!(s[0].segments.len(), 3);
        assert_eq!(s[1].segments.len(), 3);
        assert_eq!(
            s[1].segments[0].uri.to_string(),
            "https://cdn.example.com/seg_1.m4s"
        );
        assert!(s.iter().all(|x| x.kind == TrackKind::Video));
    }

    #[test]
    fn audio_track_detection() {
        let av = r#"
<MPD mediaPresentationDuration="PT10S" xmlns="urn:mpeg:dash:schema:mpd:2011">
 <Period>
  <AdaptationSet contentType="video">
   <Representation id="v" bandwidth="900000">
    <SegmentList duration="4"><SegmentURL media="v1.m4s"/></SegmentList>
   </Representation>
  </AdaptationSet>
  <AdaptationSet>
   <ContentComponent contentType="audio"/>
   <Representation id="a" bandwidth="96000">
    <SegmentList duration="4"><SegmentURL media="a1.m4s"/></SegmentList>
   </Representation>
  </AdaptationSet>
 </Period>
</MPD>
"#;
        let s = parse(av, &url("https://cdn.example.com/av.mpd"));
        assert_eq!(s.len(), 2);
        assert_eq!(s[0].kind, TrackKind::Video);
        assert_eq!(s[1].kind, TrackKind::Audio);
        assert_eq!(
            s[1].segments[0].uri.to_string(),
            "https://cdn.example.com/a1.m4s"
        );
    }

    #[test]
    fn duration_parsing() {
        assert_eq!(parse_duration("PT30S"), Some(30.0));
        assert_eq!(parse_duration("PT1H2M3S"), Some(3723.0));
        assert_eq!(parse_duration("PT0.5S"), Some(0.5));
        assert_eq!(parse_duration("P1DT1H"), Some(90_000.0));
        assert_eq!(parse_duration("bogus"), None);
    }

    #[test]
    fn time_and_bandwidth_substitution() {
        let mpd = r#"
<MPD mediaPresentationDuration="PT20S">
 <Period>
  <AdaptationSet contentType="video">
   <Representation id="v" bandwidth="123456">
    <SegmentTemplate timescale="1000" media="seg_$Time$_$Bandwidth$.m4s">
     <SegmentTimeline>
      <S t="5000" d="5000" r="1"/>
      <S d="5000" r="1"/>
     </SegmentTimeline>
    </SegmentTemplate>
   </Representation>
  </AdaptationSet>
 </Period>
</MPD>
"#;
        let s = parse(mpd, &url("https://cdn.example.com/m.mpd"));
        let got: Vec<String> = s[0].segments.iter().map(|x| x.uri.to_string()).collect();
        assert_eq!(
            got,
            vec![
                "https://cdn.example.com/seg_5000_123456.m4s",
                "https://cdn.example.com/seg_10000_123456.m4s",
                "https://cdn.example.com/seg_15000_123456.m4s",
                "https://cdn.example.com/seg_20000_123456.m4s",
            ]
        );
    }

    #[test]
    fn adaptation_level_template_and_period_base_url() {
        let mpd = r#"
<MPD mediaPresentationDuration="PT10S">
 <BaseURL>https://cdn.example.com/root/</BaseURL>
 <Period>
  <BaseURL>p1/</BaseURL>
  <AdaptationSet mimeType="video/mp4">
   <SegmentTemplate timescale="1" duration="4" startNumber="1"
                    initialization="init.mp4" media="s$Number$.m4s"/>
   <Representation id="v" bandwidth="1000"/>
  </AdaptationSet>
 </Period>
</MPD>
"#;
        let s = parse(mpd, &url("https://other.example.com/m.mpd"));
        assert_eq!(
            s[0].init_uri.as_ref().unwrap().to_string(),
            "https://cdn.example.com/root/p1/init.mp4"
        );
        assert_eq!(s[0].segments.len(), 3);
        assert_eq!(
            s[0].segments[2].uri.to_string(),
            "https://cdn.example.com/root/p1/s3.m4s"
        );
    }
}
