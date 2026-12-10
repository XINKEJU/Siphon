//! eD2K 端到端测试：用 `std::net::TcpListener` 起一个独立的 eDonkey peer
//! （以及一个只负责寻源的服务器），跑完整流程：
//! HELLO 握手 → 上传许可 → 180 KiB 分块请求/接收 → 落盘 → 进度回调 → 哈希校验。
//!
//! 与 Swift 的 `ED2KNativeTests` 一样，peer 用独立的帧编解码实现，避免客户端与
//! mock 共享同一个 bug。

use std::io::{self, Read, Write};
use std::net::{TcpListener, TcpStream};
use std::path::PathBuf;
use std::thread;
use std::time::Duration;

use siphon_engine_ed2k::{
    Cancel, Ed2kClient, Ed2kError, Progress, Source, ed2k_hash, hash_hex, parse_link, verify_file,
};

const BLOCK: usize = 180 * 1024;
const MARKER_EDONKEY: u8 = 0xE3;
const MARKER_EMULE: u8 = 0xC5;

fn encode_frame(marker: u8, opcode: u8, payload: &[u8]) -> Vec<u8> {
    let mut out = Vec::with_capacity(6 + payload.len());
    out.push(marker);
    out.extend_from_slice(&(1 + payload.len() as u32).to_le_bytes());
    out.push(opcode);
    out.extend_from_slice(payload);
    out
}

/// 测试侧独立实现的长度前缀读取；EOF / 连接重置返回 `None`。
fn read_frame(stream: &mut TcpStream) -> io::Result<Option<(u8, u8, Vec<u8>)>> {
    let mut header = [0u8; 5];
    if let Err(error) = stream.read_exact(&mut header) {
        if matches!(
            error.kind(),
            io::ErrorKind::UnexpectedEof | io::ErrorKind::ConnectionReset
        ) {
            return Ok(None);
        }
        return Err(error);
    }
    let marker = header[0];
    let size = u32::from_le_bytes([header[1], header[2], header[3], header[4]]);
    let mut body = vec![0u8; size as usize];
    stream.read_exact(&mut body)?;
    Ok(Some((marker, body[0], body[1..].to_vec())))
}

fn u32_at(payload: &[u8], offset: usize) -> u32 {
    u32::from_le_bytes([
        payload[offset],
        payload[offset + 1],
        payload[offset + 2],
        payload[offset + 3],
    ])
}

fn u64_at(payload: &[u8], offset: usize) -> u64 {
    let mut bytes = [0u8; 8];
    bytes.copy_from_slice(&payload[offset..offset + 8]);
    u64::from_le_bytes(bytes)
}

fn serve_parts_32(stream: &mut TcpStream, payload: &[u8], data: &[u8]) -> io::Result<()> {
    if payload.len() < 40 {
        return Ok(());
    }
    let hash = &payload[..16];
    for index in 0..3 {
        let start = u32_at(payload, 16 + index * 4) as usize;
        let end = u32_at(payload, 28 + index * 4) as usize;
        if end <= start || end > data.len() {
            continue;
        }
        let mut body = Vec::with_capacity(24 + end - start);
        body.extend_from_slice(hash);
        body.extend_from_slice(&(start as u32).to_le_bytes());
        body.extend_from_slice(&(end as u32).to_le_bytes());
        body.extend_from_slice(&data[start..end]);
        stream.write_all(&encode_frame(MARKER_EDONKEY, 0x46, &body))?;
    }
    Ok(())
}

fn serve_parts_64(stream: &mut TcpStream, payload: &[u8], data: &[u8]) -> io::Result<()> {
    if payload.len() < 64 {
        return Ok(());
    }
    let hash = &payload[..16];
    for index in 0..3 {
        let start = u64_at(payload, 16 + index * 8) as usize;
        let end = u64_at(payload, 40 + index * 8) as usize;
        if end <= start || end > data.len() {
            continue;
        }
        let mut body = Vec::with_capacity(32 + end - start);
        body.extend_from_slice(hash);
        body.extend_from_slice(&(start as u64).to_le_bytes());
        body.extend_from_slice(&(end as u64).to_le_bytes());
        body.extend_from_slice(&data[start..end]);
        stream.write_all(&encode_frame(MARKER_EMULE, 0xA2, &body))?;
    }
    Ok(())
}

