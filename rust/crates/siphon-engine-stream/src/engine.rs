//! Siphon 流媒体引擎（HLS / MPEG-DASH）。
//!
//! 移植自 `macos/Sources/Siphon/Engines/HLS/` 与 `Engines/DASH/`。职责边界与
//! Swift 版一致：解析播放列表 / 清单、挑选变体、处理 AES-128、按顺序拼接分片；
//! 传输、重试、续传、限速由 [`assembler`] 统一承接。
//!
//! # 输出形态
//!
//! - HLS（MPEG-TS）：分片直接顺序拼接为 `.ts`；
//! - HLS（`EXT-X-MAP` / fMP4）与 DASH：初始化段 + 分片顺序拼接为碎片化 MP4，
//!   可直接播放（Swift 版会在 macOS 上再用 AVFoundation 压平，Rust 版保持碎片化
//!   形态，跨平台且不需要外部依赖）。
//!
//! # 直播
//!
//! 媒体播放列表里没有 `#EXT-X-ENDLIST` 时按「轮询录制」处理：先下当前窗口，
//! 之后每隔 [`StreamRequest::live_poll`] 重新拉播放列表，把新分片追加到同一文件，
//! 直到出现 `ENDLIST`、达到 [`StreamRequest::max_live_polls`] 或调用方取消。
//!
//! # 分离音轨
//!
//! HLS 的 `EXT-X-MEDIA:TYPE=AUDIO` 与 DASH 的 `audio` AdaptationSet 会单独下载。
//! 合并需要重封装容器：本 crate 不绑定平台多媒体框架，因此**只在系统里能找到
//! `ffmpeg` 时**才合并（`-c copy`，不重编码）；找不到时保留视频轨并删除临时音轨，
//! 与 Swift 版「合并失败保留可播放视频」的回退一致，并可通过
//! [`StreamRequest::mux`] 关闭合并。
//!
//! # DRM
//!
//! `SAMPLE-AES` / `SAMPLE-AES-CTR` 与非 `identity` 的 `KEYFORMAT`（FairPlay、
//! Widevine）在解析阶段直接拒绝，绝不把密文当成品落盘。

use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use siphon_protocols::aes;
use siphon_protocols::credential_scope;
use siphon_protocols::uri::Uri;

use crate::assembler::{
    AssemblyConfig, Cancel, Outcome, Progress, ResumeContext, SegmentRequest, Transform,
    append_segments, assemble,
};
use crate::dash::{self, Stream as DashStream, TrackKind};
use crate::error::StreamError;
use crate::hls::{self, AudioRendition, Playlist};

/// 需要下载的流类型。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum StreamKind {
    Hls,
    Dash,
}

/// 分离音轨的合并策略。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum MuxMode {
    /// 系统里有 `ffmpeg` 就合并，没有则保留视频轨。
    Auto,
    /// 不尝试合并。
    Never,
}

/// 一次流媒体下载请求。
#[derive(Clone, Debug)]
pub struct StreamRequest {
    pub source: Uri,
    pub dest: PathBuf,
    pub headers: Vec<(String, String)>,
    /// 目标带宽；`None` 表示最高画质（与 Swift 版 `hlsBandwidth` 语义一致）。
    pub bandwidth: Option<u64>,
    pub concurrency: usize,
    pub speed_limit: Option<i64>,
    /// 调用方持有、可就地改速率的令牌桶；`None` 时按 [`Self::speed_limit`] 新建。
    pub limiter: Option<Arc<siphon_engine_http::TokenBucket>>,
    /// 直播轮询间隔。
    pub live_poll: Duration,
    /// 直播最多轮询次数；`None` 表示一直录到 `ENDLIST`。
    pub max_live_polls: Option<usize>,
    pub mux: MuxMode,
    /// 是否启用分片级续传（直播始终不启用）。
    pub resume: bool,
    /// 代理串（`scheme://[user:pass@]host:port`）；`None` = 直连。
    pub proxy: Option<String>,
}

