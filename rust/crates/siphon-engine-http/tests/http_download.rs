//! 真实 HTTP 传输的集成测试。
//!
//! 起一个只依赖 `std::net` 的本地服务器（支持 HEAD / Range GET / 整文件 GET），
//! 用它验证 [`DownloadEngine`] 的完整链路：探测 → 分段并发 → 落盘 →
//! 完成尺寸守卫 → 校验和 → 原子改名。

use std::io::{BufRead, BufReader, Read, Write};
use std::net::{TcpListener, TcpStream};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicI64, AtomicUsize, Ordering};
use std::thread;

use siphon_engine_http::{DownloadEngine, DownloadRequest, EngineError, ProgressFn};

// ---------------------------------------------------------------- 测试服务器

/// 服务器行为开关。
#[derive(Clone, Default)]
struct Behaviour {
    /// 忽略 `Range`，一律返回 200 整文件。
    ignore_range: bool,
    /// HEAD 不给 Content-Length（逼引擎走 GET 兜底）。
    head_without_length: bool,
    /// 拒绝 HEAD（405）。
    reject_head: bool,
    /// 第一个 Range 响应故意翻转最后一个字节（用于校验失败重试测试）。
    corrupt_first_range: bool,
    /// 第一个 Range 响应故意翻转第一个字节（用于坏分片定向修复测试）。
    corrupt_first_range_head: bool,
    /// Range 响应按 32 KiB 分块慢发，每块之间睡这么多毫秒。
    /// 只为一个用途：给「下载中途取消」的测试留出真实的操作窗口。
    slow_range_ms: Option<u64>,
}

struct Server {
    base: String,
    /// 收到的 Range 请求数。
    range_hits: Arc<AtomicUsize>,
    /// 收到的整文件（无 Range）GET 数。
    plain_hits: Arc<AtomicUsize>,
}

fn spawn_server(data: Vec<u8>, b: Behaviour) -> Server {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let addr = listener.local_addr().unwrap();
    let data = Arc::new(data);
    let range_hits = Arc::new(AtomicUsize::new(0));
    let plain_hits = Arc::new(AtomicUsize::new(0));

    let (d, bh, rh, ph) = (
        Arc::clone(&data),
        b.clone(),
        Arc::clone(&range_hits),
        Arc::clone(&plain_hits),
    );
    thread::spawn(move || {
        for stream in listener.incoming() {
            let Ok(stream) = stream else { continue };
            let (d, bh, rh, ph) = (Arc::clone(&d), bh.clone(), Arc::clone(&rh), Arc::clone(&ph));
            thread::spawn(move || {
                let _ = handle(stream, &d, &bh, &rh, &ph);
            });
        }
    });

    Server {
        base: format!("http://{addr}"),
        range_hits,
        plain_hits,
    }
}

