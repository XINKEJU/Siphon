//! 原始 DEFLATE（RFC 1951）解压。
//!
//! 手写而非引入 `flate2` / `miniz_oxide`：远程 ZIP 只需要**解压**这一半，
//! 而 `flate2` 会连带拖进压缩器与 `zlib-rs` / `miniz_oxide` 两套后端。
//! 这里的实现结构取自 zlib 官方 `puff.c`（规范霍夫曼解码），约 200 行，
//! 并用 RFC 1951 的三种块类型（存储块、固定码表、动态码表）各配一组自建向量。
//!
//! # 与 Swift 版的差异
//!
//! Swift 版用 `compression_decode_buffer(..., COMPRESSION_ZLIB)` 解压，
//! 输出缓冲恰好是 `uncompressedSize` 字节：解不下就返回 0，被上层当成失败。
//! 这里用 [`inflate_raw`] 的 `limit` 参数表达同一约束（超出即
//! [`InflateError::TooLarge`]），因此 ZIP 炸弹不会撑爆内存 —— 行为等价。

/// 霍夫曼码的最大长度。
pub const MAX_BITS: usize = 15;

#[derive(Debug, Clone, PartialEq, Eq, thiserror::Error)]
pub enum InflateError {
    #[error("DEFLATE 数据被截断")]
    Truncated,
    #[error("DEFLATE 块类型无效")]
    BadBlockType,
    #[error("DEFLATE 存储块长度校验失败")]
    BadStoredLength,
    #[error("DEFLATE 码表无效")]
    BadCodeTable,
    #[error("DEFLATE 距离越界")]
    BadDistance,
    #[error("DEFLATE 解压结果超出预期大小")]
    TooLarge,
}

// ---------------------------------------------------------------- 位读取

/// LSB-first 位读取器。
struct BitReader<'a> {
    data: &'a [u8],
    pos: usize,
    buf: u32,
    cnt: u32,
}

impl<'a> BitReader<'a> {
    fn new(data: &'a [u8]) -> Self {
        Self {
            data,
            pos: 0,
            buf: 0,
            cnt: 0,
        }
    }

    /// 读 `n` 个位（`n <= 16`），低位在前。
    fn bits(&mut self, n: u32) -> Result<u32, InflateError> {
        if n == 0 {
            return Ok(0);
        }
        while self.cnt < n {
            let b = *self.data.get(self.pos).ok_or(InflateError::Truncated)?;
            self.pos += 1;
            self.buf |= (b as u32) << self.cnt;
            self.cnt += 8;
        }
        let v = self.buf & ((1u32 << n) - 1);
        self.buf >>= n;
        self.cnt -= n;
        Ok(v)
    }

    /// 丢弃当前字节里剩余的位，回到字节边界。
    fn align(&mut self) {
        let drop = self.cnt % 8;
        self.buf >>= drop;
        self.cnt -= drop;
    }
}

// ---------------------------------------------------------------- 规范霍夫曼

struct Huffman {
    counts: [u16; MAX_BITS + 1],
    symbols: Vec<u16>,
}

impl Huffman {
    fn new(lengths: &[u8]) -> Result<Self, InflateError> {
        let mut counts = [0u16; MAX_BITS + 1];
        for &l in lengths {
            if l as usize > MAX_BITS {
                return Err(InflateError::BadCodeTable);
            }
            counts[l as usize] += 1;
        }
        counts[0] = 0;

        // 码长集合不得超额订阅（Kraft 和 ≤ 1）。
        let mut left = 1i32;
        for len in 1..=MAX_BITS {
            left <<= 1;
            left -= counts[len] as i32;
            if left < 0 {
                return Err(InflateError::BadCodeTable);
            }
        }

        let mut offsets = [0u16; MAX_BITS + 2];
        for len in 1..=MAX_BITS {
            offsets[len] = offsets[len - 1] + counts[len - 1];
        }
        let mut symbols = vec![0u16; lengths.len()];
        for (sym, &l) in lengths.iter().enumerate() {
            if l != 0 {
                symbols[offsets[l as usize] as usize] = sym as u16;
                offsets[l as usize] += 1;
            }
        }
        Ok(Self { counts, symbols })
    }

    fn decode(&self, br: &mut BitReader) -> Result<u16, InflateError> {
        let mut code = 0i32;
        let mut first = 0i32;
        let mut index = 0i32;
        for len in 1..=MAX_BITS {
            code |= br.bits(1)? as i32;
            let count = self.counts[len] as i32;
            if code - count < first {
                let idx = (index + (code - first)) as usize;
                return self
                    .symbols
                    .get(idx)
                    .copied()
                    .ok_or(InflateError::BadCodeTable);
            }
            index += count;
            first += count;
            first <<= 1;
            code <<= 1;
        }
        Err(InflateError::BadCodeTable)
    }
}

