//! AES-128 分组密码与 CBC 模式（PKCS#7 填充）。
//!
//! 手写而非引入 `aes` / `cbc` crate：本项目只用得到 AES-128-CBC 这一种形态
//! （Click'n'Load 2 的 payload 解密），而 `aes` crate 会拖进 AES-NI 的多套后端与
//! 泛型块密码抽象。这里约 150 行，代价是**必须**用官方向量自证 —— 见本文件末尾的
//! FIPS-197 附录 C.1 与 NIST SP 800-38A F.2 交叉测试。
//!
//! # 与 CommonCrypto 的对应
//!
//! Swift 版用 `CCCrypt(kCCAlgorithmAES, kCCOptionPKCS7Padding, …)`。
//! 本实现与其一致的部分：
//!
//! - 仅支持 128 位密钥（`kCCKeySizeAES128`），其余长度返回 [`CryptoError::BadKey`]；
//! - CBC 的 IV 由调用方给出，**不**从密钥派生；
//! - 填充为 PKCS#7：明文长度恰为 16 的倍数时会追加整整一个填充块；
//! - 密文长度不是 16 的倍数时判为失败（`CCCrypt` 返回 `kCCParamError`）。
//!
//! 差异：CommonCrypto 解密后不校验填充字节内容是否自洽（只要长度合法即剥掉末尾
//! `n` 个字节）。这里做**严格**校验 —— 密文被截断或篡改时，严格校验能更早失败，
//! 而 CnL payload 来自浏览器页面，本就不该信任。

/// AES 块长（字节）。
pub const BLOCK: usize = 16;
/// AES-128 的轮数。
pub const ROUNDS: usize = 10;
/// 密钥长度（字节）。
pub const KEY_LEN: usize = 16;

#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
pub enum CryptoError {
    #[error("CnL 密钥长度不正确")]
    BadKey,
    #[error("密文长度不是分组长度（16 字节）的整数倍")]
    BadLength,
    #[error("PKCS#7 填充无效")]
    BadPadding,
}

// ---------------------------------------------------------------- GF(2^8)

const fn xtime(b: u8) -> u8 {
    if b & 0x80 != 0 { (b << 1) ^ 0x1b } else { b << 1 }
}

/// GF(2^8) 上的乘法（本原多项式 0x11B）。
const fn gmul(a: u8, b: u8) -> u8 {
    let mut a = a;
    let mut b = b;
    let mut p = 0u8;
    let mut i = 0;
    while i < 8 {
        if b & 1 != 0 {
            p ^= a;
        }
        a = xtime(a);
        b >>= 1;
        i += 1;
    }
    p
}

/// 乘法逆元（0 没有逆元，返回 0）。
const fn gf_inv(x: u8) -> u8 {
    if x == 0 {
        return 0;
    }
    let mut y = 1u8;
    loop {
        if gmul(x, y) == 1 {
            return y;
        }
        y = y.wrapping_add(1);
        if y == 0 {
            return 0;
        }
    }
}

const fn sbox_byte(x: u8) -> u8 {
    let b = gf_inv(x);
    b ^ b.rotate_left(1) ^ b.rotate_left(2) ^ b.rotate_left(3) ^ b.rotate_left(4) ^ 0x63
}

/// 编译期生成的 S 盒（256 字节，零运行时开销）。
const SBOX: [u8; 256] = {
    let mut t = [0u8; 256];
    let mut i = 0usize;
    while i < 256 {
        t[i] = sbox_byte(i as u8);
        i += 1;
    }
    t
};

const INV_SBOX: [u8; 256] = {
    let mut t = [0u8; 256];
    let mut i = 0usize;
    while i < 256 {
        t[SBOX[i] as usize] = i as u8;
        i += 1;
    }
    t
};

const RCON: [u8; 11] = [
    0x00, 0x01, 0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80, 0x1b, 0x36,
];

// ---------------------------------------------------------------- 密钥编排

/// AES-128 的轮密钥组（11 × 16 字节）。
#[derive(Debug, Clone)]
pub struct Aes128 {
    round_keys: [[u8; BLOCK]; ROUNDS + 1],
}

