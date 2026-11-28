//! erfproto-transfer：统一传输引擎（草案 §15）。
//! 上传/下载/同步共用一个引擎，引擎只执行动作帧；比较逻辑永远在 planner（FSY），这里不内嵌。
//! 本卡的目标实现是本地文件系统（local.rs）；SSH 远端（ssh.rs）是 stub，留主机侧 WSL 验证。
pub mod engine;
pub mod gate;
pub mod hash;
pub mod local;
pub mod remote;
pub mod ssh;
pub mod target;
pub mod window;

pub use engine::{Action, Engine, FlowControl, ItemOutcome, RunReport, Source, Stats, WriteAction, SMALL_FILE_THRESHOLD};
pub use gate::{DirGate, DirStatus, Scheduler};
pub use local::{mtime_precision_ns, platform_semantic, BatchReadEvent, LocalFsTarget};
pub use remote::TcpTarget;
pub use ssh::SshTarget;
pub use target::{DataReply, Target};
pub use window::{BdpEstimator, CreditWindow, INITIAL_WINDOW, MAX_WINDOW, MIN_WINDOW};