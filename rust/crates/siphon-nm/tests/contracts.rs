//! `include_str!` 绑定共享 Native Messaging 契约：协议漂移必须让测试失败。

use std::time::Duration;

use siphon_nm::framing::{MAX_INBOUND_BYTES, MAX_OUTBOUND_BYTES};
use siphon_nm::gateway::GatewayConfig;
use siphon_nm::install::{CHROMIUM_EXTENSION_ID, FIREFOX_EXTENSION_ID, HOST_NAME, VENDORS};

const CONTRACT: &str = include_str!("../../../../shared/contracts/native-messaging.v1.md");

#[test]
fn contract_binds_wire_format_and_limits() {
    assert!(CONTRACT.contains("4 字节小端无符号长度 + UTF-8 JSON 对象"));
    assert!(CONTRACT.contains("4 * 1024 * 1024"));
    assert!(CONTRACT.contains("1 * 1024 * 1024"));
    assert_eq!(MAX_INBOUND_BYTES, 4 * 1024 * 1024);
    assert_eq!(MAX_OUTBOUND_BYTES, 1024 * 1024);
}

#[test]
fn contract_binds_every_control_path() {
    for path in [
        "/ping",
        "/recent",
        "/browser/video",
        "/add",
        "/rules",
        "/act",
        "/browser/add",
    ] {
        assert!(CONTRACT.contains(path), "契约缺少控制面路径 {path}");
    }
}

#[test]
fn contract_binds_reply_shapes() {
    for shape in [
        r#"{"ok":true,"app":"Siphon"}"#,
        r#"{"ok":true,"recent":<服务端 recent>}"#,
        r#"{"ok":false,"why":"not-running|refused","error":"..."}"#,
        r#"{"ok":false,"error":"unknown message"}"#,
        "videoIntent",
    ] {
        assert!(CONTRACT.contains(shape), "契约缺少应答形状 {shape}");
    }
}

#[test]
fn contract_binds_failure_strings_and_timeout() {
    for text in [
        "Siphon 未运行或本地控制接口未开启",
        "本地令牌无效。请在 Siphon 设置 → 集成 中确认本地控制接口已开启",
        "未找到本地令牌文件，请在 Siphon 设置 → 集成 中开启本地控制接口并重新生成令牌",
        "超时 60 秒",
    ] {
        assert!(CONTRACT.contains(text), "契约缺少错误文案或超时：{text}");
    }
    assert_eq!(
        GatewayConfig::default().video_timeout,
        Duration::from_secs(60)
    );
}

#[test]
fn contract_binds_token_channel() {
    assert!(CONTRACT.contains("SIPHON_LOCAL_API_TOKEN"));
    assert!(CONTRACT.contains("Authorization: Bearer <token>"));
    assert!(CONTRACT.contains("不得**经回环 HTTP 传递"));
    assert!(CONTRACT.contains("401 响应触发一次缓存失效与重读"));
}

#[test]
fn contract_binds_host_manifest() {
    assert_eq!(HOST_NAME, "com.xinkeju.siphon");
    assert!(CONTRACT.contains(HOST_NAME));
    assert!(CONTRACT.contains(CHROMIUM_EXTENSION_ID));
    assert!(CONTRACT.contains(FIREFOX_EXTENSION_ID));
    assert!(CONTRACT.contains("allowed_origins"));
    assert!(CONTRACT.contains("allowed_extensions"));
    assert!(CONTRACT.contains("/NativeMessagingHosts/com.xinkeju.siphon.json"));
    assert!(CONTRACT.contains(r"HKCU\Software\<厂商>\NativeMessagingHosts\com.xinkeju.siphon"));
    assert!(CONTRACT.contains("com.xinkeju.siphon.firefox.json"));
}

#[test]
fn contract_binds_every_supported_browser() {
    assert_eq!(VENDORS.len(), 12, "契约声明的浏览器数量与实现不一致");
    for id in [
        "chrome",
        "chrome-beta",
        "chrome-canary",
        "chromium",
        "edge",
        "brave",
        "opera",
        "vivaldi",
        "firefox",
        "zen",
        "librewolf",
        "waterfox",
    ] {
        assert!(
            VENDORS.iter().any(|v| v.id == id),
            "契约列出的浏览器 `{id}` 未在安装器实现"
        );
    }
}
