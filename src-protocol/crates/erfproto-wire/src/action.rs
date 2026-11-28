//! 动作帧载荷（草案 §4.2 / §6 / §7）。控制帧载荷＝UTF-8 JSON，键名即字段名（snake_case）。
//! 这里是动作载荷的**唯一定义点**：传输引擎（客户端侧）与 agent（服务端侧）共用，
//! 避免两边各写一份 JSON 结构而对不上。C# 镜像按同一份键名实现。
use serde::{Deserialize, Serialize};

use crate::frame::{status, ProtocolError, Result};

/// 块/文件哈希的十六进制长度。M0 用 xxh3-64（纯 Rust，无 C/asm 依赖）。
/// 注意：xxh3 不是密码学哈希，只用于发现传输/存储损坏，不用于对抗恶意篡改。
pub const HASH_HEX_LEN: usize = 16;

pub fn hash_hex(h: u64) -> String {
    format!("{h:016x}")
}

pub fn parse_hash(s: &str) -> Result<u64> {
    if s.len() != HASH_HEX_LEN {
        return Err(ProtocolError::new(status::PROTOCOL, format!("哈希须为 {HASH_HEX_LEN} 位十六进制")));
    }
    u64::from_str_radix(s, 16).map_err(|_| ProtocolError::new(status::PROTOCOL, "哈希含非十六进制字符"))
}

/// 前置条件（草案 §4.2 DELETE / §6.5）：{mtime,size} 或 EXPECT_ABSENT。
/// 字段缺省＝该维度不校验；expect_absent＝计划时目标不存在。
#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct Precondition {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub mtime_ns: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub size: Option<u64>,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub expect_absent: bool,
}

