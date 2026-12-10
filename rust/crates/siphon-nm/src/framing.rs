//! Chrome Native Messaging 线格式：4 字节小端长度 + UTF-8 JSON 对象。
//!
//! 与 Swift `SiphonBridge/NativeMessagingFraming.swift` 逐项对齐：
//! 入站 4 MiB、出站 1 MiB、非对象 JSON 视为协议错误、EOF 区分于半帧。

use std::fmt;
use std::io::{self, Read, Write};

use serde_json::Value;

/// 入站单帧 JSON 上限（与 Swift 版一致）。
pub const MAX_INBOUND_BYTES: usize = 4 * 1024 * 1024;
/// 出站单帧 JSON 上限（与 Swift 版一致）。
pub const MAX_OUTBOUND_BYTES: usize = 1024 * 1024;

#[derive(Debug)]
pub enum FrameError {
    Io(io::Error),
    Json(serde_json::Error),
    /// JSON 序列化后超过出站上限，或声明长度超过入站上限。
    TooLarge(usize),
    /// 声明长度与实际字节数不一致。
    LengthMismatch {
        expected: usize,
        actual: usize,
    },
    /// 帧体到达前流已关闭。
    UnexpectedEof,
    /// JSON 合法但不是对象（Native Messaging 只接受对象）。
    NotObject,
}

impl fmt::Display for FrameError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Io(e) => write!(f, "native messaging I/O error: {e}"),
            Self::Json(e) => write!(f, "native messaging JSON error: {e}"),
            Self::TooLarge(n) => write!(f, "native messaging payload too large: {n} bytes"),
            Self::LengthMismatch { expected, actual } => {
                write!(
                    f,
                    "native messaging length mismatch: expected {expected}, got {actual}"
                )
            }
            Self::UnexpectedEof => write!(f, "native messaging unexpected EOF mid-frame"),
            Self::NotObject => write!(f, "native messaging payload is not a JSON object"),
        }
    }
}

impl std::error::Error for FrameError {}

impl From<io::Error> for FrameError {
    fn from(value: io::Error) -> Self {
        Self::Io(value)
    }
}

impl From<serde_json::Error> for FrameError {
    fn from(value: serde_json::Error) -> Self {
        Self::Json(value)
    }
}

/// 编码为完整帧：4 字节小端长度 + JSON。
pub fn encode(value: &Value) -> Result<Vec<u8>, FrameError> {
    let json = serde_json::to_vec(value)?;
    if json.len() > MAX_OUTBOUND_BYTES {
        return Err(FrameError::TooLarge(json.len()));
    }
    let length = u32::try_from(json.len()).map_err(|_| FrameError::TooLarge(json.len()))?;
    let mut frame = Vec::with_capacity(4 + json.len());
    frame.extend_from_slice(&length.to_le_bytes());
    frame.extend_from_slice(&json);
    Ok(frame)
}

/// 解码一个完整帧（含 4 字节头）。多余字节会导致长度不一致。
pub fn decode(frame: &[u8]) -> Result<Value, FrameError> {
    if frame.len() < 4 {
        return Err(FrameError::UnexpectedEof);
    }
    let length = u32::from_le_bytes([frame[0], frame[1], frame[2], frame[3]]) as usize;
    if length > MAX_INBOUND_BYTES {
        return Err(FrameError::TooLarge(length));
    }
    let body = &frame[4..];
    if body.len() != length {
        return Err(FrameError::LengthMismatch {
            expected: length,
            actual: body.len(),
        });
    }
    parse_object(body)
}

/// 从流中读取一帧。`Ok(None)` 表示头字节处遇到 EOF；半帧是错误。
pub fn read_message<R: Read>(reader: &mut R) -> Result<Option<Value>, FrameError> {
    let mut header = [0u8; 4];
    if !read_exact_or_eof(reader, &mut header)? {
        return Ok(None);
    }
    let length = u32::from_le_bytes(header) as usize;
    if length > MAX_INBOUND_BYTES {
        return Err(FrameError::TooLarge(length));
    }
    let mut body = vec![0u8; length];
    if !read_exact_or_eof(reader, &mut body)? {
        return Err(FrameError::UnexpectedEof);
    }
    parse_object(&body).map(Some)
}

