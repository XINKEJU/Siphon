//! 远程 ZIP 读取：只按需取 EOCD、中央目录与被请求的条目。
//!
//! 移植自 `macos/Sources/Siphon/Protocols/RemoteZIPReader.swift`。
//!
//! # 边界
//!
//! 本模块把 HTTP Range 请求抽成 [`RangeFetcher`]，因此结构解析（EOCD / ZIP64 /
//! 中央目录 / CRC-32 / DEFLATE）全部可以离线测试；真实网络访问由上层实现。
//! [`RangeResponse::from_parts`] 负责从响应头推导 `Content-Range` 与总长，
//! 这部分同样是纯函数。
//!
//! # 相对 Swift 版修正的两处 ZIP64 缺陷
//!
//! Swift 版 `parseZip64` 把 ZIP64 EOCD 的**文件绝对偏移**直接当成尾部缓冲内的
//! 下标比较，并且返回值又被加了一次 `tailAbsoluteOffset`。结果是：真实 ZIP64
//! 归档的 ZIP64 记录几乎永远落在缓冲之外（偏移远大于 64 KiB 尾部），解析静默
//! 退回到被 0xFFFF/0xFFFFFFFF 截断的经典值。这里改为先减去尾部起点得到缓冲内
//! 下标，且 ZIP64 记录本身即为绝对偏移、不再二次相加。
//!
//! ZIP64 EOCD 落在尾部缓冲之外时仍然返回 `None`（回退到经典值）—— 与 Swift 版
//! 行为一致，不引入额外的网络往返。

use crate::inflate;

const EOCD_SIGNATURE: u32 = 0x0605_4b50;
const ZIP64_EOCD_SIGNATURE: u32 = 0x0606_4b50;
const ZIP64_LOCATOR_SIGNATURE: u32 = 0x0706_4b50;
const CENTRAL_SIGNATURE: u32 = 0x0201_4b50;
const LOCAL_SIGNATURE: u32 = 0x0403_4b50;

/// 读取尾部时最多取多少字节（EOCD 注释最长 64 KiB）。
pub const TAIL_BYTES: i64 = 65_536;
/// 中央目录单次最多读多少字节。
pub const MAX_CENTRAL_DIRECTORY: i64 = 8 * 1024 * 1024;
/// 本地文件头长度。
const LOCAL_HEADER_LEN: i64 = 30;
/// 中央目录记录定长部分。
const CENTRAL_HEADER_LEN: usize = 46;

/// 一个中央目录条目。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Entry {
    pub path: String,
    pub compressed_size: i64,
    pub uncompressed_size: i64,
    pub crc32: u32,
    /// 压缩方式：0 = 存储，8 = DEFLATE。
    pub method: u16,
    pub local_header_offset: i64,
}

impl Entry {
    pub fn is_directory(&self) -> bool {
        self.path.ends_with('/')
    }

    /// 只有存储与 DEFLATE 可读。
    pub fn is_supported(&self) -> bool {
        self.method == 0 || self.method == 8
    }
}

/// 一个已打开的远程归档。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Archive {
    pub url: String,
    pub size: i64,
    pub etag: Option<String>,
    pub last_modified: Option<String>,
    pub entries: Vec<Entry>,
}

impl Archive {
    pub fn files(&self) -> Vec<&Entry> {
        self.entries.iter().filter(|e| !e.is_directory()).collect()
    }
}

#[derive(Debug, Clone, PartialEq, Eq, thiserror::Error)]
pub enum ReaderError {
    #[error("服务器不支持按需分段读取（Range）")]
    RangeUnsupported,
    #[error("服务器未提供文件大小")]
    NoContentLength,
    #[error("不是有效的 ZIP 文件")]
    NotAZip,
    #[error("ZIP64 结构超出支持范围")]
    Zip64Unsupported,
    #[error("不支持的压缩方式：{0}")]
    UnsupportedCompression(u16),
    #[error("数据不完整")]
    Truncated,
    #[error("{path} CRC 校验失败（期望 {expected:08X}，实际 {actual:08X}）")]
    CrcMismatch {
        path: String,
        expected: u32,
        actual: u32,
    },
    #[error("解压失败：{0}")]
    Inflate(String),
    #[error("网络错误：{0}")]
    Network(String),
}

// ---------------------------------------------------------------- Range 响应

/// 一次 Range 请求的响应。
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct RangeResponse {
    pub data: Vec<u8>,
    pub status: u16,
    /// 响应体长度（没有 `Content-Range` 时的总长候选）。
    pub total_length: i64,
    /// `(start, end, total)`。
    pub content_range: Option<(i64, i64, i64)>,
    pub etag: Option<String>,
    pub last_modified: Option<String>,
}