impl Aes128 {
    /// 由 16 字节密钥展开轮密钥。
    pub fn new(key: &[u8; KEY_LEN]) -> Self {
        // w[i] 是 4 字节的「字」，共 44 个。
        let mut w = [[0u8; 4]; 44];
        for i in 0..4 {
            w[i] = [key[4 * i], key[4 * i + 1], key[4 * i + 2], key[4 * i + 3]];
        }
        for i in 4..44 {
            let mut temp = w[i - 1];
            if i % 4 == 0 {
                temp = [temp[1], temp[2], temp[3], temp[0]];
                for b in temp.iter_mut() {
                    *b = SBOX[*b as usize];
                }
                temp[0] ^= RCON[i / 4];
            }
            for j in 0..4 {
                w[i][j] = w[i - 4][j] ^ temp[j];
            }
        }
        // 状态矩阵按列主序排列：state[r + 4c] 对应 w[4*round + c][r]。
        let mut round_keys = [[0u8; BLOCK]; ROUNDS + 1];
        for (round, rk) in round_keys.iter_mut().enumerate() {
            for c in 0..4 {
                for r in 0..4 {
                    rk[r + 4 * c] = w[4 * round + c][r];
                }
            }
        }
        Self { round_keys }
    }

    /// 加密一个分组。
    pub fn encrypt_block(&self, block: &mut [u8; BLOCK]) {
        add_round_key(block, &self.round_keys[0]);
        for round in 1..ROUNDS {
            sub_bytes(block);
            shift_rows(block);
            mix_columns(block);
            add_round_key(block, &self.round_keys[round]);
        }
        sub_bytes(block);
        shift_rows(block);
        add_round_key(block, &self.round_keys[ROUNDS]);
    }

    /// 解密一个分组。
    pub fn decrypt_block(&self, block: &mut [u8; BLOCK]) {
        add_round_key(block, &self.round_keys[ROUNDS]);
        for round in (1..ROUNDS).rev() {
            inv_shift_rows(block);
            inv_sub_bytes(block);
            add_round_key(block, &self.round_keys[round]);
            inv_mix_columns(block);
        }
        inv_shift_rows(block);
        inv_sub_bytes(block);
        add_round_key(block, &self.round_keys[0]);
    }
}

fn add_round_key(state: &mut [u8; BLOCK], rk: &[u8; BLOCK]) {
    for (s, k) in state.iter_mut().zip(rk.iter()) {
        *s ^= *k;
    }
}

fn sub_bytes(state: &mut [u8; BLOCK]) {
    for b in state.iter_mut() {
        *b = SBOX[*b as usize];
    }
}

fn inv_sub_bytes(state: &mut [u8; BLOCK]) {
    for b in state.iter_mut() {
        *b = INV_SBOX[*b as usize];
    }
}

fn shift_rows(state: &mut [u8; BLOCK]) {
    let t = *state;
    for r in 1..4 {
        for c in 0..4 {
            state[r + 4 * c] = t[r + 4 * ((c + r) % 4)];
        }
    }
}

fn inv_shift_rows(state: &mut [u8; BLOCK]) {
    let t = *state;
    for r in 1..4 {
        for c in 0..4 {
            state[r + 4 * ((c + r) % 4)] = t[r + 4 * c];
        }
    }
}

fn mix_columns(state: &mut [u8; BLOCK]) {
    for c in 0..4 {
        let b = [
            state[4 * c],
            state[4 * c + 1],
            state[4 * c + 2],
            state[4 * c + 3],
        ];
        state[4 * c] = gmul(2, b[0]) ^ gmul(3, b[1]) ^ b[2] ^ b[3];
        state[4 * c + 1] = b[0] ^ gmul(2, b[1]) ^ gmul(3, b[2]) ^ b[3];
        state[4 * c + 2] = b[0] ^ b[1] ^ gmul(2, b[2]) ^ gmul(3, b[3]);
        state[4 * c + 3] = gmul(3, b[0]) ^ b[1] ^ b[2] ^ gmul(2, b[3]);
    }
}

fn inv_mix_columns(state: &mut [u8; BLOCK]) {
    for c in 0..4 {
        let b = [
            state[4 * c],
            state[4 * c + 1],
            state[4 * c + 2],
            state[4 * c + 3],
        ];
        state[4 * c] = gmul(14, b[0]) ^ gmul(11, b[1]) ^ gmul(13, b[2]) ^ gmul(9, b[3]);
        state[4 * c + 1] = gmul(9, b[0]) ^ gmul(14, b[1]) ^ gmul(11, b[2]) ^ gmul(13, b[3]);
        state[4 * c + 2] = gmul(13, b[0]) ^ gmul(9, b[1]) ^ gmul(14, b[2]) ^ gmul(11, b[3]);
        state[4 * c + 3] = gmul(11, b[0]) ^ gmul(13, b[1]) ^ gmul(9, b[2]) ^ gmul(14, b[3]);
    }
}

// ---------------------------------------------------------------- PKCS#7

