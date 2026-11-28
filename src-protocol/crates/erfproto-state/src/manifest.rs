//! 客户端 manifest（草案 §6.4）：路径→size/mtime→块哈希→位图→临时名→进度。
//! 事务式提交：一次 put 就是一个 redb ACID 提交（Immediate＝返回即持久）。
//! 跨文件事务边界在这里，不在协议（草案 §6.2 的诚实声明）。
use std::path::{Path, PathBuf};

use redb::{Database, ReadableTable, ReadableTableMetadata, TableDefinition};
use serde::{Deserialize, Serialize};

use crate::bitmap::{block_count, Bitmap};
use crate::{durable, open_db, Result, StateError};

const ENTRIES: TableDefinition<&str, &[u8]> = TableDefinition::new("entries");
const META: TableDefinition<&str, &[u8]> = TableDefinition::new("meta");

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum EntryState {
    Pending,
    Transferring,
    /// 块全部确认且哈希一致，但尚未落定（STAGED 或待改名）。
    Verified,
    Committed,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct ManifestEntry {
    /// 相对 root 的路径，'/' 分隔（线格式口径，与平台分隔符无关）。
    pub path: String,
    pub action_id: u64,
    pub size: u64,
    pub mtime_ns: u64,
    pub block_size: u32,
    /// 源侧算出的每块哈希，下标＝块序号。
    pub block_hashes: Vec<u64>,
    /// 已确认落定的块位图。
    pub done: Bitmap,
    pub temp_name: Option<String>,
    pub state: EntryState,
}

impl ManifestEntry {
    pub fn new(path: impl Into<String>, action_id: u64, size: u64, mtime_ns: u64, block_size: u32, block_hashes: Vec<u64>) -> Self {
        let n = block_count(size, block_size);
        Self {
            path: path.into(),
            action_id,
            size,
            mtime_ns,
            block_size,
            block_hashes,
            done: Bitmap::new(n),
            temp_name: None,
            state: EntryState::Pending,
        }
    }

    pub fn block_count(&self) -> u32 {
        block_count(self.size, self.block_size)
    }

    /// 位图与哈希清单长度都要对得上，否则「完成」是假的。
    pub fn is_complete(&self) -> bool {
        self.done.is_complete() && self.block_hashes.len() == self.block_count() as usize
    }
}

pub struct ClientManifest {
    db: Database,
    path: PathBuf,
}

impl ClientManifest {
    pub fn open(path: &Path) -> Result<Self> {
        let db = open_db(path)?;
        let txn = db.begin_write()?;
        {
            txn.open_table(ENTRIES)?;
            txn.open_table(META)?;
        }
        txn.commit()?;
        Ok(Self { db, path: path.to_path_buf() })
    }

    pub fn path(&self) -> &Path {
        &self.path
    }

    pub fn put(&self, e: &ManifestEntry) -> Result<()> {
        self.put_many(std::slice::from_ref(e))
    }

    pub fn put_many(&self, entries: &[ManifestEntry]) -> Result<()> {
        let mut txn = self.db.begin_write()?;
        durable(&mut txn);
        {
            let mut t = txn.open_table(ENTRIES)?;
            for e in entries {
                t.insert(e.path.as_str(), enc(e)?.as_slice())?;
            }
        }
        txn.commit()?;
        Ok(())
    }

    pub fn get(&self, path: &str) -> Result<Option<ManifestEntry>> {
        let txn = self.db.begin_read()?;
        let t = txn.open_table(ENTRIES)?;
        match t.get(path)? {
            Some(g) => Ok(Some(dec(g.value(), &self.path, path)?)),
            None => Ok(None),
        }
    }

    pub fn all(&self) -> Result<Vec<ManifestEntry>> {
        let txn = self.db.begin_read()?;
        let t = txn.open_table(ENTRIES)?;
        let mut out = Vec::new();
        for row in t.iter()? {
            let (k, v) = row?;
            out.push(dec(v.value(), &self.path, k.value())?);
        }
        Ok(out)
    }

    pub fn len(&self) -> Result<usize> {
        let txn = self.db.begin_read()?;
        Ok(txn.open_table(ENTRIES)?.len()? as usize)
    }

    pub fn is_empty(&self) -> Result<bool> {
        Ok(self.len()? == 0)
    }

    pub fn remove(&self, path: &str) -> Result<()> {
        let mut txn = self.db.begin_write()?;
        durable(&mut txn);
        txn.open_table(ENTRIES)?.remove(path)?;
        txn.commit()?;
        Ok(())
    }

    /// 确认若干块已落定（读改写在同一事务里，避免并发丢更新）。
    pub fn mark_blocks(&self, path: &str, idx: &[u32]) -> Result<()> {
        let mut txn = self.db.begin_write()?;
        durable(&mut txn);
        {
            let mut t = txn.open_table(ENTRIES)?;
            let cur = t.get(path)?.map(|g| g.value().to_vec());
            if let Some(bytes) = cur {
                let mut e: ManifestEntry = dec(&bytes, &self.path, path)?;
                for &i in idx {
                    e.done.set(i);
                }
                t.insert(path, enc(&e)?.as_slice())?;
            }
        }
        txn.commit()?;
        Ok(())
    }

    pub fn set_state(&self, path: &str, state: EntryState, temp_name: Option<String>) -> Result<()> {
        let mut txn = self.db.begin_write()?;
        durable(&mut txn);
        {
            let mut t = txn.open_table(ENTRIES)?;
            let cur = t.get(path)?.map(|g| g.value().to_vec());
            if let Some(bytes) = cur {
                let mut e: ManifestEntry = dec(&bytes, &self.path, path)?;
                e.state = state;
                if temp_name.is_some() {
                    e.temp_name = temp_name;
                }
                t.insert(path, enc(&e)?.as_slice())?;
            }
        }
        txn.commit()?;
        Ok(())
    }

    pub fn set_meta(&self, key: &str, value: &str) -> Result<()> {
        let mut txn = self.db.begin_write()?;
        durable(&mut txn);
        txn.open_table(META)?.insert(key, value.as_bytes())?;
        txn.commit()?;
        Ok(())
    }

    pub fn meta(&self, key: &str) -> Result<Option<String>> {
        let txn = self.db.begin_read()?;
        let t = txn.open_table(META)?;
        match t.get(key)? {
            Some(g) => Ok(Some(String::from_utf8_lossy(g.value()).into_owned())),
            None => Ok(None),
        }
    }
}

pub(crate) fn enc<T: Serialize>(v: &T) -> Result<Vec<u8>> {
    serde_json::to_vec(v).map_err(|e| StateError::Store(format!("序列化失败: {e}")))
}

pub(crate) fn dec<T: serde::de::DeserializeOwned>(bytes: &[u8], db: &Path, key: &str) -> Result<T> {
    serde_json::from_slice(bytes).map_err(|e| StateError::Corrupt {
        path: db.to_path_buf(),
        reason: format!("条目 {key} 反序列化失败: {e}"),
    })
}