//! eDonkey / eMule TCP 线上协议（帧、字节序辅助、消息构造与解析）。
//!
//! 移植自 `macos/Sources/Siphon/Engines/ED2K/ED2KProtocol.swift`。
//!
//! 帧布局（Wireshark `packet-edonkey.c`，eMule Protocol Specification §6）：
//!
//! ```text
//! [0]      协议标记：0xE3（eDonkey）、0xC5（eMule 扩展）、0xD4（zlib 压缩）
//! [1..4]   size，小端 u32 = 1（opcode）+ payload 长度
//! [5]      opcode
//! [6..]    payload
//! ```
//!
//! `size` 把 opcode 字节计算在内，读取方必须恰好消费 `5 + size` 字节。TCP 是字节流，
//! 因此 [`crate::client`] 用长度前缀循环读取重组帧，不假设一次 `recv` 就是一帧。
//!
//! 所有多字节整数都是小端；只有地址列表里的 IPv4 是网络字节序（见
//! [`Messages::parse_sources`]）。

use crate::error::Ed2kError;
use crate::link::Source;

/// eDonkey 标记。
pub const MARKER_EDONKEY: u8 = 0xE3;
/// eMule 扩展标记。
pub const MARKER_EMULE: u8 = 0xC5;
/// zlib 压缩标记（本 crate 不解压，只跳过）。
pub const MARKER_PACKED: u8 = 0xD4;
/// 单帧上限，与 Swift `ED2KSocket.maxFrame` 一致。
pub const MAX_FRAME_SIZE: u32 = 4 * 1024 * 1024;
/// eMule 传输块大小：180 KiB。
pub const BLOCK_SIZE: usize = 180 * 1024;

/// 线上 opcode 表。
pub mod opcode {
    // 客户端 <-> 客户端
    pub const HELLO: u8 = 0x01;
    pub const SENDING_PART: u8 = 0x46;
    pub const REQUEST_PARTS: u8 = 0x47;
    pub const NO_SUCH_FILE: u8 = 0x48;
    pub const END_OF_DOWNLOAD: u8 = 0x49;
    pub const VIEW_FILES: u8 = 0x4A;
    pub const HELLO_ANSWER: u8 = 0x4C;
    pub const FILE_STATUS_REQUEST: u8 = 0x4F;
    pub const FILE_STATUS: u8 = 0x50;
    pub const HASHSET_REQUEST: u8 = 0x51;
    pub const HASHSET_ANSWER: u8 = 0x52;
    pub const START_UPLOAD_REQUEST: u8 = 0x54;
    pub const ACCEPT_UPLOAD_REQUEST: u8 = 0x55;
    pub const CANCEL_TRANSFER: u8 = 0x56;
    pub const OUT_OF_PART_REQUESTS: u8 = 0x57;
    pub const REQUEST_FILE_NAME: u8 = 0x58;
    pub const REQUEST_FILE_NAME_ANSWER: u8 = 0x59;
    pub const QUEUE_RANK: u8 = 0x5C;

    // 客户端 <-> 服务器
    pub const LOGIN_REQUEST: u8 = 0x01;
    pub const GET_SOURCES: u8 = 0x19;
    pub const FOUND_SOURCES: u8 = 0x42;
    pub const ID_CHANGE: u8 = 0x40;
    pub const SERVER_MESSAGE: u8 = 0x38;
    pub const SERVER_STATUS: u8 = 0x34;
    pub const SERVER_IDENT: u8 = 0x41;

    // eMule 扩展层（0xC5）——大于 4 GiB 的 64 位偏移。
    pub const REQUEST_PARTS_64: u8 = 0xA3;
    pub const SENDING_PART_64: u8 = 0xA2;
}

/// 顺序小端写入器。
#[derive(Debug, Default)]
pub struct Writer {
    data: Vec<u8>,
}

impl Writer {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn u8(&mut self, value: u8) {
        self.data.push(value);
    }

    pub fn u16(&mut self, value: u16) {
        self.data.extend_from_slice(&value.to_le_bytes());
    }

