//! 状态文件的原子替换与损坏处置（草案 §6.2 / §6.4，FSY WriteAtomic 纪律）。
//! 硬纪律：损坏要报告并**保留原件**，绝不当空集合覆盖。
use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};

use serde::{Deserialize, Serialize};

use crate::manifest::ManifestEntry;
use crate::{Result, StateError};

pub const TOKEN_FORMAT: u32 = 1;

/// resume token（草案 §6.3）：客户端本地结构，重连时与服务端账本对账。
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct ResumeToken {
    pub format: u32,
    pub root: String,
    pub session_id: String,
    pub entries: Vec<ManifestEntry>,
}

impl ResumeToken {
    pub fn new(root: impl Into<String>, session_id: impl Into<String>, entries: Vec<ManifestEntry>) -> Self {
        Self { format: TOKEN_FORMAT, root: root.into(), session_id: session_id.into(), entries }
    }
}

/// 临时文件 + fsync + 安全替换。临时名与目标同目录，保证 rename 不跨卷。
pub fn write_atomic(path: &Path, bytes: &[u8]) -> Result<()> {
    if let Some(parent) = path.parent() {
        if !parent.as_os_str().is_empty() {
            fs::create_dir_all(parent)?;
        }
    }
    let nanos = SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_nanos()).unwrap_or(0);
    let tag = (nanos as u64) ^ ((std::process::id() as u64) << 32);
    let name = path.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_else(|| "state".into());
    let tmp = path.with_file_name(format!(".erf-state-tmp-{tag:016x}-{name}"));
    let wrote = (|| -> Result<()> {
        let mut f = fs::File::create(&tmp)?;
        f.write_all(bytes)?;
        f.sync_all()?; // 先落盘再改名：改名后崩溃也不会得到半截状态
        Ok(())
    })();
    if let Err(e) = wrote {
        let _ = fs::remove_file(&tmp); // 只清自己的临时文件，绝不动目标
        return Err(e);
    }
    fs::rename(&tmp, path)?;
    Ok(())
}

pub fn save_token(path: &Path, token: &ResumeToken) -> Result<()> {
    let bytes = serde_json::to_vec_pretty(token).map_err(|e| StateError::Store(format!("token 序列化失败: {e}")))?;
    write_atomic(path, &bytes)
}

/// 读 token。不存在＝Ok(None)（首次传输）；损坏/版本不认识/内部不一致＝Err(Corrupt)，**原件不动**。
pub fn load_token(path: &Path) -> Result<Option<ResumeToken>> {
    if !path.exists() {
        return Ok(None);
    }
    let bytes = fs::read(path)?;
    let token: ResumeToken = serde_json::from_slice(&bytes).map_err(|e| corrupt(path, format!("JSON 解析失败: {e}")))?;
    if token.format != TOKEN_FORMAT {
        return Err(corrupt(path, format!("token 版本 {} 不认识（本实现 {TOKEN_FORMAT}）", token.format)));
    }
    for e in &token.entries {
        if e.block_hashes.len() != e.block_count() as usize {
            return Err(corrupt(path, format!("条目 {} 的块哈希数与 size/block_size 不符", e.path)));
        }
        if e.done.len() != e.block_count() {
            return Err(corrupt(path, format!("条目 {} 的位图长度与块数不符", e.path)));
        }
    }
    Ok(Some(token))
}

fn corrupt(path: &Path, reason: String) -> StateError {
    StateError::Corrupt { path: path.to_path_buf(), reason }
}

/// 便于调用方报告：损坏时原件路径。
pub fn corrupt_path(e: &StateError) -> Option<&PathBuf> {
    match e {
        StateError::Corrupt { path, .. } => Some(path),
        _ => None,
    }
}