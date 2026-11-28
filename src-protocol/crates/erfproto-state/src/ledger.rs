//! 服务端会话账本（草案 §6.4）：已收块 / 已落定文件 / 动作日志，崩溃安全。
//! 放连接用户家目录即可，无需 root。任一侧状态丢失都能从另一侧 + 磁盘临时文件恢复。
use std::collections::BTreeMap;
use std::path::{Path, PathBuf};

use redb::{Database, ReadableTable, TableDefinition};
use serde::{Deserialize, Serialize};
use erfproto_wire::action::{hash_hex, ActionView};

use crate::bitmap::Bitmap;
use crate::manifest::{dec, enc};
use crate::{durable, open_db, Result};

/// key = "<session_id>/<action_id:016x>"
const ACTIONS: TableDefinition<&str, &[u8]> = TableDefinition::new("actions");
/// key = "<session_id>/<path>"
const COMMITTED: TableDefinition<&str, &[u8]> = TableDefinition::new("committed");
/// 追加式动作日志，key = 单调 seq
const LOG: TableDefinition<u64, &[u8]> = TableDefinition::new("log");
const META: TableDefinition<&str, &[u8]> = TableDefinition::new("meta");

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum ActionState {
    /// WRITE_OPEN 已建临时名，正在收块。
    Open,
    /// 校验通过但按 STAGED 留临时名，等 COMMIT。
    Staged,
    Committed,
    Failed,
}