/// 起一个 eDonkey peer，返回端口与线程句柄。
fn spawn_peer(data: Vec<u8>) -> (u16, thread::JoinHandle<()>) {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let port = listener.local_addr().unwrap().port();
    let handle = thread::spawn(move || {
        let (mut stream, _) = listener.accept().unwrap();
        stream
            .set_read_timeout(Some(Duration::from_secs(10)))
            .unwrap();
        while let Ok(Some((marker, opcode, payload))) = read_frame(&mut stream) {
            let result = match (marker, opcode) {
                (MARKER_EDONKEY, 0x01) => {
                    stream.write_all(&encode_frame(MARKER_EDONKEY, 0x4C, &[]))
                }
                (MARKER_EMULE, 0x01) => Ok(()),
                (MARKER_EDONKEY, 0x54) => {
                    stream.write_all(&encode_frame(MARKER_EDONKEY, 0x55, &[]))
                }
                (MARKER_EDONKEY, 0x47) => serve_parts_32(&mut stream, &payload, &data),
                (MARKER_EMULE, 0xA3) => serve_parts_64(&mut stream, &payload, &data),
                (MARKER_EDONKEY, 0x49) => break,
                _ => Ok(()),
            };
            if result.is_err() {
                break;
            }
        }
    });
    (port, handle)
}

/// 起一个只处理 LOGIN / GETSOURCES 的 eD2K 服务器，返回端口与线程句柄。
fn spawn_source_server(peer_port: u16) -> (u16, thread::JoinHandle<()>) {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let port = listener.local_addr().unwrap().port();
    let handle = thread::spawn(move || {
        let (mut stream, _) = listener.accept().unwrap();
        stream
            .set_read_timeout(Some(Duration::from_secs(10)))
            .unwrap();
        while let Ok(Some((_, opcode, payload))) = read_frame(&mut stream) {
            match opcode {
                0x01 => {
                    // IDCHANGE：客户端收到后停止等待登录握手。
                    let body = 12345u32.to_le_bytes();
                    if stream
                        .write_all(&encode_frame(MARKER_EDONKEY, 0x40, &body))
                        .is_err()
                    {
                        break;
                    }
                }
                0x19 => {
                    // FOUNDSOURCES：<hash 16><count 1><127.0.0.1><port LE>
                    let mut body = payload[..16].to_vec();
                    body.push(1);
                    body.extend_from_slice(&[127, 0, 0, 1]);
                    body.extend_from_slice(&peer_port.to_le_bytes());
                    if stream
                        .write_all(&encode_frame(MARKER_EDONKEY, 0x42, &body))
                        .is_err()
                    {
                        break;
                    }
                }
                _ => {}
            }
        }
    });
    (port, handle)
}

fn sample_data() -> Vec<u8> {
    let size = BLOCK * 4 + 777;
    (0..size).map(|index| (index % 251) as u8).collect()
}

fn link_for(data: &[u8], sources: &str) -> siphon_engine_ed2k::Ed2kLink {
    let digest = hash_hex(&ed2k_hash(data));
    let raw = format!(
        "ed2k://|file|source.bin|{}|{}|/{}",
        data.len(),
        digest,
        sources
    );
    parse_link(&raw).expect("测试链接")
}

fn dest_in(dir: &tempfile::TempDir) -> PathBuf {
    dir.path().join("downloaded.bin")
}

#[test]
fn downloads_blocks_from_local_peer_and_writes_file() {
    let data = sample_data();
    let digest = hash_hex(&ed2k_hash(&data));
    let (port, peer) = spawn_peer(data.clone());
    let link = link_for(&data, &format!("|sources,127.0.0.1:{port}|/"));
    assert_eq!(link.sources.len(), 1);
    assert_eq!(link.sources[0].port, port);
    assert_eq!(link.file_size, data.len() as i64);

    let dir = tempfile::tempdir().unwrap();
    let dest = dest_in(&dir);
    let cancel = Cancel::default();
    let mut events: Vec<Progress> = Vec::new();
    let outcome = Ed2kClient::new()
        .download(&link, &dest, &cancel, None, None, &mut |progress| {
            events.push(progress)
        })
        .expect("本地 peer 下载必须成功");
    peer.join().unwrap();

    assert_eq!(outcome.bytes, data.len() as i64);
    assert_eq!(outcome.blocks, 5, "4 个整块 + 1 个不足块");
    assert_eq!(outcome.peers, 1);
    assert_eq!(std::fs::read(&dest).unwrap(), data, "落盘字节完全一致");
    assert!(
        verify_file(&dest, &digest).unwrap(),
        "最终文件通过 eD2K 哈希校验"
    );

    assert!(!events.is_empty(), "进度回调必须触发");
    let last = events.last().unwrap();
    assert_eq!(last.total, data.len() as i64);
    assert_eq!(last.downloaded, data.len() as i64, "进度到达 100%");
    assert!(last.connected_peers >= 1, "进度报告已连接源");
}