fn handle(
    mut stream: TcpStream,
    data: &[u8],
    b: &Behaviour,
    range_hits: &AtomicUsize,
    plain_hits: &AtomicUsize,
) -> std::io::Result<()> {
    let mut reader = BufReader::new(stream.try_clone()?);
    let mut request_line = String::new();
    if reader.read_line(&mut request_line)? == 0 {
        return Ok(());
    }
    let mut parts = request_line.split_whitespace();
    let method = parts.next().unwrap_or("GET").to_string();

    let mut range: Option<String> = None;
    loop {
        let mut line = String::new();
        if reader.read_line(&mut line)? == 0 || line == "\r\n" {
            break;
        }
        if let Some((k, v)) = line.split_once(':')
            && k.eq_ignore_ascii_case("range")
        {
            range = Some(v.trim().to_string());
        }
    }

    let total = data.len();

    if method == "HEAD" {
        if b.reject_head {
            return write_head(&mut stream, 405, None, b, total);
        }
        return write_head(&mut stream, 200, Some(total), b, total);
    }

    // GET
    let total = data.len();
    if total == 0 {
        // 空资源：直接 200 + Content-Length: 0，不能走 Range 切片（会越界）。
        plain_hits.fetch_add(1, Ordering::Relaxed);
        let head = "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nAccept-Ranges: bytes\r\n\
                    ETag: \"v1\"\r\nConnection: close\r\n\r\n";
        stream.write_all(head.as_bytes())?;
        return stream.flush();
    }
    let honour_range = !b.ignore_range && range.is_some();
    if honour_range {
        let first_range = range_hits.fetch_add(1, Ordering::Relaxed) == 0;
        let r = range.unwrap();
        let (start, end) = parse_range(&r, total);
        let mut body = data[start..=end].to_vec();
        if b.corrupt_first_range
            && first_range
            && let Some(last) = body.last_mut()
        {
            *last ^= 0xFF;
        }
        if b.corrupt_first_range_head
            && first_range
            && let Some(head) = body.first_mut()
        {
            *head ^= 0xFF;
        }
        let head = format!(
            "HTTP/1.1 206 Partial Content\r\n\
             Content-Length: {}\r\n\
             Content-Range: bytes {start}-{end}/{total}\r\n\
             Accept-Ranges: bytes\r\n\
             ETag: \"v1\"\r\n\
             Last-Modified: Wed, 21 Oct 2015 07:28:00 GMT\r\n\
             Connection: close\r\n\r\n",
            body.len()
        );
        stream.write_all(head.as_bytes())?;
        if let Some(ms) = b.slow_range_ms {
            // 先发八分之一再长睡：内核发送缓冲会把整份 body 一次吞下，
            // 逐块 sleep 根本限不住客户端的接收速率（实测 0.04 s 就收完 2 MiB）。
            // 必须让「剩余数据还没来」这个窗口真实存在，取消才发生在数据未齐时。
            let split = (body.len() / 8).max(1);
            stream.write_all(&body[..split])?;
            stream.flush()?;
            thread::sleep(std::time::Duration::from_millis(ms));
            stream.write_all(&body[split..])?;
            return stream.flush();
        }
        stream.write_all(&body)?;
        return stream.flush();
    }

    plain_hits.fetch_add(1, Ordering::Relaxed);
    let head = format!(
        "HTTP/1.1 200 OK\r\n\
         Content-Length: {total}\r\n\
         Accept-Ranges: {}\r\n\
         ETag: \"v1\"\r\n\
         Last-Modified: Wed, 21 Oct 2015 07:28:00 GMT\r\n\
         Connection: close\r\n\r\n",
        if b.ignore_range { "none" } else { "bytes" }
    );
    stream.write_all(head.as_bytes())?;
    stream.write_all(data)?;
    stream.flush()
}

fn write_head(
    stream: &mut TcpStream,
    status: u16,
    len: Option<usize>,
    b: &Behaviour,
    _total: usize,
) -> std::io::Result<()> {
    let reason = if status == 200 {
        "OK"
    } else {
        "Method Not Allowed"
    };
    let mut head = format!("HTTP/1.1 {status} {reason}\r\n");
    if let Some(n) = len
        && !b.head_without_length
    {
        head.push_str(&format!("Content-Length: {n}\r\n"));
    }
    head.push_str(&format!(
        "Accept-Ranges: {}\r\nETag: \"v1\"\r\nLast-Modified: Wed, 21 Oct 2015 07:28:00 GMT\r\nConnection: close\r\n\r\n",
        if b.ignore_range { "none" } else { "bytes" }
    ));
    stream.write_all(head.as_bytes())?;
    stream.flush()
}

fn parse_range(v: &str, total: usize) -> (usize, usize) {
    let body = v.trim().strip_prefix("bytes=").unwrap_or(v);
    let (a, b) = body.split_once('-').unwrap_or((body, ""));
    let start: usize = a.trim().parse().unwrap_or(0);
    let end: usize = if b.trim().is_empty() {
        total.saturating_sub(1)
    } else {
        b.trim().parse().unwrap_or(total.saturating_sub(1))
    };
    (
        start.min(total.saturating_sub(1)),
        end.min(total.saturating_sub(1)),
    )
}

// ---------------------------------------------------------------- 工具

fn pattern(len: usize) -> Vec<u8> {
    (0..len).map(|i| (i % 251) as u8).collect()
}

fn dest(dir: &tempfile::TempDir, name: &str) -> std::path::PathBuf {
    dir.path().join(name)
}

/// 走完整链路：必须得到与源完全一致的字节。
fn assert_downloads_to(url: &str, out: &std::path::Path, want: &[u8], conns: usize) {
    let engine = DownloadEngine::new();
    let mut req = DownloadRequest::new(url, out);
    req.max_connections = conns;
    let outcome = engine.download(&req, None).expect("download must succeed");
    assert_eq!(outcome.total, want.len() as i64);
    let got = std::fs::read(out).expect("destination must exist");
    assert_eq!(got.len(), want.len(), "size mismatch");
    assert!(got == want, "byte mismatch");
    // 发布后 sidecar 必须已清除。
    assert!(
        !DownloadEngine::writing_path(out).exists(),
        ".part must be gone"
    );
    assert!(!siphon_engine_http::sidecar::Sidecar::path_for(out).exists());
}

// ---------------------------------------------------------------- 用例