/// WRITE_OPEN.flags（草案 §4.2）。JSON 里用对象而非位掩码，便于第三方读日志。
#[derive(Debug, Clone, Copy, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct WriteFlags {
    #[serde(default)]
    pub overwrite: bool,
    /// STAGED：WRITE_CLOSE 只校验、留临时名，等 COMMIT 批量改名（草案 §6.2）。
    #[serde(default)]
    pub staged: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct MkdirReq {
    pub action_id: u64,
    pub path: String,
    pub mode: u32,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct WriteOpenReq {
    pub action_id: u64,
    pub path: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub size: Option<u64>,
    pub mode: u32,
    pub mtime_ns: u64,
    #[serde(default)]
    pub flags: WriteFlags,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub precondition: Option<Precondition>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct WriteCloseReq {
    pub action_id: u64,
    pub expected_hash: String,
    pub expected_size: u64,
}

/// READ_OPEN（下载，草案 §4.2 帧型 0x24）：请求从 offset 起读一个文件。
/// 服务端随后**推 DATA 帧**（offset/block_index 子头）直到结尾 RESULT{size,hash,complete}，
/// 流式不逐块往返;hash 为**所发范围**（offset..EOF）的 xxh3，供续传校验。
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct ReadOpenReq {
    pub action_id: u64,
    pub path: String,
    #[serde(default)]
    pub offset: u64,
}

/// LIST_TREE（递归列表，帧型 0x2E）：请求一次拉整棵子树。
/// 服务端随后**推 TREE_CHUNK 帧**（每帧一批 TreeEntry 的 JSON 数组，避开 max_frame），
/// 收尾 RESULT{complete,issues}。path 相对 root；返回的 TreeEntry.path 相对**本次请求的 path**。
/// max_depth=0 不限深；symlink 一律叶子化（不跟进，防成环），dangling 如实标记。
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct ListTreeReq {
    pub action_id: u64,
    pub path: String,
    #[serde(default)]
    pub max_depth: u32,
}

/// LIST_TREE 条目。path 相对请求根（'/' 分隔）；symlink 叶子化：is_dir=false、size=0。
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct TreeEntry {
    pub path: String,
    pub is_dir: bool,
    pub size: u64,
    pub mtime_ns: u64,
    pub mode: u32,
    #[serde(default)]
    pub is_symlink: bool,
    #[serde(default)]
    pub symlink_dangling: bool,
}

/// BATCH_READ（批量下载，帧型 0x36）：一次请求拉一批小文件（服务端聚合推流，省逐文件往返）。
/// path 相对 root（树根）;files 相对 path。服务端逐文件推 FILE_META(含整文件 hash)＋DATA 帧，
/// 跳过/失败推 FILE_ITEM（ItemResult），收尾 RESULT{size=成功文件数,complete,issues}。
/// 单文件超 BATCH_FILE_MAX 由服务端拒绝（大文件走 READ_OPEN 块路径）。
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct BatchReadReq {
    pub action_id: u64,
    pub path: String,
    pub files: Vec<String>,
}

/// FILE_META（帧型 0x37）：一个待下载文件的元信息，随后是该文件的 DATA 帧（offset 相对文件起点）。
/// path 相对 BATCH_READ 请求的 path;hash 为整文件 xxh3，客户端收满 size 后据此校验。
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct FileMeta {
    pub path: String,
    pub size: u64,
    pub mtime_ns: u64,
    pub mode: u32,
    pub hash: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct RenameReq {
    pub action_id: u64,
    pub from: String,
    pub to: String,
    #[serde(default)]
    pub overwrite: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct SetAttrReq {
    pub action_id: u64,
    pub path: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub mtime_ns: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub mode: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub uid: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub gid: Option<u32>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct DeleteReq {
    pub action_id: u64,
    pub path: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub precondition: Option<Precondition>,
    /// 逐目录删除门（草案 §15.1，**该节仍是待用户确认的提议**）：
    /// 客户端 attest「该路径所属目录的源侧扫描已完整」。缺省 false＝未 attest → 服务端拒绝删除。
    /// 这是 fail-safe 方向：老客户端不带此字段时删除被挡，绝不会静默删。
    /// 「加性传输全成功」由服务端自己的账本复核，不需要客户端 attest。
    #[serde(default)]
    pub source_scan_complete: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct VerifyReq {
    pub action_id: u64,
    pub path: String,
    pub hash: String,
    pub size: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct StatBatchReq {
    pub action_id: u64,
    pub paths: Vec<String>,
}

/// STAT_BATCH 应答条目。exists=false 表示路径不存在（正常答案，不是 issue）。
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct StatEntry {
    pub path: String,
    pub exists: bool,
    pub is_dir: bool,
    pub size: u64,
    pub mtime_ns: u64,
    pub mode: u32,
}

/// BATCH_WRITE 清单里的一项（草案 §7.1）。payload_offset 指向 burst 内拼接字节的起点。
/// hash 是整文件哈希：组帧不豁免「临时名→校验→改名」的原子纪律。
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct BatchFile {
    pub path: String,
    pub mode: u32,
    pub mtime_ns: u64,
    pub size: u64,
    pub payload_offset: u64,
    pub hash: String,
    #[serde(default)]
    pub flags: WriteFlags,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub precondition: Option<Precondition>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct BatchWriteReq {
    pub action_id: u64,
    pub files: Vec<BatchFile>,
    pub total_bytes: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct BlockHaveReq {
    pub action_id: u64,
    pub hashes: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct CommitReq {
    pub action_id: u64,
    /// 要落定的 STAGED 动作（草案 §6.2：部分失败按项报告，不回滚已改名项）。
    pub action_ids: Vec<u64>,
}

/// RECONNECT（草案 §6.3）：带 resume token 的摘要重连，服务端回临时文件实况。
/// session_id 沿用旧会话——跨会话幂等锚点是临时文件名 `.erf-part-<session8>-<action8>`，
/// 沿用同一 session_id 才能让锚点在重连后仍然指向同一个临时文件。
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct ReconnectReq {
    pub session_id: String,
    pub entries: Vec<ReconnectEntry>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct ReconnectEntry {
    pub path: String,
    pub action_id: u64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub temp_name: Option<String>,
}

/// 服务端账本里一个动作的实况（RECONNECT_ACK / 对账用）。
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct ActionView {
    pub action_id: u64,
    pub path: String,
    pub temp_name: String,
    /// 磁盘上临时文件的当前长度（不是账本记的长度——以磁盘为准）。
    pub temp_len: u64,
    pub block_size: u32,
    /// 已收块下标（升序）。
    pub received: Vec<u32>,
    /// 服务端实收块的哈希（与 received 一一对应）。
    pub block_hashes: Vec<String>,
    /// open | staged | committed | failed
    pub state: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub code: Option<u16>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct ReconnectAck {
    pub session_id: String,
    pub entries: Vec<ActionView>,
    /// 账本里没有、但磁盘上存在的孤儿临时名（供客户端决定 SWEEP 或认领）。
    pub orphan_temps: Vec<String>,
}

/// 逐文件状态（BATCH_WRITE / COMMIT 的按项报告）。
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct ItemResult {
    pub path: String,
    pub action_id: u64,
    pub code: u16,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub message: Option<String>,
}

/// RESULT 帧载荷（草案 §4.2：{action_id, code, 动作专属字段}）。
/// 动作专属字段全部可选，缺省不序列化——第三方只看自己关心的字段。
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct ResultPayload {
    pub action_id: u64,
    pub code: u16,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub message: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub temp_name: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub hash: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub size: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub items: Option<Vec<ItemResult>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub entries: Option<Vec<StatEntry>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub complete: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub issues: Option<Vec<String>>,
    /// BLOCK_HAVE：服务端已有的块在请求 hashes[] 里的下标。
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub have: Option<Vec<u32>>,
    /// RECONNECT_ACK 用（与 entries 区分：这里是账本实况）。
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub actions: Option<Vec<ActionView>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub orphan_temps: Option<Vec<String>>,
    /// RECONNECT_ACK：重新挂上的会话 id。
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub session_id: Option<String>,
    /// WRITE_OPEN 应答带上服务端账本实况（已收块/临时长度），客户端据此对账续传，
    /// 不必为了问一次进度而发 RECONNECT（那会重置服务端的打开句柄）。
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub view: Option<ActionView>,
}

/// 批内逐文件动作 id：由批 action_id 与下标派生，会话内唯一且可重放。
/// 高 32 位＝批 id 的低 32 位，低 32 位＝0x8000_0000|下标（与客户端分配的普通 id 区分）。
pub fn batch_item_id(batch_action_id: u64, index: usize) -> u64 {
    ((batch_action_id as u32 as u64) << 32) | (0x8000_0000u64 | index as u64)
}

impl ResultPayload {
    pub fn ok(action_id: u64) -> Self {
        Self { action_id, code: status::OK, message: None, temp_name: None, hash: None, size: None, items: None, entries: None, complete: None, issues: None, have: None, actions: None, orphan_temps: None, session_id: None, view: None }
    }

    pub fn err(action_id: u64, code: u16, message: impl Into<String>) -> Self {
        let mut r = Self::ok(action_id);
        r.code = code;
        r.message = Some(message.into());
        r
    }

    pub fn is_ok(&self) -> bool {
        self.code == status::OK
    }
}