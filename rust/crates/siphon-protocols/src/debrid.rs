//! 付费网盘（debrid）直链解析：请求构造 + 响应解析，纯逻辑、无网络调用。
//!
//! 移植自 macOS `Managers/DebridService.swift`。5 家服务商都是
//! 「Bearer token + 表单体 + JSON 应答」，差别只在端点、字段名与成功判据。
//! 网络调用放在 `siphon-runtime::debrid_service`（用 workspace 已有的 ureq），
//! 这里只描述「要发什么请求」和「怎么读应答」，可离线单测。
//!
//! **安全纪律**：token 由调用方从 0600 的 `credentials.json` 读入并作为参数传入，
//! 本模块不读盘、不打印 token。`DebridRequest::authorization` 仅供网络层放进请求头，
//! 绝不写进任务选项 / `tasks.json`（0644）。

use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};

/// 一家服务商的静态描述。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum DebridProvider {
    RealDebrid,
    AllDebrid,
    Premiumize,
    TorBox,
    MegaDebrid,
}

impl DebridProvider {
    /// 稳定的 id（凭据键、偏好值都用它）。
    pub fn id(self) -> &'static str {
        match self {
            Self::RealDebrid => "real-debrid",
            Self::AllDebrid => "alldebrid",
            Self::Premiumize => "premiumize",
            Self::TorBox => "torbox",
            Self::MegaDebrid => "mega-debrid",
        }
    }

    /// 展示名。
    pub fn display_name(self) -> &'static str {
        match self {
            Self::RealDebrid => "Real-Debrid",
            Self::AllDebrid => "AllDebrid",
            Self::Premiumize => "Premiumize",
            Self::TorBox => "TorBox",
            Self::MegaDebrid => "Mega-Debrid",
        }
    }

    /// 注册页地址（设置页「获取 Token」链接）。
    pub fn signup_url(self) -> &'static str {
        match self {
            Self::RealDebrid => "https://real-debrid.com",
            Self::AllDebrid => "https://alldebrid.com",
            Self::Premiumize => "https://premiumize.me",
            Self::TorBox => "https://torbox.app",
            Self::MegaDebrid => "https://www.mega-debrid.eu",
        }
    }

    /// 全部服务商（设置页下拉顺序，与 macOS 一致）。
    pub const ALL: [Self; 5] = [
        Self::RealDebrid,
        Self::AllDebrid,
        Self::Premiumize,
        Self::TorBox,
        Self::MegaDebrid,
    ];

    /// 按 id 找服务商（大小写不敏感）。
    pub fn from_id(raw: &str) -> Option<Self> {
        Self::ALL
            .into_iter()
            .find(|provider| provider.id().eq_ignore_ascii_case(raw.trim()))
    }
}

/// 一条待发的 HTTP 请求描述（网络层据此调用，不含 token 之外的状态）。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DebridRequest {
    pub method: &'static str,
    pub url: String,
    /// `Authorization` 头的值（如 `Bearer xxx`）。网络层用完即弃，不落盘。
    pub authorization: Option<String>,
    /// 表单字段（已按各家要求编码）。Mega-Debrid 用 query，字段放这里由网络层拼接。
    pub form: Vec<(String, String)>,
    /// `true` 表示参数拼在 URL query（Mega-Debrid），否则是 form body。
    pub query_style: bool,
}

/// 解析后的直链。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DebridLink {
    pub url: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub file_name: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub size: Option<i64>,
}

/// 账户状态（设置页「测试」按钮用）。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DebridAccount {
    pub username: String,
    pub is_premium: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub expires_at: Option<String>,
}

/// 与 macOS `DebridError` 对应的失败分类。
#[derive(Debug, Clone, PartialEq, Eq, thiserror::Error)]
pub enum DebridError {
    #[error("尚未填写该网盘服务的 Token")]
    MissingToken,
    #[error("Token 无效或已过期")]
    Unauthorized,
    #[error("该链接需要高级账户")]
    PremiumRequired,
    #[error("流量额度已用尽")]
    QuotaExceeded,
    #[error("不支持的链接：{0}")]
    UnsupportedLink(String),
    #[error("服务返回错误：{0}")]
    Upstream(String),
    #[error("响应无法解析：{0}")]
    Parse(String),
}