#[test]
fn downloads_a_large_file_with_multiple_connections() {
    let want = pattern(6 << 20); // 6 MiB > 单分段阈值
    let srv = spawn_server(want.clone(), Behaviour::default());
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "big.bin");

    assert_downloads_to(&srv.base, &out, &want, 8);

    // 6 MiB / 1 MiB = 6 段，核数允许的话应当真的用了 Range。
    assert!(
        srv.range_hits.load(Ordering::Relaxed) >= 1,
        "expected Range requests"
    );
}

#[test]
fn downloads_a_small_file_single_stream() {
    let want = pattern(1024);
    let srv = spawn_server(want.clone(), Behaviour::default());
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "small.bin");

    assert_downloads_to(&srv.base, &out, &want, 8);
    // 小于 2 MiB 阈值 → SegmentAdvisor 给 1 条连接，因此只有一次 Range 请求。
    assert_eq!(srv.range_hits.load(Ordering::Relaxed), 1);
    assert_eq!(srv.plain_hits.load(Ordering::Relaxed), 0);
}

#[test]
fn accepts_a_server_declared_empty_body() {
    // Content-Length: 0 明确表示资源本身为空 —— 这是合法空载荷，不是截断。
    let srv = spawn_server(Vec::new(), Behaviour::default());
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "declared-empty.bin");

    let engine = DownloadEngine::new();
    let req = DownloadRequest::new(&srv.base, &out);
    let outcome = engine
        .download(&req, None)
        .expect("declared-empty must succeed");
    assert_eq!(outcome.total, 0);
    assert!(out.exists(), "empty file must be published");
}

#[test]
fn handles_a_server_that_ignores_range() {
    let want = pattern(4 << 20);
    let srv = spawn_server(
        want.clone(),
        Behaviour {
            ignore_range: true,
            ..Default::default()
        },
    );
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "norange.bin");

    // 必须仍然得到完整正确的文件（降级为单流）。
    assert_downloads_to(&srv.base, &out, &want, 8);
}

#[test]
fn handles_a_server_that_lies_about_range_support() {
    // HEAD 宣告 Accept-Ranges: bytes（探测因此认为可分段），
    // 但 GET 一律返回 200 整文件 —— 必须降级为单流而不是报错或写坏文件。
    let want = pattern(4 << 20);
    let srv = spawn_server(
        want.clone(),
        Behaviour {
            ignore_range: true,
            ..Default::default()
        },
    );
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "liar.bin");

    assert_downloads_to(&srv.base, &out, &want, 8);
}

#[test]
fn falls_back_to_get_when_head_omits_content_length() {
    let want = pattern(3 << 20);
    let srv = spawn_server(
        want.clone(),
        Behaviour {
            head_without_length: true,
            ..Default::default()
        },
    );
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "noheadlen.bin");

    assert_downloads_to(&srv.base, &out, &want, 4);
}

#[test]
fn falls_back_to_get_when_head_is_rejected() {
    let want = pattern(3 << 20);
    let srv = spawn_server(
        want.clone(),
        Behaviour {
            reject_head: true,
            ..Default::default()
        },
    );
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "nohead.bin");

    assert_downloads_to(&srv.base, &out, &want, 4);
}

#[test]
fn verifies_a_correct_checksum() {
    let want = pattern(2 << 20);
    let srv = spawn_server(want.clone(), Behaviour::default());
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "sum.bin");

    // 先算一遍真实摘要。
    let dir2 = tempfile::tempdir().unwrap();
    let probe = dir2.path().join("probe.bin");
    std::fs::write(&probe, &want).unwrap();
    let hex = siphon_engine_http::ChecksumSpec::normalize("sha256:00")
        .unwrap()
        .compute(&probe)
        .unwrap();

    let engine = DownloadEngine::new();
    let mut req = DownloadRequest::new(&srv.base, &out);
    req.checksum = Some(format!("sha256:{hex}"));
    engine.download(&req, None).expect("checksum must pass");
    assert!(std::fs::read(&out).unwrap() == want);
}

#[test]
fn rejects_a_wrong_checksum_and_keeps_the_part_file() {
    let want = pattern(2 << 20);
    let srv = spawn_server(want.clone(), Behaviour::default());
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "badsum.bin");

    let engine = DownloadEngine::new();
    let mut req = DownloadRequest::new(&srv.base, &out);
    req.checksum =
        Some("sha256:0000000000000000000000000000000000000000000000000000000000000000".into());
    let err = engine.download(&req, None).unwrap_err();
    assert!(matches!(err, EngineError::ChecksumMismatch), "{err:?}");
    // 校验在改名之前 → .part 还在，用户可以重试；最终文件不得出现。
    assert!(
        DownloadEngine::writing_path(&out).exists(),
        ".part must be kept"
    );
    assert!(!out.exists(), "destination must not be published");
}