impl RangeResponse {
    /// 从状态码、响应头与响应体构造。
    ///
    /// 头部名大小写不敏感。`Content-Range: bytes 0-0/12345` 解析为
    /// `(0, 0, 12345)`；`total` 为 `*` 时视为未知。
    pub fn from_parts(status: u16, headers: &[(String, String)], body: Vec<u8>) -> Self {
        let get = |name: &str| -> Option<&str> {
            headers
                .iter()
                .find(|(k, _)| k.eq_ignore_ascii_case(name))
                .map(|(_, v)| v.as_str())
        };
        let content_range = get("Content-Range").and_then(parse_content_range);
        let total_length = content_range.map(|(_, _, t)| t).unwrap_or(body.len() as i64);
        Self {
            data: body,
            status,
            total_length,
            content_range,
            etag: get("ETag").map(str::to_string),
            last_modified: get("Last-Modified").map(str::to_string),
        }
    }
}

/// 解析 `bytes 0-0/12345`。
pub fn parse_content_range(value: &str) -> Option<(i64, i64, i64)> {
    let rest = value.trim().strip_prefix("bytes")?.trim_start();
    let (span, total) = rest.split_once('/')?;
    let total = total.trim().parse::<i64>().ok()?;
    let (start, end) = span.split_once('-')?;
    let start = start.trim().parse::<i64>().ok()?;
    let end = end.trim().parse::<i64>().ok()?;
    Some((start, end, total))
}

/// 按需取一段字节。由引擎层实现。
pub trait RangeFetcher {
    fn fetch_range(
        &self,
        url: &str,
        start: i64,
        end: i64,
        headers: &[(String, String)],
    ) -> Result<RangeResponse, ReaderError>;
}

// ---------------------------------------------------------------- 打开归档

/// 探测远端文件并读取中央目录。
pub fn open(
    fetcher: &dyn RangeFetcher,
    url: &str,
    headers: &[(String, String)],
) -> Result<Archive, ReaderError> {
    // 单字节 ranged GET 同时告诉我们「支持 Range」与「总大小」，
    // 而且对拒绝 HEAD 的服务器也有效。
    let probe = fetcher.fetch_range(url, 0, 0, headers)?;
    let mut total = probe.content_range.map(|(_, _, t)| t).unwrap_or(-1);
    if total < 0 {
        total = probe.total_length;
    }
    if total <= 0 {
        return Err(ReaderError::NoContentLength);
    }
    if probe.status != 206 {
        return Err(ReaderError::RangeUnsupported);
    }

    let tail_length = TAIL_BYTES.min(total);
    let tail_start = total - tail_length;
    let tail = fetcher
        .fetch_range(url, tail_start, total - 1, headers)?
        .data;
    let eocd = parse_eocd(&tail, tail_start).ok_or(ReaderError::NotAZip)?;

    let cd_length = eocd.cd_size.min(MAX_CENTRAL_DIRECTORY);
    if cd_length <= 0 || eocd.cd_offset < 0 || eocd.cd_offset + cd_length > total {
        return Err(ReaderError::NotAZip);
    }
    let cd = fetcher
        .fetch_range(
            url,
            eocd.cd_offset,
            eocd.cd_offset + cd_length - 1,
            headers,
        )?
        .data;
    let entries = parse_central_directory(&cd, eocd.count.max(1));
    if entries.is_empty() {
        return Err(ReaderError::NotAZip);
    }

    Ok(Archive {
        url: url.to_string(),
        size: total,
        etag: probe.etag,
        last_modified: probe.last_modified,
        entries,
    })
}

/// 下载、解压并校验单个条目。
pub fn read(
    entry: &Entry,
    archive: &Archive,
    fetcher: &dyn RangeFetcher,
    headers: &[(String, String)],
) -> Result<Vec<u8>, ReaderError> {
    if !entry.is_supported() {
        return Err(ReaderError::UnsupportedCompression(entry.method));
    }
    let local = fetcher
        .fetch_range(
            &archive.url,
            entry.local_header_offset,
            entry.local_header_offset + LOCAL_HEADER_LEN - 1,
            headers,
        )?
        .data;
    if local.len() < 30 || u32_at(&local, 0) != LOCAL_SIGNATURE {
        return Err(ReaderError::NotAZip);
    }
    let name_length = i64::from(u16_at(&local, 26));
    let extra_length = i64::from(u16_at(&local, 28));
    let data_offset = entry.local_header_offset + LOCAL_HEADER_LEN + name_length + extra_length;
    if entry.compressed_size <= 0 {
        return Ok(Vec::new());
    }

    let raw = fetcher
        .fetch_range(
            &archive.url,
            data_offset,
            data_offset + entry.compressed_size - 1,
            headers,
        )?
        .data;
    if raw.len() as i64 != entry.compressed_size {
        return Err(ReaderError::Truncated);
    }

    let payload = match entry.method {
        0 => raw,
        8 => inflate::inflate(&raw, entry.uncompressed_size.max(0) as usize)
            .map_err(|e| ReaderError::Inflate(e.to_string()))?,
        other => return Err(ReaderError::UnsupportedCompression(other)),
    };

    let actual = crc32(&payload);
    if actual != entry.crc32 {
        return Err(ReaderError::CrcMismatch {
            path: entry.path.clone(),
            expected: entry.crc32,
            actual,
        });
    }
    Ok(payload)
}