    pub fn u32(&mut self, value: u32) {
        self.data.extend_from_slice(&value.to_le_bytes());
    }

    pub fn u64(&mut self, value: u64) {
        self.data.extend_from_slice(&value.to_le_bytes());
    }

    pub fn bytes(&mut self, bytes: &[u8]) {
        self.data.extend_from_slice(bytes);
    }

    /// `<String> ::= <length:u16 LE> <bytes>`。
    pub fn string(&mut self, value: &str) {
        let bytes = value.as_bytes();
        let length = u16::try_from(bytes.len()).expect("eD2K 字符串超过 u16");
        self.u16(length);
        self.bytes(bytes);
    }

    /// 长名元标签：`<type:u8> <nameLen:u16> <name> <value>`。
    pub fn string_tag(&mut self, name: &str, value: &str) {
        self.u8(0x02); // EDONKEY_MTAG_STRING
        let bytes = name.as_bytes();
        let length = u16::try_from(bytes.len()).expect("eD2K 标签名超过 u16");
        self.u16(length);
        self.bytes(bytes);
        self.string(value);
    }

    pub fn into_bytes(self) -> Vec<u8> {
        self.data
    }
}

/// 顺序小端读取器，越界统一报 [`Ed2kError::TruncatedFrame`]。
#[derive(Debug)]
pub struct Reader<'a> {
    data: &'a [u8],
    offset: usize,
}

impl<'a> Reader<'a> {
    pub fn new(data: &'a [u8]) -> Self {
        Self { data, offset: 0 }
    }

    pub fn remaining(&self) -> usize {
        self.data.len() - self.offset
    }

    pub fn u8(&mut self) -> Result<u8, Ed2kError> {
        Ok(self.bytes(1)?[0])
    }

    pub fn u16(&mut self) -> Result<u16, Ed2kError> {
        let bytes = self.bytes(2)?;
        Ok(u16::from_le_bytes([bytes[0], bytes[1]]))
    }

    pub fn u32(&mut self) -> Result<u32, Ed2kError> {
        let bytes = self.bytes(4)?;
        Ok(u32::from_le_bytes([bytes[0], bytes[1], bytes[2], bytes[3]]))
    }

    pub fn u64(&mut self) -> Result<u64, Ed2kError> {
        let bytes = self.bytes(8)?;
        Ok(u64::from_le_bytes([
            bytes[0], bytes[1], bytes[2], bytes[3], bytes[4], bytes[5], bytes[6], bytes[7],
        ]))
    }

    pub fn bytes(&mut self, count: usize) -> Result<&'a [u8], Ed2kError> {
        let end = self
            .offset
            .checked_add(count)
            .filter(|end| *end <= self.data.len())
            .ok_or(Ed2kError::TruncatedFrame)?;
        let slice = &self.data[self.offset..end];
        self.offset = end;
        Ok(slice)
    }

    pub fn skip(&mut self, count: usize) -> Result<(), Ed2kError> {
        self.bytes(count).map(|_| ())
    }
}

/// 一帧 eDonkey 报文。
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Frame {
    pub marker: u8,
    pub opcode: u8,
    pub payload: Vec<u8>,
}

impl Frame {
    /// 经典 0xE3 标记的帧。
    pub fn new(opcode: u8, payload: Vec<u8>) -> Self {
        Self {
            marker: MARKER_EDONKEY,
            opcode,
            payload,
        }
    }

    /// 0xC5 eMule 扩展标记的帧。
    pub fn emule(opcode: u8, payload: Vec<u8>) -> Self {
        Self {
            marker: MARKER_EMULE,
            opcode,
            payload,
        }
    }

    /// 序列化为 `[marker][size:u32 LE][opcode][payload]`，size = 1 + payload。
    pub fn encode(&self) -> Vec<u8> {
        let mut out = Vec::with_capacity(6 + self.payload.len());
        out.push(self.marker);
        out.extend_from_slice(&(1 + self.payload.len() as u32).to_le_bytes());
        out.push(self.opcode);
        out.extend_from_slice(&self.payload);
        out
    }
}

