//! Siphon 流媒体引擎（HLS / MPEG-DASH）。
//!
//! 见 [`engine`] 的模块文档：解析、变体选择、AES-128、分片组装、直播轮询、
//! 分离音轨合并与 DRM 拒绝。

pub mod assembler;
pub mod dash;
pub mod engine;
mod error;
pub mod hls;

pub use assembler::{
    AssemblyConfig, Cancel, Outcome, Progress, ResumeContext, SegmentRequest, Transform,
    append_segments, assemble, fingerprint, sidecar_path, uri_set,
};
pub use dash::{Stream as DashStream, TrackKind, parse as parse_mpd, parse_duration};
pub use engine::{MuxMode, StreamEngine, StreamKind, StreamRequest};
pub use error::StreamError;
pub use hls::{
    AudioRendition, ByteRange, Playlist, Segment, Variant, best_variant, parse as parse_hls,
    variant as hls_variant,
};