/// 把 HTTP 状态码映射成错误类别（与 macOS `unrestrict` 同判据）。
pub fn map_status(status: u16) -> Option<DebridError> {
    match status {
        200..=299 => None,
        401 | 403 => Some(DebridError::Unauthorized),
        429 => Some(DebridError::QuotaExceeded),
        other => Some(DebridError::Upstream(format!("HTTP {other}"))),
    }
}

/// 表单值编码：URL.absoluteString 已 percent 编码，先解码再按 RFC3986 编一层，
/// 避免双重编码。保留 unreserved 集（`-._~`）不编码。
fn form_encode(s: &str) -> String {
    let decoded = crate::percent::decode_lossy(s);
    crate::percent::encode_rfc3986(&decoded)
}

impl DebridProvider {
    /// 构造「把 link 解成直链」的请求。
    pub fn unrestrict_request(self, link: &str, token: &str) -> DebridRequest {
        let bearer = Some(format!("Bearer {token}"));
        match self {
            Self::RealDebrid => DebridRequest {
                method: "POST",
                url: "https://api.real-debrid.com/rest/1.0/unrestrict/link".into(),
                authorization: bearer,
                form: vec![("link".into(), form_encode(link))],
                query_style: false,
            },
            Self::AllDebrid => DebridRequest {
                method: "POST",
                url: "https://api.alldebrid.com/v4/link/unlock?agent=siphon".into(),
                authorization: bearer,
                form: vec![("link".into(), form_encode(link))],
                query_style: false,
            },
            Self::Premiumize => DebridRequest {
                method: "POST",
                url: "https://www.premiumize.me/api/transfer/directdl".into(),
                authorization: bearer,
                form: vec![("src".into(), form_encode(link))],
                query_style: false,
            },
            Self::TorBox => DebridRequest {
                method: "POST",
                url: "https://api.torbox.app/v1/api/webdl/createwebdownload".into(),
                authorization: bearer,
                form: vec![("url".into(), form_encode(link))],
                query_style: false,
            },
            Self::MegaDebrid => DebridRequest {
                method: "GET",
                url: "https://www.mega-debrid.eu/api.php".into(),
                authorization: None, // token 走 query
                form: vec![
                    ("action".into(), "getLink".into()),
                    ("token".into(), token.to_string()),
                    ("link".into(), link.to_string()),
                ],
                query_style: true,
            },
        }
    }

    /// 构造「查账户状态」的请求。
    pub fn account_request(self, token: &str) -> DebridRequest {
        let bearer = Some(format!("Bearer {token}"));
        match self {
            Self::RealDebrid => DebridRequest {
                method: "GET",
                url: "https://api.real-debrid.com/rest/1.0/user".into(),
                authorization: bearer,
                form: Vec::new(),
                query_style: false,
            },
            Self::AllDebrid => DebridRequest {
                method: "GET",
                url: "https://api.alldebrid.com/v4/user?agent=siphon".into(),
                authorization: bearer,
                form: Vec::new(),
                query_style: false,
            },
            Self::Premiumize => DebridRequest {
                method: "GET",
                url: "https://www.premiumize.me/api/account/info".into(),
                authorization: bearer,
                form: Vec::new(),
                query_style: false,
            },
            Self::TorBox => DebridRequest {
                method: "GET",
                url: "https://api.torbox.app/v1/api/user/me".into(),
                authorization: bearer,
                form: Vec::new(),
                query_style: false,
            },
            Self::MegaDebrid => DebridRequest {
                method: "GET",
                url: "https://www.mega-debrid.eu/api.php".into(),
                authorization: None,
                form: vec![
                    ("action".into(), "getHostersList".into()),
                    ("token".into(), token.to_string()),
                ],
                query_style: true,
            },
        }
    }