/// 一个 `OP_SENDINGPART` 分块。
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Part {
    pub file_hash: [u8; 16],
    pub start: u64,
    pub end: u64,
    pub data: Vec<u8>,
}

/// eDonkey / eMule 消息构造与解析。
pub struct Messages;

impl Messages {
    /// 稳定的客户端身份。eMule 要求 `user_hash[5] == 0x0E` 且
    /// `user_hash[14] == 0x6F`，以此区分客户端 HELLO 与服务器 LOGINREQUEST。
    pub fn client_hash() -> [u8; 16] {
        let mut hash = [0x33u8; 16];
        hash[5] = 0x0E;
        hash[14] = 0x6F;
        hash
    }

    /// 客户端到客户端 HELLO：`0x10 <clientInfo> <serverAddress>`。
    pub fn hello(port: u16) -> Frame {
        let mut writer = Writer::new();
        writer.u8(0x10); // user hash size = 16
        writer.bytes(&Self::client_hash());
        writer.u32(0); // client ID（LowID，等待服务器分配）
        writer.u16(port);
        writer.u32(2); // tag 数量
        writer.string_tag("name", "Siphon");
        writer.string_tag("version", "1.0");
        writer.u32(0); // server IP
        writer.u16(0); // server port
        Frame::new(opcode::HELLO, writer.into_bytes())
    }

    /// 服务器 LOGINREQUEST：`<clientInfo>`，不带 0x10 前缀。
    pub fn login(port: u16) -> Frame {
        let mut writer = Writer::new();
        writer.bytes(&Self::client_hash());
        writer.u32(0);
        writer.u16(port);
        writer.u32(2);
        writer.string_tag("name", "Siphon");
        writer.string_tag("version", "1.0");
        Frame::new(opcode::LOGIN_REQUEST, writer.into_bytes())
    }

    /// OP_GETSOURCES：`<fileHash 16> <size u32>`；超过 4 GiB 时写 0 再跟 u64。
    pub fn request_sources(file_hash: &[u8; 16], file_size: u64) -> Frame {
        let mut writer = Writer::new();
        writer.bytes(file_hash);
        if file_size <= u64::from(u32::MAX) {
            writer.u32(file_size as u32);
        } else {
            writer.u32(0);
            writer.u64(file_size);
        }
        Frame::new(opcode::GET_SOURCES, writer.into_bytes())
    }

    /// OP_FOUND_SOURCES：`<fileHash 16> <count:u8> (<ip 4 网络序><port:u16 LE>)*`。
    pub fn parse_sources(payload: &[u8]) -> Vec<Source> {
        let mut reader = Reader::new(payload);
        let Ok(_file_hash) = reader.bytes(16) else {
            return Vec::new();
        };
        let Ok(count) = reader.u8() else {
            return Vec::new();
        };
        let mut sources = Vec::new();
        for _ in 0..count {
            let Ok(ip) = reader.bytes(4) else {
                break;
            };
            let Ok(port) = reader.u16() else {
                break;
            };
            sources.push(Source {
                host: format!("{}.{}.{}.{}", ip[0], ip[1], ip[2], ip[3]),
                port,
            });
        }
        sources
    }

    /// eMule 扩展 HELLO（0xC5 / 0x01）：`<version:u16> <tagCount:u32> <tags>`。
    pub fn emule_info() -> Frame {
        let mut writer = Writer::new();
        writer.u16(0x3C);
        writer.u32(0);
        Frame::emule(opcode::HELLO, writer.into_bytes())
    }

    pub fn start_upload(file_hash: &[u8; 16]) -> Frame {
        Frame::new(opcode::START_UPLOAD_REQUEST, file_hash.to_vec())
    }