// ---------------------------------------------------------------- 结构解析

/// EOCD 记录的三个关键字段（`cd_offset` 为文件内绝对偏移）。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct EndOfCentralDirectory {
    pub count: usize,
    pub cd_size: i64,
    pub cd_offset: i64,
}

/// 在尾部缓冲里定位并解析 EOCD。`tail_absolute_offset` 是缓冲起点在文件中的偏移。
pub fn parse_eocd(data: &[u8], tail_absolute_offset: i64) -> Option<EndOfCentralDirectory> {
    if data.len() < 22 {
        return None;
    }
    let search_end = data.len() - 22;
    let lower = search_end.saturating_sub(65_536);
    let mut found = None;
    let mut at = search_end as i64;
    while at >= lower as i64 {
        if u32_at(data, at as usize) == EOCD_SIGNATURE {
            found = Some(at as usize);
            break;
        }
        at -= 1;
    }
    let eocd = found?;
    let count = usize::from(u16_at(data, eocd + 10));
    let cd_size = i64::from(u32_at(data, eocd + 12));
    let cd_offset = i64::from(u32_at(data, eocd + 16));

    let needs_zip64 =
        count == 0xFFFF || cd_size == 0xFFFF_FFFF || cd_offset == 0xFFFF_FFFF;
    if needs_zip64
        && let Some(z) = parse_zip64(data, eocd, tail_absolute_offset)
    {
        return Some(z);
    }
    Some(EndOfCentralDirectory {
        count,
        cd_size,
        cd_offset: cd_offset + tail_absolute_offset,
    })
}

fn parse_zip64(
    data: &[u8],
    eocd_offset: usize,
    tail_absolute_offset: i64,
) -> Option<EndOfCentralDirectory> {
    if eocd_offset < 20 {
        return None;
    }
    // ZIP64 EOCD 定位器紧挨在经典 EOCD 之前。
    let mut locator = eocd_offset as i64 - 20;
    let lower = (eocd_offset as i64 - 40).max(0);
    while locator >= lower {
        if u32_at(data, locator as usize) == ZIP64_LOCATOR_SIGNATURE {
            break;
        }
        locator -= 1;
    }
    if locator < lower || u32_at(data, locator as usize) != ZIP64_LOCATOR_SIGNATURE {
        return None;
    }
    // 定位器里存的是**文件绝对偏移**；只有落在尾部缓冲内才用得上。
    let absolute = u64_at(data, locator as usize + 8) as i64;
    let relative = absolute - tail_absolute_offset;
    if relative < 0 || relative as usize + 56 > data.len() {
        return None;
    }
    let at = relative as usize;
    if u32_at(data, at) != ZIP64_EOCD_SIGNATURE {
        return None;
    }
    Some(EndOfCentralDirectory {
        count: u64_at(data, at + 32) as usize,
        cd_size: u64_at(data, at + 40) as i64,
        cd_offset: u64_at(data, at + 48) as i64,
    })
}

