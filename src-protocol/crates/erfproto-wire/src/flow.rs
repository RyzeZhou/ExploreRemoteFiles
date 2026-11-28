//! 传输流控控制帧载荷（草案 §3 / §4.2 / §5）。控制帧＝UTF-8 JSON，键名即字段名。
//! 这三者是协议「传输协商与优化」的核心原语：
//!   PING/PONG       —— 带时间戳回声测 RTT；
//!   WINDOW_UPDATE   —— 信用回填：服务端确认落盘后归还发送预算，客户端据此滑动在途窗口；
//!   STATS           —— 可观测快照，定位「24 KiB 窗口」那类靠猜的成本不该再有（草案 §3）。
use serde::{Deserialize, Serialize};

/// PING 携带发送方时间戳（ns），PONG 原样回声。RTT＝收到 PONG 的本地时刻 − timestamp_ns。
/// 用同一结构体承载两帧，避免回声时改字段。
#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
pub struct PingPong {
    pub timestamp_ns: u64,
}

/// 信用回填（草案 §3 WINDOW_UPDATE）。stream_id=0 表示整个会话的共享预算。
/// credit_bytes＝本次新增的可发字节（增量信用，不是累计水位）——客户端把它加进可用窗口。
/// 服务端只在确认字节已落盘（或已可安全丢弃）后回填，保证在途量真实受控。
#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
pub struct WindowUpdate {
    pub stream_id: u32,
    pub credit_bytes: u64,
}

/// 可观测快照（草案 §3 STATS）。单调累计量 + 瞬时估计量，第三方/界面据此画进度与诊断。
#[derive(Debug, Clone, Copy, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct Stats {
    pub bytes_sent: u64,
    pub bytes_acked: u64,
    pub blocks_sent: u64,
    pub batches: u64,
    /// 瞬时已发未确认字节（应 ≤ 协商 max_inflight_bytes）。
    pub inflight_bytes: u64,
    /// 最近 RTT 估计（ns）。
    pub rtt_ns: u64,
    /// 带宽估计（bytes/s，EWMA）。
    pub bandwidth_bps: u64,
    /// 当前发送预算（字节）＝BDP 自适应夹取后的在途上限。
    pub window_bytes: u64,
}

#[cfg(test)]
mod tests {
    use super::*;

    fn roundtrip<T: serde::Serialize + serde::de::DeserializeOwned + PartialEq + std::fmt::Debug>(v: &T) {
        let json = serde_json::to_vec(v).unwrap();
        let back: T = serde_json::from_slice(&json).unwrap();
        assert_eq!(&back, v);
    }

    #[test]
    fn pingpong_echo_roundtrip() {
        let p = PingPong { timestamp_ns: 1_700_000_000_123_456_789 };
        roundtrip(&p);
        // PONG 原样回声：同一时间戳，RTT 由接收方本地时钟差算出
        let pong = PingPong { timestamp_ns: p.timestamp_ns };
        assert_eq!(pong.timestamp_ns, p.timestamp_ns);
    }

    #[test]
    fn window_update_incremental_credit() {
        let w = WindowUpdate { stream_id: 3, credit_bytes: 131_072 };
        roundtrip(&w);
        let session_wide = WindowUpdate { stream_id: 0, credit_bytes: 4_194_304 };
        roundtrip(&session_wide);
    }

    #[test]
    fn stats_roundtrip_and_keys() {
        let s = Stats {
            bytes_sent: 1_000_000,
            bytes_acked: 900_000,
            blocks_sent: 8,
            batches: 2,
            inflight_bytes: 100_000,
            rtt_ns: 41_000_000,
            bandwidth_bps: 6_250_000,
            window_bytes: 393_216,
        };
        roundtrip(&s);
        let json = serde_json::to_string(&s).unwrap();
        assert!(json.contains("\"inflight_bytes\""));
        assert!(json.contains("\"window_bytes\""));
        assert!(json.contains("\"bandwidth_bps\""));
    }
}