fn pkcs7_pad(plaintext: &[u8]) -> Vec<u8> {
    let pad = BLOCK - plaintext.len() % BLOCK;
    let mut out = Vec::with_capacity(plaintext.len() + pad);
    out.extend_from_slice(plaintext);
    out.extend(std::iter::repeat_n(pad as u8, pad));
    out
}

fn pkcs7_unpad(data: &[u8]) -> Option<&[u8]> {
    let &last = data.last()?;
    let pad = last as usize;
    if pad == 0 || pad > BLOCK || pad > data.len() {
        return None;
    }
    if !data[data.len() - pad..].iter().all(|&b| b == last) {
        return None;
    }
    Some(&data[..data.len() - pad])
}

// ---------------------------------------------------------------- CBC

/// AES-128-CBC 加密（PKCS#7）。返回密文，**不含** IV。
pub fn cbc_encrypt(
    key: &[u8; KEY_LEN],
    iv: &[u8; BLOCK],
    plaintext: &[u8],
) -> Vec<u8> {
    let cipher = Aes128::new(key);
    let padded = pkcs7_pad(plaintext);
    let mut out = Vec::with_capacity(padded.len());
    let mut prev = *iv;
    for chunk in padded.chunks(BLOCK) {
        let mut block = [0u8; BLOCK];
        for (i, b) in chunk.iter().enumerate() {
            block[i] = b ^ prev[i];
        }
        cipher.encrypt_block(&mut block);
        out.extend_from_slice(&block);
        prev = block;
    }
    out
}

