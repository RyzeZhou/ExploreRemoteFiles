//! 传输流控：信用在途窗口 + BDP 自适应发送预算（草案 §3）。
//!
//! 最贵的一课：单流吞吐 ≈ 在途字节 ÷ RTT。Dropbear 24 KiB 窗口 → 0.4 MB/s，
//! 1 MiB → 5.33 MB/s 跑满 50M 上联。所以窗口绝不硬编码，按 BDP 自适应。
//!
//! 分工：
//!   - [`CreditWindow`] 是背压闸：已发未确认字节不得超上限；服务端 WINDOW_UPDATE 回填信用。
//!     它属于传输层（Target），引擎靠 `data()` 返回 None 流式发送，背压在这里生效。
//!   - [`BdpEstimator`] 是大脑：PING/PONG 测 RTT、ACK 速率估带宽（EWMA），
//!     预算 = 带宽 × RTT × 1.5，夹在 [64 KiB, 64 MiB]，再夹到协商上限，且至少容得下一块。
//!
//! 本模块是纯逻辑，可脱离网络单测；真实 RTT/带宽来自主机侧 WSL 的 PING/PONG 与 ACK。

use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::Mutex;
use std::time::Duration;

/// 预算硬下限/上限（草案 §3）。下限保证低 BDP 链路也不至于停等；上限防内存失控。
pub const MIN_WINDOW: u64 = 65_536; // 64 KiB
pub const MAX_WINDOW: u64 = 67_108_864; // 64 MiB
/// 初始预算（尚无 RTT/带宽样本时）。不是 24 KiB——那是教训里的反例。
pub const INITIAL_WINDOW: u64 = 262_144; // 256 KiB
/// BDP 余量系数：略大于带宽×RTT，容忍估计抖动，避免窗口贴着 BDP 跑不满。
const FACTOR: f64 = 1.5;
/// EWMA 平滑系数（新样本权重）。
const ALPHA: f64 = 0.25;

/// 信用在途窗口（线程安全）。acquire 占信用、release 回填；在途量恒 ≤ 上限。
#[derive(Debug)]
pub struct CreditWindow {
    inflight: Mutex<u64>,
    max: AtomicU64,
}

impl CreditWindow {
    /// max 必须 ≥ 最大单块字节，否则大块永远占不到信用（调用方用 BdpEstimator 保证）。
    pub fn new(max: u64) -> Self {
        Self { inflight: Mutex::new(0), max: AtomicU64::new(max) }
    }

    pub fn max(&self) -> u64 {
        self.max.load(Ordering::SeqCst)
    }

    /// BDP 估计更新后调天花板。抬高立即生效；调低不追溯已占信用（自然收敛）。
    pub fn set_max(&self, max: u64) {
        self.max.store(max, Ordering::SeqCst);
    }

    pub fn inflight(&self) -> u64 {
        *self.inflight.lock().unwrap()
    }

    pub fn available(&self) -> u64 {
        self.max().saturating_sub(self.inflight())
    }

    /// 够信用就占用并返回 true；不够返回 false（不阻塞）。
    pub fn try_acquire(&self, n: u64) -> bool {
        let mut g = self.inflight.lock().unwrap();
        if *g + n <= self.max() {
            *g += n;
            true
        } else {
            false
        }
    }

    /// 服务端确认落盘后回填信用（WINDOW_UPDATE）。
    pub fn release(&self, n: u64) {
        let mut g = self.inflight.lock().unwrap();
        *g = g.saturating_sub(n);
    }

    /// 阻塞占信用，直到成功或取消。轮询 1ms（背压等待，远小于限速桶粒度）。
    /// 返回 false＝已取消，调用方必须停下（保留临时文件与位图，可续传）。
    pub fn acquire_blocking(&self, n: u64, cancel: &AtomicBool) -> bool {
        loop {
            if cancel.load(Ordering::SeqCst) {
                return false;
            }
            if self.try_acquire(n) {
                return true;
            }
            std::thread::sleep(Duration::from_millis(1));
        }
    }
}

/// BDP 自适应发送预算估计器。RTT 与带宽各走 EWMA，预算 = 带宽 × RTT × 1.5。
#[derive(Debug, Clone)]
pub struct BdpEstimator {
    rtt_ns: f64,
    bw_bps: f64,
    has_rtt: bool,
    has_bw: bool,
    initial: u64,
}

impl Default for BdpEstimator {
    fn default() -> Self {
        Self::new(INITIAL_WINDOW)
    }
}

impl BdpEstimator {
    pub fn new(initial: u64) -> Self {
        Self { rtt_ns: 0.0, bw_bps: 0.0, has_rtt: false, has_bw: false, initial }
    }