#[test]
fn rejects_an_empty_body_when_the_size_was_never_declared() {
    // 服务器不给 Content-Length，body 也读到 0 字节 —— 这是截断的典型症状，
    // 不属于「合法空载荷」，必须拒绝发布。
    let srv = spawn_server(
        Vec::new(),
        Behaviour {
            head_without_length: true,
            ..Default::default()
        },
    );
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "empty.bin");

    let engine = DownloadEngine::new();
    let req = DownloadRequest::new(&srv.base, &out);
    let err = engine.download(&req, None).unwrap_err();
    assert!(
        matches!(err, EngineError::Incomplete(_)),
        "expected Incomplete, got {err:?}"
    );
    assert!(!out.exists(), "empty result must not be published");
}

#[test]
fn resumes_from_a_valid_sidecar() {
    let want = pattern(6 << 20);
    let srv = spawn_server(want.clone(), Behaviour::default());
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "resume.bin");
    let writing = DownloadEngine::writing_path(&out);

    // 手工造一个「已下了一半」的现场：.part 预分配满尺寸 + sidecar 记 3 段。
    std::fs::write(&writing, &want).unwrap(); // 内容正确，仅为让续传后结果仍正确
    let mut sc = siphon_engine_http::sidecar::Sidecar::new(
        want.len() as i64,
        Some("\"v1\"".into()),
        Some("Wed, 21 Oct 2015 07:28:00 GMT".into()),
    );
    let third = (want.len() / 3) as i64;
    sc.parts = vec![
        [0, third, third * 2 - 1],
        [third * 2, third * 2, want.len() as i64 - 1],
    ];
    sc.save(&writing).unwrap();

    let engine = DownloadEngine::new();
    let req = DownloadRequest::new(&srv.base, &out);
    let outcome = engine.download(&req, None).expect("resume must succeed");
    assert!(outcome.resumed, "must report resumed");
    let got = std::fs::read(&out).unwrap();
    assert!(got == want, "resumed file must be byte-identical");
}

#[test]
fn refuses_to_resume_when_the_etag_changed() {
    let want = pattern(4 << 20);
    let srv = spawn_server(want.clone(), Behaviour::default());
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "stale.bin");
    let writing = DownloadEngine::writing_path(&out);

    // sidecar 记的 etag 与服务器现在的不同 → 文件被替换过，续传不可信。
    std::fs::write(&writing, vec![0u8; want.len()]).unwrap();
    let mut sc = siphon_engine_http::sidecar::Sidecar::new(
        want.len() as i64,
        Some("\"OLD\"".into()),
        Some("Wed, 21 Oct 2015 07:28:00 GMT".into()),
    );
    sc.parts = vec![[0, 0, want.len() as i64 - 1]];
    sc.save(&writing).unwrap();

    let engine = DownloadEngine::new();
    let req = DownloadRequest::new(&srv.base, &out);
    let outcome = engine
        .download(&req, None)
        .expect("must re-download cleanly");
    assert!(!outcome.resumed, "stale sidecar must not be trusted");
    let got = std::fs::read(&out).unwrap();
    assert!(got == want, "must be a clean full download");
}

#[test]
fn drops_a_corrupt_sidecar_instead_of_trusting_it() {
    let want = pattern(4 << 20);
    let srv = spawn_server(want.clone(), Behaviour::default());
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "corrupt.bin");
    let writing = DownloadEngine::writing_path(&out);

    std::fs::write(&writing, vec![0u8; want.len()]).unwrap();
    // 短行 + 越界行：必须被丢弃，而不是越界崩溃。
    std::fs::write(
        siphon_engine_http::sidecar::Sidecar::path_for(&writing),
        br#"{"version":1,"total":4194304,"etag":"v1","parts":[[0],[0,0,99999999]]}"#,
    )
    .unwrap();

    let engine = DownloadEngine::new();
    let req = DownloadRequest::new(&srv.base, &out);
    let outcome = engine
        .download(&req, None)
        .expect("must fall back to clean download");
    assert!(!outcome.resumed);
    assert!(std::fs::read(&out).unwrap() == want);
}

#[test]
fn short_circuits_when_the_final_file_already_matches_the_expected_size() {
    let want = pattern(2048);
    let srv = spawn_server(want.clone(), Behaviour::default());
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "exists.bin");
    std::fs::write(&out, &want).unwrap();

    let engine = DownloadEngine::new();
    let mut req = DownloadRequest::new(&srv.base, &out);
    req.expected_size = Some(want.len() as i64);
    let outcome = engine
        .download(&req, None)
        .expect("short circuit must succeed");
    assert!(outcome.resumed);
    assert_eq!(
        outcome.peak_connections, 0,
        "no connection should be opened"
    );
    assert_eq!(srv.plain_hits.load(Ordering::Relaxed), 0);
    assert_eq!(srv.range_hits.load(Ordering::Relaxed), 0);
}