/// AES-128-CBC 解密（严格 PKCS#7 校验）。
pub fn cbc_decrypt(
    key: &[u8; KEY_LEN],
    iv: &[u8; BLOCK],
    ciphertext: &[u8],
) -> Result<Vec<u8>, CryptoError> {
    if ciphertext.is_empty() || !ciphertext.len().is_multiple_of(BLOCK) {
        return Err(CryptoError::BadLength);
    }
    let cipher = Aes128::new(key);
    let mut raw = Vec::with_capacity(ciphertext.len());
    let mut prev = *iv;
    for chunk in ciphertext.chunks(BLOCK) {
        let mut block = [0u8; BLOCK];
        block.copy_from_slice(chunk);
        let saved = block;
        cipher.decrypt_block(&mut block);
        for (i, b) in block.iter_mut().enumerate() {
            *b ^= prev[i];
        }
        raw.extend_from_slice(&block);
        prev = saved;
    }
    pkcs7_unpad(&raw)
        .map(<[u8]>::to_vec)
        .ok_or(CryptoError::BadPadding)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn hex(s: &str) -> Vec<u8> {
        let clean: String = s.chars().filter(|c| !c.is_whitespace()).collect();
        (0..clean.len() / 2)
            .map(|i| u8::from_str_radix(&clean[2 * i..2 * i + 2], 16).unwrap())
            .collect()
    }

    fn hex16(s: &str) -> [u8; 16] {
        let v = hex(s);
        let mut out = [0u8; 16];
        out.copy_from_slice(&v);
        out
    }

    #[test]
    fn sbox_is_the_published_table() {
        // FIPS-197 图 7 的前两行与末行。
        assert_eq!(SBOX[0x00], 0x63);
        assert_eq!(SBOX[0x01], 0x7c);
        assert_eq!(SBOX[0x10], 0xca);
        assert_eq!(SBOX[0x53], 0xed);
        assert_eq!(SBOX[0xff], 0x16);
        // S 盒是置换。
        let mut seen = [false; 256];
        for &b in SBOX.iter() {
            assert!(!seen[b as usize], "S 盒有重复项");
            seen[b as usize] = true;
        }
    }

    #[test]
    fn fips197_appendix_c1_single_block() {
        let key = hex16("000102030405060708090a0b0c0d0e0f");
        let mut block = hex16("00112233445566778899aabbccddeeff");
        let cipher = Aes128::new(&key);
        cipher.encrypt_block(&mut block);
        assert_eq!(block, hex16("69c4e0d86a7b0430d8cdb78070b4c55a"));
        cipher.decrypt_block(&mut block);
        assert_eq!(block, hex16("00112233445566778899aabbccddeeff"));
    }

    #[test]
    fn fips197_appendix_b_single_block() {
        let key = hex16("2b7e151628aed2a6abf7158809cf4f3c");
        let mut block = hex16("3243f6a8885a308d313198a2e0370734");
        let cipher = Aes128::new(&key);
        cipher.encrypt_block(&mut block);
        assert_eq!(block, hex16("3925841d02dc09fbdc118597196a0b32"));
    }

    #[test]
    fn sp800_38a_f21_cbc_aes128_encrypt() {
        let key = hex16("2b7e151628aed2a6abf7158809cf4f3c");
        let iv = hex16("000102030405060708090a0b0c0d0e0f");
        let plaintext = hex(
            "6bc1bee22e409f96e93d7e117393172a\
             ae2d8a571e03ac9c9eb76fac45af8e51\
             30c81c46a35ce411e5fbc1191a0a52ef\
             f69f2445df4f9b17ad2b417be66c3710",
        );
        // 向量针对**无填充**的 4 个分组，因此逐块比对而不是走 PKCS#7。
        let cipher = Aes128::new(&key);
        let mut prev = iv;
        let mut out = Vec::new();
        for chunk in plaintext.chunks(16) {
            let mut block = [0u8; 16];
            for (i, b) in chunk.iter().enumerate() {
                block[i] = b ^ prev[i];
            }
            cipher.encrypt_block(&mut block);
            out.extend_from_slice(&block);
            prev = block;
        }
        assert_eq!(
            out,
            hex(
                "7649abac8119b246cee98e9b12e9197d\
                 5086cb9b507219ee95db113a917678b2\
                 73bed6b8e3c1743b7116e69e22229516\
                 3ff1caa1681fac09120eca307586e1a7"
            )
        );
    }

    #[test]
    fn sp800_38a_f22_cbc_aes128_decrypt() {
        let key = hex16("2b7e151628aed2a6abf7158809cf4f3c");
        let iv = hex16("000102030405060708090a0b0c0d0e0f");
        let ciphertext = hex(
            "7649abac8119b246cee98e9b12e9197d\
             5086cb9b507219ee95db113a917678b2\
             73bed6b8e3c1743b7116e69e22229516\
             3ff1caa1681fac09120eca307586e1a7",
        );
        let cipher = Aes128::new(&key);
        let mut prev = iv;
        let mut out = Vec::new();
        for chunk in ciphertext.chunks(16) {
            let mut block = [0u8; 16];
            block.copy_from_slice(chunk);
            let saved = block;
            cipher.decrypt_block(&mut block);
            for (i, b) in block.iter_mut().enumerate() {
                *b ^= prev[i];
            }
            out.extend_from_slice(&block);
            prev = saved;
        }
        assert_eq!(
            out,
            hex(
                "6bc1bee22e409f96e93d7e117393172a\
                 ae2d8a571e03ac9c9eb76fac45af8e51\
                 30c81c46a35ce411e5fbc1191a0a52ef\
                 f69f2445df4f9b17ad2b417be66c3710"
            )
        );
    }

    #[test]
    fn pkcs7_always_adds_a_block_when_aligned() {
        let key = hex16("000102030405060708090a0b0c0d0e0f");
        let iv = hex16("000102030405060708090a0b0c0d0e0f");
        let pt = [7u8; 16];
        let ct = cbc_encrypt(&key, &iv, &pt);
        assert_eq!(ct.len(), 32, "恰好一个分组时也要追加整块填充");
        assert_eq!(cbc_decrypt(&key, &iv, &ct).unwrap(), pt.to_vec());

        let empty = cbc_encrypt(&key, &iv, &[]);
        assert_eq!(empty.len(), 16);
        assert!(cbc_decrypt(&key, &iv, &empty).unwrap().is_empty());
    }

    #[test]
    fn rejects_bad_ciphertext_shape_and_padding() {
        let key = hex16("000102030405060708090a0b0c0d0e0f");
        let iv = hex16("000102030405060708090a0b0c0d0e0f");
        assert_eq!(cbc_decrypt(&key, &iv, &[]), Err(CryptoError::BadLength));
        assert_eq!(
            cbc_decrypt(&key, &iv, &[0u8; 17]),
            Err(CryptoError::BadLength)
        );
        // 篡改最后一个字节 → 填充不自洽。
        let mut ct = cbc_encrypt(&key, &iv, b"hello");
        let last = ct.len() - 1;
        ct[last] ^= 0xff;
        assert_eq!(cbc_decrypt(&key, &iv, &ct), Err(CryptoError::BadPadding));
    }

    #[test]
    fn round_trips_every_length_up_to_two_blocks() {
        // CnL 的共享密钥是 16 个 ASCII 字符，即密钥取其 UTF-8 字节。
        let key = *b"cb99b5cbc24db398";
        let iv = hex16("0f0e0d0c0b0a09080706050403020100");
        for len in 0..=32 {
            let pt: Vec<u8> = (0..len).map(|i| i as u8).collect();
            let ct = cbc_encrypt(&key, &iv, &pt);
            assert_eq!(cbc_decrypt(&key, &iv, &ct).unwrap(), pt, "len={len}");
        }
    }
}
