//! eD2K（eMule）文件哈希、哈希格式与大小格式化。
//!
//! 移植自 `macos/Sources/Siphon/Engines/ED2K/ED2KHash.swift`。文件按
//! 9,728,000 字节（9500 KiB）分块，每块取 MD4；块数大于 1 时，把各块摘要按顺序
//! 拼接后再取一次 MD4，得到最终 16 字节 eD2K 哈希。只有一个块时，文件哈希就是
//! 该块的 MD4。
//!
//! 边界行为与 Swift 版（以及 aMule/libed2k）一致：文件大小恰好是块大小的整数倍时，
//! **不**追加一个空块的摘要；空文件返回空输入的 MD4。
//!
//! 大小格式化 [`format_size`] 对应 Swift `Views/ContentView+Formatters.swift` 的
//! `formatBytes`（二进制 1024 进制）；Rust 版不依赖 `ByteCountFormatter`，因此输出
//! 与系统语言无关。

use std::fs::File;
use std::io::{self, Read};
use std::path::Path;

use crate::error::Ed2kError;
use crate::md4;

/// eD2K 分块大小：9,728,000 字节（9500 KiB）。
pub const CHUNK_SIZE: usize = 9_728_000;

/// 计算内存中数据的 eD2K 文件哈希。
pub fn hash(data: &[u8]) -> [u8; 16] {
    if data.len() <= CHUNK_SIZE {
        return md4::digest(data);
    }
    let mut digests = Vec::with_capacity(data.len().div_ceil(CHUNK_SIZE) * 16);
    for chunk in data.chunks(CHUNK_SIZE) {
        digests.extend_from_slice(&md4::digest(chunk));
    }
    md4::digest(&digests)
}

/// 流式计算 eD2K 文件哈希，不把整个文件读进内存。
pub fn hash_reader<R: Read>(reader: &mut R) -> io::Result<[u8; 16]> {
    let mut buffer = vec![0u8; CHUNK_SIZE];
    let mut digests = Vec::new();
    loop {
        let read = read_chunk(reader, &mut buffer)?;
        if read == 0 {
            break;
        }
        digests.extend_from_slice(&md4::digest(&buffer[..read]));
        if read < CHUNK_SIZE {
            break;
        }
    }
    if digests.is_empty() {
        return Ok(md4::digest(&[]));
    }
    if digests.len() == 16 {
        let mut single = [0u8; 16];
        single.copy_from_slice(&digests);
        return Ok(single);
    }
    Ok(md4::digest(&digests))
}

/// 计算本地文件的 eD2K 哈希。
pub fn hash_file(path: &Path) -> io::Result<[u8; 16]> {
    let mut file = File::open(path)?;
    hash_reader(&mut file)
}

/// 把摘要格式化为小写十六进制字符串（32 个字符）。
pub fn hex(digest: &[u8]) -> String {
    let mut out = String::with_capacity(digest.len() * 2);
    for byte in digest {
        out.push_str(&format!("{byte:02x}"));
    }
    out
}

/// 把 32 位十六进制字符串解析为 16 字节哈希，大小写均可。
pub fn from_hex(value: &str) -> Result<[u8; 16], Ed2kError> {
    let bytes = value.as_bytes();
    if bytes.len() != 32 || !bytes.iter().all(u8::is_ascii_hexdigit) {
        return Err(Ed2kError::InvalidHash(value.to_string()));
    }
    let mut out = [0u8; 16];
    for (index, chunk) in bytes.as_chunks::<2>().0.iter().enumerate() {
        let high = hex_value(chunk[0]).expect("已校验的十六进制字符");
        let low = hex_value(chunk[1]).expect("已校验的十六进制字符");
        out[index] = high * 16 + low;
    }
    Ok(out)
}

/// 校验本地文件是否与链接里的 eD2K 哈希一致（比较不区分大小写）。
pub fn verify_file(path: &Path, expected_hex: &str) -> io::Result<bool> {
    let actual = hash_file(path)?;
    Ok(hex(&actual).eq_ignore_ascii_case(expected_hex))
}

/// 把字节数格式化为 `1.5 MB` 这类可读字符串（1024 进制，保留一位小数）。
pub fn format_size(bytes: u64) -> String {
    const UNITS: [&str; 5] = ["B", "KB", "MB", "GB", "TB"];
    if bytes < 1024 {
        return format!("{bytes} B");
    }
    let mut value = bytes as f64;
    let mut unit = 0;
    while value >= 1024.0 && unit < UNITS.len() - 1 {
        value /= 1024.0;
        unit += 1;
    }
    format!("{value:.1} {}", UNITS[unit])
}