    /// PING/PONG 测得一个 RTT 样本（ns）。
    pub fn on_rtt(&mut self, ns: u64) {
        let s = ns as f64;
        self.rtt_ns = if self.has_rtt { ewma(self.rtt_ns, s) } else { s };
        self.has_rtt = true;
    }

    /// 一段确认字节及其耗时 → 带宽样本（bytes/s）。elapsed_ns 为 0 时忽略（除零保护）。
    pub fn on_ack(&mut self, bytes: u64, elapsed_ns: u64) {
        if elapsed_ns == 0 || bytes == 0 {
            return;
        }
        let s = bytes as f64 / (elapsed_ns as f64 / 1e9);
        self.bw_bps = if self.has_bw { ewma(self.bw_bps, s) } else { s };
        self.has_bw = true;
    }

    pub fn rtt_ns(&self) -> u64 {
        self.rtt_ns as u64
    }

    pub fn bandwidth_bps(&self) -> u64 {
        self.bw_bps as u64
    }

    /// 当前发送预算（字节）。
    /// 无样本 → 初始预算；有样本 → 带宽×RTT×1.5，夹 [MIN_WINDOW, MAX_WINDOW]，
    /// 至少容得下一块（block_size），再夹到协商上限 max_inflight（上限本身也至少一块）。
    pub fn budget(&self, max_inflight: u64, block_size: u64) -> u64 {
        let base = if self.has_rtt && self.has_bw {
            (self.bw_bps * (self.rtt_ns / 1e9) * FACTOR) as u64
        } else {
            self.initial
        };
        let clamped = base.clamp(MIN_WINDOW, MAX_WINDOW);
        let floored = clamped.max(block_size);
        let cap = max_inflight.max(block_size);
        floored.min(cap)
    }
}