/// 从 `data` 开头解析中央目录记录，最多 `limit` 条。
pub fn parse_central_directory(data: &[u8], limit: usize) -> Vec<Entry> {
    let mut entries = Vec::new();
    let mut offset = 0usize;
    while offset + CENTRAL_HEADER_LEN <= data.len() && entries.len() < limit {
        if u32_at(data, offset) != CENTRAL_SIGNATURE {
            break;
        }
        let method = u16_at(data, offset + 10);
        let crc = u32_at(data, offset + 16);
        let mut compressed = i64::from(u32_at(data, offset + 20));
        let mut uncompressed = i64::from(u32_at(data, offset + 24));
        let name_length = usize::from(u16_at(data, offset + 28));
        let extra_length = usize::from(u16_at(data, offset + 30));
        let comment_length = usize::from(u16_at(data, offset + 32));
        let mut local_offset = i64::from(u32_at(data, offset + 42));

        let name_start = offset + CENTRAL_HEADER_LEN;
        if name_start + name_length > data.len() {
            break;
        }
        // UTF-8 标志位（bit 11）不额外处理：名字按 UTF-8 宽松解码，
        // 旧式 CP437 名字会显示成替换字符，与 Swift 版一致。
        let name = String::from_utf8_lossy(&data[name_start..name_start + name_length]).into_owned();

        let extra_start = name_start + name_length;
        if extra_length > 0 && extra_start + extra_length <= data.len() {
            let extra = &data[extra_start..extra_start + extra_length];
            let mut pos = 0usize;
            while pos + 4 <= extra.len() {
                let id = u16_at(extra, pos);
                let size = usize::from(u16_at(extra, pos + 2));
                let body = pos + 4;
                if id == 0x0001 && body + size <= extra.len() {
                    let mut p = body;
                    if uncompressed == 0xFFFF_FFFF && p + 8 <= body + size {
                        uncompressed = u64_at(extra, p) as i64;
                        p += 8;
                    }
                    if compressed == 0xFFFF_FFFF && p + 8 <= body + size {
                        compressed = u64_at(extra, p) as i64;
                        p += 8;
                    }
                    if local_offset == 0xFFFF_FFFF && p + 8 <= body + size {
                        local_offset = u64_at(extra, p) as i64;
                    }
                }
                pos = body + size;
            }
        }

        entries.push(Entry {
            path: name,
            compressed_size: compressed,
            uncompressed_size: uncompressed,
            crc32: crc,
            method,
            local_header_offset: local_offset,
        });
        offset = extra_start + extra_length + comment_length;
    }
    entries
}

// ---------------------------------------------------------------- CRC-32

const CRC_TABLE: [u32; 256] = {
    let mut table = [0u32; 256];
    let mut i = 0usize;
    while i < 256 {
        let mut c = i as u32;
        let mut k = 0;
        while k < 8 {
            c = if c & 1 != 0 {
                0xEDB8_8320 ^ (c >> 1)
            } else {
                c >> 1
            };
            k += 1;
        }
        table[i] = c;
        i += 1;
    }
    table
};

/// 标准 CRC-32（IEEE 802.3，与 ZIP 相同）。
pub fn crc32(data: &[u8]) -> u32 {
    let mut crc = 0xFFFF_FFFFu32;
    for &byte in data {
        crc = CRC_TABLE[((crc ^ u32::from(byte)) & 0xFF) as usize] ^ (crc >> 8);
    }
    crc ^ 0xFFFF_FFFF
}

// ---------------------------------------------------------------- 小端读取

fn u16_at(data: &[u8], offset: usize) -> u16 {
    match data.get(offset..offset + 2) {
        Some(s) => u16::from_le_bytes([s[0], s[1]]),
        None => 0,
    }
}

fn u32_at(data: &[u8], offset: usize) -> u32 {
    match data.get(offset..offset + 4) {
        Some(s) => u32::from_le_bytes([s[0], s[1], s[2], s[3]]),
        None => 0,
    }
}

