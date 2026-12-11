//! `update` 子命令：检查与安装新版本。
//!
//! 与 GUI 走同一个 [`siphon_update::Checker`]，因此信任策略完全一致（HTTPS、
//! SHA-256、签名、包身份、代码签名）。这里只是把结论翻译成终端输出。
//!
//! # 两条硬性前置条件
//!
//! 1. `install` 必须显式给 `--yes`。替换应用包是破坏性操作，默认不该发生。
//! 2. 检测到应用正在运行就拒绝安装。helper 会在本进程退出后替换 bundle，
//!    若 GUI 还在跑，它的可执行文件会被换成"已解除链接"的旧映像 —— 用户看到
//!    的是一个活着但已失效的窗口。

use siphon_core::product::identity;

use crate::args::UpdateAction;
use crate::client::CliError;
use crate::commands::Output;

/// 执行一条 update 子命令。`app_running` 是可注入的探针（回环 `/ping`），
/// 让"应用在跑就不装"这条规则可以离线测试。
pub fn run(
    action: UpdateAction,
    json: bool,
    yes: bool,
    app_running: impl FnOnce() -> bool,
) -> Result<Output, CliError> {
    match action {
        UpdateAction::Status => Ok(status(json)),
        UpdateAction::Check => check(json),
        UpdateAction::Install => install(yes, app_running),
    }
}

fn checker() -> siphon_update::Checker {
    siphon_update::detect(identity::data_dir())
}

fn status(json: bool) -> Output {
    let checker = checker();
    let config = checker.config();
    let prefs = checker.preferences();
    let bundle = config
        .bundle
        .as_ref()
        .map(|path| path.display().to_string())
        .unwrap_or_else(|| "(不在 .app 内)".to_string());
    let source = match prefs.source {
        siphon_update::SourceChoice::Github => format!("github ({})", prefs.repo_or_default()),
        siphon_update::SourceChoice::Feed => {
            format!("feed ({})", prefs.feed_url.as_deref().unwrap_or("未配置"))
        }
        siphon_update::SourceChoice::Disabled => "disabled".to_string(),
    };
    if json {
        return Output::json(serde_json::json!({
            "ok": true,
            "current": config.current_version,
            "bundle": config.bundle.as_ref().map(|path| path.display().to_string()),
            "source": source,
            "autoCheck": prefs.auto_check,
            "lastCheck": prefs.last_check_epoch,
            "publicKey": config.public_key.is_some(),
        }));
    }
    let last = match prefs.last_check_epoch {
        Some(epoch) => ago(epoch),
        None => "从未".to_string(),
    };
    Output::text(format!(
        "version:    {}\nbundle:     {bundle}\nsource:     {source}\nauto-check: {}\nlast-check: {last}\npublic-key: {}",
        config.current_version,
        if prefs.auto_check { "on" } else { "off" },
        if config.public_key.is_some() {
            "内置"
        } else {
            "未内置（自定义源不能自动安装）"
        }
    ))
}

fn check(json: bool) -> Result<Output, CliError> {
    let mut checker = checker();
    let outcome = checker.check();
    if json {
        let value = match &outcome {
            siphon_update::CheckOutcome::Available(info) => serde_json::json!({
                "ok": true,
                "current": checker.config().current_version,
                "status": outcome.message(),
                "available": {
                    "version": info.version,
                    "url": info.url,
                    "sha256": info.sha256,
                    "origin": info.origin.as_str(),
                    "installable": info.installable(),
                    "notes": info.notes,
                    "pageUrl": info.page_url,
                },
            }),
            siphon_update::CheckOutcome::UpToDate { .. } => serde_json::json!({
                "ok": true,
                "current": checker.config().current_version,
                "status": outcome.message(),
                "available": serde_json::Value::Null,
            }),
            siphon_update::CheckOutcome::Disabled => serde_json::json!({
                "ok": true,
                "status": outcome.message(),
                "available": serde_json::Value::Null,
            }),
            siphon_update::CheckOutcome::Failed(reason) => {
                return Err(CliError::Api(reason.clone()));
            }
        };
        return Ok(Output::json(value));
    }
    let mut text = outcome.message();
    if let Some(info) = outcome.available() {
        text.push_str(&format!("\n  url:    {}", info.url));
        if let Some(notes) = &info.notes {
            let brief: String = notes.chars().take(600).collect();
            for line in brief.lines().take(12) {
                text.push_str(&format!("\n  {line}"));
            }
        }
        if !info.installable() {
            text.push_str("\n  （该版本未提供 SHA-256，不能自动安装）");
        }
    }
    Ok(Output::text(text))
}