/// 写出一帧并 flush。`stdout` 的串行化由调用方用 `Mutex` 保证。
pub fn write_message<W: Write>(writer: &mut W, value: &Value) -> Result<(), FrameError> {
    let frame = encode(value)?;
    writer.write_all(&frame)?;
    writer.flush()?;
    Ok(())
}

fn parse_object(body: &[u8]) -> Result<Value, FrameError> {
    let value: Value = serde_json::from_slice(body)?;
    if value.is_object() {
        Ok(value)
    } else {
        Err(FrameError::NotObject)
    }
}

/// `Read::read_exact` 无法区分「一开始就没字节」和「读到一半 EOF」，
/// 这里显式区分：前者是正常退出，后者是协议错误。
fn read_exact_or_eof<R: Read>(reader: &mut R, buf: &mut [u8]) -> Result<bool, FrameError> {
    let mut filled = 0usize;
    while filled < buf.len() {
        match reader.read(&mut buf[filled..]) {
            Ok(0) => {
                if filled == 0 {
                    return Ok(false);
                }
                return Err(FrameError::UnexpectedEof);
            }
            Ok(n) => filled += n,
            Err(e) if e.kind() == io::ErrorKind::Interrupted => continue,
            Err(e) => return Err(e.into()),
        }
    }
    Ok(true)
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn little_endian_header_and_roundtrip() {
        let frame = encode(&json!({"type":"ping"})).unwrap();
        let len = u32::from_le_bytes([frame[0], frame[1], frame[2], frame[3]]) as usize;
        assert_eq!(len, frame.len() - 4);
        assert_eq!(decode(&frame).unwrap(), json!({"type":"ping"}));
    }

    #[test]
    fn header_is_little_endian_not_big_endian() {
        // 258 bytes => [0x02, 0x01, 0x00, 0x00] in little endian.
        let value = json!({"s": "x".repeat(250)});
        let frame = encode(&value).unwrap();
        assert_eq!(&frame[..4], &[0x02, 0x01, 0x00, 0x00]);
    }

    #[test]
    fn rejects_non_object_and_malformed_frames() {
        assert!(matches!(
            decode(b"\x02\0\0\0[]"),
            Err(FrameError::NotObject)
        ));
        assert!(matches!(
            decode(b"\x03\0\0\0{}"),
            Err(FrameError::LengthMismatch { .. })
        ));
        assert!(matches!(decode(b"\x01\0"), Err(FrameError::UnexpectedEof)));
        assert!(matches!(
            decode(&(MAX_INBOUND_BYTES as u32 + 1).to_le_bytes()),
            Err(FrameError::TooLarge(_))
        ));
    }

    #[test]
    fn read_message_distinguishes_eof_from_partial_frame() {
        let mut empty: &[u8] = b"";
        assert!(read_message(&mut empty).unwrap().is_none());

        let mut partial: &[u8] = &[0x02, 0x00];
        assert!(matches!(
            read_message(&mut partial),
            Err(FrameError::UnexpectedEof)
        ));

        let frame = encode(&json!({"a":1})).unwrap();
        let mut two: &[u8] = &[frame.clone(), frame].concat();
        assert!(read_message(&mut two).unwrap().is_some());
        assert!(read_message(&mut two).unwrap().is_some());
        assert!(read_message(&mut two).unwrap().is_none());
    }

    #[test]
    fn outbound_limit_is_enforced() {
        assert!(matches!(
            encode(&json!({"s": "x".repeat(MAX_OUTBOUND_BYTES)})),
            Err(FrameError::TooLarge(_))
        ));
    }
}
