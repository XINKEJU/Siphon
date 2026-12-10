//! eDonkey / eMule **客户端到客户端 TCP 传输**。
//!
//! 移植自 `macos/Sources/Siphon/Engines/ED2K/NativeED2KBackend.swift` 的
//! `transfer` / `drainPeer` / `discoverSources` 三条路径：
//!
//! 1. HELLO（0xE3/0x01）+ eMule info（0xC5/0x01），读 HELLOANSWER（0x4C）；
//! 2. STARTUPLOADREQ（0x54），读 ACCEPTUPLOADREQ（0x55）；
//! 3. REQUESTPARTS（0x47）按每批 3 个 180 KiB 块请求，读 SENDINGPART（0x46）；
//! 4. 按绝对偏移写入目标文件、回调进度、校验文件大小；
//! 5. 完成后按链接哈希校验整文件，不匹配则改名为 `<dest>.corrupt` 并报错；
//! 6. END_OF_DOWNLOAD（0x49）。
//!
//! 链接自带 `|sources,host:port|` 时直接使用；没有源且配置了服务器时，走
//! OP_GETSOURCES / OP_FOUND_SOURCES 寻源。与 Swift 版一样，本模块不做 Kad 寻源；
//! 完成时会校验整文件哈希——损坏文件改名隔离，不会被当作成品留在目标路径。
//!
//! # 与 Swift 版的差异
//!
//! - 同步阻塞实现（`std::net` + 调用方线程），对应 Swift 的专用 `DispatchQueue`；
//!   本 crate 不引入 tokio。
//! - 取消用 [`Cancel`]（`Arc<AtomicBool>`）而不是按哈希记录的集合：一次
//!   [`Ed2kClient::download`] 对应一个令牌。
//! - 不移植 `SpeedLimitController` 令牌桶：本 crate 没有全局限速器，速率通过
//!   [`Progress::speed`] 暴露给调用方。
//! - 不移植 `DiskSpaceGuard` 预检：直接 `set_len` 预分配，写入失败返回
//!   [`Ed2kError::Io`]。
//! - 未实现 Kad（UDP DHT）、协议混淆/加密、AICH hashset、源交换与信用系统；
//!   无源链接会明确返回 [`Ed2kError::NoSources`]，绝不伪造字节。

use std::fs::{self, File, OpenOptions};
use std::io::{Read, Seek, SeekFrom, Write};
use std::net::{TcpStream, ToSocketAddrs};
use std::path::Path;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{Duration, Instant};

use siphon_core::throttle::TokenBucket;

use crate::error::Ed2kError;
use crate::hash::from_hex;
use crate::link::{Ed2kLink, Source};
use crate::protocol::{
    BLOCK_SIZE, Frame, MARKER_EDONKEY, MARKER_EMULE, MARKER_PACKED, MAX_FRAME_SIZE, Messages,
    opcode,
};

/// 默认监听/上报端口，与 Swift 版一致。
pub const LISTEN_PORT: u16 = 4662;

/// 取消令牌：任意线程置位后，后续源与分块不再抓取。
#[derive(Clone, Default)]
pub struct Cancel(Arc<AtomicBool>);

impl Cancel {
    /// 复用外部标志（统一引擎抽象层用）。
    pub fn from_flag(flag: Arc<AtomicBool>) -> Self {
        Self(flag)
    }

    /// 取出内部标志。
    pub fn flag(&self) -> Arc<AtomicBool> {
        Arc::clone(&self.0)
    }

    pub fn cancel(&self) {
        self.0.store(true, Ordering::SeqCst);
    }

    pub fn is_cancelled(&self) -> bool {
        self.0.load(Ordering::SeqCst)
    }

    /// 清除取消标记，让同一个令牌可以重新开始传输。
    pub fn reset(&self) {
        self.0.store(false, Ordering::SeqCst);
    }
}

/// 客户端配置。
#[derive(Clone, Debug)]
pub struct ClientConfig {
    /// 仅用于寻源的 eD2K 服务器；为空表示只用链接内嵌的源。
    pub servers: Vec<Source>,
    pub connect_timeout: Duration,
    pub io_timeout: Duration,
}