impl StreamRequest {
    pub fn new(source: Uri, dest: impl Into<PathBuf>) -> Self {
        Self {
            source,
            dest: dest.into(),
            headers: Vec::new(),
            bandwidth: None,
            concurrency: 6,
            speed_limit: None,
            limiter: None,
            live_poll: Duration::from_secs(4),
            max_live_polls: None,
            mux: MuxMode::Auto,
            resume: true,
            proxy: None,
        }
    }

    fn assembly(&self, dest: PathBuf, kind: &str, enable_resume: bool) -> AssemblyConfig {
        let mut cfg = AssemblyConfig::new(dest, self.source.clone());
        cfg.headers = self.headers.clone();
        cfg.concurrency = self.concurrency;
        cfg.speed_limit = self.speed_limit;
        cfg.limiter = self.limiter.clone();
        if enable_resume {
            cfg.resume = Some(ResumeContext {
                kind: kind.to_string(),
                source: self.source.to_string(),
            });
        }
        cfg
    }
}

/// HLS / DASH 下载器。
pub struct StreamEngine {
    /// 代理串（`""` = 直连）→ Agent。代理由上层按 URL 解析后放在
    /// [`StreamRequest::proxy`] 上；分片与播放列表都走同一个连接池。
    agents: Arc<Mutex<HashMap<String, ureq::Agent>>>,
}

impl Default for StreamEngine {
    fn default() -> Self {
        Self::new()
    }
}

impl StreamEngine {
    pub fn new() -> Self {
        Self {
            agents: Arc::new(Mutex::new(HashMap::new())),
        }
    }

    /// 按代理串取 Agent（含连接池）。`None` / 空串 = 直连。
    pub fn agent_for(&self, proxy: Option<&str>) -> ureq::Agent {
        let key = proxy.unwrap_or("").to_string();
        if let Ok(map) = self.agents.lock()
            && let Some(agent) = map.get(&key)
        {
            return agent.clone();
        }
        let mut builder = ureq::AgentBuilder::new()
            .timeout_connect(Duration::from_secs(20))
            .timeout_read(Duration::from_secs(60));
        if let Some(text) = proxy.filter(|t| !t.trim().is_empty())
            && let Ok(parsed) = ureq::Proxy::new(text)
        {
            builder = builder.proxy(parsed);
        }
        let agent = builder.build();
        if let Ok(mut map) = self.agents.lock() {
            map.insert(key, agent.clone());
        }
        agent
    }

    /// 按类型下载。
    pub fn download(
        &self,
        kind: StreamKind,
        req: &StreamRequest,
        cancel: &Cancel,
        progress: &mut dyn FnMut(Progress),
    ) -> Result<Outcome, StreamError> {
        match kind {
            StreamKind::Hls => self.download_hls(req, cancel, progress),
            StreamKind::Dash => self.download_dash(req, cancel, progress),
        }
    }

    // ------------------------------------------------------------ HLS