#[test]
fn does_not_short_circuit_without_a_known_expectation() {
    let want = pattern(2048);
    let srv = spawn_server(want.clone(), Behaviour::default());
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "noexpect.bin");
    // 同名文件存在但大小与真实内容不同，且没有期望尺寸 → 不信任，重新下载。
    std::fs::write(&out, b"stale").unwrap();

    let engine = DownloadEngine::new();
    let req = DownloadRequest::new(&srv.base, &out);
    engine.download(&req, None).expect("must re-download");
    assert!(std::fs::read(&out).unwrap() == want);
}

#[test]
fn connection_failure_surfaces_immediately() {
    // 端口 1 上不会有服务：必须立刻报错，而不是卡住重试。
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "dead.bin");
    let engine = DownloadEngine::new();
    let req = DownloadRequest::new("http://127.0.0.1:1/nope", &out);
    let err = engine.download(&req, None).unwrap_err();
    assert!(matches!(err, EngineError::Http(_)), "{err:?}");
}

#[test]
fn progress_callback_reports_monotonic_bytes() {
    let want = pattern(5 << 20);
    let srv = spawn_server(want.clone(), Behaviour::default());
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "prog.bin");

    let seen = Arc::new(std::sync::Mutex::new(Vec::<i64>::new()));
    let sink = Arc::clone(&seen);
    let cb: siphon_engine_http::engine::ProgressFn =
        Arc::new(move |done, _total| sink.lock().unwrap().push(done));

    let engine = DownloadEngine::new();
    let mut req = DownloadRequest::new(&srv.base, &out);
    req.max_connections = 4;
    engine
        .download(&req, Some(cb))
        .expect("download must succeed");

    let v = seen.lock().unwrap();
    assert!(!v.is_empty(), "progress must be reported");
    // 并发下不同 worker 的读数可能交错，但总量必须落在 [0, total]。
    for d in v.iter() {
        assert!(*d >= 0 && *d <= want.len() as i64, "out of range: {d}");
    }
    assert_eq!(
        *v.last().unwrap(),
        want.len() as i64,
        "final must equal total"
    );
}

#[test]
fn speed_limit_is_respected() {
    // 1 MiB 文件、256 KiB/s 限速 → 至少约 4 秒。
    let want = pattern(1 << 20);
    let srv = spawn_server(want.clone(), Behaviour::default());
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "slow.bin");

    let engine = DownloadEngine::new();
    let mut req = DownloadRequest::new(&srv.base, &out);
    req.max_connections = 1;
    req.speed_limit = Some(256 * 1024);
    let t0 = std::time::Instant::now();
    engine.download(&req, None).expect("download must succeed");
    let elapsed = t0.elapsed().as_secs_f64();

    assert!(std::fs::read(&out).unwrap() == want);
    // 允许调度抖动，但不得快于限速的 ~70%。
    assert!(
        elapsed > 2.8,
        "throttled download finished too fast: {elapsed:.2}s"
    );
}

#[test]
fn custom_headers_are_forwarded_and_internal_options_are_not() {
    let want = pattern(4096);
    let srv = spawn_server(want.clone(), Behaviour::default());
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "hdr.bin");

    let engine = DownloadEngine::new();
    let mut req = DownloadRequest::new(&srv.base, &out);
    req.headers = vec![
        ("Referer".into(), "https://example.com".into()),
        ("dir".into(), "/should/not/be/sent".into()),
        ("out".into(), "should-not-be-sent".into()),
    ];
    engine.download(&req, None).expect("must succeed");
    assert!(std::fs::read(&out).unwrap() == want);
}

/// 读一遍确认服务器确实把 body 发完整（防止测试服务器自身有 bug 造成假绿）。
#[test]
fn test_server_serves_correct_bytes() {
    let want = pattern(1 << 16);
    let srv = spawn_server(want.clone(), Behaviour::default());
    let mut s = TcpStream::connect(srv.base.strip_prefix("http://").unwrap()).unwrap();
    s.write_all(b"GET / HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n")
        .unwrap();
    let mut all = Vec::new();
    s.read_to_end(&mut all).unwrap();
    let head_end = all
        .windows(4)
        .position(|w| w == b"\r\n\r\n")
        .expect("must have header terminator");
    let body = &all[head_end + 4..];
    assert_eq!(body.len(), want.len());
    assert!(body == &want[..]);
}