impl Default for ClientConfig {
    fn default() -> Self {
        Self {
            servers: Vec::new(),
            connect_timeout: Duration::from_secs(8),
            io_timeout: Duration::from_secs(8),
        }
    }
}

impl ClientConfig {
    pub fn new() -> Self {
        Self::default()
    }
}

/// 进度快照，字段对应 Swift `DownloadProgress` 中 eD2K 会填充的部分。
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Progress {
    pub downloaded: i64,
    pub total: i64,
    pub speed: i64,
    pub connected_peers: usize,
}

/// 一次成功传输的结果。
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Outcome {
    /// 写入的字节数（成功时等于文件大小）。
    pub bytes: i64,
    /// 180 KiB 块数。
    pub blocks: usize,
    /// 真正贡献了分块的源数量。
    pub peers: usize,
}

/// eD2K TCP 客户端。
#[derive(Debug, Default, Clone)]
pub struct Ed2kClient {
    config: ClientConfig,
}

impl Ed2kClient {
    pub fn new() -> Self {
        Self::default()
    }

    /// 使用给定的 eD2K 服务器做源发现。
    pub fn with_servers(servers: Vec<Source>) -> Self {
        Self {
            config: ClientConfig {
                servers,
                ..ClientConfig::default()
            },
        }
    }

    pub fn with_config(config: ClientConfig) -> Self {
        Self { config }
    }

    pub fn config(&self) -> &ClientConfig {
        &self.config
    }

