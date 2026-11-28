//! SSH 远端目标 —— **本卡是 stub，留主机侧（WSL）实现与验证**。
//! 本机（Windows 10 VM）无 WSL、无 Linux 工具链、无 gcc/cl，远端传输与交叉编译都不在这里做。
//! 所有动作继承 Target 的默认 UNSUPPORTED：能力不足就明确降级，不静默假装支持（草案 §9）。
//! 接线时要做的事（草案 §3 / §14）：
//!   1. SSH 连接上开控制 channel + N 条数据 channel（每条各有自己的 SSH window）；
//!   2. 帧走 direct-tcpip 转发到 agent 的 loopback 端口（D2 方案 A）；
//!   3. 把本 trait 的方法映射成对应帧，RESULT 映射回 ResultPayload；
//!   4. WINDOW_UPDATE 信用 + BDP 自适应在途量（spike S-1 先在 WSL 测通道窗口）。
use crate::target::Target;

pub struct SshTarget {
    /// 形如 "user@host:port"，仅作标识；本卡不建立任何连接。
    pub endpoint: String,
    session_id: String,
}

impl SshTarget {
    pub fn new(endpoint: impl Into<String>, session_id: impl Into<String>) -> Self {
        Self { endpoint: endpoint.into(), session_id: session_id.into() }
    }
}

impl Target for SshTarget {
    fn session_id(&self) -> String {
        self.session_id.clone()
    }
    // 其余动作全部走默认 UNSUPPORTED —— 远端传输本卡不实现。
}