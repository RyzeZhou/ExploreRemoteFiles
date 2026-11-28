//! erfproto-state：双方状态（草案 §6.4）。
//! 客户端 manifest（路径→size/mtime→块哈希→位图→临时名→进度）+ 服务端会话账本（已收块/已落定/动作日志）。
//! 存储用 redb（纯 Rust、ACID、提交即 fsync）；对外导出的 resume token 走临时文件 + 安全替换。
//! 纪律：损坏要报告并保留原件，绝不当空集合覆盖（FSY WriteAtomic / IsComplete 契约）。
pub mod atomic;
pub mod bitmap;
pub mod ledger;
pub mod manifest;
pub mod reconcile;

pub use atomic::{load_token, save_token, write_atomic, ResumeToken, TOKEN_FORMAT};
pub use bitmap::Bitmap;
pub use ledger::{ActionState, CommittedFile, LedgerAction, LogRecord, ServerLedger};
pub use manifest::{ClientManifest, EntryState, ManifestEntry};
pub use reconcile::{reconcile, Reconciled, ReconciledEntry};

use std::path::PathBuf;

#[derive(Debug)]
pub enum StateError {
    Io(std::io::Error),
    /// 存储层错误（redb 原文）。
    Store(String),
    /// 状态文件损坏或版本不认识：**原件保留**，调用方必须停下来报告，不得当空集合继续。
    Corrupt { path: PathBuf, reason: String },
}

impl std::fmt::Display for StateError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::Io(e) => write!(f, "IO: {e}"),
            Self::Store(s) => write!(f, "存储: {s}"),
            Self::Corrupt { path, reason } => write!(f, "状态损坏（原件已保留 {}）: {reason}", path.display()),
        }
    }
}

impl std::error::Error for StateError {}

impl From<std::io::Error> for StateError {
    fn from(e: std::io::Error) -> Self {
        Self::Io(e)
    }
}

macro_rules! store_from {
    ($t:ty) => {
        impl From<$t> for StateError {
            fn from(e: $t) -> Self {
                Self::Store(e.to_string())
            }
        }
    };
}
store_from!(redb::Error);
store_from!(redb::DatabaseError);
store_from!(redb::TransactionError);
store_from!(redb::TableError);
store_from!(redb::StorageError);
store_from!(redb::CommitError);

pub type Result<T> = std::result::Result<T, StateError>;

/// 打开（不存在则建）redb 库。已存在的文件一律走 open：
/// 这样损坏的库会报错而不是被 create 覆盖掉——「保留原件」是硬纪律。
pub(crate) fn open_db(path: &std::path::Path) -> Result<redb::Database> {
    if let Some(parent) = path.parent() {
        if !parent.as_os_str().is_empty() {
            std::fs::create_dir_all(parent)?;
        }
    }
    let opened = if path.exists() { redb::Database::open(path) } else { redb::Database::create(path) };
    match opened {
        Ok(db) => Ok(db),
        Err(redb::DatabaseError::Storage(redb::StorageError::Corrupted(m))) => {
            Err(StateError::Corrupt { path: path.to_path_buf(), reason: m })
        }
        // redb 2.6 把「魔数不符 / 文件为空」报成 Io(InvalidData) 而不是 Corrupted
        // （page_manager.rs 头部校验）。实测为据，这里一并归为损坏：原件保留，不覆盖。
        Err(redb::DatabaseError::Storage(redb::StorageError::Io(e))) if e.kind() == std::io::ErrorKind::InvalidData => {
            Err(StateError::Corrupt { path: path.to_path_buf(), reason: format!("库头非法: {e}") })
        }
        Err(redb::DatabaseError::UpgradeRequired(v)) => Err(StateError::Corrupt {
            path: path.to_path_buf(),
            reason: format!("库版本 {v} 高于本实现，拒绝降级覆盖"),
        }),
        Err(e) => Err(e.into()),
    }
}

/// 提交即持久（草案 §6.4 崩溃安全）。不用 Eventual：账本丢一段就等于对账撒谎。
pub(crate) fn durable(txn: &mut redb::WriteTransaction) {
    txn.set_durability(redb::Durability::Immediate);
}