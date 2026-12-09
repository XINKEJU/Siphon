//! 整文件完整性校验。
//!
//! 移植自 `macos/Sources/Siphon/Engines/Shared/ChecksumVerifier.swift`。
//!
//! 规范（spec）接受 `"algorithm:hex"` 或裸 hex（默认 SHA-256），
//! 与 `DownloadTask.checksum` 一致。支持：crc32、md5、sha1、sha256、sha384、sha512。
//!
//! 按 1 MiB 分块流式读取，内存占用对多 GB 文件保持平坦。

use std::fs::File;
use std::io::{self, Read};
use std::path::Path;

use md5::Md5;
use sha1::Sha1;
use sha2::{Digest, Sha256, Sha384, Sha512};

/// 流式读取的块大小。
const CHUNK: usize = 1 << 20;

/// 校验和规范错误。
#[derive(Debug, thiserror::Error, PartialEq, Eq)]
pub enum ChecksumError {
    #[error("unsupported checksum algorithm: {0}")]
    UnsupportedAlgorithm(String),
    #[error("invalid checksum hex value: {0}")]
    InvalidHex(String),
}

/// 规范化后的规范。
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ChecksumSpec {
    pub algorithm: Algorithm,
    /// 小写十六进制。
    pub expected: String,
}

/// 支持的算法。
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Algorithm {
    Crc32,
    Md5,
    Sha1,
    Sha256,
    Sha384,
    Sha512,
}

impl Algorithm {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Crc32 => "crc32",
            Self::Md5 => "md5",
            Self::Sha1 => "sha1",
            Self::Sha256 => "sha256",
            Self::Sha384 => "sha384",
            Self::Sha512 => "sha512",
        }
    }
}

impl ChecksumSpec {
    /// 把用户给的规范规范化成 `(algorithm, 小写 hex)`。
    ///
    /// 无冒号时算法默认 SHA-256；`crc-32` / `sha-1` 等带连字符的写法也接受。
    pub fn normalize(spec: &str) -> Result<Self, ChecksumError> {
        let s = spec.trim();
        let (raw_algo, expected) = match s.find(':') {
            Some(i) => (s[..i].to_lowercase(), s[i + 1..].trim()),
            None => ("sha256".to_string(), s),
        };
        let algorithm = match raw_algo.as_str() {
            "crc32" | "crc-32" => Algorithm::Crc32,
            "md5" => Algorithm::Md5,
            "sha1" | "sha-1" => Algorithm::Sha1,
            "sha256" | "sha-256" => Algorithm::Sha256,
            "sha384" | "sha-384" => Algorithm::Sha384,
            "sha512" | "sha-512" => Algorithm::Sha512,
            other => return Err(ChecksumError::UnsupportedAlgorithm(other.to_string())),
        };
        if expected.is_empty() || !expected.chars().all(|c| c.is_ascii_hexdigit()) {
            return Err(ChecksumError::InvalidHex(expected.to_string()));
        }
        Ok(Self {
            algorithm,
            expected: expected.to_lowercase(),
        })
    }

    /// 校验文件。返回 `Ok(true)` 表示匹配。
    pub fn verify(&self, path: &Path) -> io::Result<bool> {
        let actual = self.compute(path)?;
        Ok(actual == self.expected)
    }

    /// 计算文件的实际摘要（小写 hex）。
    pub fn compute(&self, path: &Path) -> io::Result<String> {
        let mut file = File::open(path)?;
        let mut buf = vec![0u8; CHUNK];

        match self.algorithm {
            Algorithm::Crc32 => {
                let mut crc = crc32fast::Hasher::new();
                loop {
                    let n = file.read(&mut buf)?;
                    if n == 0 {
                        break;
                    }
                    crc.update(&buf[..n]);
                }
                Ok(format!("{:08x}", crc.finalize()))
            }
            Algorithm::Md5 => digest_hex::<Md5>(&mut file, &mut buf),
            Algorithm::Sha1 => digest_hex::<Sha1>(&mut file, &mut buf),
            Algorithm::Sha256 => digest_hex::<Sha256>(&mut file, &mut buf),
            Algorithm::Sha384 => digest_hex::<Sha384>(&mut file, &mut buf),
            Algorithm::Sha512 => digest_hex::<Sha512>(&mut file, &mut buf),
        }
    }
}