    pub fn download_hls(
        &self,
        req: &StreamRequest,
        cancel: &Cancel,
        progress: &mut dyn FnMut(Progress),
    ) -> Result<Outcome, StreamError> {
        let text = self.fetch_text(&req.source, req)?;
        let mut playlist = hls::parse(&text, &req.source);
        let mut media_uri = req.source.clone();
        let mut media_text = text;
        let mut audio: Option<AudioRendition> = None;

        if playlist.is_master {
            let variant = hls::variant(&playlist, req.bandwidth)
                .or_else(|| hls::best_variant(&playlist))
                .ok_or_else(|| StreamError::Parse("主播放列表没有可用变体".into()))?
                .clone();
            if let Some(group) = playlist.audio_group(&variant.uri) {
                audio = playlist.default_audio(group).cloned();
            }
            media_text = self.fetch_text(&variant.uri, req)?;
            media_uri = variant.uri;
            playlist = hls::parse(&media_text, &media_uri);
        }

        if let Some(scheme) = playlist.drm_scheme() {
            return Err(StreamError::Drm(scheme));
        }

        let live = !media_text.contains("#EXT-X-ENDLIST");
        let transform = self.hls_transform(&playlist, req)?;

        let mut requests: Vec<SegmentRequest> = Vec::new();
        if let Some(map) = &playlist.map_uri {
            requests.push(SegmentRequest {
                uri: map.clone(),
                byte_range: playlist.map_byte_range,
                media_sequence: None,
            });
        }
        for (idx, segment) in playlist.segments.iter().enumerate() {
            requests.push(SegmentRequest {
                uri: segment.uri.clone(),
                byte_range: segment.byte_range,
                media_sequence: Some(playlist.media_sequence + idx as i64),
            });
        }
        if playlist.segments.is_empty() {
            return Err(StreamError::Parse("播放列表没有分片".into()));
        }

        let dest = with_default_extension(&req.dest, if playlist.is_fmp4() { "mp4" } else { "ts" });
        let cfg = req.assembly(dest.clone(), "hls", req.resume && !live);

        let mut outcome = assemble(
            &requests,
            &cfg,
            &self.agent_for(req.proxy.as_deref()),
            transform.as_ref(),
            cancel,
            progress,
        )?;
        if outcome.cancelled {
            return Ok(outcome);
        }

        if live {
            outcome = self.record_live_hls(
                req,
                &media_uri,
                &dest,
                transform.as_ref(),
                &requests,
                outcome,
                cancel,
                progress,
            )?;
            return Ok(outcome);
        }

        if let Some(audio) = audio {
            self.download_and_mux_audio(req, &audio.uri, "hls", &dest, cancel, progress)?;
        }
        Ok(outcome)
    }

    #[allow(clippy::too_many_arguments)]
    fn record_live_hls(
        &self,
        req: &StreamRequest,
        media_uri: &Uri,
        dest: &Path,
        transform: Option<&Transform>,
        initial: &[SegmentRequest],
        mut outcome: Outcome,
        cancel: &Cancel,
        progress: &mut dyn FnMut(Progress),
    ) -> Result<Outcome, StreamError> {
        let mut known: std::collections::BTreeSet<String> =
            initial.iter().map(|r| r.uri.to_string()).collect();
        let cfg = req.assembly(dest.to_path_buf(), "hls", false);
        let mut polls = 0usize;

        loop {
            if cancel.is_cancelled() {
                outcome.cancelled = true;
                break;
            }
            if let Some(max) = req.max_live_polls
                && polls >= max
            {
                break;
            }
            std::thread::sleep(req.live_poll);
            polls += 1;

            let text = match self.fetch_text(media_uri, req) {
                Ok(t) => t,
                // 瞬时失败继续轮询，与 Swift 版一致。
                Err(_) => continue,
            };
            let fresh = hls::parse(&text, media_uri);
            if let Some(scheme) = fresh.drm_scheme() {
                return Err(StreamError::Drm(scheme));
            }
            let ended = text.contains("#EXT-X-ENDLIST");

            let mut new_requests = Vec::new();
            for (idx, segment) in fresh.segments.iter().enumerate() {
                if !known.insert(segment.uri.to_string()) {
                    continue;
                }
                new_requests.push(SegmentRequest {
                    uri: segment.uri.clone(),
                    byte_range: segment.byte_range,
                    media_sequence: Some(fresh.media_sequence + idx as i64),
                });
            }

            if !new_requests.is_empty() {
                let already = std::fs::metadata(dest).map(|m| m.len() as i64).unwrap_or(0);
                append_segments(
                    &new_requests,
                    &cfg,
                    &self.agent_for(req.proxy.as_deref()),
                    transform,
                    cancel,
                    already,
                    known.len() - new_requests.len(),
                    known.len(),
                    progress,
                )?;
                outcome.bytes = std::fs::metadata(dest).map(|m| m.len() as i64).unwrap_or(0);
                outcome.segments = known.len();
            }
            if ended {
                break;
            }
        }

        // 初始播放列表本身可能已经带 ENDLIST 之外的分片；outcome 的字节数以磁盘为准。
        outcome.bytes = std::fs::metadata(dest).map(|m| m.len() as i64).unwrap_or(0);
        outcome.segments = known.len();
        Ok(outcome)
    }