    /// 把 `link` 指向的文件下载到 `destination`。
    ///
    /// 返回 [`Ed2kError::NoSources`] 表示链接无内嵌源且服务器寻源失败；
    /// 返回 [`Ed2kError::Incomplete`] 表示仍有分块未取到（文件已按总大小预分配，
    /// 内容不完整）。取消返回 [`Ed2kError::Cancelled`]。
    /// 下载一个 eD2K 文件。
    ///
    /// `speed_limit` 是字节/秒（`None` / `<= 0` 表示不限速）。限速用令牌桶，
    /// **按块消费**：eD2K 的块是 180 KiB，所以实际速率的下界是「一块 / 桶容量」，
    /// 每小时级别的限速对单个源不再线性生效 —— 这是分块协议的固有限制，
    /// 与 Swift 版一致（那边也是按块 sleep）。
    ///
    /// `limiter` 是调用方持有、可就地改速率的令牌桶（热改限速用）：传了就优先用
    /// 它，`speed_limit` 随之失效。`None` 时按 `speed_limit` 新建。
    pub fn download(
        &self,
        link: &Ed2kLink,
        destination: &Path,
        cancel: &Cancel,
        speed_limit: Option<i64>,
        limiter: Option<Arc<TokenBucket>>,
        progress: &mut dyn FnMut(Progress),
    ) -> Result<Outcome, Ed2kError> {
        let file_hash = from_hex(&link.hash_hex)?;
        if link.file_size <= 0 {
            return Err(Ed2kError::MalformedLink("文件大小为 0".to_string()));
        }
        let total = link.file_size as u64;
        let use64 = total > u64::from(u32::MAX);

        let mut sources = link.sources.clone();
        if sources.is_empty() && !self.config.servers.is_empty() {
            sources = self.discover_sources(&file_hash, total);
        }
        if sources.is_empty() {
            return Err(Ed2kError::NoSources(
                "链接未携带 |sources,host:port|，且未配置可用的 eD2K 服务器；\
                 Kad DHT 引导未实现，无法凭哈希自行寻源"
                    .to_string(),
            ));
        }

        if let Some(parent) = destination.parent()
            && !parent.as_os_str().is_empty()
        {
            fs::create_dir_all(parent)?;
        }
        let mut file = OpenOptions::new()
            .create(true)
            .write(true)
            .truncate(true)
            .open(destination)?;
        // 预分配到最终大小，分块落后可直接按绝对偏移写入。
        file.set_len(total)?;

        let block_size = BLOCK_SIZE as u64;
        let block_count = total.div_ceil(block_size) as usize;
        let mut transfer = Transfer {
            file_hash,
            total,
            use64,
            remaining: vec![true; block_count],
            file: &mut file,
        };

        let mut written = 0i64;
        let mut peers = 0usize;
        let started = Instant::now();
        // 限速：单个源顺序取块，按块消费即可（多源时各源串行，桶是共享的）。
        // 调用方给了可热改的桶就用它 —— 按块消费读的是每块当下的 `limit`，
        // 所以运行中改速率对下一块立刻生效。
        let bucket = match limiter {
            Some(limiter) => {
                limiter.set_limit(speed_limit);
                limiter
            }
            None => Arc::new(TokenBucket::new(speed_limit, Instant::now())),
        };

        for source in &sources {
            if !transfer.has_pending() {
                break;
            }
            if cancel.is_cancelled() {
                return Err(Ed2kError::Cancelled);
            }
            let mut on_bytes = |bytes: i64| {
                bucket.consume(bytes.max(0) as u64);
                written += bytes;
                let elapsed = started.elapsed().as_secs_f64();
                let speed = if elapsed > 0.0 {
                    (written as f64 / elapsed) as i64
                } else {
                    0
                };
                progress(Progress {
                    downloaded: written.min(total as i64),
                    total: total as i64,
                    speed,
                    connected_peers: peers,
                });
            };
            let received = match self.drain_peer(source, &mut transfer, &mut on_bytes) {
                Ok(received) => received,
                Err(Ed2kError::Cancelled) => return Err(Ed2kError::Cancelled),
                // 单个源失败不终止整体，换下一个源（与 Swift 版一致）。
                Err(_) => 0,
            };
            if received > 0 {
                peers += 1;
            }
        }

        transfer.file.flush()?;
        if transfer.has_pending() {
            let missing = transfer
                .remaining
                .iter()
                .filter(|remaining| **remaining)
                .count();
            return Err(Ed2kError::Incomplete(format!(
                "仍有 {missing}/{block_count} 个分块未取到（{} 个源均不可用）",
                sources.len()
            )));
        }
        progress(Progress {
            downloaded: total as i64,
            total: total as i64,
            speed: elapsed_speed(written, started),
            connected_peers: peers,
        });

        // eD2K 的核心保证：完整收完不等于内容正确。整文件哈希必须与链接一致，
        // 否则把成品改名为 `.corrupt` 隔离，避免用户误打开损坏文件。
        let actual = crate::hash::hash_file(destination)?;
        let actual_hex = crate::hash::hex(&actual);
        if !actual_hex.eq_ignore_ascii_case(&link.hash_hex) {
            let mut corrupt = destination.as_os_str().to_os_string();
            corrupt.push(".corrupt");
            let corrupt = std::path::PathBuf::from(corrupt);
            let _ = fs::rename(destination, &corrupt);
            return Err(Ed2kError::HashMismatch {
                expected: link.hash_hex.clone(),
                actual: actual_hex,
            });
        }

        Ok(Outcome {
            bytes: total as i64,
            blocks: block_count,
            peers,
        })
    }