fn install(yes: bool, app_running: impl FnOnce() -> bool) -> Result<Output, CliError> {
    if !yes {
        return Err(CliError::Api(
            "安装会替换当前应用包，需要 --yes 明确确认".to_string(),
        ));
    }
    if app_running() {
        return Err(CliError::Api(
            "Siphon 正在运行：请先退出应用再安装（替换运行中的应用会导致其失效）".to_string(),
        ));
    }
    let mut checker = checker();
    let outcome = checker.check();
    let info = match outcome {
        siphon_update::CheckOutcome::Available(info) => *info,
        other => return Err(CliError::Api(other.message())),
    };
    if !info.installable() {
        return Err(CliError::Api(
            "该版本未提供有效的 SHA-256，无法自动安装；请从发布页手动下载".to_string(),
        ));
    }
    let staged_note = format!(
        "installing {} from {} …",
        info.version,
        siphon_update::trusted_url(&info.url)
            .map(|url| url.host)
            .unwrap_or_else(|| "unknown".to_string())
    );
    let mut last_stage = None;
    let result = checker.install(&info, &mut |progress| {
        last_stage = Some(progress.stage);
    });
    match result {
        Ok(done) => Ok(Output::text(format!(
            "{staged_note}\nverified and staged (last stage: {})\ninstaller started; log: {}\nreplacing the app and relaunching; this process exits now.",
            last_stage.map(|stage| stage.label()).unwrap_or("unknown"),
            done.log.display()
        ))),
        Err(error) => Err(CliError::Api(error.to_string())),
    }
}

/// 相对时间：终端里「2 小时前」比绝对时间戳有用，还免了时区问题。
fn ago(epoch: u64) -> String {
    let now = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|duration| duration.as_secs())
        .unwrap_or(0);
    let delta = now.saturating_sub(epoch);
    match delta {
        0..=59 => "刚刚".to_string(),
        60..=3599 => format!("{} 分钟前", delta / 60),
        3600..=86_399 => format!("{} 小时前", delta / 3600),
        _ => format!("{} 天前", delta / 86_400),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn status_lists_version_source_and_bundle_state() {
        let text = match status(false).body_text() {
            Some(text) => text,
            None => panic!("status 应输出文本"),
        };
        assert!(text.contains("version:"), "{text}");
        assert!(text.contains("source:"), "{text}");
        assert!(text.contains("auto-check:"), "{text}");
        // 测试二进制不在 .app 里，应如实写出来而不是假装能安装。
        assert!(text.contains("bundle:"), "{text}");
    }

    #[test]
    fn install_requires_explicit_confirmation() {
        let error = install(false, || false).unwrap_err();
        assert!(error.message().contains("--yes"), "{}", error.message());
    }

    #[test]
    fn install_refuses_while_the_app_is_running() {
        let error = install(true, || true).unwrap_err();
        assert!(error.message().contains("正在运行"), "{}", error.message());
    }

    #[test]
    fn relative_time_is_readable() {
        let now = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_secs();
        assert_eq!(ago(now), "刚刚");
        assert_eq!(ago(now - 120), "2 分钟前");
        assert_eq!(ago(now - 7200), "2 小时前");
        assert_eq!(ago(now - 172_800), "2 天前");
    }
}