const LENGTH_BASE: [usize; 29] = [
    3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131,
    163, 195, 227, 258,
];
const LENGTH_EXTRA: [u8; 29] = [
    0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0,
];
const DIST_BASE: [usize; 30] = [
    1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537,
    2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577,
];
const DIST_EXTRA: [u8; 30] = [
    0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13,
    13,
];

// ---------------------------------------------------------------- 块解码

fn stored_block(br: &mut BitReader, out: &mut Vec<u8>, limit: usize) -> Result<(), InflateError> {
    br.align();
    let len = br.bits(16)? as usize;
    let nlen = br.bits(16)? as usize;
    if len != (!nlen & 0xFFFF) {
        return Err(InflateError::BadStoredLength);
    }
    if out.len() + len > limit {
        return Err(InflateError::TooLarge);
    }
    for _ in 0..len {
        out.push(br.bits(8)? as u8);
    }
    Ok(())
}

fn codes_block(
    br: &mut BitReader,
    out: &mut Vec<u8>,
    limit: usize,
    lit: &Huffman,
    dist: &Huffman,
) -> Result<(), InflateError> {
    loop {
        let sym = lit.decode(br)?;
        match sym {
            0..=255 => {
                if out.len() >= limit {
                    return Err(InflateError::TooLarge);
                }
                out.push(sym as u8);
            }
            256 => return Ok(()),
            257..=285 => {
                let i = (sym - 257) as usize;
                let len = LENGTH_BASE[i] + br.bits(u32::from(LENGTH_EXTRA[i]))? as usize;
                let dsym = dist.decode(br)? as usize;
                if dsym >= DIST_BASE.len() {
                    return Err(InflateError::BadCodeTable);
                }
                let d = DIST_BASE[dsym] + br.bits(u32::from(DIST_EXTRA[dsym]))? as usize;
                if d > out.len() {
                    return Err(InflateError::BadDistance);
                }
                if out.len() + len > limit {
                    return Err(InflateError::TooLarge);
                }
                let start = out.len() - d;
                for k in 0..len {
                    let b = out[start + k];
                    out.push(b);
                }
            }
            _ => return Err(InflateError::BadCodeTable),
        }
    }
}

fn fixed_tables() -> (Huffman, Huffman) {
    let mut lit = [0u8; 288];
    for (i, v) in lit.iter_mut().enumerate() {
        *v = match i {
            0..=143 => 8,
            144..=255 => 9,
            256..=279 => 7,
            _ => 8,
        };
    }
    let dist = [5u8; 30];
    (
        Huffman::new(&lit).expect("固定码表合法"),
        Huffman::new(&dist).expect("固定距离表合法"),
    )
}

fn dynamic_tables(br: &mut BitReader) -> Result<(Huffman, Huffman), InflateError> {
    const ORDER: [usize; 19] = [
        16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15,
    ];
    let hlit = br.bits(5)? as usize + 257;
    let hdist = br.bits(5)? as usize + 1;
    let hclen = br.bits(4)? as usize + 4;
    if hlit > 286 || hdist > 30 {
        return Err(InflateError::BadCodeTable);
    }
    let mut cl_lengths = [0u8; 19];
    for &idx in ORDER.iter().take(hclen) {
        cl_lengths[idx] = br.bits(3)? as u8;
    }
    let cl = Huffman::new(&cl_lengths)?;

    let total = hlit + hdist;
    let mut lengths = vec![0u8; total];
    let mut i = 0usize;
    while i < total {
        let sym = cl.decode(br)?;
        match sym {
            0..=15 => {
                lengths[i] = sym as u8;
                i += 1;
            }
            16 => {
                if i == 0 {
                    return Err(InflateError::BadCodeTable);
                }
                let prev = lengths[i - 1];
                let rep = 3 + br.bits(2)? as usize;
                for _ in 0..rep {
                    if i >= total {
                        return Err(InflateError::BadCodeTable);
                    }
                    lengths[i] = prev;
                    i += 1;
                }
            }
            17 => i += 3 + br.bits(3)? as usize,
            18 => i += 11 + br.bits(7)? as usize,
            _ => return Err(InflateError::BadCodeTable),
        }
        if i > total {
            return Err(InflateError::BadCodeTable);
        }
    }
    Ok((
        Huffman::new(&lengths[..hlit])?,
        Huffman::new(&lengths[hlit..])?,
    ))
}