    /// 与一个源交谈到它不再产出分块为止，返回收到的块数。
    fn drain_peer<F: FnMut(i64)>(
        &self,
        source: &Source,
        transfer: &mut Transfer<'_>,
        on_bytes: &mut F,
    ) -> Result<usize, Ed2kError> {
        let mut stream = self.connect(source)?;

        send_frame(&mut stream, &Messages::hello(LISTEN_PORT))?;
        send_frame(&mut stream, &Messages::emule_info())?;

        // 握手：跳过嘈杂帧，直到 HELLOANSWER，最多读 12 帧。
        let mut handshake_ok = false;
        for _ in 0..12 {
            let frame = read_frame(&mut stream)?;
            if frame.marker == MARKER_PACKED {
                continue; // 不支持 zlib 压缩变体
            }
            if frame.opcode == opcode::HELLO_ANSWER || frame.opcode == opcode::HELLO {
                handshake_ok = true;
                break;
            }
            if frame.opcode == opcode::NO_SUCH_FILE {
                return Err(Ed2kError::PeerRejected("无此文件".to_string()));
            }
        }
        if !handshake_ok {
            return Err(Ed2kError::PeerRejected(
                "握手未收到 HELLOANSWER".to_string(),
            ));
        }

        send_frame(&mut stream, &Messages::start_upload(&transfer.file_hash))?;

        let mut accepted = false;
        for _ in 0..12 {
            let frame = read_frame(&mut stream)?;
            if frame.marker == MARKER_PACKED {
                continue;
            }
            if frame.opcode == opcode::ACCEPT_UPLOAD_REQUEST {
                accepted = true;
                break;
            }
            if frame.opcode == opcode::NO_SUCH_FILE {
                return Err(Ed2kError::PeerRejected("无此文件".to_string()));
            }
            // QUEUERANK / FILESTATUS / HASHSETANSWER 等是信息帧，跳过。
        }
        if !accepted {
            return Err(Ed2kError::PeerRejected(
                "未获上传许可（可能在队列中）".to_string(),
            ));
        }

        let mut received = 0usize;
        while transfer.has_pending() {
            let batch = transfer.next_batch();
            let ranges: Vec<(u64, u64)> = batch
                .iter()
                .map(|&index| transfer.range_of(index))
                .collect();
            let request = if transfer.use64 {
                Messages::request_parts_64(&transfer.file_hash, &ranges)
            } else {
                Messages::request_parts(&transfer.file_hash, &ranges)
            };
            send_frame(&mut stream, &request)?;

            let mut got_in_batch = 0usize;
            for _ in 0..batch.len() {
                let frame = read_frame(&mut stream)?;
                if frame.payload.is_empty() {
                    continue;
                }
                let part = match (frame.marker, frame.opcode) {
                    (MARKER_EDONKEY, opcode::SENDING_PART) => Messages::parse_part(&frame.payload)?,
                    (MARKER_EMULE, opcode::SENDING_PART_64) => {
                        Messages::parse_part_64(&frame.payload)?
                    }
                    (_, op)
                        if matches!(
                            op,
                            opcode::OUT_OF_PART_REQUESTS
                                | opcode::QUEUE_RANK
                                | opcode::FILE_STATUS
                                | opcode::HASHSET_ANSWER
                                | opcode::NO_SUCH_FILE
                        ) =>
                    {
                        if op == opcode::NO_SUCH_FILE {
                            return Err(Ed2kError::PeerRejected("无此文件".to_string()));
                        }
                        return Ok(received);
                    }
                    _ => continue,
                };
                if part.file_hash != transfer.file_hash {
                    return Err(Ed2kError::PeerRejected("分块文件哈希不匹配".to_string()));
                }
                let index = (part.start / BLOCK_SIZE as u64) as usize;
                if index >= transfer.remaining.len() || !transfer.remaining[index] {
                    continue;
                }
                let expected = transfer.range_of(index);
                if part.start != expected.0 || part.end != expected.1 || part.end > transfer.total {
                    return Err(Ed2kError::PeerRejected("分块偏移越界".to_string()));
                }
                transfer.file.seek(SeekFrom::Start(part.start))?;
                transfer.file.write_all(&part.data)?;
                transfer.remaining[index] = false;
                received += 1;
                got_in_batch += 1;
                on_bytes(part.data.len() as i64);
            }
            if got_in_batch == 0 {
                break; // 源安静了，让下一个源接手
            }
        }

        let _ = send_frame(&mut stream, &Messages::end_of_download(&transfer.file_hash));
        Ok(received)
    }

    /// 服务器寻源：登录 → 等 IDCHANGE/SERVERIDENT → GETSOURCES → FOUNDSOURCES。
    fn discover_sources(&self, file_hash: &[u8; 16], file_size: u64) -> Vec<Source> {
        for server in &self.config.servers {
            if let Ok(found) = self.discover_from(server, file_hash, file_size)
                && !found.is_empty()
            {
                return found;
            }
        }
        Vec::new()
    }

