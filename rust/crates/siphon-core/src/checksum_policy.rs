//! 完成后的完整性校验策略。
//!
//! 移植自 `macos/Sources/Siphon/Managers/ChecksumPolicy.swift`。
//!
//! 只有原生 HTTP 引擎会在上报完成**之前**内联校验用户提供的校验和。其余全部
//! 引擎 —— curl、HLS/DASH、SSH/挂载、BT/Metalink/SFTP、eD2K、`file:`/`data:`，
//! 以及**虽然标成 `.native` 但实际走 yt-dlp** 的任务 —— 都必须在这里补一次
//! store 侧校验。
//!
//! 回归背景：旧的白名单只覆盖 curl/HLS/DASH/SSH/mount，于是 BT、eD2K、
//! `file:`/`data:` 与 yt-dlp 任务即使文件已损坏、用户明确给了校验和，也会被
//! 报成「已完成」。

/// 校验结果。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Outcome {
    Verified,
    Mismatched,
    /// 规格无法解析（未知算法、长度不对等）—— 必须**响亮地失败**，不能跳过。
    Unverifiable,
}

/// 是否需要在完成后补一次校验和。
///
/// `checksum` 为空（`None` 或空串）时不需要；注意**纯空白不算空** ——
/// 畸形的规格必须走到校验器里失败，而不是被悄悄跳过。
pub fn needs_post_completion_checksum(
    is_native: bool,
    ytdlp: bool,
    checksum: Option<&str>,
) -> bool {
    let Some(spec) = checksum else { return false };
    if spec.is_empty() {
        return false;
    }
    !is_native || ytdlp
}

#[cfg(test)]
mod tests {
    use super::*;

    fn needs(is_native: bool, ytdlp: bool, spec: Option<&str>) -> bool {
        needs_post_completion_checksum(is_native, ytdlp, spec)
    }

    #[test]
    fn matches_swift_vectors() {
        // 原生引擎内联校验。
        assert!(!needs(true, false, Some("sha256:abc")));
        // yt-dlp 任务标成 native，但不是原生 HTTP 引擎。
        assert!(needs(true, true, Some("sha256:abc")));
        assert!(needs(false, false, Some("sha256:abc")));
        assert!(needs(false, false, Some("deadbeef")));
        assert!(!needs(false, false, None));
        assert!(!needs(false, false, Some("")));
        // 畸形规格必须浮出为失败，不能被跳过。
        assert!(needs(false, false, Some("   ")));
    }
}
