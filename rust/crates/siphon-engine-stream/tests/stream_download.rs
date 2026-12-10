//! HLS / DASH 端到端测试：起一个只依赖 `std::net` 的本地服务器，跑完整链路
//! （拉播放列表 → 并行分片 → AES 解密 / 初始化段 → 顺序落盘 → 续传 / 直播追加）。

use std::collections::HashMap;
use std::io::{BufRead, BufReader, Write};
use std::net::TcpListener;
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::Duration;

use siphon_engine_stream::{
    Cancel, MuxMode, SegmentRequest, StreamEngine, StreamKind, StreamRequest, fingerprint,
    sidecar_path,
};
use siphon_protocols::aes;
use siphon_protocols::uri::Uri;

// ---------------------------------------------------------------- 测试服务器

#[derive(Clone, Default)]
struct Routes(Arc<Mutex<HashMap<String, Vec<Vec<u8>>>>>);

impl Routes {
    fn single(&self, path: &str, body: impl AsRef<[u8]>) {
        self.0
            .lock()
            .unwrap()
            .insert(path.to_string(), vec![body.as_ref().to_vec()]);
    }

    /// 按请求次数依次返回不同内容；最后一个会重复使用（便于模拟直播播放列表推进）。
    fn sequence(&self, path: &str, bodies: &[&str]) {
        self.0.lock().unwrap().insert(
            path.to_string(),
            bodies.iter().map(|b| b.as_bytes().to_vec()).collect(),
        );
    }
}

struct Server {
    base: String,
    hits: Arc<Mutex<HashMap<String, usize>>>,
}

fn spawn_server(routes: Routes) -> Server {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let addr = listener.local_addr().unwrap();
    let hits: Arc<Mutex<HashMap<String, usize>>> = Arc::new(Mutex::new(HashMap::new()));
    let hits_thread = Arc::clone(&hits);
    thread::spawn(move || {
        for stream in listener.incoming() {
            let Ok(stream) = stream else { continue };
            let routes = routes.clone();
            let hits = Arc::clone(&hits_thread);
            thread::spawn(move || {
                let _ = handle(stream, &routes, &hits);
            });
        }
    });
    Server {
        base: format!("http://{addr}"),
        hits,
    }
}

impl Server {
    fn hit_count(&self, path: &str) -> usize {
        *self.hits.lock().unwrap().get(path).unwrap_or(&0)
    }

    fn url(&self, path: &str) -> Uri {
        Uri::parse(&format!("{}{path}", self.base)).expect("服务器 URL")
    }
}