fn u64_at(data: &[u8], offset: usize) -> u64 {
    let lo = u64::from(u32_at(data, offset));
    let hi = u64::from(u32_at(data, offset + 4));
    lo | (hi << 32)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::inflate::testutil::stored_stream;

    // ------------------------------------------------------------ 样本构造

    struct Spec {
        name: &'static str,
        data: Vec<u8>,
        method: u16,
    }

    fn stored(name: &'static str, data: &[u8]) -> Spec {
        Spec {
            name,
            data: data.to_vec(),
            method: 0,
        }
    }

    fn deflated(name: &'static str, data: &[u8]) -> Spec {
        Spec {
            name,
            data: data.to_vec(),
            method: 8,
        }
    }

    fn payload_of(spec: &Spec) -> Vec<u8> {
        if spec.method == 8 {
            stored_stream(&spec.data, true)
        } else {
            spec.data.clone()
        }
    }

    /// 手工拼一个 ZIP（本地头 + 数据 + 中央目录 + EOCD）。
    fn build_zip(specs: &[Spec]) -> Vec<u8> {
        let mut out: Vec<u8> = Vec::new();
        let mut locals: Vec<(usize, &Spec, Vec<u8>)> = Vec::new();
        for spec in specs {
            let payload = payload_of(spec);
            let offset = out.len();
            let crc = crc32(&spec.data);
            out.extend_from_slice(&LOCAL_SIGNATURE.to_le_bytes());
            out.extend_from_slice(&20u16.to_le_bytes()); // version needed
            out.extend_from_slice(&0u16.to_le_bytes()); // flags
            out.extend_from_slice(&spec.method.to_le_bytes());
            out.extend_from_slice(&0u16.to_le_bytes()); // time
            out.extend_from_slice(&0u16.to_le_bytes()); // date
            out.extend_from_slice(&crc.to_le_bytes());
            out.extend_from_slice(&(payload.len() as u32).to_le_bytes());
            out.extend_from_slice(&(spec.data.len() as u32).to_le_bytes());
            out.extend_from_slice(&(spec.name.len() as u16).to_le_bytes());
            out.extend_from_slice(&0u16.to_le_bytes()); // extra
            out.extend_from_slice(spec.name.as_bytes());
            out.extend_from_slice(&payload);
            locals.push((offset, spec, payload));
        }
        let cd_offset = out.len();
        for (offset, spec, payload) in &locals {
            let crc = crc32(&spec.data);
            out.extend_from_slice(&CENTRAL_SIGNATURE.to_le_bytes());
            out.extend_from_slice(&20u16.to_le_bytes()); // version made by
            out.extend_from_slice(&20u16.to_le_bytes()); // version needed
            out.extend_from_slice(&0u16.to_le_bytes()); // flags
            out.extend_from_slice(&spec.method.to_le_bytes());
            out.extend_from_slice(&0u16.to_le_bytes()); // time
            out.extend_from_slice(&0u16.to_le_bytes()); // date
            out.extend_from_slice(&crc.to_le_bytes());
            out.extend_from_slice(&(payload.len() as u32).to_le_bytes());
            out.extend_from_slice(&(spec.data.len() as u32).to_le_bytes());
            out.extend_from_slice(&(spec.name.len() as u16).to_le_bytes());
            out.extend_from_slice(&0u16.to_le_bytes()); // extra
            out.extend_from_slice(&0u16.to_le_bytes()); // comment
            out.extend_from_slice(&0u16.to_le_bytes()); // disk
            out.extend_from_slice(&0u16.to_le_bytes()); // internal attrs
            out.extend_from_slice(&0u32.to_le_bytes()); // external attrs
            out.extend_from_slice(&(*offset as u32).to_le_bytes());
            out.extend_from_slice(spec.name.as_bytes());
        }
        let cd_size = out.len() - cd_offset;
        out.extend_from_slice(&EOCD_SIGNATURE.to_le_bytes());
        out.extend_from_slice(&0u16.to_le_bytes()); // disk
        out.extend_from_slice(&0u16.to_le_bytes()); // cd disk
        out.extend_from_slice(&(specs.len() as u16).to_le_bytes());
        out.extend_from_slice(&(specs.len() as u16).to_le_bytes());
        out.extend_from_slice(&(cd_size as u32).to_le_bytes());
        out.extend_from_slice(&(cd_offset as u32).to_le_bytes());
        out.extend_from_slice(&0u16.to_le_bytes()); // comment len
        out
    }

    /// 从内存缓冲里按 Range 取数据。
    struct MemoryFetcher {
        bytes: Vec<u8>,
        status: u16,
        requests: std::cell::RefCell<Vec<(i64, i64)>>,
    }

    impl MemoryFetcher {
        fn new(bytes: Vec<u8>) -> Self {
            Self {
                bytes,
                status: 206,
                requests: std::cell::RefCell::new(Vec::new()),
            }
        }
    }

    impl RangeFetcher for MemoryFetcher {
        fn fetch_range(
            &self,
            _url: &str,
            start: i64,
            end: i64,
            _headers: &[(String, String)],
        ) -> Result<RangeResponse, ReaderError> {
            self.requests.borrow_mut().push((start, end));
            if self.status != 206 {
                return Ok(RangeResponse {
                    data: Vec::new(),
                    status: self.status,
                    total_length: self.bytes.len() as i64,
                    content_range: None,
                    etag: None,
                    last_modified: None,
                });
            }
            let start = start.max(0) as usize;
            let end = (end.max(0) as usize).min(self.bytes.len() - 1);
            let body = self.bytes[start..=end].to_vec();
            let total = self.bytes.len() as i64;
            let headers = vec![
                (
                    "Content-Range".to_string(),
                    format!("bytes {start}-{end}/{total}"),
                ),
                ("ETag".to_string(), "\"abc123\"".to_string()),
                (
                    "Last-Modified".to_string(),
                    "Wed, 21 Oct 2015 07:28:00 GMT".to_string(),
                ),
            ];
            Ok(RangeResponse::from_parts(206, &headers, body))
        }
    }

    fn sample() -> Vec<u8> {
        build_zip(&[
            stored("readme.txt", b"hello zip"),
            deflated("dir/big.bin", &vec![7u8; 300]),
        ])
    }

    const URL: &str = "https://example.test/pack.zip";

    // ------------------------------------------------------------ CRC-32

    #[test]
    fn crc32_matches_known_vectors() {
        assert_eq!(crc32(b""), 0);
        assert_eq!(crc32(b"a"), 0xE8B7_BE43);
        assert_eq!(crc32(b"123456789"), 0xCBF4_3926);
        assert_eq!(crc32(b"The quick brown fox jumps over the lazy dog"), 0x414F_A339);
    }

    // ------------------------------------------------------------ Content-Range

    #[test]
    fn content_range_is_parsed_and_headers_are_case_insensitive() {
        assert_eq!(
            parse_content_range("bytes 0-0/12345"),
            Some((0, 0, 12345))
        );
        assert_eq!(
            parse_content_range("bytes 100-199/1000"),
            Some((100, 199, 1000))
        );
        assert_eq!(parse_content_range("bytes 0-0/*"), None);
        assert_eq!(parse_content_range("items 0-0/1"), None);

        let headers = vec![
            ("content-range".to_string(), "bytes 0-0/42".to_string()),
            ("etag".to_string(), "W/\"x\"".to_string()),
        ];
        let r = RangeResponse::from_parts(206, &headers, vec![1]);
        assert_eq!(r.content_range, Some((0, 0, 42)));
        assert_eq!(r.total_length, 42);
        assert_eq!(r.etag.as_deref(), Some("W/\"x\""));
        assert!(r.last_modified.is_none());
    }

    #[test]
    fn total_length_falls_back_to_body_length() {
        let r = RangeResponse::from_parts(200, &[], vec![1, 2, 3]);
        assert_eq!(r.total_length, 3);
        assert_eq!(r.content_range, None);
    }

    // ------------------------------------------------------------ EOCD

    #[test]
    fn eocd_is_located_even_with_a_trailing_comment() {
        let mut zip = sample();
        let comment = b"this is a zip comment";
        // 把注释塞进 EOCD：先延长注释长度字段，再追加内容。
        let eocd = zip.len() - 22;
        zip[eocd + 20..eocd + 22].copy_from_slice(&(comment.len() as u16).to_le_bytes());
        zip.extend_from_slice(comment);
        let tail_start = zip.len() as i64 - TAIL_BYTES.min(zip.len() as i64);
        let tail = &zip[tail_start as usize..];
        let parsed = parse_eocd(tail, tail_start).expect("应找到 EOCD");
        assert_eq!(parsed.count, 2);
        assert!(parsed.cd_offset > 0 && parsed.cd_offset < zip.len() as i64);
    }

    #[test]
    fn garbage_has_no_eocd() {
        assert_eq!(parse_eocd(&[0u8; 100], 0), None);
        assert_eq!(parse_eocd(&[0u8; 10], 0), None);
    }

    #[test]
    fn zip64_eocd_is_resolved_relative_to_the_tail() {
        // 构造一个「经典 EOCD 值全为哨兵 + ZIP64 记录在尾部内」的样本。
        let mut tail: Vec<u8> = Vec::new();
        let zip64_at = 0usize; // 尾部内下标 0，同时让文件绝对偏移 = tail_start
        let tail_start = 1000i64;
        // ZIP64 EOCD 记录（56 字节）：
        // 0 签名 | 4 记录长 | 12 版本×2 | 16 磁盘号×2 | 24 本盘条目 | 32 总条目
        // | 40 中央目录长 | 48 中央目录偏移
        tail.extend_from_slice(&ZIP64_EOCD_SIGNATURE.to_le_bytes());
        tail.extend_from_slice(&[0u8; 8]); // size of zip64 eocd
        tail.extend_from_slice(&[0u8; 2]); // version made by
        tail.extend_from_slice(&[0u8; 2]); // version needed
        tail.extend_from_slice(&[0u8; 8]); // 本盘号 + 中央目录所在盘号
        tail.extend_from_slice(&5u64.to_le_bytes()); // 本盘条目数 @ +24
        tail.extend_from_slice(&5u64.to_le_bytes()); // 总条目数 @ +32
        tail.extend_from_slice(&222u64.to_le_bytes()); // cd size @ +40
        tail.extend_from_slice(&3333u64.to_le_bytes()); // cd offset @ +48
        assert_eq!(tail.len(), 56);
        let locator_at = tail.len();
        tail.extend_from_slice(&ZIP64_LOCATOR_SIGNATURE.to_le_bytes());
        tail.extend_from_slice(&[0u8; 4]); // disk
        tail.extend_from_slice(&((tail_start + zip64_at as i64) as u64).to_le_bytes());
        tail.extend_from_slice(&1u32.to_le_bytes()); // total disks
        let eocd_at = tail.len();
        tail.extend_from_slice(&EOCD_SIGNATURE.to_le_bytes());
        tail.extend_from_slice(&[0u8; 6]);
        tail.extend_from_slice(&0xFFFFu16.to_le_bytes()); // count 哨兵
        tail.extend_from_slice(&0xFFFF_FFFFu32.to_le_bytes()); // cd size 哨兵
        tail.extend_from_slice(&0xFFFF_FFFFu32.to_le_bytes()); // cd offset 哨兵
        tail.extend_from_slice(&0u16.to_le_bytes());
        assert_eq!(eocd_at + 22, tail.len());

        let parsed = parse_eocd(&tail, tail_start).expect("应解析 EOCD");
        assert_eq!(parsed.count, 5);
        assert_eq!(parsed.cd_size, 222);
        // ZIP64 给的是绝对偏移，**不**再加一次 tail_start。
        assert_eq!(parsed.cd_offset, 3333);
        assert!(locator_at < eocd_at);
    }

    #[test]
    fn zip64_outside_the_tail_falls_back_to_classic_values() {
        let mut tail: Vec<u8> = Vec::new();
        // 定位器指向文件里很靠前的位置（不在尾部缓冲内）。
        tail.extend_from_slice(&ZIP64_LOCATOR_SIGNATURE.to_le_bytes());
        tail.extend_from_slice(&[0u8; 4]);
        tail.extend_from_slice(&5u64.to_le_bytes());
        tail.extend_from_slice(&1u32.to_le_bytes());
        tail.extend_from_slice(&EOCD_SIGNATURE.to_le_bytes());
        tail.extend_from_slice(&[0u8; 6]);
        tail.extend_from_slice(&0xFFFFu16.to_le_bytes());
        tail.extend_from_slice(&7u32.to_le_bytes());
        tail.extend_from_slice(&9u32.to_le_bytes());
        tail.extend_from_slice(&0u16.to_le_bytes());
        let parsed = parse_eocd(&tail, 100_000).unwrap();
        assert_eq!(parsed.count, 0xFFFF);
        assert_eq!(parsed.cd_offset, 9 + 100_000);
    }

    // ------------------------------------------------------------ 中央目录

    #[test]
    fn central_directory_lists_entries_with_offsets() {
        let zip = sample();
        let fetcher = MemoryFetcher::new(zip);
        let archive = open(&fetcher, URL, &[]).unwrap();
        assert_eq!(archive.entries.len(), 2);
        assert_eq!(archive.entries[0].path, "readme.txt");
        assert_eq!(archive.entries[0].method, 0);
        assert_eq!(archive.entries[1].path, "dir/big.bin");
        assert_eq!(archive.entries[1].method, 8);
        assert_eq!(archive.entries[1].uncompressed_size, 300);
        assert_eq!(archive.etag.as_deref(), Some("\"abc123\""));
        assert_eq!(archive.size, fetcher.bytes.len() as i64);
        assert_eq!(archive.files().len(), 2);
    }

    #[test]
    fn directory_entries_are_flagged() {
        let zip = build_zip(&[stored("folder/", b"")]);
        let fetcher = MemoryFetcher::new(zip);
        let archive = open(&fetcher, URL, &[]).unwrap();
        assert!(archive.entries[0].is_directory());
        assert!(archive.files().is_empty());
    }

    #[test]
    fn limit_stops_parsing_early() {
        let zip = sample();
        let fetcher = MemoryFetcher::new(zip);
        let archive = open(&fetcher, URL, &[]).unwrap();
        assert_eq!(archive.entries.len(), 2);
        // 直接对中央目录调用，limit=1 只取一条。
        let cd = {
            let eocd = parse_eocd(&fetcher.bytes, 0).unwrap();
            fetcher.bytes[eocd.cd_offset as usize..].to_vec()
        };
        assert_eq!(parse_central_directory(&cd, 1).len(), 1);
        assert_eq!(parse_central_directory(&cd, 10).len(), 2);
        assert!(parse_central_directory(b"not a central directory", 4).is_empty());
    }

    // ------------------------------------------------------------ 读条目

    #[test]
    fn reads_stored_and_deflated_entries() {
        let zip = sample();
        let fetcher = MemoryFetcher::new(zip);
        let archive = open(&fetcher, URL, &[]).unwrap();
        assert_eq!(
            read(&archive.entries[0], &archive, &fetcher, &[]).unwrap(),
            b"hello zip".to_vec()
        );
        assert_eq!(
            read(&archive.entries[1], &archive, &fetcher, &[]).unwrap(),
            vec![7u8; 300]
        );
    }

    #[test]
    fn empty_entry_reads_without_a_data_request() {
        let zip = build_zip(&[stored("empty.txt", b"")]);
        let fetcher = MemoryFetcher::new(zip);
        let archive = open(&fetcher, URL, &[]).unwrap();
        let before = fetcher.requests.borrow().len();
        assert!(
            read(&archive.entries[0], &archive, &fetcher, &[])
                .unwrap()
                .is_empty()
        );
        // 只多了本地头那一次请求。
        assert_eq!(fetcher.requests.borrow().len(), before + 1);
    }

    #[test]
    fn crc_mismatch_is_reported() {
        let mut zip = sample();
        // 篡改第一个条目的数据（本地头 30 字节 + 文件名 10 字节之后）。
        let data_at = 30 + "readme.txt".len();
        zip[data_at] ^= 0xff;
        let fetcher = MemoryFetcher::new(zip);
        let archive = open(&fetcher, URL, &[]).unwrap();
        let err = read(&archive.entries[0], &archive, &fetcher, &[]).unwrap_err();
        match err {
            ReaderError::CrcMismatch { path, expected, actual } => {
                assert_eq!(path, "readme.txt");
                assert_eq!(expected, crc32(b"hello zip"));
                assert_ne!(expected, actual);
            }
            other => panic!("应为 CRC 不匹配，实际是 {other:?}"),
        }
    }

    #[test]
    fn unsupported_method_is_refused_before_any_request() {
        let mut zip = sample();
        // 把中央目录里第二个条目的压缩方式改成 12（bzip2）。
        let eocd = parse_eocd(&zip, 0).unwrap();
        let cd_start = eocd.cd_offset as usize;
        let second = cd_start + 46 + "readme.txt".len();
        zip[second + 10..second + 12].copy_from_slice(&12u16.to_le_bytes());
        let fetcher = MemoryFetcher::new(zip);
        let archive = open(&fetcher, URL, &[]).unwrap();
        assert!(!archive.entries[1].is_supported());
        let before = fetcher.requests.borrow().len();
        assert_eq!(
            read(&archive.entries[1], &archive, &fetcher, &[]),
            Err(ReaderError::UnsupportedCompression(12))
        );
        assert_eq!(fetcher.requests.borrow().len(), before, "不应发任何请求");
    }

    #[test]
    fn truncated_payload_is_reported() {
        let zip = sample();
        let fetcher = MemoryFetcher::new(zip);
        let mut archive = open(&fetcher, URL, &[]).unwrap();
        // 把声明长度放大到超出文件末尾：取回的字节必然不足。
        archive.entries[0].compressed_size += 1000;
        assert_eq!(
            read(&archive.entries[0], &archive, &fetcher, &[]),
            Err(ReaderError::Truncated)
        );
    }

    #[test]
    fn inflate_failure_is_reported() {
        let mut zip = sample();
        // 第二个条目：本地头 30 + 文件名 11 字节，紧跟压缩数据。
        // 第一个条目占 30 + 10 + 9 = 49 字节。
        let data_at = 49 + 30 + "dir/big.bin".len();
        for b in zip[data_at..data_at + 8].iter_mut() {
            *b = 0xff;
        }
        let fetcher = MemoryFetcher::new(zip);
        let archive = open(&fetcher, URL, &[]).unwrap();
        assert!(matches!(
            read(&archive.entries[1], &archive, &fetcher, &[]),
            Err(ReaderError::Inflate(_))
        ));
    }

    // ------------------------------------------------------------ 打开失败

    #[test]
    fn server_without_range_support_is_rejected() {
        let mut fetcher = MemoryFetcher::new(sample());
        fetcher.status = 200;
        assert_eq!(
            open(&fetcher, URL, &[]),
            Err(ReaderError::RangeUnsupported)
        );
    }

    #[test]
    fn missing_content_length_is_rejected() {
        struct Empty;
        impl RangeFetcher for Empty {
            fn fetch_range(
                &self,
                _url: &str,
                _start: i64,
                _end: i64,
                _headers: &[(String, String)],
            ) -> Result<RangeResponse, ReaderError> {
                Ok(RangeResponse {
                    data: Vec::new(),
                    status: 206,
                    total_length: 0,
                    content_range: None,
                    etag: None,
                    last_modified: None,
                })
            }
        }
        assert_eq!(open(&Empty, URL, &[]), Err(ReaderError::NoContentLength));
    }

    #[test]
    fn non_zip_payload_is_rejected() {
        let fetcher = MemoryFetcher::new(vec![0x41u8; 4096]);
        assert_eq!(open(&fetcher, URL, &[]), Err(ReaderError::NotAZip));
    }

    #[test]
    fn network_errors_surface_as_reader_errors() {
        struct Broken;
        impl RangeFetcher for Broken {
            fn fetch_range(
                &self,
                _url: &str,
                _start: i64,
                _end: i64,
                _headers: &[(String, String)],
            ) -> Result<RangeResponse, ReaderError> {
                Err(ReaderError::Network("connection reset".into()))
            }
        }
        assert_eq!(
            open(&Broken, URL, &[]),
            Err(ReaderError::Network("connection reset".into()))
        );
    }
}