    fn discover_from(
        &self,
        server: &Source,
        file_hash: &[u8; 16],
        file_size: u64,
    ) -> Result<Vec<Source>, Ed2kError> {
        let mut stream = self.connect(server)?;
        send_frame(&mut stream, &Messages::login(LISTEN_PORT))?;
        for _ in 0..12 {
            let frame = read_frame(&mut stream)?;
            if frame.opcode == opcode::ID_CHANGE || frame.opcode == opcode::SERVER_IDENT {
                break;
            }
        }
        send_frame(
            &mut stream,
            &Messages::request_sources(file_hash, file_size),
        )?;
        for _ in 0..12 {
            let frame = read_frame(&mut stream)?;
            if frame.opcode == opcode::FOUND_SOURCES {
                let found = Messages::parse_sources(&frame.payload);
                if !found.is_empty() {
                    return Ok(found);
                }
            }
        }
        Ok(Vec::new())
    }

    fn connect(&self, source: &Source) -> Result<TcpStream, Ed2kError> {
        let addresses = (source.host.as_str(), source.port)
            .to_socket_addrs()
            .map_err(|error| {
                Ed2kError::ConnectionFailed(format!(
                    "{}:{} 无法解析（{error}）",
                    source.host, source.port
                ))
            })?;
        let mut last_error = None;
        for address in addresses {
            match TcpStream::connect_timeout(&address, self.config.connect_timeout) {
                Ok(stream) => {
                    stream.set_read_timeout(Some(self.config.io_timeout))?;
                    stream.set_write_timeout(Some(self.config.io_timeout))?;
                    return Ok(stream);
                }
                Err(error) => last_error = Some(error),
            }
        }
        let detail = match last_error {
            Some(error) => error.to_string(),
            None => "连接超时或被拒绝".to_string(),
        };
        Err(Ed2kError::ConnectionFailed(format!(
            "{}:{} {detail}",
            source.host, source.port
        )))
    }
}

struct Transfer<'a> {
    file_hash: [u8; 16],
    total: u64,
    use64: bool,
    remaining: Vec<bool>,
    file: &'a mut File,
}

impl Transfer<'_> {
    fn has_pending(&self) -> bool {
        self.remaining.iter().any(|remaining| *remaining)
    }

    fn next_batch(&self) -> Vec<usize> {
        self.remaining
            .iter()
            .enumerate()
            .filter(|(_, remaining)| **remaining)
            .map(|(index, _)| index)
            .take(3)
            .collect()
    }

    fn range_of(&self, index: usize) -> (u64, u64) {
        let start = index as u64 * BLOCK_SIZE as u64;
        (start, (start + BLOCK_SIZE as u64).min(self.total))
    }
}

fn elapsed_speed(written: i64, started: Instant) -> i64 {
    let elapsed = started.elapsed().as_secs_f64();
    if elapsed > 0.0 {
        (written as f64 / elapsed) as i64
    } else {
        0
    }
}

fn send_frame(stream: &mut TcpStream, frame: &Frame) -> Result<(), Ed2kError> {
    stream.write_all(&frame.encode())?;
    Ok(())
}

/// 读取一条长度前缀的 eDonkey 帧。
fn read_frame(stream: &mut TcpStream) -> Result<Frame, Ed2kError> {
    let mut header = [0u8; 5];
    stream.read_exact(&mut header)?;
    let marker = header[0];
    if !matches!(marker, MARKER_EDONKEY | MARKER_EMULE | MARKER_PACKED) {
        return Err(Ed2kError::InvalidMarker(marker));
    }
    let size = u32::from_le_bytes([header[1], header[2], header[3], header[4]]);
    if size == 0 {
        return Err(Ed2kError::TruncatedFrame);
    }
    if size > MAX_FRAME_SIZE {
        return Err(Ed2kError::FrameTooLarge(size));
    }
    let mut body = vec![0u8; size as usize];
    stream.read_exact(&mut body)?;
    let opcode = body[0];
    let payload = body[1..].to_vec();
    Ok(Frame {
        marker,
        opcode,
        payload,
    })
}