#[test]
fn discovers_sources_from_server_then_downloads() {
    let mut data = vec![0x42u8; BLOCK];
    data.resize(BLOCK + 321, 0x24);
    let digest = hash_hex(&ed2k_hash(&data));
    let (peer_port, peer) = spawn_peer(data.clone());
    let (server_port, server) = spawn_source_server(peer_port);
    let link = link_for(&data, "");
    assert!(link.sources.is_empty(), "链接本身不带源");

    let dir = tempfile::tempdir().unwrap();
    let dest = dest_in(&dir);
    let client = Ed2kClient::with_servers(vec![Source {
        host: "127.0.0.1".to_string(),
        port: server_port,
    }]);
    let outcome = client
        .download(&link, &dest, &Cancel::default(), None, None, &mut |_| {})
        .expect("服务器寻源后必须能下载");
    peer.join().unwrap();
    server.join().unwrap();

    assert_eq!(outcome.bytes, data.len() as i64);
    assert_eq!(std::fs::read(&dest).unwrap(), data);
    assert!(verify_file(&dest, &digest).unwrap());
}

#[test]
fn source_less_link_fails_explicitly_without_output() {
    let data = sample_data();
    let link = link_for(&data, "");
    let dir = tempfile::tempdir().unwrap();
    let dest = dest_in(&dir);
    let error = Ed2kClient::new()
        .download(&link, &dest, &Cancel::default(), None, None, &mut |_| {})
        .unwrap_err();
    assert!(
        matches!(error, Ed2kError::NoSources(_)),
        "无源必须显式失败，而不是伪造成功：{error}"
    );
    assert!(!dest.exists(), "失败传输不得创建输出文件");
}

#[test]
fn cancelled_before_start_stops_immediately() {
    let data = sample_data();
    let link = link_for(&data, "|sources,127.0.0.1:1|/");
    let dir = tempfile::tempdir().unwrap();
    let cancel = Cancel::default();
    cancel.cancel();
    let error = Ed2kClient::new()
        .download(&link, &dest_in(&dir), &cancel, None, None, &mut |_| {})
        .unwrap_err();
    assert!(matches!(error, Ed2kError::Cancelled), "{error}");
}

#[test]
fn cancel_can_be_reset_for_restart() {
    let cancel = Cancel::default();
    cancel.cancel();
    assert!(cancel.is_cancelled());
    cancel.reset();
    assert!(!cancel.is_cancelled());
}

/// 完整收完但内容被破坏：必须报哈希不匹配，并把成品改名 `.corrupt` 隔离，
/// 不能在目标路径留下一个「看起来已完成」的坏文件。
#[test]
fn hash_mismatch_is_isolated_as_corrupt_file() {
    let good = sample_data();
    let mut corrupt = good.clone();
    corrupt[0] ^= 0xFF;
    let (port, peer) = spawn_peer(corrupt);
    let link = link_for(&good, &format!("|sources,127.0.0.1:{port}|/"));
    let dir = tempfile::tempdir().unwrap();
    let dest = dest_in(&dir);

    let err = Ed2kClient::new()
        .download(&link, &dest, &Cancel::default(), None, None, &mut |_| {})
        .unwrap_err();
    assert!(matches!(err, Ed2kError::HashMismatch { .. }), "got {err:?}");
    assert!(!dest.exists(), "损坏文件不能留在目标路径");
    let isolated = PathBuf::from(format!("{}.corrupt", dest.display()));
    assert!(isolated.exists(), "损坏文件应改名 .corrupt");
    peer.join().unwrap();
}

#[test]
fn a_speed_limit_slows_the_transfer_down() {
    // 一个整块（180 KiB）配 512 KiB/s：理论 0.35 s。断言下界而不是精确值，
    // 因此不会因为机器快慢而抖；不限速的同一份数据在毫秒级完成。
    let data = vec![0x5Au8; BLOCK];
    let digest = hash_hex(&ed2k_hash(&data));
    let (port, peer) = spawn_peer(data.clone());
    let link = link_for(&data, &format!("|sources,127.0.0.1:{port}|/"));
    let dir = tempfile::tempdir().unwrap();
    let dest = dest_in(&dir);

    let started = std::time::Instant::now();
    let outcome = Ed2kClient::new()
        .download(
            &link,
            &dest,
            &Cancel::default(),
            Some(512 * 1024),
            None,
            &mut |_| {},
        )
        .expect("限速下载仍必须成功");
    let elapsed = started.elapsed();
    peer.join().unwrap();

    assert_eq!(outcome.bytes, data.len() as i64);
    assert_eq!(std::fs::read(&dest).unwrap(), data, "限速不影响落盘内容");
    assert!(verify_file(&dest, &digest).unwrap());
    assert!(
        elapsed >= std::time::Duration::from_millis(250),
        "限速应当真的拖慢传输，实测 {elapsed:?}"
    );
}
