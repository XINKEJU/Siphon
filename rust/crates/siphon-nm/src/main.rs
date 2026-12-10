//! `siphon-nm` 可执行入口：stdin 逐帧读，stdout 逐帧写。
//!
//! 视频类消息可能在控制面等待 yt-dlp 数秒，必须放到独立线程，避免后续
//! 浏览器消息在stdin 读循环里排队超时。stdin EOF 后等待在途视频写完再退出。

use std::io;
use std::sync::Arc;
use std::thread;

use siphon_nm::framing::{FrameError, read_message};
use siphon_nm::gateway::{CommandLauncher, Gateway, GatewayConfig, NoopLauncher};
use siphon_nm::token::{TokenCache, TokenSource};
use siphon_nm::transport::{ControlClient, HttpControlClient};

fn main() {
    let config = GatewayConfig::from_env();
    let client: Arc<dyn ControlClient> = Arc::new(HttpControlClient::new(config.control_port));
    let tokens = Arc::new(TokenCache::new(TokenSource::from_env()));
    let launcher: Arc<dyn siphon_nm::gateway::AppLauncher> = match CommandLauncher::from_env() {
        Some(launcher) => Arc::new(launcher),
        None => Arc::new(NoopLauncher),
    };
    let gateway: Arc<Gateway<io::Stdout>> = Arc::new(Gateway::<io::Stdout>::with_stdout(
        client, tokens, launcher, config,
    ));

    let mut stdin = io::stdin();
    let mut pending = Vec::new();
    loop {
        match read_message(&mut stdin) {
            Ok(Some(message)) => {
                if Gateway::<io::Stdout>::is_video_handoff(&message) {
                    let worker = Arc::clone(&gateway);
                    pending.push(thread::spawn(move || worker.handle(&message)));
                } else {
                    gateway.handle(&message);
                }
            }
            Ok(None) => break,
            Err(error) => {
                report_frame_error(&error);
                break;
            }
        }
    }
    for worker in pending {
        let _ = worker.join();
    }
}

fn report_frame_error(error: &FrameError) {
    // 诊断写到 stderr 而非 stdout：stdout 只承载协议帧，混写会破坏帧边界。
    eprintln!("siphon-nm: {error}");
}