    /// 解析直链应答。各家字段路径不同，这里逐一分支。
    pub fn parse_unrestrict(self, json: &str) -> Result<DebridLink, DebridError> {
        match self {
            Self::RealDebrid => {
                let obj: RdUnrestrict = parse(json)?;
                let url = obj.download.ok_or_else(|| {
                    DebridError::UnsupportedLink(obj.error.unwrap_or_else(|| "no download".into()))
                })?;
                Ok(DebridLink {
                    url,
                    file_name: obj.filename,
                    size: obj.filesize,
                })
            }
            Self::AllDebrid => {
                let obj: AdEnvelope<AdUnrestrict> = parse(json)?;
                if !obj.status.eq_ignore_ascii_case("success") {
                    return Err(DebridError::UnsupportedLink(
                        obj.error
                            .and_then(|e| e.message)
                            .unwrap_or_else(|| "unknown".into()),
                    ));
                }
                let data = obj
                    .data
                    .ok_or_else(|| DebridError::Parse("missing data".into()))?;
                Ok(DebridLink {
                    url: data
                        .link
                        .ok_or_else(|| DebridError::Parse("missing data.link".into()))?,
                    file_name: data.filename,
                    size: data.size,
                })
            }
            Self::Premiumize => {
                let obj: PmUnrestrict = parse(json)?;
                if !obj.status.eq_ignore_ascii_case("success") {
                    return Err(DebridError::UnsupportedLink(
                        obj.message.unwrap_or_else(|| "no content".into()),
                    ));
                }
                let first = obj
                    .content
                    .and_then(|c| c.into_iter().next())
                    .ok_or_else(|| DebridError::Parse("no content".into()))?;
                let file_name = first.path.and_then(|p| {
                    p.rsplit(['/', '\\'])
                        .next()
                        .filter(|s| !s.is_empty())
                        .map(str::to_string)
                });
                Ok(DebridLink {
                    url: first
                        .link
                        .ok_or_else(|| DebridError::Parse("no link".into()))?,
                    file_name,
                    size: first.size,
                })
            }
            Self::TorBox => {
                let obj: TbEnvelope<TbUnrestrict> = parse(json)?;
                if !obj.success {
                    return Err(DebridError::UnsupportedLink(
                        obj.detail.unwrap_or_else(|| "no download_url".into()),
                    ));
                }
                let data = obj
                    .data
                    .ok_or_else(|| DebridError::Parse("missing data".into()))?;
                Ok(DebridLink {
                    url: data
                        .download_url
                        .ok_or_else(|| DebridError::Parse("no download_url".into()))?,
                    file_name: data.name,
                    size: data.size,
                })
            }
            Self::MegaDebrid => {
                let obj: MdUnrestrict = parse(json)?;
                if obj.response_code.unwrap_or(0) != 200 {
                    return Err(DebridError::UnsupportedLink(
                        obj.error.unwrap_or_else(|| "no link".into()),
                    ));
                }
                Ok(DebridLink {
                    url: obj
                        .link
                        .ok_or_else(|| DebridError::Parse("no link".into()))?,
                    file_name: obj.filename,
                    size: obj.size,
                })
            }
        }
    }

