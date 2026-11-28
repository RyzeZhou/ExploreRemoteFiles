//! 统一传输引擎（草案 §15）：上传/下载/同步共用，引擎只执行动作帧，比较逻辑留在 planner。
//! 内部按大小分流：小文件组帧 BATCH_WRITE，大文件定长块 + 位图续传。
//! 失败不中断批（FSY 纪律）；暂停/取消/调速走控制面钩子，≤1s 生效。
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::{Duration, Instant, UNIX_EPOCH};

use erfproto_state::bitmap::Bitmap;
use erfproto_state::ledger::parent_dir;
use erfproto_state::manifest::{ClientManifest, EntryState, ManifestEntry};
use erfproto_state::reconcile::reconcile;
use erfproto_wire::action::*;
use erfproto_wire::frame::{status, DataHeader};
use erfproto_wire::hello::Limits;

use crate::gate::Scheduler;
use crate::hash::{hash_bytes, hash_bytes_blocks, hash_file, hash_file_blocks, read_block_at};
use crate::target::Target;

/// 小文件阈值：≤ 此值走组帧。默认 64 KiB（块大小的一半，避免「一个文件一块」还去走块路径）。
pub const SMALL_FILE_THRESHOLD: u64 = 64 * 1024;
/// 暂停/取消的轮询粒度。20ms 远小于验收要求的 1s。
const POLL: Duration = Duration::from_millis(20);

#[derive(Debug, Clone)]
pub enum Source {
    Bytes(Vec<u8>),
    File(PathBuf),
}

#[derive(Debug, Clone)]
pub struct WriteAction {
    pub path: String,
    pub source: Source,
    pub mode: u32,
    /// 0＝沿用源文件 mtime（Bytes 源则为 0）。
    pub mtime_ns: u64,
    pub staged: bool,
    pub overwrite: bool,
    pub precondition: Option<Precondition>,
}

impl WriteAction {
    pub fn bytes(path: impl Into<String>, data: Vec<u8>) -> Self {
        Self { path: path.into(), source: Source::Bytes(data), mode: 0o644, mtime_ns: 0, staged: false, overwrite: true, precondition: None }
    }
    pub fn file(path: impl Into<String>, src: impl Into<PathBuf>) -> Self {
        Self { path: path.into(), source: Source::File(src.into()), mode: 0o644, mtime_ns: 0, staged: false, overwrite: true, precondition: None }
    }
}

/// planner 产出的动作流。上传/下载＝照搬动作；同步＝差异动作。引擎不区分模式。
#[derive(Debug, Clone)]
pub enum Action {
    Mkdir { path: String, mode: u32 },
    Write(WriteAction),
    Rename { from: String, to: String, overwrite: bool },
    SetAttr { path: String, mtime_ns: Option<u64>, mode: Option<u32> },
    /// 删除候选由 planner 生成；能不能删由逐目录门决定（草案 §15.1），引擎不自己做比较。
    Delete { path: String, precondition: Option<Precondition> },
    Verify { path: String, size: u64, hash: u64 },
}