    fn hls_transform(
        &self,
        playlist: &Playlist,
        req: &StreamRequest,
    ) -> Result<Option<Transform>, StreamError> {
        let Some(key_uri) = &playlist.key_uri else {
            return Ok(None);
        };
        if playlist
            .method
            .as_deref()
            .is_some_and(|m| m.eq_ignore_ascii_case("NONE"))
        {
            return Ok(None);
        }
        let key = self.fetch_bytes(key_uri, req)?;
        let key: [u8; 16] = key.as_slice().try_into().map_err(|_| {
            StreamError::Crypto(format!("AES-128 key 长度不是 16 字节（{}）", key.len()))
        })?;
        let explicit_iv = playlist.key_iv;
        let first_sequence = playlist.media_sequence;
        let map_uri = playlist.map_uri.clone();

        Ok(Some(Arc::new(
            move |data: &[u8], request: &SegmentRequest| {
                if map_uri.as_ref().is_some_and(|m| m == &request.uri) {
                    return Ok(data.to_vec());
                }
                let iv = explicit_iv.unwrap_or_else(|| {
                    default_iv(request.media_sequence.unwrap_or(first_sequence))
                });
                aes::cbc_decrypt(&key, &iv, data)
                    .map_err(|e| StreamError::Crypto(format!("AES-128 解密失败：{e}")))
            },
        )))
    }

    // ------------------------------------------------------------ DASH

    pub fn download_dash(
        &self,
        req: &StreamRequest,
        cancel: &Cancel,
        progress: &mut dyn FnMut(Progress),
    ) -> Result<Outcome, StreamError> {
        let xml = self.fetch_text(&req.source, req)?;
        let streams = dash::parse(&xml, &req.source);
        if streams.is_empty() {
            return Err(StreamError::Parse("MPD 没有可用 Representation".into()));
        }
        let video: Vec<&DashStream> = streams
            .iter()
            .filter(|s| s.kind != TrackKind::Audio)
            .collect();
        let chosen = match req.bandwidth {
            Some(target) if !video.is_empty() => video
                .into_iter()
                .min_by_key(|s| s.bandwidth.abs_diff(target))
                .unwrap(),
            _ => streams
                .iter()
                .filter(|s| s.kind != TrackKind::Audio)
                .max_by_key(|s| s.bandwidth)
                .or_else(|| streams.iter().max_by_key(|s| s.bandwidth))
                .unwrap(),
        };
        let audio = streams
            .iter()
            .filter(|s| s.kind == TrackKind::Audio)
            .max_by_key(|s| s.bandwidth)
            .filter(|_| chosen.kind != TrackKind::Audio);

        let mut requests = Vec::new();
        if let Some(init) = &chosen.init_uri {
            requests.push(SegmentRequest::new(init.clone()));
        }
        requests.extend(
            chosen
                .segments
                .iter()
                .map(|s| SegmentRequest::new(s.uri.clone())),
        );
        if requests.is_empty() {
            return Err(StreamError::Parse("选中的 Representation 没有分片".into()));
        }

        let dest = with_default_extension(&req.dest, "mp4");
        let cfg = req.assembly(dest.clone(), "dash", req.resume);
        let mut outcome = assemble(
            &requests,
            &cfg,
            &self.agent_for(req.proxy.as_deref()),
            None,
            cancel,
            progress,
        )?;
        if outcome.cancelled {
            return Ok(outcome);
        }

        if let Some(audio) = audio {
            let audio_requests: Vec<SegmentRequest> = audio
                .init_uri
                .iter()
                .map(|u| SegmentRequest::new(u.clone()))
                .chain(
                    audio
                        .segments
                        .iter()
                        .map(|s| SegmentRequest::new(s.uri.clone())),
                )
                .collect();
            let temp = temp_beside(&dest, "audio", "mp4");
            let mut audio_cfg = req.assembly(temp.clone(), "dash", false);
            audio_cfg.resume = None;
            let audio_outcome = assemble(
                &audio_requests,
                &audio_cfg,
                &self.agent_for(req.proxy.as_deref()),
                None,
                cancel,
                progress,
            )?;
            if audio_outcome.cancelled {
                let _ = std::fs::remove_file(&temp);
                outcome.cancelled = true;
                return Ok(outcome);
            }
            if req.mux == MuxMode::Auto && mux_with_ffmpeg(&dest, &temp) {
                outcome.bytes = std::fs::metadata(&dest)
                    .map(|m| m.len() as i64)
                    .unwrap_or(outcome.bytes);
            }
            let _ = std::fs::remove_file(&temp);
        }

        Ok(outcome)
    }

