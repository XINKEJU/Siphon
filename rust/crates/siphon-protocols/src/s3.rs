//! AWS Signature V4 预签名 GET URL 生成器。
//!
//! 移植自 `macos/Sources/Siphon/Protocols/S3Signer.swift`。
//!
//! 覆盖 S3、MinIO、Cloudflare R2、Wasabi、Backblaze B2 S3 API、GCS XML API。
//! 预签名 URL 就是普通 HTTP(S) URL，因此产出之后直接交给原生 HTTP 引擎 ——
//! 不需要额外引擎，凭据也不进入下载循环。
//!
//! # 时间来源
//!
//! Swift 版用 `Date()` + `Calendar`。这里改为**调用方传入 Unix 秒**：
//! 既让官方测试向量可确定性复现，也避免引入 `chrono` / `time`（体积）。
//! `presign_now` 用 `SystemTime` 包装，方便生产调用。

use crate::percent;
use crate::uri::Uri;
use sha2::{Digest, Sha256};

/// S3 签名错误。
#[derive(Debug, Clone, PartialEq, Eq, thiserror::Error)]
pub enum S3Error {
    #[error("S3 凭据未配置。请在「设置 → 协议网关」填写 Access Key / Secret Key / Region。")]
    MissingCredentials,
    #[error("无效的 S3 Endpoint：{0}")]
    InvalidEndpoint(String),
    #[error("无效的 s3:// 链接：{0}")]
    InvalidUri(String),
}

/// S3 连接配置。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Config {
    /// 主机，可带 `:port`，**不含** scheme。
    pub endpoint: String,
    pub region: String,
    pub access_key: String,
    pub secret_key: String,
    pub use_https: bool,
    /// STS / 临时凭据的 session token。它是规范查询串的一部分
    /// （`X-Amz-Security-Token`），漏了会得到 403。
    pub session_token: String,
}

impl Default for Config {
    fn default() -> Self {
        Self {
            endpoint: "s3.amazonaws.com".into(),
            region: "us-east-1".into(),
            access_key: String::new(),
            secret_key: String::new(),
            use_https: true,
            session_token: String::new(),
        }
    }
}

/// `s3://bucket/path/to/key` → 有效期 `expires` 秒的签名 URL。
///
/// `unix_secs` 是签名时刻（UTC）。
pub fn presign(
    s3_uri: &Uri,
    config: &Config,
    expires: i64,
    unix_secs: i64,
) -> Result<String, S3Error> {
    if config.access_key.is_empty() || config.secret_key.is_empty() {
        return Err(S3Error::MissingCredentials);
    }
    let bucket = s3_uri.host();
    if bucket.is_empty() {
        return Err(S3Error::InvalidUri(s3_uri.to_string()));
    }
    let key = s3_uri.path().strip_prefix('/').unwrap_or(s3_uri.path());

    let host = config
        .endpoint
        .replace("https://", "")
        .replace("http://", "");
    let host = host.trim_matches(|c| c == '/' || c == ' ');
    if host.is_empty() {
        return Err(S3Error::InvalidEndpoint(config.endpoint.clone()));
    }

    let (amz_date, date_stamp) = timestamps(unix_secs);
    let scope = format!("{date_stamp}/{}/s3/aws4_request", config.region);
    let canonical_uri = format!(
        "/{}/{}",
        percent::encode_s3_path(bucket),
        percent::encode_s3_path(key)
    );

    // 原 `s3://` URI 上的查询参数是被签名请求的一部分（`versionId`、
    // `response-content-disposition` …）。丢掉它们会同时改变请求对象与签名。
    let mut query: Vec<(String, String)> = vec![
        ("X-Amz-Algorithm".into(), "AWS4-HMAC-SHA256".into()),
        (
            "X-Amz-Credential".into(),
            format!("{}/{}", config.access_key, scope),
        ),
        ("X-Amz-Date".into(), amz_date.clone()),
        (
            "X-Amz-Expires".into(),
            expires.clamp(1, 604_800).to_string(),
        ),
        ("X-Amz-SignedHeaders".into(), "host".into()),
    ];
    for (name, value) in s3_uri.query_pairs() {
        if name.is_empty() || name.to_ascii_lowercase().starts_with("x-amz-") {
            continue;
        }
        query.push((name, value));
    }
    if !config.session_token.is_empty() {
        query.push(("X-Amz-Security-Token".into(), config.session_token.clone()));
    }
    query.sort_by(|a, b| a.0.cmp(&b.0).then_with(|| a.1.cmp(&b.1)));
    let canonical_query = query
        .iter()
        .map(|(k, v)| {
            format!(
                "{}={}",
                percent::encode_rfc3986(k),
                percent::encode_rfc3986(v)
            )
        })
        .collect::<Vec<_>>()
        .join("&");

    let canonical_headers = format!("host:{host}\n");
    let canonical_request = [
        "GET",
        canonical_uri.as_str(),
        canonical_query.as_str(),
        canonical_headers.as_str(),
        "host",
        "UNSIGNED-PAYLOAD",
    ]
    .join("\n");

    let string_to_sign = [
        "AWS4-HMAC-SHA256",
        amz_date.as_str(),
        scope.as_str(),
        sha256_hex(canonical_request.as_bytes()).as_str(),
    ]
    .join("\n");

    let k_date = hmac_sha256(
        format!("AWS4{}", config.secret_key).as_bytes(),
        date_stamp.as_bytes(),
    );
    let k_region = hmac_sha256(&k_date, config.region.as_bytes());
    let k_service = hmac_sha256(&k_region, b"s3");
    let k_signing = hmac_sha256(&k_service, b"aws4_request");
    let signature = hex(&hmac_sha256(&k_signing, string_to_sign.as_bytes()));

    let scheme = if config.use_https { "https" } else { "http" };
    Ok(format!(
        "{scheme}://{host}{canonical_uri}?{canonical_query}&X-Amz-Signature={signature}"
    ))
}