fn handle(
    mut stream: std::net::TcpStream,
    routes: &Routes,
    hits: &Arc<Mutex<HashMap<String, usize>>>,
) -> std::io::Result<()> {
    let mut reader = BufReader::new(stream.try_clone()?);
    let mut line = String::new();
    if reader.read_line(&mut line)? == 0 {
        return Ok(());
    }
    let path = line
        .split_whitespace()
        .nth(1)
        .unwrap_or("/")
        .split('?')
        .next()
        .unwrap_or("/")
        .to_string();
    // 读掉剩余请求头，避免对端在写响应时遇到 RST。
    loop {
        let mut header = String::new();
        if reader.read_line(&mut header)? == 0 || header == "\r\n" || header == "\n" {
            break;
        }
    }

    let mut count = hits.lock().unwrap();
    let seen = count.entry(path.clone()).or_insert(0);
    let index = *seen;
    *seen += 1;
    drop(count);

    let body = {
        let map = routes.0.lock().unwrap();
        match map.get(&path) {
            Some(bodies) if !bodies.is_empty() => bodies[index.min(bodies.len() - 1)].clone(),
            _ => {
                let _ = write!(
                    stream,
                    "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                );
                return Ok(());
            }
        }
    };
    write!(
        stream,
        "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
        body.len()
    )?;
    stream.write_all(&body)?;
    Ok(())
}

// ---------------------------------------------------------------- 辅助

fn request(server: &Server, playlist: &str, dest: std::path::PathBuf) -> StreamRequest {
    let mut req = StreamRequest::new(server.url(playlist), dest);
    req.concurrency = 2;
    req.mux = MuxMode::Never;
    req
}

fn run(
    engine: &StreamEngine,
    kind: StreamKind,
    req: &StreamRequest,
) -> Result<siphon_engine_stream::Outcome, siphon_engine_stream::StreamError> {
    let cancel = Cancel::default();
    engine.download(kind, req, &cancel, &mut |_| {})
}

// ---------------------------------------------------------------- HLS

#[test]
fn hls_ts_segments_are_concatenated_in_order() {
    let routes = Routes::default();
    routes.single(
        "/media.m3u8",
        "#EXTM3U\n#EXTINF:4,\nseg0.ts\n#EXTINF:4,\nseg1.ts\n#EXT-X-ENDLIST\n",
    );
    routes.single("/seg0.ts", "AAAA");
    routes.single("/seg1.ts", "BBBBBB");
    let server = spawn_server(routes);
    let dir = tempfile::tempdir().unwrap();
    let dest = dir.path().join("movie");

    let out = run(
        &StreamEngine::new(),
        StreamKind::Hls,
        &request(&server, "/media.m3u8", dest.clone()),
    )
    .expect("HLS 下载必须成功");
    assert_eq!(out.bytes, 10);
    assert_eq!(out.segments, 2);
    assert_eq!(
        std::fs::read(dir.path().join("movie.ts")).unwrap(),
        b"AAAABBBBBB"
    );
}

#[test]
fn hls_master_picks_highest_bandwidth() {
    let routes = Routes::default();
    routes.single(
        "/master.m3u8",
        "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=100\nlow.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=900\nhigh.m3u8\n",
    );
    routes.single("/low.m3u8", "#EXTM3U\n#EXTINF:1,\nlow.ts\n#EXT-X-ENDLIST\n");
    routes.single(
        "/high.m3u8",
        "#EXTM3U\n#EXTINF:1,\nhigh.ts\n#EXT-X-ENDLIST\n",
    );
    routes.single("/low.ts", "low");
    routes.single("/high.ts", "high");
    let server = spawn_server(routes);
    let dir = tempfile::tempdir().unwrap();
    let dest = dir.path().join("picked");

    run(
        &StreamEngine::new(),
        StreamKind::Hls,
        &request(&server, "/master.m3u8", dest.clone()),
    )
    .unwrap();
    assert_eq!(
        std::fs::read(dir.path().join("picked.ts")).unwrap(),
        b"high"
    );
    assert_eq!(server.hit_count("/low.ts"), 0);
}

#[test]
fn hls_aes128_with_explicit_iv_is_decrypted() {
    let key = *b"0123456789abcdef";
    let iv = {
        let mut v = [0u8; 16];
        v[15] = 1;
        v
    };
    let routes = Routes::default();
    routes.single("/key.bin", key);
    routes.single(
        "/media.m3u8",
        "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\",IV=0x00000000000000000000000000000001\n#EXTINF:4,\nseg0.ts\n#EXTINF:4,\nseg1.ts\n#EXT-X-ENDLIST\n",
    );
    routes.single("/seg0.ts", aes::cbc_encrypt(&key, &iv, b"HELLO"));
    routes.single("/seg1.ts", aes::cbc_encrypt(&key, &iv, b"WORLD"));
    let server = spawn_server(routes);
    let dir = tempfile::tempdir().unwrap();

    run(
        &StreamEngine::new(),
        StreamKind::Hls,
        &request(&server, "/media.m3u8", dir.path().join("aes")),
    )
    .unwrap();
    assert_eq!(
        std::fs::read(dir.path().join("aes.ts")).unwrap(),
        b"HELLOWORLD"
    );
}

#[test]
fn hls_aes128_default_iv_uses_media_sequence() {
    let key = *b"fedcba9876543210";
    let default_iv = |seq: i64| {
        let mut iv = [0u8; 16];
        iv[8..].copy_from_slice(&(seq as u64).to_be_bytes());
        iv
    };
    let routes = Routes::default();
    routes.single("/k", key);
    routes.single(
        "/media.m3u8",
        "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:5\n#EXT-X-KEY:METHOD=AES-128,URI=\"k\"\n#EXTINF:4,\ns0.ts\n#EXTINF:4,\ns1.ts\n#EXT-X-ENDLIST\n",
    );
    routes.single("/s0.ts", aes::cbc_encrypt(&key, &default_iv(5), b"AAA"));
    routes.single("/s1.ts", aes::cbc_encrypt(&key, &default_iv(6), b"BBB"));
    let server = spawn_server(routes);
    let dir = tempfile::tempdir().unwrap();

    run(
        &StreamEngine::new(),
        StreamKind::Hls,
        &request(&server, "/media.m3u8", dir.path().join("seq")),
    )
    .unwrap();
    assert_eq!(std::fs::read(dir.path().join("seq.ts")).unwrap(), b"AAABBB");
}

#[test]
fn hls_fmp4_writes_init_segment_first() {
    let routes = Routes::default();
    routes.single(
        "/media.m3u8",
        "#EXTM3U\n#EXT-X-MAP:URI=\"init.mp4\"\n#EXTINF:4,\nseg0.m4s\n#EXTINF:4,\nseg1.m4s\n#EXT-X-ENDLIST\n",
    );
    routes.single("/init.mp4", "INIT");
    routes.single("/seg0.m4s", "AA");
    routes.single("/seg1.m4s", "BB");
    let server = spawn_server(routes);
    let dir = tempfile::tempdir().unwrap();

    run(
        &StreamEngine::new(),
        StreamKind::Hls,
        &request(&server, "/media.m3u8", dir.path().join("frag")),
    )
    .unwrap();
    assert_eq!(
        std::fs::read(dir.path().join("frag.mp4")).unwrap(),
        b"INITAABB"
    );
}

#[test]
fn hls_drm_is_rejected() {
    let routes = Routes::default();
    routes.single(
        "/media.m3u8",
        "#EXTM3U\n#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"skd://key\"\n#EXTINF:4,\nseg0.ts\n#EXT-X-ENDLIST\n",
    );
    routes.single("/seg0.ts", "x");
    let server = spawn_server(routes);
    let dir = tempfile::tempdir().unwrap();
    let err = run(
        &StreamEngine::new(),
        StreamKind::Hls,
        &request(&server, "/media.m3u8", dir.path().join("drm")),
    )
    .unwrap_err();
    assert!(matches!(err, siphon_engine_stream::StreamError::Drm(_)));
    assert_eq!(server.hit_count("/seg0.ts"), 0, "DRM 拒绝后不得抓取分片");
}

// ---------------------------------------------------------------- DASH

#[test]
fn dash_init_plus_segments() {
    let routes = Routes::default();
    routes.single(
        "/manifest.mpd",
        r#"<?xml version="1.0"?>
<MPD mediaPresentationDuration="PT8S">
 <Period>
  <AdaptationSet mimeType="video/mp4">
   <Representation id="v" bandwidth="1000">
    <SegmentTemplate timescale="1000" duration="4000" startNumber="1"
                     initialization="init.mp4" media="seg$Number$.m4s"/>
   </Representation>
  </AdaptationSet>
 </Period>
</MPD>
"#,
    );
    routes.single("/init.mp4", "INIT");
    routes.single("/seg1.m4s", "AA");
    routes.single("/seg2.m4s", "BB");
    let server = spawn_server(routes);
    let dir = tempfile::tempdir().unwrap();

    run(
        &StreamEngine::new(),
        StreamKind::Dash,
        &request(&server, "/manifest.mpd", dir.path().join("dash")),
    )
    .unwrap();
    assert_eq!(
        std::fs::read(dir.path().join("dash.mp4")).unwrap(),
        b"INITAABB"
    );
}

// ---------------------------------------------------------------- 续传 / 直播

#[test]
fn hls_resumes_from_recorded_segment() {
    let routes = Routes::default();
    routes.single(
        "/media.m3u8",
        "#EXTM3U\n#EXTINF:4,\nseg0.ts\n#EXTINF:4,\nseg1.ts\n#EXT-X-ENDLIST\n",
    );
    routes.single("/seg0.ts", "AAAA");
    // 第一次：seg1 缺失（404），预期在写完 seg0 后失败并留下续传记录。
    let server = spawn_server(routes.clone());
    let dir = tempfile::tempdir().unwrap();
    let dest = dir.path().join("resume");
    let engine = StreamEngine::new();
    let req = request(&server, "/media.m3u8", dest.clone());
    let first = run(&engine, StreamKind::Hls, &req);
    assert!(first.is_err(), "缺分片必须报错");
    assert_eq!(
        std::fs::read(dir.path().join("resume.ts")).unwrap(),
        b"AAAA"
    );
    assert!(sidecar_path(&dir.path().join("resume.ts")).exists());

    // 第二次：补上 seg1，应从第 2 个分片继续，不重复抓 seg0。
    routes.single("/seg1.ts", "BBBB");
    let second = run(&engine, StreamKind::Hls, &req).unwrap();
    assert_eq!(second.resumed_from, 1);
    assert_eq!(server.hit_count("/seg0.ts"), 1, "已写分片不得重下");
    assert_eq!(
        std::fs::read(dir.path().join("resume.ts")).unwrap(),
        b"AAAABBBB"
    );
    assert!(!sidecar_path(&dir.path().join("resume.ts")).exists());
}

#[test]
fn hls_live_polls_until_endlist() {
    let routes = Routes::default();
    // 第一次返回不含 ENDLIST 的窗口；之后返回多一个分片并收尾。
    routes.sequence(
        "/live.m3u8",
        &[
            "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:0\n#EXTINF:2,\nseg0.ts\n",
            "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:0\n#EXTINF:2,\nseg0.ts\n#EXTINF:2,\nseg1.ts\n#EXT-X-ENDLIST\n",
        ],
    );
    routes.single("/seg0.ts", "AAA");
    routes.single("/seg1.ts", "BBB");
    let server = spawn_server(routes);
    let dir = tempfile::tempdir().unwrap();

    let mut req = request(&server, "/live.m3u8", dir.path().join("live"));
    req.live_poll = Duration::from_millis(50);
    req.max_live_polls = Some(5);
    let out = run(&StreamEngine::new(), StreamKind::Hls, &req).unwrap();
    assert!(!out.cancelled);
    assert_eq!(
        std::fs::read(dir.path().join("live.ts")).unwrap(),
        b"AAABBB"
    );
    assert_eq!(out.segments, 2);
}

#[test]
fn hls_pause_token_stops_before_next_chunk() {
    let routes = Routes::default();
    let mut playlist = String::from("#EXTM3U\n");
    for i in 0..6 {
        playlist.push_str(&format!("#EXTINF:1,\ns{i}.ts\n"));
        routes.single(&format!("/s{i}.ts"), format!("seg{i}"));
    }
    playlist.push_str("#EXT-X-ENDLIST\n");
    routes.single("/media.m3u8", playlist);
    let server = spawn_server(routes);
    let dir = tempfile::tempdir().unwrap();
    let mut req = request(&server, "/media.m3u8", dir.path().join("paused"));
    req.concurrency = 1;
    let cancel = Cancel::default();
    cancel.cancel(); // 一开始就取消：一块都不该下
    let out = StreamEngine::new()
        .download(StreamKind::Hls, &req, &cancel, &mut |_| {})
        .unwrap();
    assert!(out.cancelled);
    assert_eq!(out.bytes, 0);
}

#[test]
fn fingerprint_changes_with_segment_list() {
    let a = SegmentRequest::new(Uri::parse("https://a.example/1.ts").unwrap());
    let b = SegmentRequest::new(Uri::parse("https://a.example/2.ts").unwrap());
    assert_ne!(
        fingerprint(std::slice::from_ref(&a)),
        fingerprint(std::slice::from_ref(&b))
    );
    assert_eq!(
        fingerprint(&[a]),
        fingerprint(&[SegmentRequest::new(
            Uri::parse("https://a.example/1.ts").unwrap()
        )])
    );
}