impl ActionState {
    pub fn as_str(&self) -> &'static str {
        match self {
            Self::Open => "open",
            Self::Staged => "staged",
            Self::Committed => "committed",
            Self::Failed => "failed",
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct LedgerAction {
    pub session_id: String,
    pub action_id: u64,
    pub path: String,
    pub temp_name: String,
    pub expected_size: Option<u64>,
    pub block_size: u32,
    pub mtime_ns: u64,
    pub mode: u32,
    pub staged: bool,
    /// 已收块：块下标 → 服务端实收块哈希。位图由它派生（单一事实来源，避免两份状态打架）。
    pub blocks: BTreeMap<u32, u64>,
    pub state: ActionState,
    /// 最近一次 RESULT 的码：重放同一 action_id 回同一结果（草案 §6.1 幂等）。
    pub code: Option<u16>,
}

impl LedgerAction {
    pub fn received(&self) -> Bitmap {
        let n = match self.expected_size {
            Some(s) => crate::bitmap::block_count(s, self.block_size),
            None => self.blocks.keys().last().map(|i| i + 1).unwrap_or(0),
        };
        Bitmap::from_indices(n, &self.blocks.keys().copied().collect::<Vec<_>>())
    }

    pub fn to_view(&self, temp_len: u64) -> ActionView {
        ActionView {
            action_id: self.action_id,
            path: self.path.clone(),
            temp_name: self.temp_name.clone(),
            temp_len,
            block_size: self.block_size,
            received: self.blocks.keys().copied().collect(),
            block_hashes: self.blocks.values().map(|h| hash_hex(*h)).collect(),
            state: self.state.as_str().into(),
            code: self.code,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct CommittedFile {
    pub session_id: String,
    pub path: String,
    pub size: u64,
    pub mtime_ns: u64,
    pub hash: u64,
    pub action_id: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct LogRecord {
    pub seq: u64,
    pub session_id: String,
    pub action_id: u64,
    /// mkdir | write_open | data | write_close | batch_write | rename | set_attr | delete | verify | commit
    pub kind: String,
    pub path: String,
    pub code: u16,
    pub detail: String,
}

pub struct ServerLedger {
    db: Database,
    path: PathBuf,
}

impl ServerLedger {
    pub fn open(path: &Path) -> Result<Self> {
        let db = open_db(path)?;
        let txn = db.begin_write()?;
        {
            txn.open_table(ACTIONS)?;
            txn.open_table(COMMITTED)?;
            txn.open_table(LOG)?;
            txn.open_table(META)?;
        }
        txn.commit()?;
        Ok(Self { db, path: path.to_path_buf() })
    }

    pub fn path(&self) -> &Path {
        &self.path
    }

    fn akey(session_id: &str, action_id: u64) -> String {
        format!("{session_id}/{action_id:016x}")
    }

    pub fn put_action(&self, a: &LedgerAction) -> Result<()> {
        let mut txn = self.db.begin_write()?;
        durable(&mut txn);
        Self::put_action_in(&mut txn, a)?;
        txn.commit()?;
        Ok(())
    }

    /// 事务内写一条动作（组提交用，调用方负责 commit）。
    pub fn put_action_in(txn: &mut redb::WriteTransaction, a: &LedgerAction) -> Result<()> {
        txn.open_table(ACTIONS)?.insert(Self::akey(&a.session_id, a.action_id).as_str(), enc(a)?.as_slice())?;
        Ok(())
    }

    /// 组提交：一个写事务里批量落账，只 fsync 一次（草案 §6.4 崩溃安全不变，
    /// 把「每文件 3 次 redb fsync」降为「每批 1 次」）。f 内用 *_in 助手与 append_log_in。
    pub fn group_commit<F>(&self, f: F) -> Result<()>
    where
        F: FnOnce(&mut redb::WriteTransaction, &Path) -> Result<()>,
    {
        let mut txn = self.db.begin_write()?;
        durable(&mut txn);
        f(&mut txn, &self.path)?;
        txn.commit()?;
        Ok(())
    }

    pub fn action(&self, session_id: &str, action_id: u64) -> Result<Option<LedgerAction>> {
        let txn = self.db.begin_read()?;
        let t = txn.open_table(ACTIONS)?;
        let key = Self::akey(session_id, action_id);
        match t.get(key.as_str())? {
            Some(g) => Ok(Some(dec(g.value(), &self.path, &key)?)),
            None => Ok(None),
        }
    }

    /// 会话内全部动作（按 action_id 升序，因为 key 是定长十六进制）。
    pub fn actions(&self, session_id: &str) -> Result<Vec<LedgerAction>> {
        let txn = self.db.begin_read()?;
        let t = txn.open_table(ACTIONS)?;
        let start = format!("{session_id}/");
        let end = format!("{session_id}0"); // '/' = 0x2F，'0' = 0x30：恰好覆盖该会话前缀
        let mut out = Vec::new();
        for row in t.range(start.as_str()..end.as_str())? {
            let (k, v) = row?;
            out.push(dec(v.value(), &self.path, k.value())?);
        }
        Ok(out)
    }

    /// 改一个动作（读改写在同一事务里）。不存在则忽略，返回 false。
    pub fn update_action<F>(&self, session_id: &str, action_id: u64, f: F) -> Result<bool>
    where
        F: FnOnce(&mut LedgerAction),
    {
        let key = Self::akey(session_id, action_id);
        let mut txn = self.db.begin_write()?;
        durable(&mut txn);
        let found;
        {
            let mut t = txn.open_table(ACTIONS)?;
            let cur = t.get(key.as_str())?.map(|g| g.value().to_vec());
            match cur {
                Some(bytes) => {
                    let mut a: LedgerAction = dec(&bytes, &self.path, &key)?;
                    f(&mut a);
                    t.insert(key.as_str(), enc(&a)?.as_slice())?;
                    found = true;
                }
                None => found = false,
            }
        }
        txn.commit()?;
        Ok(found)
    }

    pub fn commit_file(&self, f: &CommittedFile) -> Result<()> {
        let mut txn = self.db.begin_write()?;
        durable(&mut txn);
        Self::commit_file_in(&mut txn, f)?;
        txn.commit()?;
        Ok(())
    }

    /// 事务内记一条已落定文件（组提交用）。
    pub fn commit_file_in(txn: &mut redb::WriteTransaction, f: &CommittedFile) -> Result<()> {
        let key = format!("{}/{}", f.session_id, f.path);
        txn.open_table(COMMITTED)?.insert(key.as_str(), enc(f)?.as_slice())?;
        Ok(())
    }

    pub fn committed(&self, session_id: &str, path: &str) -> Result<Option<CommittedFile>> {
        let key = format!("{session_id}/{path}");
        let txn = self.db.begin_read()?;
        let t = txn.open_table(COMMITTED)?;
        match t.get(key.as_str())? {
            Some(g) => Ok(Some(dec(g.value(), &self.path, &key)?)),
            None => Ok(None),
        }
    }

    pub fn committed_all(&self, session_id: &str) -> Result<Vec<CommittedFile>> {
        let txn = self.db.begin_read()?;
        let t = txn.open_table(COMMITTED)?;
        let start = format!("{session_id}/");
        let end = format!("{session_id}0");
        let mut out = Vec::new();
        for row in t.range(start.as_str()..end.as_str())? {
            let (k, v) = row?;
            out.push(dec(v.value(), &self.path, k.value())?);
        }
        Ok(out)
    }

    /// 追加动作日志，返回分配到的 seq。与业务写入同一事务时请用 append_log_in。
    pub fn append_log(&self, r: &LogRecord) -> Result<u64> {
        let mut txn = self.db.begin_write()?;
        durable(&mut txn);
        let seq = Self::append_log_in(&mut txn, &self.path, r)?;
        txn.commit()?;
        Ok(seq)
    }

    pub fn append_log_in(txn: &mut redb::WriteTransaction, db: &Path, r: &LogRecord) -> Result<u64> {
        let seq = {
            let mut meta = txn.open_table(META)?;
            let cur = meta.get("log_seq")?.map(|g| g.value().to_vec());
            let last = match cur {
                Some(b) => dec::<u64>(&b, db, "log_seq")?,
                None => 0,
            };
            let next = last + 1;
            meta.insert("log_seq", enc(&next)?.as_slice())?;
            next
        };
        let mut rec = r.clone();
        rec.seq = seq;
        txn.open_table(LOG)?.insert(seq, enc(&rec)?.as_slice())?;
        Ok(seq)
    }

    pub fn log(&self) -> Result<Vec<LogRecord>> {
        let txn = self.db.begin_read()?;
        let t = txn.open_table(LOG)?;
        let mut out = Vec::new();
        for row in t.iter()? {
            let (k, v) = row?;
            out.push(dec(v.value(), &self.path, &k.value().to_string())?);
        }
        Ok(out)
    }

    /// 逐目录删除门的「加性传输全成功」判据（草案 §15.1）。
    /// 该目录内（含目录自身）的每个加性动作都必须已收尾且 code=OK；
    /// 有未收尾（Open）或失败/部分失败的，一律挡住删除。比 FSY 的 Failed==0 更严：这是保守方向。
    pub fn additive_all_ok(&self, session_id: &str, dir: &str) -> Result<bool> {
        for a in self.actions(session_id)? {
            if !path_in_dir(&a.path, dir) {
                continue;
            }
            let ok = matches!(a.state, ActionState::Staged | ActionState::Committed)
                && a.code == Some(erfproto_wire::status::OK);
            if !ok {
                return Ok(false);
            }
        }
        Ok(true)
    }
}

/// path 是否落在 dir 里（含 dir 自身）。dir 为空＝根目录。路径一律 '/' 分隔。
pub fn path_in_dir(path: &str, dir: &str) -> bool {
    if dir.is_empty() {
        return true;
    }
    path == dir || path.starts_with(&format!("{dir}/"))
}

/// 协议路径的父目录（'/' 分隔）。根下文件返回 ""。
pub fn parent_dir(path: &str) -> &str {
    match path.rfind('/') {
        Some(i) => &path[..i],
        None => "",
    }
}