fn digest_hex<D: Digest>(file: &mut File, buf: &mut [u8]) -> io::Result<String> {
    let mut hasher = D::new();
    loop {
        let n = file.read(buf)?;
        if n == 0 {
            break;
        }
        hasher.update(&buf[..n]);
    }
    Ok(hasher
        .finalize()
        .iter()
        .map(|b| format!("{b:02x}"))
        .collect())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Write;

    fn write_tmp(name: &str, data: &[u8]) -> tempfile::TempDir {
        let d = tempfile::tempdir().unwrap();
        let mut f = File::create(d.path().join(name)).unwrap();
        f.write_all(data).unwrap();
        d
    }

    #[test]
    fn bare_hex_defaults_to_sha256() {
        let s = ChecksumSpec::normalize("abc123").unwrap();
        assert_eq!(s.algorithm, Algorithm::Sha256);
        assert_eq!(s.expected, "abc123");
    }

    #[test]
    fn algorithm_aliases_are_accepted() {
        for (spec, want) in [
            ("crc32:00", Algorithm::Crc32),
            ("crc-32:00", Algorithm::Crc32),
            ("MD5:00", Algorithm::Md5),
            ("sha1:00", Algorithm::Sha1),
            ("sha-1:00", Algorithm::Sha1),
            ("SHA256:00", Algorithm::Sha256),
            ("sha-256:00", Algorithm::Sha256),
            ("sha384:00", Algorithm::Sha384),
            ("sha-384:00", Algorithm::Sha384),
            ("sha512:00", Algorithm::Sha512),
            ("sha-512:00", Algorithm::Sha512),
        ] {
            assert_eq!(
                ChecksumSpec::normalize(spec).unwrap().algorithm,
                want,
                "{spec}"
            );
        }
    }

    #[test]
    fn unknown_algorithm_is_rejected() {
        assert_eq!(
            ChecksumSpec::normalize("blake3:00"),
            Err(ChecksumError::UnsupportedAlgorithm("blake3".into()))
        );
    }

    #[test]
    fn invalid_hex_is_rejected() {
        for bad in ["sha256:", "sha256:zz", "sha256: 12 34", ""] {
            assert!(
                matches!(
                    ChecksumSpec::normalize(bad),
                    Err(ChecksumError::InvalidHex(_))
                ),
                "{bad:?}"
            );
        }
    }

    #[test]
    fn expected_hex_is_lowercased_and_trimmed() {
        let s = ChecksumSpec::normalize("  SHA256:  ABCDEF  ").unwrap();
        assert_eq!(s.expected, "abcdef");
    }

    #[test]
    fn known_vectors_match() {
        // "abc" 的标准测试向量。
        let d = write_tmp("abc.bin", b"abc");
        let p = d.path().join("abc.bin");

        let cases = [
            ("md5", "900150983cd24fb0d6963f7d28e17f72"),
            ("sha1", "a9993e364706816aba3e25717850c26c9cd0d89d"),
            (
                "sha256",
                "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            ),
            (
                "sha384",
                "cb00753f45a35e8bb5a03d699ac65007272c32ab0eded1631a8b605a43ff5bed\
                 8086072ba1e7cc2358baeca134c825a7",
            ),
            (
                "sha512",
                "ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a\
                 2192992a274fc1a836ba3c23a3feebbd454d4423643ce80e2a9ac94fa54ca49f",
            ),
            ("crc32", "352441c2"),
        ];
        for (algo, hex) in cases {
            let spec = ChecksumSpec::normalize(&format!("{algo}:{hex}")).unwrap();
            assert!(spec.verify(&p).unwrap(), "{algo} vector must match");
        }
    }

    #[test]
    fn mismatch_is_detected() {
        let d = write_tmp("x.bin", b"abc");
        let spec = ChecksumSpec::normalize("sha256:0000").unwrap();
        assert!(!spec.verify(&d.path().join("x.bin")).unwrap());
    }

    #[test]
    fn empty_file_hashes_correctly() {
        let d = write_tmp("empty.bin", b"");
        let p = d.path().join("empty.bin");
        assert!(
            ChecksumSpec::normalize(
                "sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"
            )
            .unwrap()
            .verify(&p)
            .unwrap()
        );
        assert!(
            ChecksumSpec::normalize("md5:d41d8cd98f00b204e9800998ecf8427e")
                .unwrap()
                .verify(&p)
                .unwrap()
        );
    }

    #[test]
    fn streaming_covers_files_larger_than_one_chunk() {
        // 3 MiB + 7 字节，跨过 CHUNK 边界。
        let data: Vec<u8> = (0..(3 * (1 << 20) + 7)).map(|i| (i % 251) as u8).collect();
        let d = write_tmp("big.bin", &data);
        let p = d.path().join("big.bin");

        let sha = ChecksumSpec::normalize("sha256:00").unwrap();
        let whole = sha.compute(&p).unwrap();

        // 与一次性计算的结果一致 → 流式没有漏读。
        let mut h = Sha256::new();
        h.update(&data);
        let oneshot: String = h.finalize().iter().map(|b| format!("{b:02x}")).collect();
        assert_eq!(whole, oneshot);
    }

    #[test]
    fn missing_file_is_an_io_error() {
        let spec = ChecksumSpec::normalize("sha256:00").unwrap();
        assert!(spec.verify(Path::new("/nonexistent/nope.bin")).is_err());
    }
}
