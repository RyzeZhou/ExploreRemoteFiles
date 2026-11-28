//! 本地文件系统目标：动作帧的可测实现（草案 §15「本卡用本地 FS 当传输目标」）。
//! agent 与引擎共用这一份，避免两边各写一套落地逻辑而对不上。
//! SSH 远端目标见 ssh.rs（本卡是 stub，留主机侧 WSL 验证）。
use std::collections::{BTreeMap, HashMap, HashSet};
use std::fs::{self, File, Metadata, OpenOptions};
use std::io::{self, Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::{Duration, UNIX_EPOCH};

use erfproto_state::ledger::{parent_dir, LedgerAction, LogRecord, ServerLedger};
use erfproto_state::{ActionState, CommittedFile, StateError};
use erfproto_wire::action::*;
use erfproto_wire::frame::{status, DataHeader};
use erfproto_wire::session::TEMP_NAMESPACE;
use erfproto_wire::{NameConstraints, Semantic};

use crate::hash::{hash_bytes, hash_file, read_full};
use crate::target::{DataReply, Target};
use xxhash_rust::xxh3::Xxh3;

/// 平台如实声明（草案 §5.1「谁声明，谁定语义」）。
/// Windows 上 mode/uid/gid 不可设、mtime 精度 100ns、大小写不敏感——不假装成 POSIX。
pub fn platform_semantic() -> Semantic {
    if cfg!(windows) {
        Semantic {
            backend: "ntfs".into(),
            case_sensitive: false,
            permission_model: "none".into(),
            mtime_precision_ns: 100,
            uid_mapping: "none".into(),
            name_constraints: NameConstraints {
                max_bytes: 255,
                forbidden: vec!["\0".into(), "/".into(), "\\".into()],
                reserved_names: vec!["CON".into(), "PRN".into(), "AUX".into(), "NUL".into(), "COM1".into(), "LPT1".into()],
            },
            collision_policy: "error".into(),
        }
    } else {
        Semantic::unix_default()
    }
}

pub fn mtime_precision_ns() -> u32 {
    if cfg!(windows) { 100 } else { 1 }
}

fn mtime_ns(md: &Metadata) -> u64 {
    md.modified().ok().and_then(|t| t.duration_since(UNIX_EPOCH).ok()).map(|d| d.as_nanos() as u64).unwrap_or(0)
}

fn apply_mtime(path: &Path, ns: u64) -> io::Result<()> {
    let f = OpenOptions::new().write(true).open(path)?;
    f.set_times(fs::FileTimes::new().set_modified(UNIX_EPOCH + Duration::from_nanos(ns)))
}

#[cfg(unix)]
fn apply_mode(path: &Path, mode: u32) -> io::Result<()> {
    use std::os::unix::fs::PermissionsExt;
    fs::set_permissions(path, fs::Permissions::from_mode(mode))
}

#[cfg(not(unix))]
fn apply_mode(_path: &Path, _mode: u32) -> io::Result<()> {
    Err(io::Error::new(io::ErrorKind::Unsupported, "本平台不支持 POSIX mode"))
}

struct OpenWrite {
    file: File,
    action: LedgerAction,
}

pub struct LocalFsTarget {
    root: PathBuf,
    /// 共享账本：agent 每条连接一个线程，但同一份账本（redb 内部串行化写事务）。
    ledger: Arc<ServerLedger>,
    session_id: String,
    block_size: u32,
    open: HashMap<u64, OpenWrite>,
}

type LResult = Result<ResultPayload, StateError>;
type PathResult = Result<PathBuf, (u16, String)>;

/// BATCH_READ 推流事件（单回调，避免 agent 侧多回调同时可变借用发送端）。
pub enum BatchReadEvent<'a> {
    Meta(FileMeta),
    Data(u64, u32, &'a [u8]),
    Item(ItemResult),
}

impl LocalFsTarget {
    pub fn new(root: impl Into<PathBuf>, ledger: Arc<ServerLedger>, session_id: impl Into<String>, block_size: u32) -> Self {
        Self { root: root.into(), ledger, session_id: session_id.into(), block_size, open: HashMap::new() }
    }

    pub fn root(&self) -> &Path {
        &self.root
    }

    pub fn ledger(&self) -> &ServerLedger {
        &self.ledger
    }

    pub fn block_size(&self) -> u32 {
        self.block_size
    }

    /// 临时名自描述（草案 §6.1）：跨会话幂等锚点是它，不是 action_id。
    pub fn temp_name(&self, action_id: u64) -> String {
        let s8: String = self.session_id.chars().take(8).collect();
        format!("{TEMP_NAMESPACE}{s8}-{:08x}", action_id as u32)
    }

    /// 下载读流（READ_OPEN 服务端侧）：安全解析 path，从 offset 逐块读并回调
    /// emit(offset, block_index, bytes)；返回 (文件总长, 所发范围 xxh3)。
    /// emit 返回 Err 即中断（客户端取消/写盘失败）。不保留句柄，读完即关。
    pub fn read_stream(
        &self,
        path: &str,
        offset: u64,
        emit: &mut dyn FnMut(u64, u32, &[u8]) -> Result<(), (u16, String)>,
    ) -> Result<(u64, String), (u16, String)> {
        let abs = self.resolve(path)?;
        let meta = fs::metadata(&abs).map_err(|e| (status::NOT_FOUND, e.to_string()))?;
        if meta.is_dir() {
            return Err((status::IS_DIR, "READ 目标是目录".into()));
        }
        let size = meta.len();
        if offset > size {
            return Err((status::PROTOCOL, "offset 超文件长".into()));
        }
        let mut f = File::open(&abs).map_err(|e| (status::IO_ERROR, e.to_string()))?;
        f.seek(SeekFrom::Start(offset)).map_err(|e| (status::IO_ERROR, e.to_string()))?;
        let mut h = Xxh3::new();
        let mut buf = vec![0u8; self.block_size as usize];
        let mut off = offset;
        let mut idx = 0u32;
        loop {
            let n = read_full(&mut f, &mut buf).map_err(|e| (status::IO_ERROR, e.to_string()))?;
            if n == 0 {
                break;
            }
            h.update(&buf[..n]);
            emit(off, idx, &buf[..n])?;
            off += n as u64;
            idx += 1;
        }
        Ok((size, hash_hex(h.digest())))
    }

    /// 递归列表（LIST_TREE 服务端侧）：一次拉整棵子树，分批回调 emit(&[TreeEntry])。
    /// 返回 (条目总数, issues)。symlink 叶子化不跟进（防成环）;不可读子目录记 issue
    /// 而非当空目录（草案 §5.3，complete=false 时 planner 禁入删除阶段）。
    /// 条目路径相对请求根；跳过临时命名空间。迭代栈遍历，深树不爆栈。
    pub fn list_tree(
        &self,
        path: &str,
        max_depth: u32,
        emit: &mut dyn FnMut(&[TreeEntry]) -> Result<(), (u16, String)>,
    ) -> Result<(u64, Vec<String>), (u16, String)> {
        let abs = self.resolve(path)?;
        let meta = fs::metadata(&abs).map_err(|e| (status::NOT_FOUND, e.to_string()))?;
        if !meta.is_dir() {
            return Err((status::NOT_DIR, "LIST_TREE 目标不是目录".into()));
        }
        let mut issues: Vec<String> = Vec::new();
        let mut count = 0u64;
        let mut batch: Vec<TreeEntry> = Vec::new();
        let mut batch_bytes = 0usize;
        // 栈元素：(绝对路径, 相对前缀, 深度)。深度 0＝请求根的直接子项。
        let mut stack: Vec<(PathBuf, String, u32)> = vec![(abs, String::new(), 0)];
        const HARD_DEPTH: u32 = 4096;
        const MAX_ENTRIES: u64 = 2_000_000;
        while let Some((dir, prefix, depth)) = stack.pop() {
            let rd = match fs::read_dir(&dir) {
                Ok(rd) => rd,
                Err(e) => {
                    issues.push(format!("{}: {e}", if prefix.is_empty() { "." } else { &prefix }));
                    continue;
                }
            };
            let mut kids: Vec<_> = rd.flatten().collect();
            kids.sort_by_key(|e| e.file_name());
            for e in kids {
                let name = e.file_name().to_string_lossy().into_owned();
                if name.starts_with(TEMP_NAMESPACE) {
                    continue; // 内部临时名不暴露
                }
                let rel = if prefix.is_empty() { name.clone() } else { format!("{prefix}/{name}") };
                let p = e.path();
                let md = match fs::symlink_metadata(&p) {
                    Ok(md) => md,
                    Err(err) => { issues.push(format!("{rel}: {err}")); continue; }
                };
                let is_symlink = md.file_type().is_symlink();
                let entry = if is_symlink {
                    // 叶子化：不跟进 symlink（防成环）;dangling＝follow 失败。
                    let dangling = fs::metadata(&p).is_err();
                    TreeEntry { path: rel.clone(), is_dir: false, size: 0, mtime_ns: mtime_ns(&md), mode: mode_of(&md), is_symlink: true, symlink_dangling: dangling }
                } else if md.is_dir() {
                    if (max_depth == 0 || depth + 1 < max_depth) && depth + 1 < HARD_DEPTH {
                        stack.push((p, rel.clone(), depth + 1));
                    } else if depth + 1 >= HARD_DEPTH {
                        issues.push(format!("{rel}: 超最大深度 {HARD_DEPTH}"));
                    }
                    TreeEntry { path: rel.clone(), is_dir: true, size: 0, mtime_ns: mtime_ns(&md), mode: mode_of(&md), is_symlink: false, symlink_dangling: false }
                } else {
                    TreeEntry { path: rel.clone(), is_dir: false, size: md.len(), mtime_ns: mtime_ns(&md), mode: mode_of(&md), is_symlink: false, symlink_dangling: false }
                };
                count += 1;
                batch_bytes += rel.len() + 96;
                batch.push(entry);
                if batch_bytes > 160 * 1024 {
                    emit(&batch)?;
                    batch.clear();
                    batch_bytes = 0;
                }
                if count >= MAX_ENTRIES {
                    issues.push(format!("条目数超上限 {MAX_ENTRIES}，列表截断"));
                    stack.clear();
                    break;
                }
            }
        }
        if !batch.is_empty() {
            emit(&batch)?;
        }
        Ok((count, issues))
    }

    /// 批量下载（BATCH_READ 服务端侧）：逐文件聚合推流。每个文件先 Meta(含整文件 hash)，
    /// 再按 block_size 分块 Data(offset 相对文件起点);跳过/失败 Item。
    /// 返回 (成功文件数, issues)。单文件缓冲上限 BATCH_FILE_MAX（大文件走 READ_OPEN）。
    /// symlink 叶子化跳过（无内容）;不内嵌比较——下载哪些文件由客户端清单决定。
    pub fn read_batch(
        &self,
        action_id: u64,
        root: &str,
        files: &[String],
        emit: &mut dyn FnMut(BatchReadEvent) -> Result<(), (u16, String)>,
    ) -> Result<(u64, Vec<String>), (u16, String)> {
        const BATCH_FILE_MAX: u64 = 4 * 1024 * 1024;
        let mut issues: Vec<String> = Vec::new();
        let mut ok_count = 0u64;
        for (i, file) in files.iter().enumerate() {
            let aid = batch_item_id(action_id, i);
            let full = if root.is_empty() { file.clone() } else { format!("{root}/{file}") };
            let abs = match self.resolve(&full) {
                Ok(p) => p,
                Err((c, m)) => {
                    emit(BatchReadEvent::Item(ItemResult { path: file.clone(), action_id: aid, code: c, message: Some(m.clone()) }))?;
                    issues.push(format!("{file}: [0x{c:04X}] {m}"));
                    continue;
                }
            };
            let md = match fs::symlink_metadata(&abs) {
                Ok(md) => md,
                Err(e) => {
                    let c = if e.kind() == io::ErrorKind::NotFound { status::NOT_FOUND } else { status::IO_ERROR };
                    emit(BatchReadEvent::Item(ItemResult { path: file.clone(), action_id: aid, code: c, message: Some(e.to_string()) }))?;
                    issues.push(format!("{file}: {e}"));
                    continue;
                }
            };
            if md.file_type().is_symlink() {
                emit(BatchReadEvent::Item(ItemResult { path: file.clone(), action_id: aid, code: status::OK, message: Some("symlink 叶子，无内容".into()) }))?;
                continue;
            }
            if md.is_dir() {
                emit(BatchReadEvent::Item(ItemResult { path: file.clone(), action_id: aid, code: status::IS_DIR, message: Some("目标是目录".into()) }))?;
                issues.push(format!("{file}: 是目录"));
                continue;
            }
            if md.len() > BATCH_FILE_MAX {
                let m = format!("超批量单文件上限 {BATCH_FILE_MAX}，请走 READ_OPEN");
                emit(BatchReadEvent::Item(ItemResult { path: file.clone(), action_id: aid, code: status::PROTOCOL, message: Some(m.clone()) }))?;
                issues.push(format!("{file}: {m}"));
                continue;
            }
            let mut buf = Vec::with_capacity(md.len() as usize);
            if let Err(e) = File::open(&abs).and_then(|mut f| f.read_to_end(&mut buf)) {
                emit(BatchReadEvent::Item(ItemResult { path: file.clone(), action_id: aid, code: status::IO_ERROR, message: Some(e.to_string()) }))?;
                issues.push(format!("{file}: {e}"));
                continue;
            }
            let hash = hash_bytes(&buf);
            emit(BatchReadEvent::Meta(FileMeta { path: file.clone(), size: buf.len() as u64, mtime_ns: mtime_ns(&md), mode: mode_of(&md), hash: hash_hex(hash) }))?;
            let bs = self.block_size as usize;
            let mut off = 0u64;
            for (idx, chunk) in buf.chunks(bs).enumerate() {
                emit(BatchReadEvent::Data(off, idx as u32, chunk))?;
                off += chunk.len() as u64;
            }
            ok_count += 1;
        }
        Ok((ok_count, issues))
    }

    fn resolve(&self, p: &str) -> PathResult {
        if p.is_empty() {
            return Err((status::PROTOCOL, "空路径".into()));
        }
        if p.contains('\0') || p.contains('\\') {
            return Err((status::PROTOCOL, "路径含非法字符（NUL 或反斜杠）".into()));
        }
        if p.starts_with('/') || (p.len() >= 2 && p.as_bytes()[1] == b':') {
            return Err((status::PERMISSION, "只接受相对 root 的路径".into()));
        }
        for c in p.split('/') {
            if c == ".." {
                return Err((status::PERMISSION, "根外路径穿越".into()));
            }
            if c == "." || c.is_empty() {
                return Err((status::PROTOCOL, "路径含空分量或 . 分量".into()));
            }
        }
        let last = p.rsplit('/').next().unwrap_or("");
        if last.starts_with(TEMP_NAMESPACE) {
            return Err((status::PERMISSION, "保留临时命名空间不可作为正式目标".into()));
        }
        Ok(self.root.join(p))
    }

    fn rel(&self, abs: &Path) -> String {
        abs.strip_prefix(&self.root).unwrap_or(abs).to_string_lossy().replace('\\', "/")
    }

    fn log(&self, action_id: u64, kind: &str, path: &str, code: u16, detail: &str) -> Result<(), StateError> {
        self.ledger.append_log(&LogRecord {
            seq: 0,
            session_id: self.session_id.clone(),
            action_id,
            kind: kind.into(),
            path: path.into(),
            code,
            detail: detail.into(),
        })?;
        Ok(())
    }

    fn finish(res: LResult, action_id: u64) -> ResultPayload {
        match res {
            Ok(p) => p,
            // 存储层失败也要如实回给客户端，不吞掉
            Err(e) => ResultPayload::err(action_id, status::IO_ERROR, e.to_string()),
        }
    }

    /// 前置复核（草案 §6.5）：目标自计划后已变 → PRECONDITION，不覆盖。
    fn check_precondition(target: &Path, pre: &Precondition) -> Option<(u16, String)> {
        match fs::metadata(target) {
            Err(e) if e.kind() == io::ErrorKind::NotFound => {
                if pre.expect_absent {
                    None
                } else {
                    Some((status::PRECONDITION, "计划时目标存在，现已消失".into()))
                }
            }
            Err(e) => Some((status::IO_ERROR, format!("stat 失败: {e}"))),
            Ok(md) => {
                if pre.expect_absent {
                    return Some((status::PRECONDITION, "计划时目标不存在，现已出现".into()));
                }
                if let Some(sz) = pre.size {
                    if md.len() != sz {
                        return Some((status::PRECONDITION, format!("size 变了：期望 {sz}，实际 {}", md.len())));
                    }
                }
                if let Some(mt) = pre.mtime_ns {
                    let actual = mtime_ns(&md);
                    if actual != mt {
                        return Some((status::PRECONDITION, format!("mtime 变了：期望 {mt}，实际 {actual}")));
                    }
                }
                None
            }
        }
    }

    /// 从磁盘临时文件重建已收块位图。
    /// 为什么不信账本：账本提交可能领先于尚未 fsync 的数据（WRITE_CLOSE 才整文件校验），
    /// 硬杀后磁盘才是事实。只认完整块；尾部残块只有在长度恰好等于声明大小时才认。
    fn rebuild_blocks(temp: &Path, block_size: u32, expected: Option<u64>) -> Result<BTreeMap<u32, u64>, StateError> {
        let mut out = BTreeMap::new();
        if !temp.exists() {
            return Ok(out);
        }
        let total = fs::metadata(temp)?.len();
        let mut f = File::open(temp)?;
        let mut buf = vec![0u8; block_size as usize];
        let mut idx = 0u32;
        loop {
            let n = read_full(&mut f, &mut buf)?;
            if n == 0 {
                break;
            }
            let off = idx as u64 * block_size as u64;
            let complete = n == block_size as usize || (expected == Some(total) && off + n as u64 == total);
            if complete {
                out.insert(idx, hash_bytes(&buf[..n]));
            }
            idx += 1;
        }
        Ok(out)
    }

    fn do_mkdir(&mut self, r: &MkdirReq) -> LResult {
        let p = match self.resolve(&r.path) {
            Ok(p) => p,
            Err((c, m)) => return Ok(ResultPayload::err(r.action_id, c, m)),
        };
        let code;
        let msg;
        match fs::metadata(&p) {
            Ok(md) if md.is_dir() => {
                code = status::OK; // 幂等：已存在且是目录 → OK
                msg = "已存在".to_string();
            }
            Ok(_) => {
                code = status::EXISTS;
                msg = "同名非目录已存在".into();
            }
            Err(e) if e.kind() == io::ErrorKind::NotFound => {
                // 单级创建：父目录不存在就如实报 NOT_FOUND，不替 planner 顺手建父目录
                match p.parent().map(fs::metadata) {
                    Some(Ok(md)) if md.is_dir() => match fs::create_dir(&p) {
                        Ok(()) => {
                            let _ = apply_mode(&p, r.mode); // permission_model=none 的平台上忽略，已在 semantic 声明
                            code = status::OK;
                            msg = String::new();
                        }
                        Err(e) => {
                            code = status::IO_ERROR;
                            msg = e.to_string();
                        }
                    },
                    _ => {
                        code = status::NOT_FOUND;
                        msg = "父目录不存在（MKDIR 是单级动作）".into();
                    }
                }
            }
            Err(e) => {
                code = status::IO_ERROR;
                msg = e.to_string();
            }
        }
        self.log(r.action_id, "mkdir", &r.path, code, &msg)?;
        let a = LedgerAction {
            session_id: self.session_id.clone(),
            action_id: r.action_id,
            path: r.path.clone(),
            temp_name: String::new(),
            expected_size: None,
            block_size: self.block_size,
            mtime_ns: 0,
            mode: r.mode,
            staged: false,
            blocks: BTreeMap::new(),
            state: if code == status::OK { ActionState::Committed } else { ActionState::Failed },
            code: Some(code),
        };
        self.ledger.put_action(&a)?;
        Ok(if code == status::OK {
            let mut p = ResultPayload::ok(r.action_id);
            if !msg.is_empty() { p.message = Some(msg); }
            p
        } else {
            ResultPayload::err(r.action_id, code, msg)
        })
    }

    fn do_write_open(&mut self, r: &WriteOpenReq) -> LResult {
        let target = match self.resolve(&r.path) {
            Ok(p) => p,
            Err((c, m)) => return Ok(ResultPayload::err(r.action_id, c, m)),
        };
        if let Some(pre) = &r.precondition {
            if let Some((c, m)) = Self::check_precondition(&target, pre) {
                self.log(r.action_id, "write_open", &r.path, c, &m)?;
                return Ok(ResultPayload::err(r.action_id, c, m));
            }
        }
        match fs::metadata(&target) {
            Ok(md) if md.is_dir() => return Ok(ResultPayload::err(r.action_id, status::IS_DIR, "目标是目录")),
            Ok(_) if !r.flags.overwrite => {
                return Ok(ResultPayload::err(r.action_id, status::EXISTS, "目标已存在且未声明 OVERWRITE"));
            }
            Ok(_) => {}
            Err(e) if e.kind() == io::ErrorKind::NotFound => {}
            Err(e) => return Ok(ResultPayload::err(r.action_id, status::IO_ERROR, e.to_string())),
        }
        let parent_ok = target.parent().map(|p| p.is_dir()).unwrap_or(false);
        if !parent_ok {
            return Ok(ResultPayload::err(r.action_id, status::NOT_FOUND, "父目录不存在（先发 MKDIR）"));
        }

        // 幂等：已落定/已 STAGED 的动作重放 → 回同一结果，不重复执行（草案 §6.1）
        if let Some(prev) = self.ledger.action(&self.session_id, r.action_id)? {
            if matches!(prev.state, ActionState::Committed | ActionState::Staged) {
                let mut p = ResultPayload::ok(r.action_id);
                p.temp_name = Some(prev.temp_name.clone());
                p.size = prev.expected_size;
                p.message = Some("幂等重放：动作已收尾".into());
                return Ok(p);
            }
            if prev.state == ActionState::Failed && !retryable(prev.code.unwrap_or(status::OK)) {
                return Ok(ResultPayload::err(r.action_id, prev.code.unwrap_or(status::IO_ERROR), "幂等重放：动作已失败且不可重试"));
            }
        }

        let temp_name = self.temp_name(r.action_id);
        let temp = target.with_file_name(&temp_name);
        // 临时名只取 action_id 低 32 位（草案 §6.1 的 <action8>），不同 id 理论上可能撞名。
        // 撞名必须显式报错，绝不覆盖别人的半成品。
        if let Some(other) = self.ledger.actions(&self.session_id)?.into_iter().find(|a| a.temp_name == temp_name && a.action_id != r.action_id) {
            let m = format!("临时名 {temp_name} 与动作 {} 冲突", other.action_id);
            self.log(r.action_id, "write_open", &r.path, status::EXISTS, &m)?;
            return Ok(ResultPayload::err(r.action_id, status::EXISTS, m));
        }
        if temp.exists() && fs::metadata(&temp)?.is_dir() {
            return Ok(ResultPayload::err(r.action_id, status::EXISTS, "临时名被目录占用"));
        }
        let blocks = Self::rebuild_blocks(&temp, self.block_size, r.size)?;
        let file = OpenOptions::new().create(true).read(true).write(true).open(&temp)?;
        let len = file.metadata()?.len();
        let action = LedgerAction {
            session_id: self.session_id.clone(),
            action_id: r.action_id,
            path: r.path.clone(),
            temp_name: temp_name.clone(),
            expected_size: r.size,
            block_size: self.block_size,
            mtime_ns: r.mtime_ns,
            mode: r.mode,
            staged: r.flags.staged,
            blocks,
            state: ActionState::Open,
            code: None,
        };
        self.ledger.put_action(&action)?;
        self.log(r.action_id, "write_open", &r.path, status::OK, &format!("temp={temp_name} len={len}"))?;
        let view = action.to_view(len);
        self.open.insert(r.action_id, OpenWrite { file, action });
        let mut p = ResultPayload::ok(r.action_id);
        p.temp_name = Some(temp_name);
        p.size = Some(len); // 回当前临时长度，客户端据此续传
        p.view = Some(view);
        Ok(p)
    }

    fn do_data(&mut self, action_id: u64, h: &DataHeader, bytes: &[u8]) -> Result<DataReply, StateError> {
        let bs = self.block_size as u64;
        if bs == 0 {
            return Ok(Some(ResultPayload::err(action_id, status::PROTOCOL, "block_size 为 0")));
        }
        if h.block_index as u64 != h.offset / bs {
            return Ok(Some(ResultPayload::err(action_id, status::PROTOCOL, "定长模式 block_index 必须等于 offset/block_size")));
        }
        let ow = match self.open.get_mut(&action_id) {
            Some(ow) => ow,
            None => {
                return Ok(Some(ResultPayload::err(action_id, status::PROTOCOL, "DATA 没有对应的 WRITE_OPEN（重连后须重新 WRITE_OPEN）")));
            }
        };
        let end = h.offset + bytes.len() as u64;
        if let Some(sz) = ow.action.expected_size {
            if end > sz {
                return Ok(Some(ResultPayload::err(action_id, status::PROTOCOL, format!("DATA 超出声明大小 {sz}"))));
            }
        }
        ow.file.seek(SeekFrom::Start(h.offset))?;
        ow.file.write_all(bytes)?;

        let before = ow.action.blocks.clone();
        record_blocks(&mut ow.action, h.offset, bytes, self.block_size);
        // 只有块集合变了才提交账本：半块写入不改变位图，不必逐帧 fsync。
        // 数据本身不逐块 fsync——WRITE_CLOSE 会整文件校验，任何损坏都过不了改名那一关。
        if ow.action.blocks != before {
            let snapshot = ow.action.clone();
            self.ledger.put_action(&snapshot)?;
        }
        Ok(None)
    }

    fn do_write_close(&mut self, r: &WriteCloseReq) -> LResult {
        let expected = match parse_hash(&r.expected_hash) {
            Ok(h) => h,
            Err(e) => return Ok(ResultPayload::err(r.action_id, e.code, e.message)),
        };
        let prev = self.ledger.action(&self.session_id, r.action_id)?;
        let Some(prev) = prev else {
            return Ok(ResultPayload::err(r.action_id, status::NOT_FOUND, "没有该动作的 WRITE_OPEN 记录"));
        };
        if matches!(prev.state, ActionState::Committed | ActionState::Staged) {
            let mut p = ResultPayload::ok(r.action_id);
            p.temp_name = Some(prev.temp_name.clone());
            p.size = Some(r.expected_size);
            p.hash = Some(r.expected_hash.clone());
            p.message = Some("幂等重放：动作已收尾".into());
            return Ok(p);
        }

        let target = self.resolve(&prev.path).map_err(|(c, m)| StateError::Store(format!("[0x{c:04X}] {m}")))?;
        let temp = target.with_file_name(&prev.temp_name);
        if let Some(ow) = self.open.remove(&r.action_id) {
            ow.file.sync_all()?; // 校验前先落盘，避免校到页缓存里的假数据
            drop(ow);
        }
        if !temp.exists() {
            self.mark_failed(&prev, status::NOT_FOUND, "临时文件不见了")?;
            return Ok(ResultPayload::err(r.action_id, status::NOT_FOUND, "临时文件不见了"));
        }
        let len = fs::metadata(&temp)?.len();
        if len != r.expected_size {
            // 校验不过：保留临时文件可续传，绝不改名（草案 C2）
            self.mark_failed(&prev, status::CHECKSUM, &format!("长度不符：期望 {}，实际 {len}", r.expected_size))?;
            return Ok(ResultPayload::err(r.action_id, status::CHECKSUM, format!("长度不符：期望 {}，实际 {len}", r.expected_size)));
        }
        let actual = hash_file(&temp)?;
        if actual != expected {
            self.mark_failed(&prev, status::CHECKSUM, "整文件哈希不符")?;
            return Ok(ResultPayload::err(r.action_id, status::CHECKSUM, format!("哈希不符：期望 {}，实际 {}", r.expected_hash, hash_hex(actual))));
        }

        apply_mtime(&temp, prev.mtime_ns)?;
        if prev.staged {
            self.ledger.update_action(&self.session_id, r.action_id, |a| {
                a.state = ActionState::Staged;
                a.code = Some(status::OK);
            })?;
            self.log(r.action_id, "write_close", &prev.path, status::OK, "STAGED 留临时名")?;
            let mut p = ResultPayload::ok(r.action_id);
            p.temp_name = Some(prev.temp_name.clone());
            p.hash = Some(r.expected_hash.clone());
            p.size = Some(len);
            p.message = Some("STAGED：等 COMMIT 落定".into());
            return Ok(p);
        }
        self.land(&prev, &temp, &target, actual, len, r.action_id, "write_close")
    }

    /// 校验通过后的原子改名落地 + 账本记「已落定」。
    fn land(&self, prev: &LedgerAction, temp: &Path, target: &Path, hash: u64, len: u64, action_id: u64, kind: &str) -> LResult {
        if let Err(e) = fs::rename(temp, target) {
            self.mark_failed(prev, status::IO_ERROR, &e.to_string())?;
            return Ok(ResultPayload::err(action_id, status::IO_ERROR, format!("改名失败: {e}")));
        }
        self.ledger.update_action(&self.session_id, action_id, |a| {
            a.state = ActionState::Committed;
            a.code = Some(status::OK);
        })?;
        self.ledger.commit_file(&CommittedFile {
            session_id: self.session_id.clone(),
            path: prev.path.clone(),
            size: len,
            mtime_ns: prev.mtime_ns,
            hash,
            action_id,
        })?;
        self.log(action_id, kind, &prev.path, status::OK, &format!("landed size={len}"))?;
        let mut p = ResultPayload::ok(action_id);
        p.hash = Some(hash_hex(hash));
        p.size = Some(len);
        Ok(p)
    }

    fn mark_failed(&self, prev: &LedgerAction, code: u16, detail: &str) -> Result<(), StateError> {
        self.ledger.update_action(&self.session_id, prev.action_id, |a| {
            a.state = ActionState::Failed;
            a.code = Some(code);
        })?;
        self.log(prev.action_id, "write_close", &prev.path, code, detail)?;
        Ok(())
    }

    fn do_batch_write(&mut self, r: &BatchWriteReq, blob: &[u8]) -> LResult {
        if blob.len() as u64 != r.total_bytes {
            return Ok(ResultPayload::err(r.action_id, status::PROTOCOL, format!("burst 字节数不符：清单 {}，实际 {}", r.total_bytes, blob.len())));
        }
        let mut items = Vec::new();
        let mut all_ok = true;
        let mut common: Option<String> = None;
        // 组提交：逐文件只做文件系统工作（写临时→sync→校验→改名），账本记录先收集，
        // 末尾一个写事务批量落账（每批 1 次 fsync，而非每文件 3 次）。原子纪律不变。
        let mut pending_actions: Vec<LedgerAction> = Vec::new();
        let mut pending_committed: Vec<CommittedFile> = Vec::new();
        let mut pending_logs: Vec<LogRecord> = Vec::new();
        for (i, f) in r.files.iter().enumerate() {
            let aid = batch_item_id(r.action_id, i);
            let code;
            let msg;
            let lo = f.payload_offset as usize;
            let hi = lo + f.size as usize;
            if hi > blob.len() {
                items.push(ItemResult { path: f.path.clone(), action_id: aid, code: status::PROTOCOL, message: Some("payload_offset/size 越界".into()) });
                all_ok = false;
                continue;
            }
            let data = &blob[lo..hi];
            let target = match self.resolve(&f.path) {
                Ok(p) => p,
                Err((c, m)) => {
                    items.push(ItemResult { path: f.path.clone(), action_id: aid, code: c, message: Some(m) });
                    all_ok = false;
                    continue;
                }
            };
            let dir = parent_dir(&f.path).to_string();
            common = Some(match common { None => dir, Some(c) if c == dir => c, Some(_) => String::new() });

            if let Some(pre) = &f.precondition {
                if let Some((c, m)) = Self::check_precondition(&target, pre) {
                    items.push(ItemResult { path: f.path.clone(), action_id: aid, code: c, message: Some(m) });
                    all_ok = false;
                    continue;
                }
            }
            match fs::metadata(&target) {
                Ok(md) if md.is_dir() => {
                    items.push(ItemResult { path: f.path.clone(), action_id: aid, code: status::IS_DIR, message: Some("目标是目录".into()) });
                    all_ok = false;
                    continue;
                }
                Ok(_) if !f.flags.overwrite => {
                    items.push(ItemResult { path: f.path.clone(), action_id: aid, code: status::EXISTS, message: Some("目标已存在且未声明 OVERWRITE".into()) });
                    all_ok = false;
                    continue;
                }
                _ => {}
            }
            if !target.parent().map(|p| p.is_dir()).unwrap_or(false) {
                items.push(ItemResult { path: f.path.clone(), action_id: aid, code: status::NOT_FOUND, message: Some("父目录不存在".into()) });
                all_ok = false;
                continue;
            }
            let want = match parse_hash(&f.hash) {
                Ok(h) => h,
                Err(e) => {
                    items.push(ItemResult { path: f.path.clone(), action_id: aid, code: e.code, message: Some(e.message) });
                    all_ok = false;
                    continue;
                }
            };
            // 组帧不豁免原子纪律：临时名 → 校验 → 改名，逐文件走一遍
            let temp = target.with_file_name(self.temp_name(aid));
            let wrote = (|| -> io::Result<()> {
                let mut tf = OpenOptions::new().create(true).write(true).truncate(true).open(&temp)?;
                tf.write_all(data)?;
                // 空文件无数据可刷，省一次 fsync（海量微型文件的主要剩余成本）;
                // 非空仍逐文件 sync 保证改名前数据落盘（崩溃安全不变）。
                if !data.is_empty() {
                    tf.sync_all()?;
                }
                Ok(())
            })();
            if let Err(e) = wrote {
                code = status::IO_ERROR;
                msg = e.to_string();
            } else if hash_bytes(data) != want {
                code = status::CHECKSUM;
                msg = "哈希不符，临时文件保留".into();
            } else if let Err(e) = apply_mtime(&temp, f.mtime_ns) {
                code = status::IO_ERROR;
                msg = format!("设 mtime 失败: {e}");
            } else if f.flags.staged {
                code = status::OK;
                msg = "STAGED".into();
            } else if let Err(e) = fs::rename(&temp, &target) {
                code = status::IO_ERROR;
                msg = format!("改名失败: {e}");
            } else {
                code = status::OK;
                msg = String::new();
            }
            let landed = code == status::OK && !f.flags.staged;
            if code != status::OK {
                all_ok = false;
            }
            let staged_ok = code == status::OK && f.flags.staged;
            pending_actions.push(LedgerAction {
                session_id: self.session_id.clone(),
                action_id: aid,
                path: f.path.clone(),
                temp_name: self.temp_name(aid),
                expected_size: Some(f.size),
                block_size: self.block_size,
                mtime_ns: f.mtime_ns,
                mode: f.mode,
                staged: f.flags.staged,
                blocks: if code == status::OK { [(0u32, want)].into_iter().collect() } else { BTreeMap::new() },
                state: if landed { ActionState::Committed } else if staged_ok { ActionState::Staged } else { ActionState::Failed },
                code: Some(code),
            });
            if landed {
                pending_committed.push(CommittedFile {
                    session_id: self.session_id.clone(),
                    path: f.path.clone(),
                    size: f.size,
                    mtime_ns: f.mtime_ns,
                    hash: want,
                    action_id: aid,
                });
            }
            pending_logs.push(LogRecord {
                seq: 0, session_id: self.session_id.clone(), action_id: aid,
                kind: "batch_write".into(), path: f.path.clone(), code, detail: msg.clone(),
            });
            items.push(ItemResult {
                path: f.path.clone(),
                action_id: aid,
                code,
                message: if msg.is_empty() { None } else { Some(msg) },
            });
        }
        // 批动作本身也记一条：逐目录删除门看的是「该目录加性动作是否全成功」
        let dir = common.unwrap_or_default();
        let code = if all_ok { status::OK } else { status::PARTIAL };
        let batch_action = LedgerAction {
            session_id: self.session_id.clone(),
            action_id: r.action_id,
            path: dir,
            temp_name: String::new(),
            expected_size: Some(r.total_bytes),
            block_size: self.block_size,
            mtime_ns: 0,
            mode: 0,
            staged: false,
            blocks: BTreeMap::new(),
            state: if all_ok { ActionState::Committed } else { ActionState::Failed },
            code: Some(code),
        };
        let batch_log = LogRecord {
            seq: 0, session_id: self.session_id.clone(), action_id: r.action_id,
            kind: "batch_write".into(), path: String::new(), code, detail: format!("{} 个文件", r.files.len()),
        };
        // 一个写事务批量落账：整批要么全记要么全不记（原子），只 fsync 一次。
        self.ledger.group_commit(|txn, db| {
            for a in &pending_actions { ServerLedger::put_action_in(txn, a)?; }
            for c in &pending_committed { ServerLedger::commit_file_in(txn, c)?; }
            for l in &pending_logs { ServerLedger::append_log_in(txn, db, l)?; }
            ServerLedger::put_action_in(txn, &batch_action)?;
            ServerLedger::append_log_in(txn, db, &batch_log)?;
            Ok(())
        })?;
        let mut p = if all_ok {
            ResultPayload::ok(r.action_id)
        } else {
            ResultPayload::err(r.action_id, code, "部分文件失败，按项报告")
        };
        p.items = Some(items);
        Ok(p)
    }

    fn do_rename(&mut self, r: &RenameReq) -> LResult {
        let from = match self.resolve(&r.from) { Ok(p) => p, Err((c, m)) => return Ok(ResultPayload::err(r.action_id, c, m)) };
        let to = match self.resolve(&r.to) { Ok(p) => p, Err((c, m)) => return Ok(ResultPayload::err(r.action_id, c, m)) };
        if !from.exists() {
            return Ok(ResultPayload::err(r.action_id, status::NOT_FOUND, "源不存在"));
        }
        if to.exists() && !r.overwrite {
            return Ok(ResultPayload::err(r.action_id, status::EXISTS, "目标已存在且未声明 overwrite"));
        }
        let (code, msg) = match fs::rename(&from, &to) {
            Ok(()) => (status::OK, String::new()),
            Err(e) => (status::IO_ERROR, e.to_string()),
        };
        self.log(r.action_id, "rename", &r.to, code, &msg)?;
        Ok(if code == status::OK { ResultPayload::ok(r.action_id) } else { ResultPayload::err(r.action_id, code, msg) })
    }

    fn do_set_attr(&mut self, r: &SetAttrReq) -> LResult {
        let p = match self.resolve(&r.path) { Ok(p) => p, Err((c, m)) => return Ok(ResultPayload::err(r.action_id, c, m)) };
        if !p.exists() {
            return Ok(ResultPayload::err(r.action_id, status::NOT_FOUND, "目标不存在"));
        }
        let mut applied = 0;
        let mut failed: Vec<String> = Vec::new();
        if let Some(mt) = r.mtime_ns {
            match apply_mtime(&p, mt) {
                Ok(()) => applied += 1,
                Err(e) => failed.push(format!("mtime: {e}")),
            }
        }
        if let Some(mode) = r.mode {
            match apply_mode(&p, mode) {
                Ok(()) => applied += 1,
                Err(e) => failed.push(format!("mode: {e}")),
            }
        }
        if r.uid.is_some() { failed.push("uid: 本平台不支持".into()); }
        if r.gid.is_some() { failed.push("gid: 本平台不支持".into()); }
        // 成败如实：全成 OK，部分成 PARTIAL（禁止报成功），全不成 UNSUPPORTED
        let code = if failed.is_empty() && applied > 0 {
            status::OK
        } else if applied > 0 {
            status::PARTIAL
        } else if failed.is_empty() {
            status::OK
        } else {
            status::UNSUPPORTED
        };
        let msg = failed.join("; ");
        self.log(r.action_id, "set_attr", &r.path, code, &msg)?;
        Ok(if code == status::OK { ResultPayload::ok(r.action_id) } else { ResultPayload::err(r.action_id, code, msg) })
    }

    fn do_delete(&mut self, r: &DeleteReq) -> LResult {
        // 逐目录删除门（草案 §15.1）：源侧扫描不完整 → 绝不删。
        if !r.source_scan_complete {
            let m = "删除门：客户端未 attest 源侧该目录扫描完整";
            self.log(r.action_id, "delete", &r.path, status::PRECONDITION, m)?;
            return Ok(ResultPayload::err(r.action_id, status::PRECONDITION, m));
        }
        let dir = parent_dir(&r.path);
        if !self.ledger.additive_all_ok(&self.session_id, dir)? {
            let m = format!("删除门：目录 {dir} 的加性传输未全成功");
            self.log(r.action_id, "delete", &r.path, status::PRECONDITION, &m)?;
            return Ok(ResultPayload::err(r.action_id, status::PRECONDITION, m));
        }
        let p = match self.resolve(&r.path) { Ok(p) => p, Err((c, m)) => return Ok(ResultPayload::err(r.action_id, c, m)) };
        let md = match fs::metadata(&p) {
            Ok(md) => md,
            Err(e) if e.kind() == io::ErrorKind::NotFound => {
                return Ok(ResultPayload::err(r.action_id, status::NOT_FOUND, "目标不存在"));
            }
            Err(e) => return Ok(ResultPayload::err(r.action_id, status::IO_ERROR, e.to_string())),
        };
        // 逐项前置复核：服务端自己再 stat 一遍，不只信客户端带来的期望值
        if let Some(pre) = &r.precondition {
            if let Some((c, m)) = Self::check_precondition(&p, pre) {
                self.log(r.action_id, "delete", &r.path, c, &m)?;
                return Ok(ResultPayload::err(r.action_id, c, m));
            }
        }
        let res = if md.is_dir() { fs::remove_dir(&p) } else { fs::remove_file(&p) };
        let (code, msg) = match res {
            Ok(()) => (status::OK, String::new()),
            Err(e) if e.kind() == io::ErrorKind::DirectoryNotEmpty => (status::NOT_EMPTY, "目录非空（DELETE 不做递归删除）".into()),
            Err(e) => (status::IO_ERROR, e.to_string()),
        };
        self.log(r.action_id, "delete", &r.path, code, &msg)?;
        Ok(if code == status::OK { ResultPayload::ok(r.action_id) } else { ResultPayload::err(r.action_id, code, msg) })
    }

    fn do_verify(&mut self, r: &VerifyReq) -> LResult {
        let p = match self.resolve(&r.path) { Ok(p) => p, Err((c, m)) => return Ok(ResultPayload::err(r.action_id, c, m)) };
        let want = match parse_hash(&r.hash) { Ok(h) => h, Err(e) => return Ok(ResultPayload::err(r.action_id, e.code, e.message)) };
        let md = match fs::metadata(&p) {
            Ok(md) => md,
            Err(e) if e.kind() == io::ErrorKind::NotFound => return Ok(ResultPayload::err(r.action_id, status::NOT_FOUND, "目标不存在")),
            Err(e) => return Ok(ResultPayload::err(r.action_id, status::IO_ERROR, e.to_string())),
        };
        if md.len() != r.size {
            return Ok(ResultPayload::err(r.action_id, status::CHECKSUM, format!("长度不符：期望 {}，实际 {}", r.size, md.len())));
        }
        let actual = hash_file(&p)?;
        self.log(r.action_id, "verify", &r.path, if actual == want { status::OK } else { status::CHECKSUM }, "")?;
        if actual != want {
            return Ok(ResultPayload::err(r.action_id, status::CHECKSUM, format!("哈希不符：期望 {}，实际 {}", r.hash, hash_hex(actual))));
        }
        let mut out = ResultPayload::ok(r.action_id);
        out.hash = Some(hash_hex(actual));
        out.size = Some(md.len());
        Ok(out)
    }

    fn do_stat_batch(&mut self, r: &StatBatchReq) -> LResult {
        let mut entries = Vec::new();
        let mut issues = Vec::new();
        for path in &r.paths {
            let p = match self.resolve(path) {
                Ok(p) => p,
                Err((c, m)) => {
                    issues.push(format!("{path}: [0x{c:04X}] {m}"));
                    continue;
                }
            };
            match fs::metadata(&p) {
                Ok(md) => entries.push(StatEntry {
                    path: path.clone(),
                    exists: true,
                    is_dir: md.is_dir(),
                    size: md.len(),
                    mtime_ns: mtime_ns(&md),
                    mode: mode_of(&md),
                }),
                // 不存在是正常答案，不是 issue
                Err(e) if e.kind() == io::ErrorKind::NotFound => entries.push(StatEntry {
                    path: path.clone(), exists: false, is_dir: false, size: 0, mtime_ns: 0, mode: 0,
                }),
                // 不可读/不是目录 → issues + complete=false，绝不当空目录（草案 §5.3）
                Err(e) => issues.push(format!("{path}: {e}")),
            }
        }
        let complete = issues.is_empty();
        let mut out = ResultPayload::ok(r.action_id);
        out.entries = Some(entries);
        out.complete = Some(complete);
        out.issues = Some(issues);
        if !complete {
            out.code = status::PARTIAL;
            out.message = Some("扫描不完整：planner 禁止进入删除阶段".into());
        }
        Ok(out)
    }

    fn do_commit(&mut self, r: &CommitReq) -> LResult {
        let mut items = Vec::new();
        let mut all_ok = true;
        for aid in &r.action_ids {
            let prev = self.ledger.action(&self.session_id, *aid)?;
            let Some(prev) = prev else {
                items.push(ItemResult { path: String::new(), action_id: *aid, code: status::NOT_FOUND, message: Some("账本无此动作".into()) });
                all_ok = false;
                continue;
            };
            if prev.state == ActionState::Committed {
                items.push(ItemResult { path: prev.path.clone(), action_id: *aid, code: status::OK, message: Some("已落定（幂等）".into()) });
                continue;
            }
            if prev.state != ActionState::Staged {
                items.push(ItemResult { path: prev.path.clone(), action_id: *aid, code: status::PRECONDITION, message: Some(format!("不是 STAGED（当前 {}）", prev.state.as_str())) });
                all_ok = false;
                continue;
            }
            let target = match self.resolve(&prev.path) {
                Ok(p) => p,
                Err((c, m)) => {
                    items.push(ItemResult { path: prev.path.clone(), action_id: *aid, code: c, message: Some(m) });
                    all_ok = false;
                    continue;
                }
            };
            let temp = target.with_file_name(&prev.temp_name);
            let len = match fs::metadata(&temp) {
                Ok(md) => md.len(),
                Err(e) => {
                    items.push(ItemResult { path: prev.path.clone(), action_id: *aid, code: status::NOT_FOUND, message: Some(format!("临时文件丢失: {e}")) });
                    all_ok = false;
                    continue;
                }
            };
            if Some(len) != prev.expected_size {
                items.push(ItemResult { path: prev.path.clone(), action_id: *aid, code: status::CHECKSUM, message: Some("临时文件长度与声明不符".into()) });
                all_ok = false;
                continue;
            }
            // COMMIT 不重算整文件哈希（WRITE_CLOSE 已校验）；这里只复核长度与存在性
            let hash = hash_file(&temp)?;
            match fs::rename(&temp, &target) {
                Ok(()) => {
                    self.ledger.update_action(&self.session_id, *aid, |a| { a.state = ActionState::Committed; a.code = Some(status::OK); })?;
                    self.ledger.commit_file(&CommittedFile {
                        session_id: self.session_id.clone(), path: prev.path.clone(), size: len, mtime_ns: prev.mtime_ns, hash, action_id: *aid,
                    })?;
                    self.log(*aid, "commit", &prev.path, status::OK, "landed")?;
                    items.push(ItemResult { path: prev.path.clone(), action_id: *aid, code: status::OK, message: None });
                }
                // 部分失败按项报告，**不回滚已改名项**（草案 §6.2：不承诺跨文件 ACID）
                Err(e) => {
                    self.log(*aid, "commit", &prev.path, status::IO_ERROR, &e.to_string())?;
                    items.push(ItemResult { path: prev.path.clone(), action_id: *aid, code: status::IO_ERROR, message: Some(e.to_string()) });
                    all_ok = false;
                }
            }
        }
        let code = if all_ok { status::OK } else { status::PARTIAL };
        let mut out = if all_ok { ResultPayload::ok(r.action_id) } else { ResultPayload::err(r.action_id, code, "部分失败，已改名项不回滚") };
        out.items = Some(items);
        Ok(out)
    }

    fn do_reconnect(&mut self, r: &ReconnectReq) -> LResult {
        // 重新挂到旧会话：临时名锚点含 session8，沿用同一 session_id 才能指向同一个临时文件。
        // 回的是**整个会话账本**（含 MKDIR 等），请求里的 entries 只是客户端关心什么的提示，不做过滤。
        self.open.clear();
        self.session_id = r.session_id.clone();
        let actions = self.ledger.actions(&self.session_id)?;
        let known: HashSet<String> = actions.iter().map(|a| a.temp_name.clone()).collect();
        let mut views = Vec::new();
        for a in &actions {
            let len = if a.temp_name.is_empty() {
                0
            } else {
                let target = self.root.join(&a.path);
                let temp = target.with_file_name(&a.temp_name);
                fs::metadata(&temp).map(|m| m.len()).unwrap_or(0)
            };
            views.push(a.to_view(len));
        }
        let mut orphans = Vec::new();
        self.walk_temps(&self.root.clone(), &known, &mut orphans)?;
        let mut out = ResultPayload::ok(0);
        out.actions = Some(views);
        out.orphan_temps = Some(orphans);
        out.session_id = Some(self.session_id.clone());
        Ok(out)
    }

    fn walk_temps(&self, dir: &Path, known: &HashSet<String>, out: &mut Vec<String>) -> Result<(), StateError> {
        let rd = match fs::read_dir(dir) { Ok(rd) => rd, Err(_) => return Ok(()) };
        for e in rd.flatten() {
            let p = e.path();
            let name = e.file_name().to_string_lossy().into_owned();
            if p.is_dir() {
                self.walk_temps(&p, known, out)?;
            } else if name.starts_with(TEMP_NAMESPACE) && !known.contains(&name) {
                out.push(self.rel(&p));
            }
        }
        Ok(())
    }
}

/// 批内逐文件动作 id 的派生规则是协议口径，定义在 wire::action::batch_item_id。
pub use erfproto_wire::action::batch_item_id;

#[cfg(test)]
mod tests {
    use super::*;

    fn target(tag: &str) -> (PathBuf, LocalFsTarget) {
        let base = std::env::temp_dir().join(format!("erf-listtree-{tag}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&base);
        fs::create_dir_all(&base).unwrap();
        let ledger = Arc::new(ServerLedger::open(&base.join("ledger.redb")).unwrap());
        let t = LocalFsTarget::new(base.clone(), ledger, "test", 65536);
        (base, t)
    }

    fn collect(t: &LocalFsTarget, path: &str, depth: u32) -> (Vec<TreeEntry>, Vec<String>) {
        let mut all = Vec::new();
        let (count, issues) = t.list_tree(path, depth, &mut |b| { all.extend_from_slice(b); Ok(()) }).unwrap();
        assert_eq!(count as usize, all.len());
        (all, issues)
    }

    #[test]
    fn list_tree_recursive_depth_and_temp_skip() {
        let (base, t) = target("basic");
        let r = base.join("tree");
        fs::create_dir_all(r.join("a/b")).unwrap();
        fs::write(r.join("f.txt"), b"hello").unwrap();
        fs::write(r.join("a/g.txt"), b"world").unwrap();
        fs::write(r.join("a/b/h.txt"), b"!").unwrap();
        fs::write(r.join(".erf-part-deadbeef-00000001"), b"temp").unwrap();
        let (all, issues) = collect(&t, "tree", 0);
        assert!(issues.is_empty());
        let paths: Vec<_> = all.iter().map(|e| e.path.as_str()).collect();
        for want in ["f.txt", "a", "a/g.txt", "a/b", "a/b/h.txt"] {
            assert!(paths.contains(&want), "缺 {want}");
        }
        assert!(!paths.iter().any(|p| p.starts_with(".erf-part-")), "临时名不应暴露");
        let f = all.iter().find(|e| e.path == "f.txt").unwrap();
        assert!(!f.is_dir && f.size == 5);
        let (d1, _) = collect(&t, "tree", 1);
        let p1: Vec<_> = d1.iter().map(|e| e.path.as_str()).collect();
        assert!(p1.contains(&"a") && p1.contains(&"f.txt"));
        assert!(!p1.contains(&"a/g.txt"), "depth=1 不应进子目录");
        let _ = fs::remove_dir_all(&base);
    }

    #[test]
    fn list_tree_not_dir() {
        let (base, t) = target("notdir");
        fs::write(base.join("f.txt"), b"x").unwrap();
        let err = t.list_tree("f.txt", 0, &mut |_| Ok(())).unwrap_err();
        assert_eq!(err.0, status::NOT_DIR);
        let _ = fs::remove_dir_all(&base);
    }

    #[test]
    fn read_batch_content_and_skips() {
        let (base, t) = target("batch");
        let r = base.join("tree");
        fs::create_dir_all(r.join("sub")).unwrap();
        fs::write(r.join("f.txt"), b"hello").unwrap();
        fs::write(r.join("sub/g.txt"), b"world").unwrap();
        fs::write(r.join("empty.txt"), b"").unwrap();
        let mut files = vec!["f.txt".to_string(), "sub/g.txt".to_string(), "empty.txt".to_string(), "sub".to_string()];
        #[cfg(unix)]
        { std::os::unix::fs::symlink("f.txt", r.join("link")).unwrap(); files.push("link".to_string()); }
        let mut got: std::collections::HashMap<String, Vec<u8>> = Default::default();
        let mut metas: Vec<FileMeta> = Vec::new();
        let mut items: Vec<ItemResult> = Vec::new();
        let mut cur: Option<String> = None;
        let (ok, issues) = t.read_batch(1, "tree", &files, &mut |ev| {
            match ev {
                BatchReadEvent::Meta(m) => { cur = Some(m.path.clone()); got.insert(m.path.clone(), Vec::new()); metas.push(m); }
                BatchReadEvent::Data(_, _, bytes) => { got.get_mut(cur.as_ref().unwrap()).unwrap().extend_from_slice(bytes); }
                BatchReadEvent::Item(it) => { items.push(it); }
            }
            Ok(())
        }).unwrap();
        assert_eq!(ok, 3);
        assert_eq!(got["f.txt"], b"hello");
        assert_eq!(got["sub/g.txt"], b"world");
        assert_eq!(got["empty.txt"], b"");
        for m in &metas {
            assert_eq!(hash_bytes(&got[&m.path]), parse_hash(&m.hash).unwrap(), "哈希不符 {}", m.path);
        }
        assert!(items.iter().any(|it| it.path == "sub" && it.code == status::IS_DIR));
        assert!(issues.iter().any(|s| s.contains("sub")));
        #[cfg(unix)]
        assert!(items.iter().any(|it| it.path == "link" && it.code == status::OK));
        let _ = fs::remove_dir_all(&base);
    }

    #[cfg(unix)]
    #[test]
    fn list_tree_symlink_leaf_and_dangling() {
        let (base, t) = target("sym");
        let r = base.join("tree");
        fs::create_dir_all(r.join("sub")).unwrap();
        fs::write(r.join("sub/g.txt"), b"w").unwrap();
        fs::write(r.join("f.txt"), b"h").unwrap();
        std::os::unix::fs::symlink("sub", r.join("link_dir")).unwrap();
        std::os::unix::fs::symlink("nope", r.join("dangling")).unwrap();
        let (all, issues) = collect(&t, "tree", 0);
        assert!(issues.is_empty());
        let ld = all.iter().find(|e| e.path == "link_dir").unwrap();
        assert!(ld.is_symlink && !ld.is_dir && !ld.symlink_dangling);
        let dg = all.iter().find(|e| e.path == "dangling").unwrap();
        assert!(dg.is_symlink && dg.symlink_dangling);
        assert!(!all.iter().any(|e| e.path == "link_dir/g.txt"), "symlink-to-dir 不应跟进");
        assert!(all.iter().any(|e| e.path == "sub/g.txt"));
        let _ = fs::remove_dir_all(&base);
    }
}

fn retryable(code: u16) -> bool {
    matches!(code, status::CHECKSUM | status::RETRY_LATER | status::BUSY | status::IO_ERROR)
}

fn mode_of(md: &Metadata) -> u32 {
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        md.permissions().mode()
    }
    #[cfg(not(unix))]
    {
        if md.permissions().readonly() { 0o444 } else { 0o644 }
    }
}

/// 把一次 DATA 写入落到块位图上：整块覆盖 → 记哈希；部分覆盖 → 作废该块（必须重传）。
fn record_blocks(a: &mut LedgerAction, offset: u64, bytes: &[u8], block_size: u32) {
    if bytes.is_empty() || block_size == 0 {
        return;
    }
    let bs = block_size as u64;
    let len = bytes.len() as u64;
    let total = a.expected_size.unwrap_or(u64::MAX);
    let first = offset / bs;
    let last = (offset + len - 1) / bs;
    for i in first..=last {
        let bstart = i * bs;
        let bend = (bstart + bs).min(total);
        let lo = offset.max(bstart);
        let hi = (offset + len).min(bend);
        if lo == bstart && hi == bend && hi > lo {
            a.blocks.insert(i as u32, hash_bytes(&bytes[(lo - offset) as usize..(hi - offset) as usize]));
        } else {
            a.blocks.remove(&(i as u32));
        }
    }
}

impl Target for LocalFsTarget {
    fn session_id(&self) -> String {
        self.session_id.clone()
    }
    fn mkdir(&mut self, r: &MkdirReq) -> ResultPayload {
        Self::finish(self.do_mkdir(r), r.action_id)
    }
    fn write_open(&mut self, r: &WriteOpenReq) -> ResultPayload {
        Self::finish(self.do_write_open(r), r.action_id)
    }
    fn data(&mut self, action_id: u64, h: &DataHeader, bytes: &[u8]) -> DataReply {
        match self.do_data(action_id, h, bytes) {
            Ok(reply) => reply,
            Err(e) => Some(ResultPayload::err(action_id, status::IO_ERROR, e.to_string())),
        }
    }
    fn write_close(&mut self, r: &WriteCloseReq) -> ResultPayload {
        Self::finish(self.do_write_close(r), r.action_id)
    }
    fn rename(&mut self, r: &RenameReq) -> ResultPayload {
        Self::finish(self.do_rename(r), r.action_id)
    }
    fn set_attr(&mut self, r: &SetAttrReq) -> ResultPayload {
        Self::finish(self.do_set_attr(r), r.action_id)
    }
    fn delete(&mut self, r: &DeleteReq) -> ResultPayload {
        Self::finish(self.do_delete(r), r.action_id)
    }
    fn verify(&mut self, r: &VerifyReq) -> ResultPayload {
        Self::finish(self.do_verify(r), r.action_id)
    }
    fn stat_batch(&mut self, r: &StatBatchReq) -> ResultPayload {
        Self::finish(self.do_stat_batch(r), r.action_id)
    }
    fn batch_write(&mut self, r: &BatchWriteReq, blob: &[u8]) -> ResultPayload {
        Self::finish(self.do_batch_write(r, blob), r.action_id)
    }
    fn commit(&mut self, r: &CommitReq) -> ResultPayload {
        Self::finish(self.do_commit(r), r.action_id)
    }
    fn reconnect(&mut self, r: &ReconnectReq) -> ResultPayload {
        Self::finish(self.do_reconnect(r), 0)
    }
}