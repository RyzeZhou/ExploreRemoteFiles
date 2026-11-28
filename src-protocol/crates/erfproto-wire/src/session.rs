//! 握手协商与 L0 降级策略（草案 §5、§9）。
use crate::frame::{status, ProtocolError, Result};
use crate::hello::{HelloAck, HelloRequest, Limits, Semantic};

pub const MAJOR: u32 = 1;
pub const SERVER_NAME: &str = "erf-xfer-agent/0.1";
pub const TEMP_NAMESPACE: &str = ".erf-part-";

pub fn parse_caps(s: &str) -> Result<u64> {
    u64::from_str_radix(s.trim_start_matches("0x"), 16)
        .map_err(|_| ProtocolError::new(status::PROTOCOL, "caps 非法"))
}

pub fn format_caps(c: u64) -> String {
    format!("0x{c:016X}")
}

/// 版本规则：major 不符断开；minor 高者容忍低者。能力取交集（未知位自然掩掉）；limits 取双方较小。
pub fn accept(
    req: &HelloRequest,
    server_caps: u64,
    semantic: Semantic,
    server_limits: &Limits,
    session_id: &str,
) -> Result<HelloAck> {
    if req.v.len() < 2 || req.v[0] != MAJOR {
        return Err(ProtocolError::new(status::PROTOCOL, format!("major 版本不符（要 {MAJOR}）")));
    }
    let want = parse_caps(&req.caps_want)?;
    let negotiated = want & server_caps;
    let limits = Limits {
        max_frame: req.limits.max_frame.min(server_limits.max_frame),
        max_streams: req.limits.max_streams.min(server_limits.max_streams),
        max_batch_files: req.limits.max_batch_files.min(server_limits.max_batch_files),
        max_batch_bytes: req.limits.max_batch_bytes.min(server_limits.max_batch_bytes),
        block_size: req.limits.block_size.min(server_limits.block_size),
        max_inflight_bytes: req.limits.max_inflight_bytes.min(server_limits.max_inflight_bytes),
    };
    Ok(HelloAck {
        v: vec![MAJOR, req.v[1]],
        server: SERVER_NAME.into(),
        caps: format_caps(negotiated),
        semantic,
        limits,
        session_id: session_id.into(),
        temp_namespace: TEMP_NAMESPACE.into(),
    })
}

/// L0 兼容档：握手失败回退标准 SFTP 时的保守能力与显式禁用清单（继承旧计划兼容回退初衷）。
pub mod tier {
    use crate::frame::caps;

    pub const L0_CAPS: u64 = caps::ATOMIC_RENAME | caps::SET_MTIME | caps::SYMLINK | caps::POSIX_PERM;

    /// 每条给界面标灰口径，不静默假装支持（草案 §9）。
    pub fn l0_disabled() -> Vec<(u64, &'static str)> {
        vec![
            (caps::BATCH_STAT, "扫描走 readdir，无批量 stat"),
            (caps::BATCH_WRITE, "服务器未启用 ERF agent，小文件逐个传输"),
            (caps::BLOCK_HASH, "需要 ERF agent"),
            (caps::CDC, "需要 ERF agent"),
            (caps::BYTE_RESUME, "仅支持文件级续传"),
            (caps::CHANGE_EVENTS, "同步模式需要 ERF agent"),
            (caps::SPACE_QUERY, "预检不可用则保守处理"),
            (caps::MULTI_STREAM, "L0 用多会话替代"),
            (caps::PAUSE, "暂停将在当前请求完成后生效"),
            (caps::THROTTLE, "调速将在当前请求完成后生效"),
            (caps::SERVER_COPY, "需要 ERF agent"),
            (caps::TRASH, "SFTP 无通用回收站"),
        ]
    }
}