    /// OP_REQUESTPARTS：`<fileHash 16> <start[3]:u32> <end[3]:u32>`。
    ///
    /// 三个 start 在前，三个 end 在后，**不**交错；未用槽位写 0。
    /// end 是开区间，调用方保证偏移不超过 `u32::MAX`。
    pub fn request_parts(file_hash: &[u8; 16], ranges: &[(u64, u64)]) -> Frame {
        let mut writer = Writer::new();
        writer.bytes(file_hash);
        for index in 0..3 {
            writer.u32(ranges.get(index).map_or(0, |range| range.0 as u32));
        }
        for index in 0..3 {
            writer.u32(ranges.get(index).map_or(0, |range| range.1 as u32));
        }
        Frame::new(opcode::REQUEST_PARTS, writer.into_bytes())
    }

    /// OP_SENDINGPART：`<fileHash 16> <start:u32> <end:u32> <data>`。
    pub fn parse_part(payload: &[u8]) -> Result<Part, Ed2kError> {
        let mut reader = Reader::new(payload);
        let hash = reader.bytes(16)?;
        let mut file_hash = [0u8; 16];
        file_hash.copy_from_slice(hash);
        let start = u64::from(reader.u32()?);
        let end = u64::from(reader.u32()?);
        let remaining = reader.remaining();
        let data = reader.bytes(remaining)?.to_vec();
        if end < start || data.len() as u64 != end - start {
            return Err(Ed2kError::TruncatedFrame);
        }
        Ok(Part {
            file_hash,
            start,
            end,
            data,
        })
    }

    /// OP_REQUESTPARTS_64（0xC5 / 0xA3）：`<fileHash 16> <start[3]:u64> <end[3]:u64>`。
    pub fn request_parts_64(file_hash: &[u8; 16], ranges: &[(u64, u64)]) -> Frame {
        let mut writer = Writer::new();
        writer.bytes(file_hash);
        for index in 0..3 {
            writer.u64(ranges.get(index).map_or(0, |range| range.0));
        }
        for index in 0..3 {
            writer.u64(ranges.get(index).map_or(0, |range| range.1));
        }
        Frame::emule(opcode::REQUEST_PARTS_64, writer.into_bytes())
    }

    /// OP_SENDINGPART_64：`<fileHash 16> <start:u64> <end:u64> <data>`。
    pub fn parse_part_64(payload: &[u8]) -> Result<Part, Ed2kError> {
        let mut reader = Reader::new(payload);
        let hash = reader.bytes(16)?;
        let mut file_hash = [0u8; 16];
        file_hash.copy_from_slice(hash);
        let start = reader.u64()?;
        let end = reader.u64()?;
        let remaining = reader.remaining();
        let data = reader.bytes(remaining)?.to_vec();
        if end < start || data.len() as u64 != end - start {
            return Err(Ed2kError::TruncatedFrame);
        }
        Ok(Part {
            file_hash,
            start,
            end,
            data,
        })
    }

    pub fn end_of_download(file_hash: &[u8; 16]) -> Frame {
        Frame::new(opcode::END_OF_DOWNLOAD, file_hash.to_vec())
    }
}

#[cfg(test)]
mod tests {
    use super::{Frame, MARKER_EDONKEY, MARKER_EMULE, Messages, Reader, opcode};

    #[test]
    fn frame_length_marker_and_size_field() {
        let frame = Frame::new(0x46, vec![0xAA, 0xBB]);
        let bytes = frame.encode();
        assert_eq!(bytes.len(), 8, "5 字节头 + opcode + 2 字节 payload");
        assert_eq!(bytes[0], MARKER_EDONKEY);
        let size = u32::from_le_bytes([bytes[1], bytes[2], bytes[3], bytes[4]]);
        assert_eq!(size, 3, "size 把 opcode 字节算进去");
        assert_eq!(bytes[5], 0x46);
    }

    #[test]
    fn writer_reader_round_trip() {
        let mut writer = super::Writer::new();
        writer.u16(0x1234);
        writer.u32(0xDEAD_BEEF);
        writer.u64(0x0102_0304_0506_0708);
        let data = writer.into_bytes();
        let mut reader = Reader::new(&data);
        assert_eq!(reader.u16().unwrap(), 0x1234);
        assert_eq!(reader.u32().unwrap(), 0xDEAD_BEEF);
        assert_eq!(reader.u64().unwrap(), 0x0102_0304_0506_0708);
        assert_eq!(reader.remaining(), 0, "读取器消费了每个字节");
    }

