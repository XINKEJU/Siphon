//! Metalink `<pieces>` 逐块校验与定向修复（aria2 ChunkChecksum 模型）。
//!
//! 移植自 `macos/Sources/Siphon/Engines/NativeHTTP/HTTPDownloadEngine+CoreFlow.swift`
//! 的 `badPieceRanges` / `repairRanges`，对齐 `engine-http` 的完成流程：
//! 整文件下载完成后、整文件 checksum 之前，先按 `pieceLength` 逐块比对 SHA-1，
//! 只把坏块对应的字节区间重新 Range 下载，而不是为了 1 MiB 的坏块重下 4 GB。
//!
//! 与 Swift 版一致：
//! - 逐块哈希固定 SHA-1（Metalink `<pieces type="sha-1">` 的唯一合法类型）；
//! - 超出 EOF 的块忽略（大小未知时不误判为坏块）；
//! - 坏块范围按相邻/重叠合并，避免为连续坏块发一堆细小 Range 请求；
//! - 修复轮次上限 [`MAX_REPAIR_ROUNDS`] = 2。

use std::fs::File;
use std::io::{self, Read, Seek, SeekFrom};

use sha1::{Digest, Sha1};

/// 修复轮次上限，与 Swift `HTTPDownloadEngine.maxPieceRepairRounds` 一致。
pub const MAX_REPAIR_ROUNDS: u32 = 2;

/// 一个需要重下的半开区间 `[start, end)`。
pub type ByteRange = std::ops::Range<i64>;

/// 逐块校验文件，返回坏块的字节范围（全部正常时为空）。
///
/// 规则与 Swift `badPieceRanges` 一致：
/// - 文件不存在或为空 → 返回空（由整文件 checksum / 完成尺寸守卫报错）；
/// - 哈希数量多于实际块数时，超出 EOF 的块忽略（大小未知场景）；
/// - 大小写不敏感（Metalink 解析已转小写，这里仍容忍大写 hex）。
pub fn bad_piece_ranges(
    path: &std::path::Path,
    piece_length: i64,
    hashes: &[String],
) -> io::Result<Vec<ByteRange>> {
    if piece_length <= 0 || hashes.is_empty() {
        return Ok(Vec::new());
    }
    let size = match std::fs::metadata(path) {
        Ok(m) => m.len() as i64,
        Err(e) if e.kind() == io::ErrorKind::NotFound => return Ok(Vec::new()),
        Err(e) => return Err(e),
    };
    if size <= 0 {
        return Ok(Vec::new());
    }

    let mut file = File::open(path)?;
    let mut buf = vec![0u8; piece_length as usize];
    let mut bad: Vec<ByteRange> = Vec::new();
    for (i, hex) in hashes.iter().enumerate() {
        let start = (i as i64).saturating_mul(piece_length);
        if start >= size {
            break;
        }
        let want = (piece_length).min(size - start);
        file.seek(SeekFrom::Start(start as u64))?;
        let mut filled = 0usize;
        while filled < want as usize {
            let n = file.read(&mut buf[filled..want as usize])?;
            if n == 0 {
                break;
            }
            filled += n;
        }
        let digest = Sha1::digest(&buf[..filled]);
        let actual = hex_encode(&digest);
        if !actual.eq_ignore_ascii_case(hex) {
            bad.push(start..(start + want));
        }
    }
    Ok(merge_ranges(bad))
}

fn hex_encode(bytes: &[u8]) -> String {
    const HEX: &[u8; 16] = b"0123456789abcdef";
    let mut s = String::with_capacity(bytes.len() * 2);
    for &b in bytes {
        s.push(HEX[(b >> 4) as usize] as char);
        s.push(HEX[(b & 0x0f) as usize] as char);
    }
    s
}

/// 合并相邻/重叠的坏块区间，减少 Range 请求数。
fn merge_ranges(mut ranges: Vec<ByteRange>) -> Vec<ByteRange> {
    ranges.sort_by_key(|r| r.start);
    let mut out: Vec<ByteRange> = Vec::with_capacity(ranges.len());
    for r in ranges {
        if let Some(last) = out.last_mut()
            && r.start <= last.end
        {
            last.end = last.end.max(r.end);
        } else {
            out.push(r);
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Write;

    fn sha1(data: &[u8]) -> String {
        hex_encode(&Sha1::digest(data))
    }

    #[test]
    fn hex_encoding() {
        assert_eq!(hex_encode(&[]), "");
        assert_eq!(hex_encode(&[0x00, 0x0f, 0xff]), "000fff");
    }

    #[test]
    fn merges_adjacent_and_overlapping() {
        let merged = merge_ranges(vec![0..3, 3..6, 10..20, 15..25]);
        assert_eq!(merged, vec![0..6, 10..25]);
    }

    #[test]
    fn detects_bad_pieces_only() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("f.bin");
        let mut f = File::create(&path).unwrap();
        f.write_all(b"AAAABBBBCCCC").unwrap();
        drop(f);

        let hashes = vec![sha1(b"AAAA"), sha1(b"BBBB"), sha1(b"CCCC")];
        assert!(bad_piece_ranges(&path, 4, &hashes).unwrap().is_empty());

        let mut bad_hashes = hashes.clone();
        bad_hashes[1] = sha1(b"XXXX");
        assert_eq!(bad_piece_ranges(&path, 4, &bad_hashes).unwrap(), vec![4..8]);
    }

    #[test]
    fn ignores_pieces_beyond_eof_and_handles_tail() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("f.bin");
        let mut f = File::create(&path).unwrap();
        f.write_all(b"ABCDE").unwrap();
        drop(f);

        // 第二块只有 1 字节（尾块），第三块超出 EOF。
        let hashes = vec![sha1(b"ABCD"), sha1(b"E"), sha1(b"ignored")];
        assert!(bad_piece_ranges(&path, 4, &hashes).unwrap().is_empty());

        let mut bad = hashes.clone();
        bad[1] = sha1(b"X");
        assert_eq!(bad_piece_ranges(&path, 4, &bad).unwrap(), vec![4..5]);
    }

    #[test]
    fn short_inputs_are_noops() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("f.bin");
        std::fs::write(&path, b"abc").unwrap();
        assert!(
            bad_piece_ranges(&path, 0, &[sha1(b"abc")])
                .unwrap()
                .is_empty()
        );
        assert!(bad_piece_ranges(&path, 3, &[]).unwrap().is_empty());
        assert!(
            bad_piece_ranges(&dir.path().join("missing"), 3, &[sha1(b"abc")])
                .unwrap()
                .is_empty()
        );
    }
}