    /// 解析账户应答。
    pub fn parse_account(self, json: &str) -> Result<DebridAccount, DebridError> {
        match self {
            Self::RealDebrid => {
                let obj: RdAccount = parse(json)?;
                Ok(DebridAccount {
                    username: obj.username.unwrap_or_else(|| "Real-Debrid".into()),
                    is_premium: obj
                        .license
                        .as_deref()
                        .is_some_and(|s| s.eq_ignore_ascii_case("premium")),
                    expires_at: obj.expiration,
                })
            }
            Self::AllDebrid => {
                let obj: AdEnvelope<AdAccount> = parse(json)?;
                let user = obj.data.and_then(|d| d.user).unwrap_or_default();
                Ok(DebridAccount {
                    username: user.username.unwrap_or_else(|| "AllDebrid".into()),
                    is_premium: user.is_premium.unwrap_or(false),
                    expires_at: user.premium_until.map(|n| n.to_string()),
                })
            }
            Self::Premiumize => {
                let obj: PmAccount = parse(json)?;
                let until = obj.premium_until.unwrap_or(0);
                let now = std::time::SystemTime::now()
                    .duration_since(std::time::UNIX_EPOCH)
                    .map(|d| d.as_secs() as i64)
                    .unwrap_or(0);
                Ok(DebridAccount {
                    username: obj.customer_id.unwrap_or_else(|| "Premiumize".into()),
                    is_premium: until > now,
                    expires_at: (until > 0).then(|| until.to_string()),
                })
            }
            Self::TorBox => {
                let obj: TbEnvelope<TbAccount> = parse(json)?;
                let data = obj.data.unwrap_or_default();
                Ok(DebridAccount {
                    username: data.email.unwrap_or_else(|| "TorBox".into()),
                    is_premium: data.plan.unwrap_or(0) > 0,
                    expires_at: data.premium_expires_at,
                })
            }
            Self::MegaDebrid => {
                let obj: MdAccount = parse(json)?;
                if obj.response_code.unwrap_or(0) != 200 {
                    return Err(DebridError::Unauthorized);
                }
                Ok(DebridAccount {
                    username: "Mega-Debrid".into(),
                    is_premium: true,
                    expires_at: None,
                })
            }
        }
    }
}

fn parse<T: DeserializeOwned>(json: &str) -> Result<T, DebridError> {
    serde_json::from_str(json).map_err(|e| DebridError::Parse(e.to_string()))
}

// ---- 各家的应答形状（只声明用到的字段，其余由 serde 忽略）----

#[derive(Deserialize)]
struct RdUnrestrict {
    download: Option<String>,
    filename: Option<String>,
    filesize: Option<i64>,
    error: Option<String>,
}

#[derive(Deserialize)]
struct RdAccount {
    username: Option<String>,
    #[serde(rename = "type")]
    license: Option<String>,
    expiration: Option<String>,
}

#[derive(Deserialize)]
struct AdEnvelope<T> {
    status: String,
    data: Option<T>,
    error: Option<AdError>,
}

#[derive(Deserialize)]
struct AdError {
    message: Option<String>,
}

#[derive(Deserialize)]
struct AdUnrestrict {
    link: Option<String>,
    filename: Option<String>,
    size: Option<i64>,
}

#[derive(Deserialize, Default)]
struct AdAccount {
    user: Option<AdUser>,
}

#[derive(Deserialize, Default)]
struct AdUser {
    username: Option<String>,
    is_premium: Option<bool>,
    premium_until: Option<i64>,
}

#[derive(Deserialize)]
struct PmUnrestrict {
    status: String,
    content: Option<Vec<PmContent>>,
    message: Option<String>,
}

#[derive(Deserialize)]
struct PmContent {
    link: Option<String>,
    path: Option<String>,
    size: Option<i64>,
}

#[derive(Deserialize)]
struct PmAccount {
    customer_id: Option<String>,
    premium_until: Option<i64>,
}

#[derive(Deserialize)]
struct TbEnvelope<T> {
    success: bool,
    data: Option<T>,
    detail: Option<String>,
}

#[derive(Deserialize)]
struct TbUnrestrict {
    download_url: Option<String>,
    name: Option<String>,
    size: Option<i64>,
}

#[derive(Deserialize, Default)]
struct TbAccount {
    email: Option<String>,
    plan: Option<i64>,
    premium_expires_at: Option<String>,
}

#[derive(Deserialize)]
struct MdUnrestrict {
    response_code: Option<i64>,
    link: Option<String>,
    filename: Option<String>,
    size: Option<i64>,
    error: Option<String>,
}

#[derive(Deserialize)]
struct MdAccount {
    response_code: Option<i64>,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ids_are_stable_and_round_trip() {
        for provider in DebridProvider::ALL {
            assert_eq!(DebridProvider::from_id(provider.id()), Some(provider));
        }
        assert_eq!(
            DebridProvider::from_id(" REAL-DEBRID "),
            Some(DebridProvider::RealDebrid)
        );
        assert_eq!(DebridProvider::from_id("nope"), None);
    }