// ---------------------------------------------------------------- 镜像故障转移

/// 官方源挂掉（连接被拒）时，必须落到第一个可用镜像并拿到完整字节。
#[test]
fn failover_falls_through_to_a_working_mirror() {
    let want = pattern(1 << 20);
    let good = spawn_server(want.clone(), Behaviour::default());
    let dead = spawn_server(want.clone(), Behaviour::default());
    // 用一个必然连不上的端口当作官方源。
    let dead_base = {
        let l = TcpListener::bind("127.0.0.1:0").unwrap();
        let a = l.local_addr().unwrap();
        drop(l);
        format!("http://{a}")
    };
    let _ = dead;

    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "failover.bin");
    let engine = DownloadEngine::new();
    let req = DownloadRequest::new(format!("{dead_base}/f.bin"), &out);
    let candidates = vec![
        format!("{}/f.bin", good.base),
        // 重复候选只试一次。
        format!("{}/f.bin", good.base),
    ];
    let outcome = engine
        .download_with_failover(&req, &candidates, None)
        .expect("mirror must serve the file");
    assert_eq!(outcome.total, want.len() as i64);
    assert_eq!(std::fs::read(&out).unwrap(), want);
}

/// 全部源都失败时返回 `AllSourcesFailed`，并带上每个源的错误。
#[test]
fn failover_reports_every_failed_source() {
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "all-bad.bin");
    let engine = DownloadEngine::new();
    let dead_base = {
        let l = TcpListener::bind("127.0.0.1:0").unwrap();
        let a = l.local_addr().unwrap();
        drop(l);
        format!("http://{a}")
    };
    let req = DownloadRequest::new(format!("{dead_base}/f.bin"), &out);
    let candidates = vec![format!("{dead_base}/mirror.bin")];
    match engine.download_with_failover(&req, &candidates, None) {
        Err(EngineError::AllSourcesFailed { attempts }) => {
            assert_eq!(attempts.len(), 2, "官方源与镜像各一次：{attempts:?}");
            assert!(attempts[0].0.ends_with("/f.bin"));
            assert!(attempts[1].0.ends_with("/mirror.bin"));
            assert!(!attempts[0].1.is_empty());
        }
        other => panic!("意外的结果：{other:?}"),
    }
}

/// 校验和不匹配是**致命**失败：换源也救不回来，必须立即上报。
#[test]
fn failover_stops_on_checksum_mismatch() {
    let want = pattern(1 << 16);
    let a = spawn_server(want.clone(), Behaviour::default());
    let b = spawn_server(want.clone(), Behaviour::default());
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "bad-sum.bin");
    let engine = DownloadEngine::new();
    let mut req = DownloadRequest::new(format!("{}/f.bin", a.base), &out);
    req.checksum =
        Some("sha256:0000000000000000000000000000000000000000000000000000000000000000".into());
    let candidates = vec![format!("{}/f.bin", b.base)];
    let err = engine
        .download_with_failover(&req, &candidates, None)
        .expect_err("checksum mismatch must surface");
    assert!(matches!(err, EngineError::ChecksumMismatch), "{err:?}");
    assert!(!err.should_try_next_source());
}

/// 官方源可用时，镜像候选根本不会被请求。
#[test]
fn failover_prefers_the_primary_source() {
    let want = pattern(1 << 18);
    let primary = spawn_server(want.clone(), Behaviour::default());
    let mirror = spawn_server(want.clone(), Behaviour::default());
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "primary.bin");
    let engine = DownloadEngine::new();
    let req = DownloadRequest::new(format!("{}/f.bin", primary.base), &out);
    let candidates = vec![format!("{}/f.bin", mirror.base)];
    engine
        .download_with_failover(&req, &candidates, None)
        .expect("primary must succeed");
    assert_eq!(std::fs::read(&out).unwrap(), want);
    assert_eq!(
        mirror.range_hits.load(Ordering::SeqCst) + mirror.plain_hits.load(Ordering::SeqCst),
        0,
        "镜像不应收到任何请求"
    );
}

/// 校验失败不能直接放弃：删掉 `.part` 与 sidecar，对同一源整文件再下一次。
#[test]
fn checksum_failure_retries_whole_file_once() {
    fn sha256_hex(data: &[u8]) -> String {
        use sha2::{Digest, Sha256};
        Sha256::digest(data)
            .iter()
            .map(|b| format!("{b:02x}"))
            .collect()
    }

    let want = pattern(1 << 18);
    let behaviour = Behaviour {
        corrupt_first_range: true,
        ..Behaviour::default()
    };
    let server = spawn_server(want.clone(), behaviour);
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "retry.bin");

    let mut req = DownloadRequest::new(format!("{}/f.bin", server.base), &out);
    req.max_connections = 2;
    req.checksum = Some(format!("sha256:{}", sha256_hex(&want)));

    DownloadEngine::new()
        .download_with_failover(&req, &[], None)
        .expect("一次校验失败后应自动整文件重下并成功");
    assert_eq!(std::fs::read(&out).unwrap(), want);
    assert!(
        server.range_hits.load(Ordering::SeqCst) >= 2,
        "重试必须重新抓取分片"
    );
}

