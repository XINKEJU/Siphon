//! 用假 curl 脚本跑端到端：验证参数、续传、进度、失败与取消。
//!
//! 只在 Unix 生效（脚本依赖 shebang 与 `chmod`）；Windows 上跳过，目标平台
//! 的 curl 行为由 CI 或手工验证。

#![cfg(unix)]

use std::os::unix::fs::PermissionsExt;
use std::path::Path;
use std::time::{Duration, Instant};

use siphon_engine_external::{Cancel, CurlEngine, CurlError, CurlRequest};

fn write_script(path: &Path, body: &str) {
    std::fs::write(path, body).unwrap();
    let mut permissions = std::fs::metadata(path).unwrap().permissions();
    permissions.set_mode(0o755);
    std::fs::set_permissions(path, permissions).unwrap();
}

/// 假 curl：支持 `--output`、`--continue-at`，并把收到的参数写进 `<out>.args`。
fn fake_curl(dir: &Path) -> String {
    let script = dir.join("fake-curl");
    write_script(
        &script,
        r#"#!/bin/sh
out=""
prev=""
for a in "$@"; do
  if [ "$prev" = "--output" ]; then out="$a"; fi
  prev="$a"
done
: > "$out.args"
for a in "$@"; do printf '%s\n' "$a" >> "$out.args"; done
if printf '%s\n' "$@" | grep -q -- '--continue-at'; then
  printf 'WORLD' >> "$out"
else
  printf 'HELLO' > "$out"
fi
printf '5'
"#,
    );
    script.to_string_lossy().into_owned()
}

#[test]
fn downloads_and_reports_progress() {
    let dir = tempfile::tempdir().unwrap();
    let curl = fake_curl(dir.path());
    let dest = dir.path().join("out.bin");
    let mut req = CurlRequest::new("ftp://example.com/f", &dest);
    req.speed_limit = Some(2048);
    req.poll_interval = Duration::from_millis(10);

    let mut seen = Vec::new();
    let outcome = CurlEngine::with_path(curl)
        .download(&req, &Cancel::default(), &mut |p| seen.push(p))
        .unwrap();
    assert_eq!(outcome.bytes, 5);
    assert_eq!(outcome.resumed_from, 0);
    assert_eq!(std::fs::read(&dest).unwrap(), b"HELLO");
    let args = std::fs::read_to_string(dir.path().join("out.bin.args")).unwrap();
    assert!(args.contains("--limit-rate"));
    assert!(args.contains("ftp://example.com/f"));
}

#[test]
fn resumes_when_destination_exists() {
    let dir = tempfile::tempdir().unwrap();
    let curl = fake_curl(dir.path());
    let dest = dir.path().join("resume.bin");
    std::fs::write(&dest, b"HELLO").unwrap();

    let outcome = CurlEngine::with_path(curl)
        .download(
            &CurlRequest::new("ftp://example.com/f", &dest),
            &Cancel::default(),
            &mut |_| {},
        )
        .unwrap();
    assert_eq!(outcome.resumed_from, 5);
    assert_eq!(outcome.bytes, 10);
    assert_eq!(std::fs::read(&dest).unwrap(), b"HELLOWORLD");
}

#[test]
fn non_zero_exit_surfaces_stderr() {
    let dir = tempfile::tempdir().unwrap();
    let script = dir.path().join("fail-curl");
    write_script(&script, "#!/bin/sh\necho 'boom' >&2\nexit 7\n");
    let err = CurlEngine::with_path(script.to_string_lossy().into_owned())
        .download(
            &CurlRequest::new("ftp://host/f", dir.path().join("x")),
            &Cancel::default(),
            &mut |_| {},
        )
        .unwrap_err();
    match err {
        CurlError::TransferFailed(msg) => assert!(msg.contains("boom"), "got {msg}"),
        other => panic!("unexpected {other:?}"),
    }
}

#[test]
fn cancellation_kills_the_process_quickly() {
    let dir = tempfile::tempdir().unwrap();
    let script = dir.path().join("slow-curl");
    write_script(&script, "#!/bin/sh\nsleep 10\n");
    let cancel = Cancel::default();
    let trigger = cancel.clone();
    std::thread::spawn(move || {
        std::thread::sleep(Duration::from_millis(150));
        trigger.cancel();
    });

    let started = Instant::now();
    let outcome = CurlEngine::with_path(script.to_string_lossy().into_owned())
        .download(
            &CurlRequest::new("ftp://host/f", dir.path().join("slow")),
            &cancel,
            &mut |_| {},
        )
        .unwrap();
    assert!(outcome.cancelled);
    assert!(
        started.elapsed() < Duration::from_secs(3),
        "取消后必须尽快结束进程"
    );
}

#[test]
fn missing_curl_is_reported() {
    let dir = tempfile::tempdir().unwrap();
    let err = CurlEngine::with_path("/definitely/not/a/curl")
        .download(
            &CurlRequest::new("ftp://host/f", dir.path().join("x")),
            &Cancel::default(),
            &mut |_| {},
        )
        .unwrap_err();
    assert!(matches!(err, CurlError::CurlMissing(_)));
}