fn read_chunk<R: Read>(reader: &mut R, buffer: &mut [u8]) -> io::Result<usize> {
    let mut total = 0;
    while total < buffer.len() {
        match reader.read(&mut buffer[total..]) {
            Ok(0) => break,
            Ok(read) => total += read,
            Err(error) if error.kind() == io::ErrorKind::Interrupted => continue,
            Err(error) => return Err(error),
        }
    }
    Ok(total)
}

fn hex_value(byte: u8) -> Option<u8> {
    match byte {
        b'0'..=b'9' => Some(byte - b'0'),
        b'a'..=b'f' => Some(byte - b'a' + 10),
        b'A'..=b'F' => Some(byte - b'A' + 10),
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use std::io::Cursor;

    use super::{
        CHUNK_SIZE, format_size, from_hex, hash, hash_file, hash_reader, hex, verify_file,
    };
    use crate::md4;

    fn expected_multichunk(data: &[u8]) -> [u8; 16] {
        let mut digests = Vec::new();
        for chunk in data.chunks(CHUNK_SIZE) {
            digests.extend_from_slice(&md4::digest(chunk));
        }
        md4::digest(&digests)
    }

    #[test]
    fn small_file_hash_is_plain_md4() {
        assert_eq!(hash(b"abc"), md4::digest(b"abc"));
        assert_eq!(
            hex(&hash(b"")),
            "31d6cfe0d16ae931b73c59d7e0c089c0",
            "空文件 = 空输入的 MD4"
        );
    }

    #[test]
    fn exact_single_chunk_is_its_md4_not_rehash() {
        let data = vec![0x41u8; CHUNK_SIZE];
        assert_eq!(hash(&data), md4::digest(&data));
        assert_ne!(hash(&data), md4::digest(&md4::digest(&data)));
    }

    #[test]
    fn multiple_chunks_are_rehashed() {
        let mut data = vec![0x5au8; CHUNK_SIZE];
        data.resize(CHUNK_SIZE + 1234, 0xa5u8);
        let expected = expected_multichunk(&data);
        assert_eq!(hash(&data), expected);
    }

    #[test]
    fn exact_multiple_of_chunk_does_not_append_empty_chunk() {
        let mut data = vec![0x11u8; CHUNK_SIZE];
        data.resize(CHUNK_SIZE * 2, 0x22u8);
        let expected = md4::digest(
            &[
                md4::digest(&data[..CHUNK_SIZE]),
                md4::digest(&data[CHUNK_SIZE..]),
            ]
            .concat(),
        );
        assert_eq!(hash(&data), expected);
        assert_eq!(hex(&hash(&data)).len(), 32);
    }

    #[test]
    fn streaming_reader_matches_in_memory() {
        let mut data = vec![0x7eu8; CHUNK_SIZE];
        data.resize(CHUNK_SIZE + 99, 0x01u8);
        let mut cursor = Cursor::new(&data);
        assert_eq!(hash_reader(&mut cursor).unwrap(), hash(&data));
    }

    #[test]
    fn streaming_file_hash_matches_in_memory() {
        let mut data = vec![0x33u8; CHUNK_SIZE];
        data.resize(CHUNK_SIZE + 4, 0x44u8);
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("blob.bin");
        std::fs::write(&path, &data).unwrap();
        assert_eq!(hash_file(&path).unwrap(), hash(&data));
    }

    #[test]
    fn verify_matches_case_insensitively() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("small.bin");
        std::fs::write(&path, b"abc").unwrap();
        let upper = hex(&hash(b"abc")).to_ascii_uppercase();
        assert!(verify_file(&path, &upper).unwrap());
        assert!(!verify_file(&path, "00000000000000000000000000000000").unwrap());
    }

    #[test]
    fn from_hex_accepts_both_cases_and_rejects_bad_input() {
        let expected = [
            0xab, 0xcd, 0xef, 0x01, 0x23, 0x45, 0x67, 0x89, 0xab, 0xcd, 0xef, 0x01, 0x23, 0x45,
            0x67, 0x89,
        ];
        assert_eq!(
            from_hex("ABCDEF0123456789ABCDEF0123456789").unwrap(),
            expected
        );
        assert_eq!(
            from_hex("abcdef0123456789abcdef0123456789").unwrap(),
            expected
        );
        assert!(from_hex("abc").is_err(), "长度不足必须拒绝");
        assert!(
            from_hex("abcdef0123456789abcdef01234567zz").is_err(),
            "非十六进制字符必须拒绝"
        );
    }

    #[test]
    fn format_size_uses_binary_units() {
        assert_eq!(format_size(0), "0 B");
        assert_eq!(format_size(1023), "1023 B");
        assert_eq!(format_size(1024), "1.0 KB");
        assert_eq!(format_size(1536), "1.5 KB");
        assert_eq!(format_size(1_048_576), "1.0 MB");
        assert_eq!(format_size(1_500_000), "1.4 MB");
        assert_eq!(format_size(1_099_511_627_776), "1.0 TB");
    }
}
