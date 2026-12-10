//! BitTorrent 引擎错误。

use std::io;
use std::time::Duration;

/// BT 会话创建、种子操作与等待过程中的失败。
#[derive(Debug, thiserror::Error)]
pub enum BtError {
    /// 无法创建内部 tokio 运行时。
    #[error("无法创建 BT 运行时：{0}")]
    Runtime(String),
    /// 创建或操作 librqbit 会话失败。
    #[error("BT 会话失败：{0}")]
    Session(String),
    /// 添乘、暂停、删除等种子操作失败。
    #[error("BT 种子操作失败：{0}")]
    Torrent(String),
    /// 传入的 id 不属于当前会话。
    #[error("BT 会话中不存在 id={0} 的种子")]
    NotFound(usize),
    /// 磁力链接格式不合法。
    #[error("不是有效的磁力链接：{0}")]
    InvalidMagnet(String),
    /// 文件选择为空：至少保留一个文件。
    #[error("文件选择不能为空")]
    EmptySelection,
    /// 等待完成超时。
    #[error("等待 BT 任务完成超时（{0:?}）")]
    Timeout(Duration),
    /// 本地目录或文件操作失败。
    #[error("BT 本地 I/O 失败：{0}")]
    Io(#[from] io::Error),
}