    // ------------------------------------------------------------ 分离音轨

    fn download_and_mux_audio(
        &self,
        req: &StreamRequest,
        audio_playlist_uri: &Uri,
        kind: &str,
        video: &Path,
        cancel: &Cancel,
        progress: &mut dyn FnMut(Progress),
    ) -> Result<(), StreamError> {
        let text = match self.fetch_text(audio_playlist_uri, req) {
            Ok(t) => t,
            // 音轨取不到不阻塞视频，保持可播放——与 Swift 版的容错一致。
            Err(_) => return Ok(()),
        };
        let playlist = hls::parse(&text, audio_playlist_uri);
        if playlist.is_master || playlist.segments.is_empty() {
            return Ok(());
        }
        if playlist.drm_scheme().is_some() {
            // 音轨受 DRM 保护：视频已经完成，这里只放弃音轨。
            return Ok(());
        }
        // 音轨可能有自己的密钥，复用同一套解密封装。
        let transform = self.hls_transform(&playlist, req)?;
        let mut requests = Vec::new();
        if let Some(map) = &playlist.map_uri {
            requests.push(SegmentRequest {
                uri: map.clone(),
                byte_range: playlist.map_byte_range,
                media_sequence: None,
            });
        }
        for (idx, segment) in playlist.segments.iter().enumerate() {
            requests.push(SegmentRequest {
                uri: segment.uri.clone(),
                byte_range: segment.byte_range,
                media_sequence: Some(playlist.media_sequence + idx as i64),
            });
        }
        let ext = if playlist.is_fmp4() {
            "mp4"
        } else if playlist
            .segments
            .first()
            .is_some_and(|s| s.uri.path_extension().eq_ignore_ascii_case("aac"))
        {
            "aac"
        } else {
            "ts"
        };
        let temp = temp_beside(video, "audio", ext);
        let cfg = req.assembly(temp.clone(), kind, false);
        let outcome = assemble(
            &requests,
            &cfg,
            &self.agent_for(req.proxy.as_deref()),
            transform.as_ref(),
            cancel,
            progress,
        )?;
        if !outcome.cancelled && req.mux == MuxMode::Auto && mux_with_ffmpeg(video, &temp) {
            // 合并成功时 ffmpeg 已通过临时文件替换了视频，无需额外处理。
        }
        let _ = std::fs::remove_file(&temp);
        Ok(())
    }

    // ------------------------------------------------------------ HTTP