    #[test]
    fn reader_rejects_truncated_input() {
        let mut reader = Reader::new(&[0x01, 0x02]);
        assert!(reader.u32().is_err());
        assert_eq!(reader.remaining(), 2, "失败不应移动偏移");
    }

    #[test]
    fn request_parts_layout_is_three_starts_then_three_ends() {
        let hash = [0x7fu8; 16];
        let frame = Messages::request_parts(&hash, &[(0, 10), (20, 30)]);
        let mut reader = Reader::new(&frame.payload);
        assert_eq!(reader.bytes(16).unwrap(), &hash);
        let mut values = Vec::new();
        for _ in 0..6 {
            values.push(reader.u32().unwrap());
        }
        assert_eq!(values, [0, 20, 0, 10, 30, 0], "未用槽位为 0");
        assert_eq!(frame.payload.len(), 16 + 24);
        assert_eq!(frame.opcode, opcode::REQUEST_PARTS);
    }

    #[test]
    fn request_parts_64_uses_emule_marker_and_offsets() {
        let hash = [0x11u8; 16];
        let frame = Messages::request_parts_64(&hash, &[(5_000_000_000, 5_000_100_000)]);
        assert_eq!(frame.marker, MARKER_EMULE);
        assert_eq!(frame.opcode, opcode::REQUEST_PARTS_64);
        let mut reader = Reader::new(&frame.payload);
        assert_eq!(reader.bytes(16).unwrap(), &hash);
        assert_eq!(reader.u64().unwrap(), 5_000_000_000, "超过 4 GiB 的偏移");
    }

    #[test]
    fn parses_found_sources_network_ip_and_le_port() {
        let mut payload = vec![0x22u8; 16];
        payload.push(2);
        payload.extend_from_slice(&[127, 0, 0, 1]);
        payload.extend_from_slice(&18450u16.to_le_bytes());
        payload.extend_from_slice(&[10, 0, 0, 2]);
        payload.extend_from_slice(&4662u16.to_le_bytes());
        let sources = Messages::parse_sources(&payload);
        assert_eq!(sources.len(), 2);
        assert_eq!(sources[0].host, "127.0.0.1");
        assert_eq!(sources[0].port, 18450);
        assert_eq!(sources[1].host, "10.0.0.2");
        assert_eq!(sources[1].port, 4662);
    }

    #[test]
    fn parses_sending_part() {
        let hash = [0x33u8; 16];
        let mut payload = hash.to_vec();
        payload.extend_from_slice(&16u32.to_le_bytes());
        payload.extend_from_slice(&24u32.to_le_bytes());
        payload.extend_from_slice(&[0x5au8; 8]);
        let part = Messages::parse_part(&payload).unwrap();
        assert_eq!(part.file_hash, hash);
        assert_eq!(part.start, 16);
        assert_eq!(part.end, 24);
        assert_eq!(part.data, [0x5au8; 8]);
    }

    #[test]
    fn rejects_part_with_wrong_length() {
        let mut payload = [0x33u8; 16].to_vec();
        payload.extend_from_slice(&0u32.to_le_bytes());
        payload.extend_from_slice(&8u32.to_le_bytes());
        payload.extend_from_slice(&[0x5au8; 4]);
        assert!(Messages::parse_part(&payload).is_err());
    }

    #[test]
    fn hello_payload_starts_with_hash_size_and_carries_client_hash() {
        let frame = Messages::hello(4662);
        assert_eq!(frame.marker, MARKER_EDONKEY);
        assert_eq!(frame.opcode, opcode::HELLO);
        assert_eq!(frame.payload[0], 0x10);
        assert_eq!(&frame.payload[1..17], &Messages::client_hash());
        assert_eq!(Messages::client_hash()[5], 0x0E);
        assert_eq!(Messages::client_hash()[14], 0x6F);
    }
}