impl Action {
    pub fn path(&self) -> &str {
        match self {
            Self::Mkdir { path, .. } | Self::SetAttr { path, .. } | Self::Delete { path, .. } | Self::Verify { path, .. } => path,
            Self::Write(w) => &w.path,
            Self::Rename { to, .. } => to,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ItemOutcome {
    pub path: String,
    pub action_id: u64,
    pub code: u16,
    pub message: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct RunReport {
    pub items: Vec<ItemOutcome>,
    pub succeeded: usize,
    pub failed: usize,
    pub skipped: usize,
    pub cancelled: bool,
}

impl RunReport {
    /// FSY 提交门口径：失败、跳过、取消任一非零都不算全成功（跳过也算未完成）。
    pub fn all_succeeded(&self) -> bool {
        self.failed == 0 && self.skipped == 0 && !self.cancelled
    }

    fn push(&mut self, o: ItemOutcome) {
        if o.code == status::OK {
            self.succeeded += 1;
        } else if o.code == status::PRECONDITION {
            // 前置复核挡住＝有意的非动作，记 Skipped（与 FSY InternalTransferEngine 一致，规范 §16.3）：
            // 计入未完成（挡提交门 AllSucceeded），但不算传输失败（删除门 SafeToDelete 只看 Failed）。
            self.skipped += 1;
        } else {
            self.failed += 1;
        }
        self.items.push(o);
    }

    fn push_skipped(&mut self, path: String, why: String) {
        self.skipped += 1;
        self.items.push(ItemOutcome { path, action_id: 0, code: status::PRECONDITION, message: Some(format!("跳过：{why}")) });
    }
}

/// 控制面钩子：暂停 / 取消 / 调速。可从别的线程调（控制 channel 不排在数据后面）。
#[derive(Debug)]
pub struct FlowControl {
    paused: AtomicBool,
    cancelled: AtomicBool,
    bps: AtomicU64,
    bucket: Mutex<Bucket>,
}

#[derive(Debug)]
struct Bucket {
    tokens: f64,
    last: Instant,
    /// 首次限速时把桶装满一个 burst：否则第一块就要白等 bytes/rate，起步被无谓罚慢。
    primed: bool,
}

impl Default for FlowControl {
    fn default() -> Self {
        Self { paused: AtomicBool::new(false), cancelled: AtomicBool::new(false), bps: AtomicU64::new(0), bucket: Mutex::new(Bucket { tokens: 0.0, last: Instant::now(), primed: false }) }
    }
}

impl FlowControl {
    pub fn new() -> Self {
        Self::default()
    }
    pub fn pause(&self) {
        self.paused.store(true, Ordering::SeqCst);
    }
    pub fn resume(&self) {
        self.paused.store(false, Ordering::SeqCst);
    }
    pub fn is_paused(&self) -> bool {
        self.paused.load(Ordering::SeqCst)
    }
    pub fn cancel(&self) {
        self.cancelled.store(true, Ordering::SeqCst);
    }
    pub fn is_cancelled(&self) -> bool {
        self.cancelled.load(Ordering::SeqCst)
    }
    /// 0＝不限速。
    pub fn set_throttle(&self, bytes_per_sec: u64) {
        self.bps.store(bytes_per_sec, Ordering::SeqCst);
    }
    pub fn throttle(&self) -> u64 {
        self.bps.load(Ordering::SeqCst)
    }

    /// 发一块之前调用。返回 false＝已取消，调用方必须停下（不回滚已落地项）。
    pub fn wait(&self, bytes: u64) -> bool {
        loop {
            if self.is_cancelled() {
                return false;
            }
            if self.is_paused() {
                thread::sleep(POLL);
                continue;
            }
            let bps = self.throttle();
            if bps == 0 {
                return true;
            }
            let delay = self.bucket.lock().map(|mut b| b.take(bytes, bps)).unwrap_or(Duration::ZERO);
            if delay.is_zero() {
                return true;
            }
            let mut deadline = Instant::now() + delay;
            loop {
                if self.is_cancelled() {
                    return false;
                }
                let now = Instant::now();
                if now >= deadline {
                    return true;
                }
                if self.is_paused() {
                    // 暂停期间不吃限速预算：把截止时刻往后推
                    deadline += POLL;
                    thread::sleep(POLL);
                    continue;
                }
                thread::sleep((deadline - now).min(POLL));
            }
        }
    }
}

impl Bucket {
    /// 令牌桶：够就立刻走，不够就**记欠账**并返回要等多久。burst＝1 秒的量（至少 64 KiB）。
    /// 为什么用负数欠账而不是清零：清零后等待期间的 refill 会把同一批字节再送一次，
    /// 实测限速会跑成设定值的约两倍。欠账让等待时间恰好抵掉欠的量，平均速率才等于设定值。
    fn take(&mut self, bytes: u64, bps: u64) -> Duration {
        let now = Instant::now();
        let elapsed = now.duration_since(self.last).as_secs_f64();
        self.last = now;
        let rate = bps as f64;
        let burst = rate.max(65_536.0);
        if !self.primed {
            self.tokens = burst;
            self.primed = true;
        }
        self.tokens = (self.tokens + elapsed * rate).min(burst);
        self.tokens -= bytes as f64;
        if self.tokens >= 0.0 {
            return Duration::ZERO;
        }
        Duration::from_secs_f64(-self.tokens / rate)
    }
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct Stats {
    pub bytes_sent: u64,
    pub blocks_sent: u64,
    pub batches: u64,
}

struct Prepared {
    w: WriteAction,
    size: u64,
    mtime_ns: u64,
    hashes: Vec<u64>,
    /// 小文件在 prepare 阶段就读进内存，组帧时直接拼；大文件为 None，逐块读。
    data: Option<Vec<u8>>,
}

pub struct Engine<'a, T: Target> {
    target: &'a mut T,
    manifest: &'a ClientManifest,
    limits: Limits,
    flow: Arc<FlowControl>,
    next_id: u64,
    pub stats: Stats,
}

impl<'a, T: Target> Engine<'a, T> {
    pub fn new(target: &'a mut T, manifest: &'a ClientManifest, limits: Limits, flow: Arc<FlowControl>) -> Self {
        // action_id 空间划分（临时名只取低 32 位，必须保证不撞名）：
        //   普通动作 id < 0x8000_0000；批内项 id = (批 id << 32) | 0x8000_0000 | 下标。
        // 于是普通 id 的低 32 位恒 < 0x8000_0000，批内项恒 >= 0x8000_0000，两者不可能撞。
        // 续跑时要把批 id 也算进水位（批内项的高 32 位就是批 id），否则会重复分配已用过的号。
        let max = manifest
            .all()
            .map(|v| {
                v.iter()
                    .map(|e| if e.action_id < 0x8000_0000 { e.action_id } else { e.action_id >> 32 })
                    .max()
                    .unwrap_or(0)
            })
            .unwrap_or(0);
        Self { target, manifest, limits, flow, next_id: max, stats: Stats::default() }
    }

    fn alloc_id(&mut self) -> u64 {
        self.next_id += 1;
        self.next_id
    }

    pub fn block_size(&self) -> u32 {
        self.limits.block_size
    }

    /// 照搬模式（上传/下载）：整批动作直接执行。
    /// 注意：这里**不 attest 任何目录的源侧扫描完整性**，所以动作流里若含 Delete，一律被门挡住并报告为跳过。
    /// 要放行删除，调用方必须用 Scheduler 显式登记扫描结果（同步模式由 planner 提供）。
    pub fn run(&mut self, actions: &[Action]) -> RunReport {
        let mut s = Scheduler::new();
        s.extend(actions.iter().cloned());
        self.run_stream(&mut s)
    }

    pub fn run_stream(&mut self, sched: &mut Scheduler) -> RunReport {
        let mut report = RunReport::default();
        let mut batch: Vec<Prepared> = Vec::new();
        let mut batch_bytes = 0u64;
        while let Some(a) = sched.next() {
            if self.flow.is_cancelled() {
                report.cancelled = true;
                break;
            }
            match a {
                Action::Write(w) => {
                    let prep = match self.prepare(&w) {
                        Ok(p) => p,
                        Err(o) => {
                            sched.note_result(&w.path, o.code);
                            report.push(o);
                            continue;
                        }
                    };
                    let fits = batch.len() < self.limits.max_batch_files as usize
                        && batch_bytes + prep.size <= self.limits.max_batch_bytes as u64;
                    if prep.size <= SMALL_FILE_THRESHOLD && fits {
                        batch_bytes += prep.size;
                        batch.push(prep);
                        continue;
                    }
                    // 先冲掉已攒的批，保持动作顺序（MKDIR 必须在写之前生效）
                    self.flush_batch(&mut batch, &mut batch_bytes, &mut report, sched);
                    if report.cancelled {
                        break;
                    }
                    if prep.size <= SMALL_FILE_THRESHOLD {
                        batch_bytes = prep.size;
                        batch.push(prep);
                    } else {
                        let path = prep.w.path.clone();
                        let o = self.write_large(prep);
                        sched.note_result(&path, o.code);
                        report.push(o);
                    }
                }
                other => {
                    self.flush_batch(&mut batch, &mut batch_bytes, &mut report, sched);
                    if report.cancelled {
                        break;
                    }
                    let scan_ok = sched.gate.scan_complete(parent_dir(other.path()));
                    let path = other.path().to_string();
                    let o = self.execute(&other, scan_ok);
                    sched.note_result(&path, o.code);
                    report.push(o);
                }
            }
            // 动作执行中途被取消（如大文件逐块发送时）也要如实置 cancelled：
            // 不能只靠下一轮循环顶的检查——最后一个动作取消时没有下一轮（沙箱 S9 抓出）。
            if self.flow.is_cancelled() {
                report.cancelled = true;
                break;
            }
        }
        if !report.cancelled {
            self.flush_batch(&mut batch, &mut batch_bytes, &mut report, sched);
        }
        // 仍被挡的删除：可见地报告为跳过，绝不静默丢
        for (p, why) in sched.blocked_deletes() {
            report.push_skipped(p, why);
        }
        report
    }

    /// 批量落定 STAGED 动作（草案 §6.2）。部分失败按项报告、不回滚已改名项；
    /// 客户端 manifest 也**按项**提交：只有真落定的项才标 Committed，失败项保留旧状态。
    /// 跨文件事务边界在这里，不在协议——协议不承诺跨文件 ACID。
    pub fn commit(&mut self, action_ids: &[u64]) -> RunReport {
        let mut report = RunReport::default();
        let aid = self.alloc_id();
        let reply = self.target.commit(&CommitReq { action_id: aid, action_ids: action_ids.to_vec() });
        let (rcode, rmsg) = (reply.code, reply.message.clone());
        let items = reply.items.unwrap_or_default();
        let entries = match self.manifest.all() {
            Ok(v) => v,
            Err(e) => {
                report.push(ItemOutcome { path: String::new(), action_id: aid, code: status::IO_ERROR, message: Some(format!("manifest 读取失败: {e}")) });
                return report;
            }
        };
        for it in items {
            let mut code = it.code;
            let mut message = it.message.clone();
            if code == status::OK {
                if let Some(e) = entries.iter().find(|e| e.action_id == it.action_id) {
                    if let Err(x) = self.manifest.set_state(&e.path, EntryState::Committed, None) {
                        code = status::IO_ERROR;
                        message = Some(format!("落定成功但 manifest 提交失败: {x}"));
                    }
                }
            }
            report.push(ItemOutcome { path: it.path.clone(), action_id: it.action_id, code, message });
        }
        if report.items.is_empty() && rcode != status::OK {
            report.push(ItemOutcome { path: String::new(), action_id: aid, code: rcode, message: rmsg });
        }
        report
    }

    fn prepare(&mut self, w: &WriteAction) -> Result<Prepared, ItemOutcome> {
        let err = |code: u16, m: String| ItemOutcome { path: w.path.clone(), action_id: 0, code, message: Some(m) };
        let bs = self.limits.block_size;
        if bs == 0 {
            return Err(err(status::PROTOCOL, "block_size 为 0".into()));
        }
        match &w.source {
            Source::Bytes(b) => {
                let size = b.len() as u64;
                let hashes = hash_bytes_blocks(b, bs);
                let data = if size <= SMALL_FILE_THRESHOLD { Some(b.clone()) } else { None };
                Ok(Prepared { w: w.clone(), size, mtime_ns: w.mtime_ns, hashes, data })
            }
            Source::File(p) => {
                let md = std::fs::metadata(p).map_err(|e| err(status::NOT_FOUND, format!("源不可读: {e}")))?;
                if md.is_dir() {
                    return Err(err(status::IS_DIR, "源是目录（目录请先展开成 MKDIR + 逐文件 Write）".into()));
                }
                let size = md.len();
                let mtime_ns = if w.mtime_ns != 0 {
                    w.mtime_ns
                } else {
                    md.modified().ok().and_then(|t| t.duration_since(UNIX_EPOCH).ok()).map(|d| d.as_nanos() as u64).unwrap_or(0)
                };
                let hashes = hash_file_blocks(p, bs).map_err(|e| err(status::IO_ERROR, format!("源哈希失败: {e}")))?;
                let data = if size <= SMALL_FILE_THRESHOLD {
                    Some(std::fs::read(p).map_err(|e| err(status::IO_ERROR, format!("源读取失败: {e}")))?)
                } else {
                    None
                };
                Ok(Prepared { w: w.clone(), size, mtime_ns, hashes, data })
            }
        }
    }

    fn flush_batch(&mut self, batch: &mut Vec<Prepared>, batch_bytes: &mut u64, report: &mut RunReport, sched: &mut Scheduler) {
        if batch.is_empty() {
            return;
        }
        let bid = self.alloc_id();
        let mut files = Vec::with_capacity(batch.len());
        let mut blob: Vec<u8> = Vec::with_capacity(*batch_bytes as usize);
        for p in batch.iter() {
            let data = p.data.as_deref().unwrap_or(&[]);
            files.push(BatchFile {
                path: p.w.path.clone(),
                mode: p.w.mode,
                mtime_ns: p.mtime_ns,
                size: p.size,
                payload_offset: blob.len() as u64,
                hash: hash_hex(hash_bytes(data)),
                flags: WriteFlags { overwrite: p.w.overwrite, staged: p.w.staged },
                precondition: p.w.precondition.clone(),
            });
            blob.extend_from_slice(data);
        }
        if !self.flow.wait(blob.len() as u64) {
            report.cancelled = true;
            batch.clear();
            *batch_bytes = 0;
            return;
        }
        let req = BatchWriteReq { action_id: bid, files, total_bytes: blob.len() as u64 };
        let reply = self.target.batch_write(&req, &blob);
        self.stats.batches += 1;
        self.stats.bytes_sent += blob.len() as u64;
        let items = reply.items.unwrap_or_default();
        for (i, p) in batch.iter().enumerate() {
            let aid = batch_item_id(bid, i);
            let item = items.get(i);
            let mut code = item.map(|x| x.code).unwrap_or(reply.code);
            let mut message = item.and_then(|x| x.message.clone()).or_else(|| reply.message.clone());
            let mut e = ManifestEntry::new(p.w.path.clone(), aid, p.size, p.mtime_ns, self.limits.block_size, p.hashes.clone());
            if code == status::OK {
                e.done = Bitmap::full(e.block_count());
                e.state = if p.w.staged { EntryState::Verified } else { EntryState::Committed };
            }
            if let Err(x) = self.manifest.put(&e) {
                // 传成功但状态记不下来＝不能报成功（跨文件事务边界在客户端 manifest）
                code = status::IO_ERROR;
                message = Some(format!("manifest 写入失败: {x}"));
            }
            sched.note_result(&p.w.path, code);
            report.push(ItemOutcome { path: p.w.path.clone(), action_id: aid, code, message });
        }
        batch.clear();
        *batch_bytes = 0;
    }

    fn write_large(&mut self, p: Prepared) -> ItemOutcome {
        let path = p.w.path.clone();
        let fail = |code: u16, m: String| ItemOutcome { path: path.clone(), action_id: 0, code, message: Some(m) };
        let bs = self.limits.block_size;
        let aid = match self.manifest.get(&path) {
            Ok(Some(old)) => old.action_id,
            _ => self.alloc_id(),
        };
        let mut entry = ManifestEntry::new(path.clone(), aid, p.size, p.mtime_ns, bs, p.hashes.clone());
        if let Ok(Some(old)) = self.manifest.get(&path) {
            // 源内容变了（块哈希不同）→ 旧位图作废，从头传；否则接着用
            if old.block_hashes == p.hashes && old.block_size == bs && old.size == p.size {
                entry = old;
            }
        }
        if entry.is_complete() && entry.state == EntryState::Committed {
            return ItemOutcome { path, action_id: aid, code: status::OK, message: Some("已完成，跳过".into()) };
        }

        let open = self.target.write_open(&WriteOpenReq {
            action_id: aid,
            path: path.clone(),
            size: Some(p.size),
            mode: p.w.mode,
            mtime_ns: p.mtime_ns,
            flags: WriteFlags { overwrite: p.w.overwrite, staged: p.w.staged },
            precondition: p.w.precondition.clone(),
        });
        if !open.is_ok() {
            return ItemOutcome { path, action_id: aid, code: open.code, message: open.message };
        }
        entry.temp_name = open.temp_name.clone();
        entry.state = EntryState::Transferring;
        if let Err(e) = self.manifest.put(&entry) {
            return fail(status::IO_ERROR, format!("manifest 写入失败: {e}"));
        }

        // 对账：只补双方不一致的块（草案 §6.3）。服务端没给实况就退回本地位图。
        let missing = match &open.view {
            Some(v) => reconcile(&[entry.clone()], &[v.clone()]).entries.first().map(|r| r.missing.clone()).unwrap_or_else(|| entry.done.missing()),
            None => entry.done.missing(),
        };

        for i in missing {
            let off = i as u64 * bs as u64;
            let data = match &p.w.source {
                Source::Bytes(b) => {
                    let lo = off as usize;
                    let hi = (lo + bs as usize).min(b.len());
                    if lo > b.len() {
                        return fail(status::IO_ERROR, "源比声明的短".into());
                    }
                    b[lo..hi].to_vec()
                }
                Source::File(src) => match read_block_at(src, off, bs) {
                    Ok(d) => d,
                    Err(e) => return fail(status::IO_ERROR, format!("读源块 {i} 失败: {e}")),
                },
            };
            if data.is_empty() {
                return fail(status::IO_ERROR, format!("源块 {i} 为空，源可能已变"));
            }
            if !self.flow.wait(data.len() as u64) {
                return fail(status::CANCELLED, "已取消（临时文件与位图保留，可续传）".into());
            }
            let h = DataHeader { offset: off, block_index: i };
            if let Some(err) = self.target.data(aid, &h, &data) {
                return ItemOutcome { path, action_id: aid, code: err.code, message: err.message };
            }
            self.stats.blocks_sent += 1;
            self.stats.bytes_sent += data.len() as u64;
            entry.done.set(i);
            if let Err(e) = self.manifest.mark_blocks(&path, &[i]) {
                return fail(status::IO_ERROR, format!("manifest 写入失败: {e}"));
            }
        }

        let whole = match &p.w.source {
            Source::Bytes(b) => hash_bytes(b),
            Source::File(src) => match hash_file(src) {
                Ok(h) => h,
                Err(e) => return fail(status::IO_ERROR, format!("源整文件哈希失败: {e}")),
            },
        };
        let close = self.target.write_close(&WriteCloseReq { action_id: aid, expected_hash: hash_hex(whole), expected_size: p.size });
        if close.is_ok() {
            entry.done = Bitmap::full(entry.block_count());
            entry.state = if p.w.staged { EntryState::Verified } else { EntryState::Committed };
            if let Err(e) = self.manifest.put(&entry) {
                return fail(status::IO_ERROR, format!("manifest 写入失败: {e}"));
            }
            return ItemOutcome { path, action_id: aid, code: status::OK, message: close.message };
        }
        // 校验不过：临时文件与位图都保留，下次只补缺块（草案 C2 / D1）
        entry.state = EntryState::Transferring;
        let _ = self.manifest.put(&entry);
        ItemOutcome { path, action_id: aid, code: close.code, message: close.message }
    }

    fn execute(&mut self, a: &Action, scan_complete: bool) -> ItemOutcome {
        let aid = self.alloc_id();
        let path = a.path().to_string();
        let reply = match a {
            Action::Mkdir { path, mode } => self.target.mkdir(&MkdirReq { action_id: aid, path: path.clone(), mode: *mode }),
            Action::Rename { from, to, overwrite } => self.target.rename(&RenameReq { action_id: aid, from: from.clone(), to: to.clone(), overwrite: *overwrite }),
            Action::SetAttr { path, mtime_ns, mode } => self.target.set_attr(&SetAttrReq { action_id: aid, path: path.clone(), mtime_ns: *mtime_ns, mode: *mode, uid: None, gid: None }),
            Action::Delete { path, precondition } => self.target.delete(&DeleteReq {
                action_id: aid,
                path: path.clone(),
                precondition: precondition.clone(),
                source_scan_complete: scan_complete,
            }),
            Action::Verify { path, size, hash } => self.target.verify(&VerifyReq { action_id: aid, path: path.clone(), hash: hash_hex(*hash), size: *size }),
            Action::Write(_) => return ItemOutcome { path, action_id: aid, code: status::PROTOCOL, message: Some("Write 应由批/块路径处理".into()) },
        };
        ItemOutcome { path, action_id: aid, code: reply.code, message: reply.message }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn throttle_bucket_limits_rate() {
        let mut b = Bucket { tokens: 0.0, last: Instant::now(), primed: false };
        // 1 MiB/s 下要发 2 MiB：第一秒的 burst 只够 1 MiB，剩下的要等
        let d = b.take(2 * 1024 * 1024, 1024 * 1024);
        assert!(d >= Duration::from_millis(900), "实际 {d:?}");
        assert!(d <= Duration::from_millis(1200), "实际 {d:?}");
    }

    #[test]
    fn pause_and_cancel_take_effect_fast() {
        let f = FlowControl::new();
        f.pause();
        let t = Instant::now();
        let handle = {
            let f = Arc::new(f);
            let f2 = f.clone();
            let h = thread::spawn(move || f2.wait(1024));
            thread::sleep(Duration::from_millis(120));
            assert!(t.elapsed() < Duration::from_millis(500), "暂停期间必须一直等");
            f.resume();
            h
        };
        assert!(handle.join().unwrap());
    }

    #[test]
    fn cancel_returns_false() {
        let f = FlowControl::new();
        f.cancel();
        assert!(!f.wait(1));
        let f2 = FlowControl::new();
        f2.set_throttle(1);
        let f2 = Arc::new(f2);
        let f3 = f2.clone();
        let h = thread::spawn(move || f3.wait(10_000_000));
        thread::sleep(Duration::from_millis(50));
        f2.cancel();
        assert!(!h.join().unwrap(), "限速等待中也要能立刻取消");
    }

    #[test]
    fn report_all_succeeded_is_strict() {
        let mut r = RunReport::default();
        assert!(r.all_succeeded());
        r.push_skipped("d/x".into(), "门未开".into());
        assert!(!r.all_succeeded(), "跳过也算未完成（FSY 提交门口径）");
    }
}