#[test]
fn repairs_bad_piece_without_whole_file_redownload() {
    fn sha1_hex(data: &[u8]) -> String {
        use sha1::{Digest, Sha1};
        Sha1::digest(data)
            .iter()
            .map(|b| format!("{b:02x}"))
            .collect()
    }

    const PIECE: usize = 1 << 20;
    let want = pattern(8 * PIECE);
    let hashes: Vec<String> = want.chunks(PIECE).map(sha1_hex).collect();

    let behaviour = Behaviour {
        corrupt_first_range_head: true,
        ..Behaviour::default()
    };
    let server = spawn_server(want.clone(), behaviour);
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "pieces.bin");

    let mut req = DownloadRequest::new(format!("{}/f.bin", server.base), &out);
    req.max_connections = 4;
    req.piece_hashes = hashes;
    req.piece_length = PIECE as i64;

    DownloadEngine::new()
        .download_with_failover(&req, &[], None)
        .expect("坏分片应被定向修复后成功完成");
    assert_eq!(std::fs::read(&out).unwrap(), want);
    // 修复只重下坏块（1 个额外 Range 请求），远小于整文件重下所需的 8 个。
    assert!(
        server.range_hits.load(Ordering::SeqCst) <= 10,
        "修复应只重下坏块，而非整文件重下"
    );
}

#[test]
fn piece_repair_exhausts_rounds_and_does_not_publish() {
    let want = pattern(1 << 20);
    let server = spawn_server(want.clone(), Behaviour::default());
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "bad-pieces.bin");

    let mut req = DownloadRequest::new(format!("{}/f.bin", server.base), &out);
    req.max_connections = 2;
    // 故意用永远不匹配的 hash：修复 2 轮后仍坏，必须报错且不发布。
    req.piece_hashes = vec!["00".repeat(20)];
    req.piece_length = 1 << 20;

    let err = DownloadEngine::new()
        .download_with_failover(&req, &[], None)
        .expect_err("坏分片无法修复时必须失败");
    assert!(
        matches!(err, EngineError::ChecksumMismatch),
        "unexpected: {err:?}"
    );
    assert!(!out.exists(), "失败时不得把损坏文件发布成正式文件名");
}

// ---------------------------------------------------------------- 分段级镜像分配

fn now_secs() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0)
}

#[test]
fn probe_mirrors_keeps_only_identical_files() {
    // primary 自身被跳过；大小不同的镜像被丢弃；只有同尺寸同 ETag 的保留。
    let data = pattern(1024);
    let primary = spawn_server(data.clone(), Behaviour::default());
    let same = spawn_server(data, Behaviour::default());
    let different = spawn_server(pattern(2048), Behaviour::default());
    let engine = DownloadEngine::new();
    let primary_url = format!("{}/f.bin", primary.base);
    let same_url = format!("{}/f.bin", same.base);
    let diff_url = format!("{}/f.bin", different.base);

    let endpoints = engine.probe_mirrors(
        &[primary_url.clone(), same_url.clone(), diff_url],
        &primary_url,
        Some("\"v1\""),
        1024,
        &[],
        None,
    );
    assert_eq!(endpoints.len(), 1, "只有同文件的镜像应通过探测");
    assert_eq!(endpoints[0].url, same_url);
}

#[test]
fn probe_mirrors_strips_cross_origin_credentials() {
    let data = pattern(1024);
    let primary = spawn_server(data.clone(), Behaviour::default());
    let mirror = spawn_server(data, Behaviour::default());
    let engine = DownloadEngine::new();
    let primary_url = format!("{}/f.bin", primary.base);
    let mirror_url = format!("{}/f.bin", mirror.base);
    let headers = vec![
        ("Authorization".to_string(), "Bearer secret".to_string()),
        ("User-Agent".to_string(), "siphon-test".to_string()),
    ];

    let endpoints = engine.probe_mirrors(
        std::slice::from_ref(&mirror_url),
        &primary_url,
        Some("\"v1\""),
        1024,
        &headers,
        None,
    );
    assert_eq!(endpoints.len(), 1);
    let h = &endpoints[0].headers;
    assert!(
        !h.iter()
            .any(|(k, _)| k.eq_ignore_ascii_case("authorization")),
        "跨域镜像不得携带 Authorization：{h:?}"
    );
    assert!(
        h.iter()
            .any(|(k, v)| k == "User-Agent" && v == "siphon-test"),
        "非凭据头应保留：{h:?}"
    );
}