/// 解压原始 DEFLATE 流，输出不得超过 `limit` 字节。
pub fn inflate_raw(data: &[u8], limit: usize) -> Result<Vec<u8>, InflateError> {
    let mut br = BitReader::new(data);
    // 预分配取小值：预期大小可能来自远端声明，不该直接信任。
    let mut out: Vec<u8> = Vec::with_capacity(limit.min(64 * 1024));
    loop {
        let last = br.bits(1)?;
        let ty = br.bits(2)?;
        match ty {
            0 => stored_block(&mut br, &mut out, limit)?,
            1 => {
                let (lit, dist) = fixed_tables();
                codes_block(&mut br, &mut out, limit, &lit, &dist)?;
            }
            2 => {
                let (lit, dist) = dynamic_tables(&mut br)?;
                codes_block(&mut br, &mut out, limit, &lit, &dist)?;
            }
            _ => return Err(InflateError::BadBlockType),
        }
        if last == 1 {
            break;
        }
    }
    Ok(out)
}

/// 解压 ZIP 条目的压缩数据。
///
/// 与 Swift 版 `RemoteZIPReader.inflate` 一致：先按原始 DEFLATE 试，失败后
/// 跳过 2 字节再试一次（有些编码器会多写一个 zlib 头）。
pub fn inflate(data: &[u8], expected_size: usize) -> Result<Vec<u8>, InflateError> {
    if data.is_empty() || expected_size == 0 {
        return Ok(Vec::new());
    }
    match inflate_raw(data, expected_size) {
        Ok(v) => Ok(v),
        Err(first) => {
            if data.len() > 6
                && let Ok(v) = inflate_raw(&data[2..], expected_size)
            {
                return Ok(v);
            }
            Err(first)
        }
    }
}

#[cfg(test)]
pub(crate) mod testutil {
    /// LSB-first 位写入器：头部字段低位在前，霍夫曼码高位在前（写时反转）。
    pub(crate) struct BitWriter {
        pub out: Vec<u8>,
        acc: u32,
        cnt: u32,
    }

    impl BitWriter {
        pub fn new() -> Self {
            Self {
                out: Vec::new(),
                acc: 0,
                cnt: 0,
            }
        }

        pub fn put(&mut self, value: u32, n: u32) {
            for i in 0..n {
                let bit = (value >> i) & 1;
                self.acc |= bit << self.cnt;
                self.cnt += 1;
                if self.cnt == 8 {
                    self.out.push(self.acc as u8);
                    self.acc = 0;
                    self.cnt = 0;
                }
            }
        }

        /// 写一个霍夫曼码：码字按高位在前发出。
        pub fn put_code(&mut self, code: u32, n: u32) {
            for i in (0..n).rev() {
                self.put((code >> i) & 1, 1);
            }
        }

        pub fn align(&mut self) {
            if self.cnt > 0 {
                self.out.push(self.acc as u8);
                self.acc = 0;
                self.cnt = 0;
            }
        }

        pub fn finish(mut self) -> Vec<u8> {
            self.align();
            self.out
        }
    }

    /// 用「存储块」包一层原始 DEFLATE（不需要压缩器即可造样本）。
    pub fn stored_stream(payload: &[u8], last: bool) -> Vec<u8> {
        let mut w = BitWriter::new();
        w.put(u32::from(last), 1);
        w.put(0, 2);
        w.align();
        let len = payload.len() as u16;
        w.out.extend_from_slice(&len.to_le_bytes());
        w.out.extend_from_slice(&(!len).to_le_bytes());
        w.out.extend_from_slice(payload);
        w.out
    }

    /// 固定码表下每个字面量的码字。
    pub fn fixed_literal_code(b: u8) -> (u32, u32) {
        match b {
            0..=143 => (0x30 + u32::from(b), 8),
            144..=255 => (0x190 + u32::from(b) - 144, 9),
        }
    }

    /// 固定码表字面量流。
    pub fn fixed_literal_stream(payload: &[u8]) -> Vec<u8> {
        let mut w = BitWriter::new();
        w.put(1, 1); // BFINAL
        w.put(1, 2); // 固定码表
        for &b in payload {
            let (code, n) = fixed_literal_code(b);
            w.put_code(code, n);
        }
        w.put_code(0, 7); // 256 = 块结束
        w.finish()
    }
}

#[cfg(test)]
mod tests {
    use super::testutil::*;
    use super::*;

