//! 纯 Rust MD4（RFC 1320）。
//!
//! 移植自 `macos/Sources/Siphon/Engines/ED2K/MD4.swift`。`CryptoKit` 没有 MD4，
//! 而 eD2K / eMule 的文件哈希完全由 MD4 定义，因此这里自带实现，并用 RFC 1320
//! 官方测试向量（空串、`abc`、80 字符数字串、1,000,000 个 `a`）锁定行为。
//!
//! 只提供一次性摘要 [`digest`]：eD2K 分块哈希每块最多 9,728,000 字节，
//! [`crate::hash`] 按块读取后直接调用即可；Swift 版同样每块一次性计算。

const SHIFT_1: [u32; 4] = [3, 7, 11, 19];
const SHIFT_2: [u32; 4] = [3, 5, 9, 13];
const SHIFT_3: [u32; 4] = [3, 9, 11, 15];
const ROUND_2_INDEX: [usize; 16] = [0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15];
const ROUND_3_INDEX: [usize; 16] = [0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15];

/// 计算 16 字节 MD4 摘要。
pub fn digest(data: &[u8]) -> [u8; 16] {
    // 填充：0x80，随后补零到长度 ≡ 56 (mod 64)，最后追加 64 位小端比特长度。
    let mut message = Vec::with_capacity(data.len() + 72);
    message.extend_from_slice(data);
    let bit_length = (data.len() as u64).wrapping_mul(8);
    message.push(0x80);
    while message.len() % 64 != 56 {
        message.push(0);
    }
    message.extend_from_slice(&bit_length.to_le_bytes());

    let mut state: [u32; 4] = [0x6745_2301, 0xefcd_ab89, 0x98ba_dcfe, 0x1032_5476];
    for block in message.as_chunks::<64>().0 {
        let mut x = [0u32; 16];
        for (word, bytes) in x.iter_mut().zip(block.as_chunks::<4>().0) {
            *word = u32::from_le_bytes(*bytes);
        }

        let [mut a, mut b, mut c, mut d] = state;

        // 第 1 轮：F(X,Y,Z) = (X & Y) | (~X & Z)
        for (k, &xk) in x.iter().enumerate() {
            let f = (b & c) | (!b & d);
            a = a
                .wrapping_add(f)
                .wrapping_add(xk)
                .rotate_left(SHIFT_1[k % 4]);
            (a, b, c, d) = (d, a, b, c);
        }
        // 第 2 轮：G(X,Y,Z) = (X&Y)|(X&Z)|(Y&Z)，常量 0x5A827999
        for (k, &index) in ROUND_2_INDEX.iter().enumerate() {
            let g = (b & c) | (b & d) | (c & d);
            a = a
                .wrapping_add(g)
                .wrapping_add(x[index])
                .wrapping_add(0x5a82_7999)
                .rotate_left(SHIFT_2[k % 4]);
            (a, b, c, d) = (d, a, b, c);
        }
        // 第 3 轮：H(X,Y,Z) = X ^ Y ^ Z，常量 0x6ED9EBA1
        for (k, &index) in ROUND_3_INDEX.iter().enumerate() {
            let h = b ^ c ^ d;
            a = a
                .wrapping_add(h)
                .wrapping_add(x[index])
                .wrapping_add(0x6ed9_eba1)
                .rotate_left(SHIFT_3[k % 4]);
            (a, b, c, d) = (d, a, b, c);
        }

        state[0] = state[0].wrapping_add(a);
        state[1] = state[1].wrapping_add(b);
        state[2] = state[2].wrapping_add(c);
        state[3] = state[3].wrapping_add(d);
    }

    let mut out = [0u8; 16];
    for (chunk, word) in out.as_chunks_mut::<4>().0.iter_mut().zip(state) {
        chunk.copy_from_slice(&word.to_le_bytes());
    }
    out
}

#[cfg(test)]
mod tests {
    use super::digest;

    fn hex(bytes: [u8; 16]) -> String {
        let mut out = String::with_capacity(32);
        for byte in bytes {
            out.push_str(&format!("{byte:02x}"));
        }
        out
    }

    /// RFC 1320 附录 A.5 的官方向量。
    #[test]
    fn rfc1320_vectors() {
        let cases: [(&[u8], &str); 7] = [
            (b"", "31d6cfe0d16ae931b73c59d7e0c089c0"),
            (b"a", "bde52cb31de33e46245e05fbdbd6fb24"),
            (b"abc", "a448017aaf21d8525fc10ae87aa6729d"),
            (b"message digest", "d9130a8164549fe818874806e1c7014b"),
            (
                b"abcdefghijklmnopqrstuvwxyz",
                "d79e1c308aa5bbcdeea8ed63df412da9",
            ),
            (
                b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789",
                "043f8582f241db351ce627e153e7f0e4",
            ),
            (
                b"12345678901234567890123456789012345678901234567890123456789012345678901234567890",
                "e33b4ddc9c38f2199c3e7b164fcc0536",
            ),
        ];
        for (input, expected) in cases {
            assert_eq!(hex(digest(input)), expected, "输入 {input:?}");
        }
    }

    /// 多块消息（1,000,000 字节）覆盖 64 字节分组循环。
    #[test]
    fn million_a_bytes() {
        let data = vec![b'a'; 1_000_000];
        assert_eq!(hex(digest(&data)), "bbce80cc6bb65e5c6745e30d4eeca9a4");
    }
}