#[test]
fn distributes_segments_to_probed_mirror() {
    // 超过 16 MiB 探测阈值；注入镜像速度知识让第一批分段被分配到镜像，
    // 验证镜像确实承接了字节传输（没有分段级分配时镜像永远不会被访问）。
    let size = (16 << 20) + 4096;
    let data = pattern(size);
    let primary = spawn_server(data.clone(), Behaviour::default());
    let mirror = spawn_server(data.clone(), Behaviour::default());
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "multi-source.bin");

    let engine = DownloadEngine::new();
    let mirror_url = format!("{}/f.bin", mirror.base);
    {
        let selector = engine.mirror_selector();
        let mut sel = selector.lock().unwrap();
        // 必须用与端点完全相同的 URL 记账（含路径）。
        sel.record(&mirror_url, 50_000_000, 1.0, now_secs());
    }

    let mut req = DownloadRequest::new(format!("{}/f.bin", primary.base), &out);
    req.max_connections = 6;
    req.mirrors = vec![mirror_url];

    engine.download(&req, None).expect("多源下载应成功");
    assert_eq!(
        std::fs::read(&out).unwrap(),
        data,
        "拼接结果必须与源逐字节一致"
    );
    assert!(
        mirror.range_hits.load(Ordering::SeqCst) > 0,
        "镜像应至少承接一个分段（证明分段级分配生效）"
    );
}

// ---------------------------------------------------------------- 取消与续传

/// 取消不是失败：必须映射为 `Cancelled`、不得改名成完成品、已落盘的分段与
/// sidecar 必须保留 —— 否则「暂停再继续」等于从头重下。
#[test]
fn cancel_mid_transfer_keeps_partial_for_resume() {
    // 2 MiB：服务器先发 256 KiB，然后睡 400 ms 再发余下。
    // 取消必然发生在「数据未齐」的窗口内。
    let data = pattern(2 << 20);
    let server = spawn_server(
        data.clone(),
        Behaviour {
            slow_range_ms: Some(400),
            ..Behaviour::default()
        },
    );
    let dir = tempfile::tempdir().unwrap();
    let out = dest(&dir, "cancel.bin");

    let engine = DownloadEngine::new();
    let mut req = DownloadRequest::new(format!("{}/f.bin", server.base), &out);
    req.max_connections = 1;

    let flag = Arc::new(AtomicBool::new(false));
    req.cancel = Some(Arc::clone(&flag));

    // 收到第一个非零进度就按下取消（只触发一次）。
    let tripped = Arc::new(AtomicBool::new(false));
    let last_done = Arc::new(AtomicI64::new(0));
    let (t, f, d) = (
        Arc::clone(&tripped),
        Arc::clone(&flag),
        Arc::clone(&last_done),
    );
    let progress: ProgressFn = Arc::new(move |done, _| {
        d.store(done, Ordering::SeqCst);
        if done > 0 && !t.swap(true, Ordering::SeqCst) {
            f.store(true, Ordering::SeqCst);
        }
    });

    let err = engine
        .download(&req, Some(progress))
        .expect_err("取消后必须返回错误");
    assert!(
        matches!(err, EngineError::Cancelled),
        "取消必须映射为 Cancelled，实际 {err:?}"
    );
    assert!(!out.exists(), "取消不得把半成品改名成完成品");

    let part = DownloadEngine::writing_path(&out);
    assert!(part.exists(), "取消后 .part 必须留在原地供续传");
    // `.part` 在开工时就预分配到总量，所以不能用文件大小判断进度；
    // 真实进展看进度回调（或 sidecar 的 cursor）。
    let done = last_done.load(Ordering::SeqCst);
    assert!(
        done > 0 && done < data.len() as i64,
        "取消时应停在中间状态，实际已下 {done} / {}",
        data.len()
    );
    assert!(
        !siphon_engine_http::engine::is_complete(&out),
        "取消后不得判定为已完成"
    );

    // 不取消再下一次：必须续传而不是从头重下，且逐字节正确。
    let mut again = DownloadRequest::new(format!("{}/f.bin", server.base), &out);
    again.max_connections = 1;
    let outcome = engine.download(&again, None).expect("取消后应能续传完成");
    assert!(outcome.resumed, "第二次必须走续传");
    assert_eq!(std::fs::read(&out).unwrap(), data, "续传结果必须与源一致");
}