    fn fetch_text(&self, uri: &Uri, req: &StreamRequest) -> Result<String, StreamError> {
        let bytes = self.fetch_bytes(uri, req)?;
        String::from_utf8(bytes).map_err(|_| StreamError::Parse(format!("{uri} 不是 UTF-8")))
    }

    fn fetch_bytes(&self, uri: &Uri, req: &StreamRequest) -> Result<Vec<u8>, StreamError> {
        let scoped = credential_scope::headers(&req.headers, &req.source, uri);
        let agent = self.agent_for(req.proxy.as_deref());
        let mut request = agent.get(&uri.to_string());
        for (k, v) in &scoped {
            if !matches!(k.to_ascii_lowercase().as_str(), "dir" | "out") {
                request = request.set(k, v);
            }
        }
        match request.call() {
            Ok(resp) => {
                let mut data = Vec::new();
                use std::io::Read;
                resp.into_reader()
                    .take(64 * 1024 * 1024)
                    .read_to_end(&mut data)?;
                Ok(data)
            }
            Err(ureq::Error::Status(code, _)) => Err(StreamError::Status(code)),
            Err(ureq::Error::Transport(t)) => Err(StreamError::Network(t.to_string())),
        }
    }
}

// ---------------------------------------------------------------- 工具

fn with_default_extension(dest: &Path, ext: &str) -> PathBuf {
    if dest.extension().is_some() {
        dest.to_path_buf()
    } else {
        dest.with_extension(ext)
    }
}

fn temp_beside(dest: &Path, tag: &str, ext: &str) -> PathBuf {
    let stem = dest
        .file_stem()
        .map(|s| s.to_string_lossy().to_string())
        .unwrap_or_else(|| "stream".into());
    let dir = dest.parent().unwrap_or(Path::new("."));
    dir.join(format!(".siphon-{stem}-{tag}-{}.{ext}", std::process::id()))
}

/// RFC 8216 §5.2：没有显式 IV 时，IV 是 128 位大端媒体序列号（低 8 字节有效）。
fn default_iv(media_sequence: i64) -> [u8; 16] {
    let mut iv = [0u8; 16];
    iv[8..].copy_from_slice(&(media_sequence as u64).to_be_bytes());
    iv
}

/// 用 `ffmpeg -c copy` 把视频轨与音轨合成到 `video`（先写临时文件再原子替换）。
///
/// 不重编码、不经过 shell；`ffmpeg` 不存在或失败时返回 `false`，调用方保留原视频。
fn mux_with_ffmpeg(video: &Path, audio: &Path) -> bool {
    let merged = temp_beside(video, "merged", "mp4");
    let status = Command::new("ffmpeg")
        .arg("-hide_banner")
        .arg("-loglevel")
        .arg("error")
        .arg("-y")
        .arg("-i")
        .arg(video)
        .arg("-i")
        .arg(audio)
        .arg("-map")
        .arg("0:v:0")
        .arg("-map")
        .arg("1:a:0")
        .arg("-c")
        .arg("copy")
        .arg(&merged)
        .status();
    let ok = status.map(|s| s.success()).unwrap_or(false);
    let non_empty = ok
        && std::fs::metadata(&merged)
            .map(|m| m.len() > 0)
            .unwrap_or(false);
    if non_empty && std::fs::rename(&merged, video).is_ok() {
        return true;
    }
    let _ = std::fs::remove_file(&merged);
    false
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn default_iv_is_big_endian_sequence() {
        let iv = default_iv(7);
        assert_eq!(&iv[..8], &[0u8; 8]);
        assert_eq!(&iv[8..], &7u64.to_be_bytes());
    }

    #[test]
    fn default_extension_rules() {
        assert_eq!(
            with_default_extension(Path::new("/tmp/movie"), "ts"),
            PathBuf::from("/tmp/movie.ts")
        );
        assert_eq!(
            with_default_extension(Path::new("/tmp/movie.mp4"), "ts"),
            PathBuf::from("/tmp/movie.mp4")
        );
    }
}