fn ewma(old: f64, sample: f64) -> f64 {
    old * (1.0 - ALPHA) + sample * ALPHA
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn credit_window_bounds_inflight() {
        let w = CreditWindow::new(1000);
        assert_eq!(w.available(), 1000);
        assert!(w.try_acquire(600));
        assert_eq!(w.inflight(), 600);
        assert_eq!(w.available(), 400);
        assert!(!w.try_acquire(500), "超上限必须挡住");
        assert!(w.try_acquire(400));
        assert_eq!(w.inflight(), 1000);
        assert!(!w.try_acquire(1));
        w.release(700);
        assert_eq!(w.inflight(), 300);
        assert!(w.try_acquire(700));
        assert_eq!(w.inflight(), 1000);
    }

    #[test]
    fn release_saturates_not_underflow() {
        let w = CreditWindow::new(100);
        w.try_acquire(50);
        w.release(200); // 回填多于在途（重复 ACK）→ 夹到 0，不下溢
        assert_eq!(w.inflight(), 0);
    }

    #[test]
    fn set_max_raises_immediately() {
        let w = CreditWindow::new(100);
        assert!(w.try_acquire(100));
        assert!(!w.try_acquire(1));
        w.set_max(200);
        assert!(w.try_acquire(100));
        assert_eq!(w.inflight(), 200);
    }

    #[test]
    fn acquire_blocking_respects_cancel() {
        let w = CreditWindow::new(10);
        w.try_acquire(10); // 占满
        let cancel = AtomicBool::new(true);
        assert!(!w.acquire_blocking(1, &cancel), "已取消立即返回 false");
        let cancel2 = AtomicBool::new(false);
        w.release(10);
        assert!(w.acquire_blocking(5, &cancel2));
        assert_eq!(w.inflight(), 5);
    }

    #[test]
    fn budget_initial_fallback() {
        let e = BdpEstimator::default();
        // 无样本 → 初始 256 KiB（≥ 块 128 KiB，≤ 上限 16 MiB）
        assert_eq!(e.budget(16_777_216, 131_072), INITIAL_WINDOW);
    }

    #[test]
    fn rtt_ewma_converges() {
        let mut e = BdpEstimator::default();
        e.on_rtt(100_000_000); // 100 ms
        assert_eq!(e.rtt_ns(), 100_000_000);
        for _ in 0..40 {
            e.on_rtt(40_000_000); // 持续 40 ms
        }
        let r = e.rtt_ns();
        assert!(r < 45_000_000 && r >= 40_000_000, "EWMA 应收敛到 ~40ms，实际 {r}");
    }

    #[test]
    fn bandwidth_from_ack() {
        let mut e = BdpEstimator::default();
        e.on_ack(6_250_000, 1_000_000_000); // 6.25 MB 用 1s → 6.25 MB/s
        assert_eq!(e.bandwidth_bps(), 6_250_000);
        e.on_ack(0, 1_000_000_000); // 空样本忽略
        e.on_ack(100, 0); // 零耗时忽略（除零保护）
        assert_eq!(e.bandwidth_bps(), 6_250_000);
    }

    #[test]
    fn budget_wan_bdp_needs_pipelining() {
        // 50 Mbit/s 上联 = 6.25 MB/s，RTT 41 ms（教训里的 netem 场景）
        let mut e = BdpEstimator::default();
        e.on_rtt(41_000_000);
        e.on_ack(6_250_000, 1_000_000_000);
        let b = e.budget(16_777_216, 131_072);
        // BDP = 6.25e6 × 0.041 = 256250；×1.5 = 384375
        assert!((380_000..=390_000).contains(&b), "预算应 ≈384375，实际 {b}");
        assert!(b > 131_072, "必须大于一块，否则退化成停等");
    }

    #[test]
    fn budget_lan_floor_is_block_size() {
        // 千兆 LAN：100 MB/s，RTT 0.2 ms → BDP 极小，下限/块大小主导
        let mut e = BdpEstimator::default();
        e.on_rtt(200_000);
        e.on_ack(100_000_000, 1_000_000_000);
        let b = e.budget(16_777_216, 131_072);
        assert_eq!(b, 131_072, "低 BDP 时窗口至少容一块");
    }

    #[test]
    fn budget_capped_by_negotiated_max() {
        let mut e = BdpEstimator::default();
        e.on_rtt(41_000_000);
        e.on_ack(6_250_000, 1_000_000_000);
        // 协商上限只给 256 KiB → 预算被夹到 256 KiB
        assert_eq!(e.budget(262_144, 131_072), 262_144);
    }

    #[test]
    fn budget_hard_clamp_upper() {
        let mut e = BdpEstimator::default();
        e.on_rtt(1_000_000_000); // 1 s
        e.on_ack(1_000_000_000, 1_000_000_000); // 1 GB/s → BDP 巨大
        // 硬上限 64 MiB，协商上限给足 → 64 MiB
        assert_eq!(e.budget(u64::MAX, 131_072), MAX_WINDOW);
    }

    // ---- 逻辑时钟管道模型：确定性证明「大窗口流水线 ≫ 停等」，不依赖真实计时 ----

    /// 信用窗口流体模型：链路以 rate 排空，ACK 在 rtt + 块传输时间后返回。
    /// 返回发完 total 字节的逻辑耗时（秒）。window=block → 停等；window≥total → 流水线。
    fn pipe_time(total: u64, block: u64, window: u64, rtt_s: f64, rate: f64) -> f64 {
        use std::collections::VecDeque;
        let mut t = 0.0f64;
        let mut sent = 0u64;
        let mut inflight = 0u64;
        let mut acked = 0u64;
        let mut acks: VecDeque<(f64, u64)> = VecDeque::new();
        while acked < total {
            while let Some(&(at, b)) = acks.front() {
                if at <= t + 1e-12 {
                    inflight -= b;
                    acked += b;
                    acks.pop_front();
                } else {
                    break;
                }
            }
            while sent < total && inflight + block <= window {
                let b = block.min(total - sent);
                inflight += b;
                sent += b;
                acks.push_back((t + rtt_s + b as f64 / rate, b));
            }
            if acked >= total {
                break;
            }
            // 时间推进到下一个 ACK（信用回填点）
            if let Some(&(at, _)) = acks.front() {
                t = at;
            } else {
                break;
            }
        }
        t
    }

    #[test]
    fn pipelined_beats_stop_and_wait() {
        let total = 8_388_608u64; // 8 MiB
        let block = 131_072u64; // 128 KiB → 64 块
        let rtt = 0.041; // 41 ms
        let rate = 6_250_000.0; // 6.25 MB/s
        let stop_wait = pipe_time(total, block, block, rtt, rate);
        let pipelined = pipe_time(total, block, total, rtt, rate);
        // 停等 ≈ 64 × (RTT + 块时间)；流水线 ≈ RTT + 总量/速率
        let ideal = rtt + total as f64 / rate;
        assert!(pipelined < ideal * 1.05, "流水线应接近理想 {ideal:.3}s，实际 {pipelined:.3}");
        assert!(pipelined < stop_wait * 0.2, "流水线应远快于停等：{pipelined:.3} vs {stop_wait:.3}");
        // 停等确实被 RTT 主导（64 个往返）
        assert!(stop_wait > 64.0 * rtt * 0.9);
    }

    #[test]
    fn window_at_bdp_fills_pipe() {
        let total = 8_388_608u64;
        let block = 131_072u64;
        let rtt = 0.041;
        let rate = 6_250_000.0;
        let bdp = (rate * rtt) as u64; // ≈256 KiB
        let with_bdp = pipe_time(total, block, bdp * 2, rtt, rate);
        let ideal = rtt + total as f64 / rate;
        // 窗口 ≥ BDP 即可跑满链路（这里给 2×BDP 余量）
        assert!(with_bdp < ideal * 1.1, "BDP 窗口应跑满：{with_bdp:.3} vs 理想 {ideal:.3}");
    }
}