    /// 一个只含字面量的动态码表块：257 个 lit/len 码全为 9 位，1 个距离码为 0。
    fn dynamic_literal_stream(payload: &[u8]) -> Vec<u8> {
        const ORDER: [usize; 19] = [
            16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15,
        ];
        let mut w = BitWriter::new();
        w.put(1, 1); // BFINAL
        w.put(2, 2); // 动态码表
        w.put(0, 5); // HLIT = 257
        w.put(0, 5); // HDIST = 1
        w.put(3, 4); // HCLEN = 7
        // 码长字母表只用 0 与 9，各 1 位（规范码：0 → 0，9 → 1）。
        let mut cl = [0u8; 19];
        cl[0] = 1;
        cl[9] = 1;
        for &idx in ORDER.iter().take(7) {
            w.put(u32::from(cl[idx]), 3);
        }
        // 257 个 lit/len 码长，全为 9。
        for _ in 0..257 {
            w.put_code(1, 1);
        }
        // 1 个距离码长：0。
        w.put_code(0, 1);
        // 数据：字面量码 = 符号值本身（等长 9 位）。
        for &b in payload {
            w.put_code(u32::from(b), 9);
        }
        w.put_code(256, 9); // 块结束
        w.finish()
    }

    #[test]
    fn stored_block_round_trips() {
        let payload = b"the quick brown fox jumps over the lazy dog";
        let stream = stored_stream(payload, true);
        assert_eq!(inflate_raw(&stream, 4096).unwrap(), payload.to_vec());
    }

    #[test]
    fn multiple_stored_blocks_concatenate() {
        let mut stream = stored_stream(b"abc", false);
        stream.extend_from_slice(&stored_stream(b"def", true));
        assert_eq!(inflate_raw(&stream, 4096).unwrap(), b"abcdef".to_vec());
    }

    #[test]
    fn fixed_huffman_literals_round_trip() {
        let payload: Vec<u8> = (0..=255u8).collect();
        let stream = fixed_literal_stream(&payload);
        assert_eq!(inflate_raw(&stream, 4096).unwrap(), payload);
    }

    #[test]
    fn dynamic_huffman_literals_round_trip() {
        let payload = b"dynamic huffman block, all literals, 9-bit codes";
        let stream = dynamic_literal_stream(payload);
        assert_eq!(inflate_raw(&stream, 4096).unwrap(), payload.to_vec());
    }

    #[test]
    fn fixed_huffman_back_reference() {
        // "abcabcabc"：后 6 字节用长度 6、距离 3 的回溯。
        let mut w = BitWriter::new();
        w.put(1, 1);
        w.put(1, 2);
        for b in *b"abc" {
            let (code, n) = fixed_literal_code(b);
            w.put_code(code, n);
        }
        // 长度符号 260 = 长度 6、无额外位；固定码表下 256..=279 为 7 位码。
        w.put_code(260 - 256, 7);
        // 距离符号 2 = 距离 3、无额外位（5 位码，码值 = 符号值）。
        w.put_code(2, 5);
        w.put_code(0, 7); // 块结束
        let stream = w.finish();
        assert_eq!(inflate_raw(&stream, 4096).unwrap(), b"abcabcabc".to_vec());
    }

    #[test]
    fn rejects_truncated_and_malformed_streams() {
        assert_eq!(inflate_raw(&[], 16), Err(InflateError::Truncated));
        assert_eq!(inflate_raw(&[0x07], 16), Err(InflateError::BadBlockType));
        // 存储块长度与反码不符。
        let mut bad = stored_stream(b"x", true);
        bad[3] ^= 0xff;
        assert_eq!(inflate_raw(&bad, 16), Err(InflateError::BadStoredLength));
    }

    #[test]
    fn output_limit_is_enforced() {
        let stream = stored_stream(&[0u8; 64], true);
        assert_eq!(inflate_raw(&stream, 32), Err(InflateError::TooLarge));
        assert_eq!(inflate_raw(&stream, 64).unwrap().len(), 64);
    }

    #[test]
    fn distance_beyond_history_is_rejected() {
        let mut w = BitWriter::new();
        w.put(1, 1);
        w.put(1, 2);
        // 立刻用长度 3、距离 3 的回溯，但输出还是空的。
        w.put_code(257 - 256, 7);
        w.put_code(2, 5);
        w.put_code(0, 7);
        let stream = w.finish();
        assert_eq!(inflate_raw(&stream, 64), Err(InflateError::BadDistance));
    }

    #[test]
    fn zlib_header_is_tolerated_on_fallback() {
        let body = stored_stream(b"zlib wrapped", true);
        let mut stream = vec![0x78, 0x9c];
        stream.extend_from_slice(&body);
        assert_eq!(inflate(&stream, 64).unwrap(), b"zlib wrapped".to_vec());
    }

    #[test]
    fn empty_input_and_zero_expectation_short_circuit() {
        assert!(inflate(&[], 100).unwrap().is_empty());
        assert!(inflate(b"whatever", 0).unwrap().is_empty());
    }
}