/// 用当前系统时间签名。
pub fn presign_now(s3_uri: &Uri, config: &Config, expires: i64) -> Result<String, S3Error> {
    let now = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0);
    presign(s3_uri, config, expires, now)
}

/// HMAC-SHA256（RFC 2104）。手写而非引入 `hmac` crate —— 只有 15 行。
pub fn hmac_sha256(key: &[u8], data: &[u8]) -> Vec<u8> {
    const BLOCK: usize = 64;
    let mut k = [0u8; BLOCK];
    if key.len() > BLOCK {
        let digest = Sha256::digest(key);
        k[..digest.len()].copy_from_slice(&digest);
    } else {
        k[..key.len()].copy_from_slice(key);
    }
    let mut ipad = [0x36u8; BLOCK];
    let mut opad = [0x5cu8; BLOCK];
    for i in 0..BLOCK {
        ipad[i] ^= k[i];
        opad[i] ^= k[i];
    }
    let mut inner = Sha256::new();
    inner.update(ipad);
    inner.update(data);
    let inner = inner.finalize();
    let mut outer = Sha256::new();
    outer.update(opad);
    outer.update(inner);
    outer.finalize().to_vec()
}

/// SHA-256 的小写十六进制。
pub fn sha256_hex(data: &[u8]) -> String {
    hex(&Sha256::digest(data))
}

fn hex(bytes: &[u8]) -> String {
    let mut out = String::with_capacity(bytes.len() * 2);
    for b in bytes {
        out.push_str(&format!("{b:02x}"));
    }
    out
}