    #[test]
    fn form_encoding_avoids_double_encoding() {
        // URL 已编码的 %20 先解码再编一层，结果是单个 %20（+ 号按 RFC3986 编码成 %2B）。
        assert_eq!(
            form_encode("https://h/a%20b.bin?x=1"),
            "https%3A%2F%2Fh%2Fa%20b.bin%3Fx%3D1"
        );
        assert_eq!(form_encode("a+b"), "a%2Bb");
    }

    #[test]
    fn real_debrid_request_and_parse() {
        let req = DebridProvider::RealDebrid.unrestrict_request("https://h/f.bin", "tok");
        assert_eq!(req.method, "POST");
        assert_eq!(req.authorization.as_deref(), Some("Bearer tok"));
        assert_eq!(req.form[0].0, "link");
        let link = DebridProvider::RealDebrid
            .parse_unrestrict(
                r#"{"download":"https://cdn/x.bin","filename":"x.bin","filesize":42}"#,
            )
            .unwrap();
        assert_eq!(link.url, "https://cdn/x.bin");
        assert_eq!(link.size, Some(42));
        assert!(
            DebridProvider::RealDebrid
                .parse_unrestrict(r#"{"error":"bad"}"#)
                .is_err()
        );
    }

    #[test]
    fn all_five_parsers_handle_success_and_error() {
        let cases: [(DebridProvider, &str, &str); 5] = [
            (DebridProvider::RealDebrid, r#"{"download":"u"}"#, "u"),
            (
                DebridProvider::AllDebrid,
                r#"{"status":"success","data":{"link":"u"}}"#,
                "u",
            ),
            (
                DebridProvider::Premiumize,
                r#"{"status":"success","content":[{"link":"u","path":"/d/f.bin"}]}"#,
                "u",
            ),
            (
                DebridProvider::TorBox,
                r#"{"success":true,"data":{"download_url":"u"}}"#,
                "u",
            ),
            (
                DebridProvider::MegaDebrid,
                r#"{"response_code":200,"link":"u"}"#,
                "u",
            ),
        ];
        for (provider, json, expected) in cases {
            let link = provider
                .parse_unrestrict(json)
                .unwrap_or_else(|e| panic!("{provider:?}: {e}"));
            assert_eq!(link.url, expected, "{provider:?}");
        }
        // 错误路径：每家都要给出 UnsupportedLink 而非 panic。
        for (provider, json) in [
            (DebridProvider::RealDebrid, r#"{"error":"x"}"#),
            (
                DebridProvider::AllDebrid,
                r#"{"status":"error","error":{"message":"x"}}"#,
            ),
            (
                DebridProvider::Premiumize,
                r#"{"status":"error","message":"x"}"#,
            ),
            (DebridProvider::TorBox, r#"{"success":false,"detail":"x"}"#),
            (
                DebridProvider::MegaDebrid,
                r#"{"response_code":400,"error":"x"}"#,
            ),
        ] {
            assert!(
                matches!(
                    provider.parse_unrestrict(json),
                    Err(DebridError::UnsupportedLink(_))
                ),
                "{provider:?}"
            );
        }
    }

    #[test]
    fn account_parsers_and_status_mapping() {
        let rd = DebridProvider::RealDebrid
            .parse_account(r#"{"username":"bob","type":"premium"}"#)
            .unwrap();
        assert_eq!(rd.username, "bob");
        assert!(rd.is_premium);
        assert_eq!(map_status(200), None);
        assert_eq!(map_status(401), Some(DebridError::Unauthorized));
        assert_eq!(map_status(403), Some(DebridError::Unauthorized));
        assert_eq!(map_status(429), Some(DebridError::QuotaExceeded));
        assert_eq!(
            map_status(500),
            Some(DebridError::Upstream("HTTP 500".into()))
        );
    }

    #[test]
    fn premiumize_file_name_uses_last_path_component() {
        let link = DebridProvider::Premiumize
            .parse_unrestrict(
                r#"{"status":"success","content":[{"link":"u","path":"/a/b/f.zip"}]}"#,
            )
            .unwrap();
        assert_eq!(link.file_name.as_deref(), Some("f.zip"));
    }
}