/// Unix 秒 → `(amzDate, dateStamp)`，均为 UTC。
///
/// 日期换算用 [`siphon_core::civil`]（Howard Hinnant 算法），不引入日期库，
/// 也不在本 crate 留第二份实现。
pub fn timestamps(unix_secs: i64) -> (String, String) {
    let days = unix_secs.div_euclid(86_400);
    let secs_of_day = unix_secs.rem_euclid(86_400);
    let (y, m, d) = siphon_core::civil::civil_from_days(days);
    let amz = format!(
        "{:04}{:02}{:02}T{:02}{:02}{:02}Z",
        y,
        m,
        d,
        secs_of_day / 3600,
        (secs_of_day % 3600) / 60,
        secs_of_day % 60
    );
    let stamp = format!("{y:04}{m:02}{d:02}");
    (amz, stamp)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn cfg() -> Config {
        Config {
            endpoint: "s3.amazonaws.com".into(),
            region: "us-east-1".into(),
            access_key: "AKIAIOSFODNN7EXAMPLE".into(),
            secret_key: "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY".into(),
            use_https: true,
            session_token: String::new(),
        }
    }

    /// AWS 官方 SigV4 示例（2013-05-24T00:00:00Z）。
    const FIXED: i64 = 1_369_353_600;

    #[test]
    fn matches_aws_canonical_vector() {
        let uri = Uri::parse("s3://examplebucket/test.txt").unwrap();
        let signed = presign(&uri, &cfg(), 86_400, FIXED).unwrap();
        let expected = "https://s3.amazonaws.com/examplebucket/test.txt\
?X-Amz-Algorithm=AWS4-HMAC-SHA256\
&X-Amz-Credential=AKIAIOSFODNN7EXAMPLE%2F20130524%2Fus-east-1%2Fs3%2Faws4_request\
&X-Amz-Date=20130524T000000Z\
&X-Amz-Expires=86400\
&X-Amz-SignedHeaders=host\
&X-Amz-Signature=733255ef022bec3f2a8701cd61d4b371f3f28c9f193a1f02279211d48d5193d7";
        assert_eq!(signed, expected);
    }

    #[test]
    fn timestamps_are_utc() {
        assert_eq!(timestamps(FIXED).0, "20130524T000000Z");
        assert_eq!(timestamps(FIXED).1, "20130524");
        assert_eq!(timestamps(0).0, "19700101T000000Z");
        // 闰年 2 月 29 日与跨年边界。
        assert_eq!(timestamps(1_709_164_800).1, "20240229");
        assert_eq!(timestamps(1_735_689_599).0, "20241231T235959Z");
    }

    #[test]
    fn sha256_matches_known_vector() {
        assert_eq!(
            sha256_hex(b"abc"),
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
        );
    }

    #[test]
    fn hmac_matches_rfc4231_vector() {
        // RFC 4231 Test Case 2。
        let mac = hmac_sha256(b"Jefe", b"what do ya want for nothing?");
        assert_eq!(
            hex(&mac),
            "5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843"
        );
    }

    #[test]
    fn hmac_handles_oversized_key() {
        // RFC 4231 Test Case 6：key 131 字节，需先哈希。
        let key = vec![0xaau8; 131];
        let mac = hmac_sha256(
            &key,
            b"Test Using Larger Than Block-Size Key - Hash Key First",
        );
        assert_eq!(
            hex(&mac),
            "60e431591ee0b67f0d8a26aacbf5b77f8e0bc6213728c5140546040f0ee37f54"
        );
    }

    #[test]
    fn star_in_key_stays_literal() {
        // 回归：`*` 被编码成 %2A 会让本地签名与 S3 期望不一致，得到
        // 403 SignatureDoesNotMatch。
        let uri = Uri::parse("s3://examplebucket/path/with*star.bin").unwrap();
        let signed = presign(&uri, &cfg(), 3600, FIXED).unwrap();
        assert!(signed.contains('*'), "签名 URL 必须保留字面 *");
        assert!(!signed.contains("%2A"), "* 不得被百分号编码");
    }

    #[test]
    fn original_query_params_are_signed() {
        let uri =
            Uri::parse("s3://b/k?versionId=v1&response-content-disposition=attachment").unwrap();
        let signed = presign(&uri, &cfg(), 3600, FIXED).unwrap();
        assert!(signed.contains("versionId=v1"));
        assert!(signed.contains("response-content-disposition=attachment"));
    }

    #[test]
    fn x_amz_query_params_from_source_are_not_duplicated() {
        let uri = Uri::parse("s3://b/k?X-Amz-Expires=999").unwrap();
        let signed = presign(&uri, &cfg(), 3600, FIXED).unwrap();
        assert!(signed.contains("X-Amz-Expires=3600"));
        assert!(!signed.contains("999"));
    }

    #[test]
    fn session_token_joins_canonical_query() {
        let mut c = cfg();
        c.session_token = "tok".into();
        let uri = Uri::parse("s3://b/k").unwrap();
        let signed = presign(&uri, &c, 3600, FIXED).unwrap();
        assert!(signed.contains("X-Amz-Security-Token=tok"));
    }

    #[test]
    fn expires_is_clamped_to_aws_limits() {
        let uri = Uri::parse("s3://b/k").unwrap();
        assert!(
            presign(&uri, &cfg(), 0, FIXED)
                .unwrap()
                .contains("X-Amz-Expires=1")
        );
        assert!(
            presign(&uri, &cfg(), 999_999_999, FIXED)
                .unwrap()
                .contains("X-Amz-Expires=604800")
        );
    }

    #[test]
    fn endpoint_scheme_prefix_is_stripped() {
        let mut c = cfg();
        c.endpoint = "https://minio.example:9000/".into();
        let uri = Uri::parse("s3://b/k").unwrap();
        let signed = presign(&uri, &c, 3600, FIXED).unwrap();
        assert!(signed.starts_with("https://minio.example:9000/b/k?"));
    }

    #[test]
    fn rejects_missing_credentials_and_bad_input() {
        let uri = Uri::parse("s3://b/k").unwrap();
        assert_eq!(
            presign(&uri, &Config::default(), 3600, FIXED),
            Err(S3Error::MissingCredentials)
        );
        assert!(matches!(
            presign(&uri, &cfg(), 3600, FIXED).and_then(|_| {
                let mut c = cfg();
                c.endpoint = "   ".into();
                presign(&uri, &c, 3600, FIXED)
            }),
            Err(S3Error::InvalidEndpoint(_))
        ));
        let no_bucket = Uri::parse("s3:///k").unwrap();
        assert!(matches!(
            presign(&no_bucket, &cfg(), 3600, FIXED),
            Err(S3Error::InvalidUri(_))
        ));
    }
}
