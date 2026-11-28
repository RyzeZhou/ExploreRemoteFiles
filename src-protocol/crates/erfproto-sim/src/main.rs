//! ERF-Proto 统一引擎文件安全模拟沙箱。
//! 驱动**真引擎**（Engine + LocalFsTarget + Scheduler + FlowControl），在临时目录建源/目标树，
//! 注入故障并断言安全不变量。Windows 本地可跑，不依赖 WSL/SSH（网络故障留主机侧）。
//! 用法：cargo run -p erfproto-sim --release
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{mpsc, Arc};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use erfproto_state::{ClientManifest, ServerLedger};
use erfproto_transfer::hash::hash_bytes;
use erfproto_transfer::{Action, CreditWindow, DataReply, Engine, FlowControl, LocalFsTarget, Scheduler, Target, WriteAction};
use erfproto_wire::action::{BatchWriteReq, CommitReq, DeleteReq, MkdirReq, RenameReq, ResultPayload, SetAttrReq, VerifyReq, WriteCloseReq, WriteOpenReq};
use erfproto_wire::action::Precondition;
use erfproto_wire::frame::{status, DataHeader};
use erfproto_wire::hello::Limits;

const BLOCK: u32 = 131_072; // 128 KiB，与规范默认一致

fn main() {
    println!("ERF-Proto 引擎文件安全模拟沙箱（驱动真引擎，本地文件系统）\n");
    let cases: Vec<(&str, fn() -> Result<(), String>)> = vec![
        ("S1 往返保真 + 零临时残留（小文件组帧/大文件块/中文空格名）", s1_fidelity),
        ("S2 前置复核：目标被改 → 跳过不覆盖", s2_precondition),
        ("S3 逐目录删除门：源不完整目录绝不删，邻目录不受牵连", s3_dir_gate),
        ("S4 加性传输失败 → 该目录删除被挡", s4_failure_blocks_delete),
        ("S5 STAGED：COMMIT 前只有临时名；COMMIT 后原子落定", s5_staged_commit),
        ("S6 取消：不提交、不留正式半截文件", s6_cancel),
        ("S7 调速：令牌桶限速实测生效", s7_throttle),
        ("S8 信用窗口：在途量恒 ≤ 协商上限，背压 engages，保真+续传不破", s8_credit_window),
        ("S9 中断续传：取消留临时+位图，续跑只补缺块", s9_resume_after_interrupt),
        ("S10 源变更检测：块哈希变 → 位图作废全量重传，绝不混旧块", s10_source_changed),
        ("S11 全动作流顺序：Mkdir→Write→SetAttr→Rename→Verify→门控 Delete", s11_full_action_stream),
        ("S12 批量边界+失败不中断批：>256 小文件多批，单项失败不拖累其余", s12_batch_limits_isolation),
        ("S13 mtime 保真：大文件/小文件落地后修改时间一致", s13_mtime_fidelity),
        ("S14 边界尺寸：0/1/64KiB±1/128KiB±1/多块 全保真零残留", s14_boundary_sizes),
        ("S15 expect_absent 前置：目标已出现 → 跳过；不存在 → 写入", s15_expect_absent),
        ("S16 删除门祖先传播：子目录不完整 → 祖先目录删除被挡", s16_gate_ancestor_propagation),
        ("S17 COMMIT 部分失败：按项报告，已落定项不回滚", s17_commit_partial_failure),
        ("S18 暂停/恢复：暂停及时生效，恢复后传完", s18_pause_resume),
        ("S19 服务端账本丢失：仍凭磁盘临时文件续传", s19_ledger_lost_resume),
        ("S20 Verify 哈希不符：正确→OK，错误→CHECKSUM", s20_verify_mismatch),
    ];
    let mut fail = 0;
    for (name, f) in &cases {
        match f() {
            Ok(()) => println!("PASS  {name}"),
            Err(e) => {
                fail += 1;
                println!("FAIL  {name}\n      → {e}");
            }
        }
    }
    println!("\n{} / {} PASS", cases.len() - fail, cases.len());
    std::process::exit(if fail == 0 { 0 } else { 1 });
}

// ── 沙箱与工具 ──────────────────────────────────────────────────────────

fn check(cond: bool, msg: &str) -> Result<(), String> {
    if cond { Ok(()) } else { Err(msg.to_string()) }
}

fn unique() -> u128 {
    SystemTime::now().duration_since(UNIX_EPOCH).unwrap().as_nanos()
}

fn with_sandbox(tag: &str, f: impl FnOnce(&Path) -> Result<(), String>) -> Result<(), String> {
    let base = std::env::temp_dir().join(format!("erfproto-sim-{tag}-{}", unique()));
    fs::create_dir_all(&base).map_err(|e| e.to_string())?;
    let r = f(&base);
    let _ = fs::remove_dir_all(&base); // 沙箱自清理，绝不碰用户数据
    r
}

fn setup(base: &Path) -> Result<(PathBuf, Arc<ServerLedger>, ClientManifest), String> {
    let target = base.join("target");
    fs::create_dir_all(&target).map_err(|e| e.to_string())?;
    let ledger = Arc::new(ServerLedger::open(&base.join("ledger.redb")).map_err(|e| e.to_string())?);
    let manifest = ClientManifest::open(&base.join("manifest.redb")).map_err(|e| e.to_string())?;
    Ok((target, ledger, manifest))
}

fn target(root: &Path, ledger: Arc<ServerLedger>) -> LocalFsTarget {
    LocalFsTarget::new(root.to_path_buf(), ledger, "sim-session", BLOCK)
}

/// 递归收集目标里所有 `.erf-part-` 临时文件（保留命名空间残留）。
fn temp_files(root: &Path) -> Vec<PathBuf> {
    fn rec(d: &Path, out: &mut Vec<PathBuf>) {
        if let Ok(rd) = fs::read_dir(d) {
            for e in rd.flatten() {
                let p = e.path();
                if p.is_dir() {
                    rec(&p, out);
                } else if e.file_name().to_string_lossy().starts_with(".erf-part-") {
                    out.push(p);
                }
            }
        }
    }
    let mut out = Vec::new();
    rec(root, &mut out);
    out
}

fn write_src(base: &Path, rel: &str, data: &[u8]) -> Result<PathBuf, String> {
    let p = base.join("src").join(rel);
    fs::create_dir_all(p.parent().unwrap()).map_err(|e| e.to_string())?;
    fs::write(&p, data).map_err(|e| e.to_string())?;
    Ok(p)
}

// ── 场景 ────────────────────────────────────────────────────────────────

fn s1_fidelity() -> Result<(), String> {
    with_sandbox("s1", |base| {
        let (root, ledger, manifest) = setup(base)?;
        // 小文件（<64KiB 走组帧）、大文件（>64KiB 走块）、嵌套目录、中文+空格名
        let small = write_src(base, "a.txt", &vec![1u8; 100])?;
        let nested = write_src(base, "子目录/b.bin", &vec![2u8; 5000])?;
        let big = write_src(base, "big.dat", &vec![7u8; 300 * 1024])?;
        let unicode = write_src(base, "中文 名.txt", "你好世界".as_bytes())?;

        let mut t = target(&root, ledger);
        let flow = Arc::new(FlowControl::new());
        let mut eng = Engine::new(&mut t, &manifest, Limits::default(), flow);
        let actions = vec![
            Action::Mkdir { path: "子目录".into(), mode: 0o755 },
            Action::Write(WriteAction::file("a.txt", small.clone())),
            Action::Write(WriteAction::file("子目录/b.bin", nested.clone())),
            Action::Write(WriteAction::file("big.dat", big.clone())),
            Action::Write(WriteAction::file("中文 名.txt", unicode.clone())),
        ];
        let report = eng.run(&actions);
        check(report.all_succeeded(), &format!("应全成功，实际 {report:?}"))?;

        // 逐文件字节级保真
        for (rel, src) in [("a.txt", &small), ("子目录/b.bin", &nested), ("big.dat", &big), ("中文 名.txt", &unicode)] {
            let got = fs::read(root.join(rel)).map_err(|e| format!("{rel} 读不到: {e}"))?;
            let want = fs::read(src).map_err(|e| e.to_string())?;
            check(got == want, &format!("{rel} 内容不一致（{} vs {} 字节）", got.len(), want.len()))?;
        }
        check(temp_files(&root).is_empty(), "落地后不应有 .erf-part- 残留")?;
        Ok(())
    })
}

fn s2_precondition() -> Result<(), String> {
    with_sandbox("s2", |base| {
        let (root, ledger, manifest) = setup(base)?;
        fs::write(root.join("guard.txt"), b"ORIGINAL").map_err(|e| e.to_string())?;

        let mut t = target(&root, ledger);
        let flow = Arc::new(FlowControl::new());
        let mut eng = Engine::new(&mut t, &manifest, Limits::default(), flow);
        // 前置 size 与目标实际(8)不符 → 必须跳过，绝不覆盖
        let mut w = WriteAction::bytes("guard.txt", b"OVERWRITTEN".to_vec());
        w.precondition = Some(Precondition { mtime_ns: None, size: Some(999), expect_absent: false });
        let report = eng.run(&[Action::Write(w)]);

        check(report.skipped >= 1, &format!("前置不符应跳过，实际 {report:?}"))?;
        check(!report.all_succeeded(), "跳过应使 all_succeeded=false（提交门）")?;
        let got = fs::read(root.join("guard.txt")).map_err(|e| e.to_string())?;
        check(got == b"ORIGINAL", "目标被覆盖了！前置复核失效")?;
        Ok(())
    })
}

fn s3_dir_gate() -> Result<(), String> {
    with_sandbox("s3", |base| {
        let (root, ledger, manifest) = setup(base)?;
        fs::create_dir_all(root.join("ok")).map_err(|e| e.to_string())?;
        fs::create_dir_all(root.join("blocked")).map_err(|e| e.to_string())?;
        fs::write(root.join("ok/extra.txt"), b"x").map_err(|e| e.to_string())?;
        fs::write(root.join("blocked/extra.txt"), b"x").map_err(|e| e.to_string())?;

        let mut t = target(&root, ledger);
        let flow = Arc::new(FlowControl::new());
        let mut eng = Engine::new(&mut t, &manifest, Limits::default(), flow);
        let mut sched = Scheduler::new();
        sched.gate.set_scan("ok", true); // ok 目录源侧扫描完整
        sched.gate.set_scan("blocked", false); // blocked 目录源侧不完整
        sched.push(Action::Delete { path: "ok/extra.txt".into(), precondition: None });
        sched.push(Action::Delete { path: "blocked/extra.txt".into(), precondition: None });
        let _ = eng.run_stream(&mut sched);

        check(!root.join("ok/extra.txt").exists(), "ok 目录门开，多余项应被删")?;
        check(root.join("blocked/extra.txt").exists(), "blocked 目录源不完整，绝不能删！")?;
        check(sched.blocked_deletes().iter().any(|(p, _)| p == "blocked/extra.txt"), "被挡删除应可见报告")?;
        Ok(())
    })
}

fn s4_failure_blocks_delete() -> Result<(), String> {
    with_sandbox("s4", |base| {
        let (root, ledger, manifest) = setup(base)?;
        fs::create_dir_all(root.join("d")).map_err(|e| e.to_string())?;
        fs::write(root.join("d/file.txt"), b"12345678").map_err(|e| e.to_string())?;
        fs::write(root.join("d/extra.txt"), b"x").map_err(|e| e.to_string())?;

        let mut t = target(&root, ledger);
        let flow = Arc::new(FlowControl::new());
        let mut eng = Engine::new(&mut t, &manifest, Limits::default(), flow);
        let mut sched = Scheduler::new();
        sched.gate.set_scan("d", true);
        // 加性写：前置不符 → 跳过（非 OK）→ 该目录记失败
        let mut w = WriteAction::bytes("d/file.txt", b"new".to_vec());
        w.precondition = Some(Precondition { mtime_ns: None, size: Some(999), expect_absent: false });
        sched.push(Action::Write(w));
        sched.push(Action::Delete { path: "d/extra.txt".into(), precondition: None });
        let _ = eng.run_stream(&mut sched);

        check(root.join("d/extra.txt").exists(), "加性失败应挡住该目录删除（失败不删）")?;
        Ok(())
    })
}

fn s5_staged_commit() -> Result<(), String> {
    with_sandbox("s5", |base| {
        let (root, ledger, manifest) = setup(base)?;
        let mut t = target(&root, ledger);
        let flow = Arc::new(FlowControl::new());
        let mut eng = Engine::new(&mut t, &manifest, Limits::default(), flow);

        let mut w = WriteAction::bytes("staged.txt", b"payload".to_vec());
        w.staged = true;
        let report = eng.run(&[Action::Write(w)]);
        check(report.all_succeeded(), &format!("staged 写应成功，实际 {report:?}"))?;

        // COMMIT 前（模拟崩溃点）：只有临时名，无正式文件
        check(!root.join("staged.txt").exists(), "COMMIT 前不应有正式文件")?;
        check(!temp_files(&root).is_empty(), "COMMIT 前应留有临时名")?;

        let id = report.items.iter().find(|i| i.path == "staged.txt").map(|i| i.action_id)
            .ok_or("找不到 staged 动作 id")?;
        let cr = eng.commit(&[id]);
        check(cr.all_succeeded(), &format!("COMMIT 应成功，实际 {cr:?}"))?;
        check(root.join("staged.txt").exists(), "COMMIT 后应有正式文件")?;
        check(fs::read(root.join("staged.txt")).map_err(|e| e.to_string())? == b"payload", "COMMIT 后内容应保真")?;
        check(temp_files(&root).is_empty(), "COMMIT 后临时名应清掉")?;
        Ok(())
    })
}

fn s6_cancel() -> Result<(), String> {
    with_sandbox("s6", |base| {
        let (root, ledger, manifest) = setup(base)?;
        let mut t = target(&root, ledger);
        let flow = Arc::new(FlowControl::new());
        flow.cancel(); // 运行前取消
        let mut eng = Engine::new(&mut t, &manifest, Limits::default(), flow);
        let report = eng.run(&[Action::Write(WriteAction::bytes("cancel.dat", vec![9u8; 300 * 1024]))]);

        check(report.cancelled, "应报告 cancelled")?;
        check(!report.all_succeeded(), "取消不能算全成功（不提交）")?;
        check(!root.join("cancel.dat").exists(), "取消不应留下正式半截文件")?;
        Ok(())
    })
}

fn s7_throttle() -> Result<(), String> {
    with_sandbox("s7", |base| {
        let (root, ledger, manifest) = setup(base)?;
        let mut t = target(&root, ledger);
        let flow = Arc::new(FlowControl::new());
        flow.set_throttle(150 * 1024); // 150 KiB/s
        let mut eng = Engine::new(&mut t, &manifest, Limits::default(), flow);
        let t0 = Instant::now();
        let report = eng.run(&[Action::Write(WriteAction::bytes("throttle.dat", vec![3u8; 300 * 1024]))]);
        let elapsed = t0.elapsed();
        check(report.all_succeeded(), &format!("限速下仍应成功，实际 {report:?}"))?;
        // 300KiB @ 150KiB/s ≈ 2s（扣除一个 burst 起步），保守断言 ≥ 0.8s
        check(elapsed >= Duration::from_millis(800), &format!("限速未生效：300KiB@150KiB/s 仅用 {elapsed:?}"))?;
        Ok(())
    })
}

// ── S8：信用窗口背压（驱动真引擎）─────────────────────────────────────────
//
// PacedTarget 包住真 LocalFsTarget：DATA 先占信用（在途量受窗口约束），落盘后把字节数
// 交给后台「链路」线程，延迟 pace 再回填信用（模拟服务端 ACK 滞后）。于是小窗口下引擎
// 必然在窗口满时阻塞＝背压 engages。速度增益由 window.rs 的逻辑时钟模型确定性证明，
// 这里只断言安全不变量（在途 ≤ 窗口、保真、零残留、续传幂等），不依赖易抖的真实计时。

struct PacedTarget {
    inner: LocalFsTarget,
    window: Arc<CreditWindow>,
    peak: Arc<AtomicU64>,
    stalls: Arc<AtomicU64>,
    cancel: Arc<AtomicBool>,
    ack_tx: mpsc::Sender<u64>,
}

impl PacedTarget {
    fn new(inner: LocalFsTarget, window_bytes: u64, pace: Duration) -> Self {
        let window = Arc::new(CreditWindow::new(window_bytes));
        let peak = Arc::new(AtomicU64::new(0));
        let stalls = Arc::new(AtomicU64::new(0));
        let cancel = Arc::new(AtomicBool::new(false));
        let (tx, rx) = mpsc::channel::<u64>();
        let w = window.clone();
        std::thread::spawn(move || {
            while let Ok(n) = rx.recv() {
                std::thread::sleep(pace);
                w.release(n);
            }
        });
        Self { inner, window, peak, stalls, cancel, ack_tx: tx }
    }

    /// 占信用；不够就记一次背压并阻塞等待。返回 false＝取消。
    fn account(&self, n: u64) -> bool {
        if !self.window.try_acquire(n) {
            self.stalls.fetch_add(1, Ordering::SeqCst);
            if !self.window.acquire_blocking(n, &self.cancel) {
                return false;
            }
        }
        self.peak.fetch_max(self.window.inflight(), Ordering::SeqCst);
        true
    }
}

impl Target for PacedTarget {
    fn session_id(&self) -> String {
        self.inner.session_id()
    }
    fn mkdir(&mut self, r: &MkdirReq) -> ResultPayload {
        self.inner.mkdir(r)
    }
    fn write_open(&mut self, r: &WriteOpenReq) -> ResultPayload {
        self.inner.write_open(r)
    }
    fn data(&mut self, action_id: u64, h: &DataHeader, bytes: &[u8]) -> DataReply {
        let n = bytes.len() as u64;
        if !self.account(n) {
            return Some(ResultPayload::err(action_id, status::CANCELLED, "信用窗口等待时取消"));
        }
        let reply = self.inner.data(action_id, h, bytes);
        let _ = self.ack_tx.send(n);
        reply
    }
    fn write_close(&mut self, r: &WriteCloseReq) -> ResultPayload {
        self.inner.write_close(r)
    }
    fn batch_write(&mut self, r: &BatchWriteReq, blob: &[u8]) -> ResultPayload {
        let n = blob.len() as u64;
        if !self.account(n) {
            return ResultPayload::err(r.action_id, status::CANCELLED, "信用窗口等待时取消");
        }
        let reply = self.inner.batch_write(r, blob);
        let _ = self.ack_tx.send(n);
        reply
    }
    fn rename(&mut self, r: &RenameReq) -> ResultPayload {
        self.inner.rename(r)
    }
    fn set_attr(&mut self, r: &SetAttrReq) -> ResultPayload {
        self.inner.set_attr(r)
    }
    fn delete(&mut self, r: &DeleteReq) -> ResultPayload {
        self.inner.delete(r)
    }
    fn verify(&mut self, r: &VerifyReq) -> ResultPayload {
        self.inner.verify(r)
    }
    fn commit(&mut self, r: &CommitReq) -> ResultPayload {
        self.inner.commit(r)
    }
}

fn s8_credit_window() -> Result<(), String> {
    with_sandbox("s8", |base| {
        let (root, ledger, manifest) = setup(base)?;
        let window_bytes = 512 * 1024u64; // 4 块
        let payload = vec![5u8; 2 * 1024 * 1024]; // 2 MiB → 16 块
        let src = write_src(base, "paced.dat", &payload)?;

        let inner = target(&root, ledger);
        let mut t = PacedTarget::new(inner, window_bytes, Duration::from_millis(50));
        let peak = t.peak.clone();
        let stalls = t.stalls.clone();
        let flow = Arc::new(FlowControl::new());
        let mut limits = Limits::default();
        limits.max_inflight_bytes = window_bytes as u32;
        let mut eng = Engine::new(&mut t, &manifest, limits, flow);
        let report = eng.run(&[Action::Write(WriteAction::file("paced.dat", src.clone()))]);
        check(report.all_succeeded(), &format!("信用窗口下应全成功，实际 {report:?}"))?;

        let got = fs::read(root.join("paced.dat")).map_err(|e| e.to_string())?;
        check(got == payload, "内容不一致")?;
        check(temp_files(&root).is_empty(), "落地后不应有临时残留")?;

        // 安全不变量：在途峰值恒 ≤ 协商窗口（背压硬约束）
        let pk = peak.load(Ordering::SeqCst);
        check(pk <= window_bytes, &format!("在途峰值 {pk} 超窗口 {window_bytes}！背压失效"))?;
        check(pk >= BLOCK as u64, "至少应有一块在途")?;
        // 窗口（512KiB）远小于文件（2MiB），必然发生背压等待
        check(stalls.load(Ordering::SeqCst) > 0, "窗口小于文件却从未背压，窗口没起作用")?;

        // 续传幂等：再跑一次应直接跳过已完成项
        let report2 = eng.run(&[Action::Write(WriteAction::file("paced.dat", src.clone()))]);
        check(report2.all_succeeded(), &format!("续跑应成功，实际 {report2:?}"))?;
        check(
            report2.items.iter().any(|i| i.message.as_deref().map(|m| m.contains("已完成")).unwrap_or(false)),
            "已完成项应跳过（续传幂等）",
        )?;
        Ok(())
    })
}

// ── 续传/中断助手 ─────────────────────────────────────────────────────────

/// 与 LocalFsTarget.temp_name 同口径（session "sim-session" 取前 8 字符 "sim-sess"）。
fn temp_name_for(action_id: u64) -> String {
    format!(".erf-part-sim-sess-{:08x}", action_id as u32)
}

/// 包住真 LocalFsTarget：第 after 次 DATA 后取消 FlowControl，模拟传输中途硬中断。
/// 确定性（按块计数，不依赖计时），用于驱动真引擎的「中断→续传」路径。
struct InterruptTarget {
    inner: LocalFsTarget,
    flow: Arc<FlowControl>,
    after: usize,
    count: usize,
}

impl InterruptTarget {
    fn new(inner: LocalFsTarget, flow: Arc<FlowControl>, after: usize) -> Self {
        Self { inner, flow, after, count: 0 }
    }
}

impl Target for InterruptTarget {
    fn session_id(&self) -> String {
        self.inner.session_id()
    }
    fn mkdir(&mut self, r: &MkdirReq) -> ResultPayload {
        self.inner.mkdir(r)
    }
    fn write_open(&mut self, r: &WriteOpenReq) -> ResultPayload {
        self.inner.write_open(r)
    }
    fn data(&mut self, action_id: u64, h: &DataHeader, bytes: &[u8]) -> DataReply {
        let reply = self.inner.data(action_id, h, bytes);
        self.count += 1;
        if self.count >= self.after {
            self.flow.cancel();
        }
        reply
    }
    fn write_close(&mut self, r: &WriteCloseReq) -> ResultPayload {
        self.inner.write_close(r)
    }
    fn batch_write(&mut self, r: &BatchWriteReq, blob: &[u8]) -> ResultPayload {
        self.inner.batch_write(r, blob)
    }
    fn rename(&mut self, r: &RenameReq) -> ResultPayload {
        self.inner.rename(r)
    }
    fn set_attr(&mut self, r: &SetAttrReq) -> ResultPayload {
        self.inner.set_attr(r)
    }
    fn delete(&mut self, r: &DeleteReq) -> ResultPayload {
        self.inner.delete(r)
    }
    fn verify(&mut self, r: &VerifyReq) -> ResultPayload {
        self.inner.verify(r)
    }
    fn commit(&mut self, r: &CommitReq) -> ResultPayload {
        self.inner.commit(r)
    }
}

// ── S9–S20：引擎完整行为面 ────────────────────────────────────────────────

fn s9_resume_after_interrupt() -> Result<(), String> {
    with_sandbox("s9", |base| {
        let (root, ledger, manifest) = setup(base)?;
        let payload = vec![7u8; 1024 * 1024]; // 8 块
        let action = Action::Write(WriteAction::bytes("resume.dat", payload.clone()));
        let flow = Arc::new(FlowControl::new());
        {
            let mut t = InterruptTarget::new(target(&root, ledger.clone()), flow.clone(), 3);
            let mut eng = Engine::new(&mut t, &manifest, Limits::default(), flow.clone());
            let r = eng.run(&[action.clone()]);
            check(r.cancelled, &format!("应被取消，实际 {r:?}"))?;
            check(!root.join("resume.dat").exists(), "取消不应留正式文件")?;
            check(!temp_files(&root).is_empty(), "取消应保留临时文件供续传")?;
        }
        let mut t2 = target(&root, ledger.clone());
        let mut eng2 = Engine::new(&mut t2, &manifest, Limits::default(), Arc::new(FlowControl::new()));
        let r2 = eng2.run(&[action]);
        check(r2.all_succeeded(), &format!("续跑应成功，实际 {r2:?}"))?;
        check(eng2.stats.blocks_sent == 5, &format!("应只补 5 块（8-3），实际 {}", eng2.stats.blocks_sent))?;
        check(fs::read(root.join("resume.dat")).map_err(|e| e.to_string())? == payload, "续传后内容应保真")?;
        check(temp_files(&root).is_empty(), "续传落地后不应有临时残留")?;
        Ok(())
    })
}

fn s10_source_changed() -> Result<(), String> {
    with_sandbox("s10", |base| {
        let (root, ledger, manifest) = setup(base)?;
        let a = vec![1u8; 1024 * 1024];
        let b = vec![2u8; 1024 * 1024];
        let flow = Arc::new(FlowControl::new());
        {
            let mut t = InterruptTarget::new(target(&root, ledger.clone()), flow.clone(), 3);
            let mut eng = Engine::new(&mut t, &manifest, Limits::default(), flow.clone());
            let r = eng.run(&[Action::Write(WriteAction::bytes("changed.dat", a.clone()))]);
            check(r.cancelled, "第一段应取消")?;
        }
        // 源换成 B：块哈希不同 → 本地位图作废，全量重传，绝不混磁盘上的旧块 A
        let mut t2 = target(&root, ledger.clone());
        let mut eng2 = Engine::new(&mut t2, &manifest, Limits::default(), Arc::new(FlowControl::new()));
        let r2 = eng2.run(&[Action::Write(WriteAction::bytes("changed.dat", b.clone()))]);
        check(r2.all_succeeded(), &format!("源变更后续跑应成功，实际 {r2:?}"))?;
        check(eng2.stats.blocks_sent == 8, &format!("源变更应全量重传 8 块，实际 {}", eng2.stats.blocks_sent))?;
        check(fs::read(root.join("changed.dat")).map_err(|e| e.to_string())? == b, "落地必须是新内容 B，绝不混旧块 A")?;
        Ok(())
    })
}

fn s11_full_action_stream() -> Result<(), String> {
    with_sandbox("s11", |base| {
        let (root, ledger, manifest) = setup(base)?;
        fs::create_dir_all(root.join("d")).map_err(|e| e.to_string())?;
        fs::write(root.join("d/extra.txt"), b"x").map_err(|e| e.to_string())?;
        let mut t = target(&root, ledger);
        let mut eng = Engine::new(&mut t, &manifest, Limits::default(), Arc::new(FlowControl::new()));
        let mut sched = Scheduler::new();
        sched.gate.set_scan("d", true);
        sched.extend([
            Action::Mkdir { path: "d".into(), mode: 0o755 },
            Action::Write(WriteAction::bytes("d/f.txt", b"hello".to_vec())),
            Action::SetAttr { path: "d/f.txt".into(), mtime_ns: Some(1_700_000_000_000_000_000), mode: None },
            Action::Rename { from: "d/f.txt".into(), to: "d/g.txt".into(), overwrite: false },
            Action::Verify { path: "d/g.txt".into(), size: 5, hash: hash_bytes(b"hello") },
            Action::Delete { path: "d/extra.txt".into(), precondition: None },
        ]);
        let r = eng.run_stream(&mut sched);
        check(r.failed == 0, &format!("全动作流应无失败，实际 {r:?}"))?;
        check(!root.join("d/f.txt").exists(), "Rename 后旧名应消失")?;
        check(fs::read(root.join("d/g.txt")).map_err(|e| e.to_string())? == b"hello", "Rename 后内容保真")?;
        check(!root.join("d/extra.txt").exists(), "门开后多余项应被删")?;
        check(r.items.iter().any(|i| i.code == status::OK && i.path == "d/g.txt"), "Verify 应通过")?;
        Ok(())
    })
}

fn s12_batch_limits_isolation() -> Result<(), String> {
    with_sandbox("s12", |base| {
        let (root, ledger, manifest) = setup(base)?;
        let mut t = target(&root, ledger);
        let mut eng = Engine::new(&mut t, &manifest, Limits::default(), Arc::new(FlowControl::new()));
        let n = 300;
        let mut actions = Vec::new();
        let mut srcs = Vec::new();
        for i in 0..n {
            let data = format!("file-{i}").into_bytes();
            let src = write_src(base, &format!("f{i}.txt"), &data)?;
            srcs.push((format!("f{i}.txt"), src.clone()));
            let mut w = WriteAction::file(format!("f{i}.txt"), src.clone());
            if i == 100 {
                w.precondition = Some(Precondition { mtime_ns: None, size: Some(999), expect_absent: false });
            }
            actions.push(Action::Write(w));
        }
        let r = eng.run(&actions);
        check(eng.stats.batches >= 2, &format!("300 文件应分多批（>256），实际 {}", eng.stats.batches))?;
        check(r.succeeded == 299, &format!("应 299 成功，实际 {}", r.succeeded))?;
        check(r.skipped == 1, &format!("应 1 跳过（前置不符），实际 {}", r.skipped))?;
        check(r.failed == 0, &format!("单项前置不符不应记失败，实际 {}", r.failed))?;
        for (i, (rel, src)) in srcs.iter().enumerate() {
            if i == 100 {
                continue;
            }
            let got = fs::read(root.join(rel)).map_err(|e| format!("{rel}: {e}"))?;
            let want = fs::read(src).map_err(|e| e.to_string())?;
            check(got == want, &format!("{rel} 内容不一致"))?;
        }
        check(!root.join("f100.txt").exists(), "前置不符项不应被写入")?;
        Ok(())
    })
}

fn s13_mtime_fidelity() -> Result<(), String> {
    with_sandbox("s13", |base| {
        let (root, ledger, manifest) = setup(base)?;
        let mut t = target(&root, ledger);
        let mut eng = Engine::new(&mut t, &manifest, Limits::default(), Arc::new(FlowControl::new()));
        let want_ns = 1_700_000_000_000_000_000u64;
        let mut big = WriteAction::bytes("big.dat", vec![3u8; 300 * 1024]);
        big.mtime_ns = want_ns;
        let mut small = WriteAction::bytes("small.txt", b"tiny".to_vec());
        small.mtime_ns = want_ns;
        let r = eng.run(&[Action::Write(big), Action::Write(small)]);
        check(r.all_succeeded(), &format!("应成功，实际 {r:?}"))?;
        for rel in ["big.dat", "small.txt"] {
            let md = fs::metadata(root.join(rel)).map_err(|e| e.to_string())?;
            let got = md.modified().map_err(|e| e.to_string())?.duration_since(UNIX_EPOCH).map_err(|e| e.to_string())?.as_nanos() as u64;
            let diff = got.abs_diff(want_ns);
            check(diff <= 1000, &format!("{rel} mtime 未保真：期望 {want_ns}，实际 {got}（差 {diff}ns）"))?;
        }
        Ok(())
    })
}

fn s14_boundary_sizes() -> Result<(), String> {
    with_sandbox("s14", |base| {
        let (root, ledger, manifest) = setup(base)?;
        let mut t = target(&root, ledger);
        let mut eng = Engine::new(&mut t, &manifest, Limits::default(), Arc::new(FlowControl::new()));
        let sizes = [0usize, 1, 65535, 65536, 65537, 131072, 131073, 300000];
        let mut actions = Vec::new();
        for (k, &sz) in sizes.iter().enumerate() {
            let data = vec![(k as u8).wrapping_add(1); sz];
            actions.push(Action::Write(WriteAction::bytes(format!("b{sz}.dat"), data)));
        }
        let r = eng.run(&actions);
        check(r.all_succeeded(), &format!("边界尺寸应全成功，实际 {r:?}"))?;
        for (k, &sz) in sizes.iter().enumerate() {
            let want = vec![(k as u8).wrapping_add(1); sz];
            let got = fs::read(root.join(format!("b{sz}.dat"))).map_err(|e| e.to_string())?;
            check(got == want, &format!("尺寸 {sz} 内容不一致（{} vs {}）", got.len(), want.len()))?;
        }
        check(temp_files(&root).is_empty(), "边界尺寸落地后不应有临时残留")?;
        Ok(())
    })
}

fn s15_expect_absent() -> Result<(), String> {
    with_sandbox("s15", |base| {
        let (root, ledger, manifest) = setup(base)?;
        fs::write(root.join("exists.txt"), b"OLD").map_err(|e| e.to_string())?;
        let mut t = target(&root, ledger);
        let mut eng = Engine::new(&mut t, &manifest, Limits::default(), Arc::new(FlowControl::new()));
        let mut w_new = WriteAction::bytes("new.txt", b"NEW".to_vec());
        w_new.precondition = Some(Precondition { mtime_ns: None, size: None, expect_absent: true });
        let mut w_exists = WriteAction::bytes("exists.txt", b"OVERWRITE".to_vec());
        w_exists.precondition = Some(Precondition { mtime_ns: None, size: None, expect_absent: true });
        let r = eng.run(&[Action::Write(w_new), Action::Write(w_exists)]);
        check(r.skipped == 1, &format!("已存在项应跳过，实际 {r:?}"))?;
        check(fs::read(root.join("new.txt")).map_err(|e| e.to_string())? == b"NEW", "不存在项应写入")?;
        check(fs::read(root.join("exists.txt")).map_err(|e| e.to_string())? == b"OLD", "已存在项绝不能覆盖")?;
        Ok(())
    })
}

fn s16_gate_ancestor_propagation() -> Result<(), String> {
    with_sandbox("s16", |base| {
        let (root, ledger, manifest) = setup(base)?;
        fs::create_dir_all(root.join("a/b")).map_err(|e| e.to_string())?;
        fs::write(root.join("a/x.txt"), b"x").map_err(|e| e.to_string())?;
        fs::write(root.join("a/b/y.txt"), b"y").map_err(|e| e.to_string())?;
        let mut t = target(&root, ledger);
        let mut eng = Engine::new(&mut t, &manifest, Limits::default(), Arc::new(FlowControl::new()));
        let mut sched = Scheduler::new();
        sched.gate.set_scan("a", true);
        sched.gate.set_scan("a/b", true);
        sched.push(Action::Delete { path: "a/b/y.txt".into(), precondition: None });
        let r1 = eng.run_stream(&mut sched);
        check(r1.failed == 0, &format!("子目录完整应可删，实际 {r1:?}"))?;
        check(!root.join("a/b/y.txt").exists(), "子目录完整应可删")?;
        // 子目录转不完整 → 向上传播到 a → 祖先目录删除被挡
        sched.gate.set_scan("a/b", false);
        sched.push(Action::Delete { path: "a/x.txt".into(), precondition: None });
        let _ = eng.run_stream(&mut sched);
        check(root.join("a/x.txt").exists(), "子不完整传播到祖先，a/x.txt 绝不能删")?;
        check(sched.blocked_deletes().iter().any(|(p, _)| p == "a/x.txt"), "被挡删除应可见报告")?;
        Ok(())
    })
}

fn s17_commit_partial_failure() -> Result<(), String> {
    with_sandbox("s17", |base| {
        let (root, ledger, manifest) = setup(base)?;
        let mut t = target(&root, ledger);
        let mut eng = Engine::new(&mut t, &manifest, Limits::default(), Arc::new(FlowControl::new()));
        let mut wa = WriteAction::bytes("a.txt", b"AAA".to_vec());
        wa.staged = true;
        let mut wb = WriteAction::bytes("b.txt", b"BBB".to_vec());
        wb.staged = true;
        let r = eng.run(&[Action::Write(wa), Action::Write(wb)]);
        check(r.all_succeeded(), &format!("staged 写应成功，实际 {r:?}"))?;
        let id_a = r.items.iter().find(|i| i.path == "a.txt").map(|i| i.action_id).ok_or("无 a id")?;
        let id_b = r.items.iter().find(|i| i.path == "b.txt").map(|i| i.action_id).ok_or("无 b id")?;
        // 模拟 b 的临时文件丢失（崩溃）
        fs::remove_file(root.join(temp_name_for(id_b))).map_err(|e| format!("删 b 临时失败: {e}"))?;
        let cr = eng.commit(&[id_a, id_b]);
        check(!cr.all_succeeded(), "部分失败不能算全成功")?;
        check(root.join("a.txt").exists(), "已落定的 a 不应回滚")?;
        check(fs::read(root.join("a.txt")).map_err(|e| e.to_string())? == b"AAA", "a 内容保真")?;
        check(!root.join("b.txt").exists(), "b 临时丢失不应落定")?;
        check(cr.items.iter().any(|i| i.action_id == id_b && i.code != status::OK), "b 应按项报失败")?;
        check(cr.items.iter().any(|i| i.action_id == id_a && i.code == status::OK), "a 应按项报成功")?;
        Ok(())
    })
}

fn s18_pause_resume() -> Result<(), String> {
    with_sandbox("s18", |base| {
        let (root, ledger, manifest) = setup(base)?;
        let mut t = target(&root, ledger);
        let flow = Arc::new(FlowControl::new());
        let mut eng = Engine::new(&mut t, &manifest, Limits::default(), flow.clone());
        flow.pause();
        let f = flow.clone();
        std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(200));
            f.resume();
        });
        let t0 = Instant::now();
        let r = eng.run(&[Action::Write(WriteAction::bytes("pause.dat", vec![4u8; 300 * 1024]))]);
        let elapsed = t0.elapsed();
        check(r.all_succeeded(), &format!("恢复后应传完，实际 {r:?}"))?;
        check(elapsed >= Duration::from_millis(150), &format!("暂停未生效：仅用 {elapsed:?}"))?;
        check(fs::read(root.join("pause.dat")).map_err(|e| e.to_string())? == vec![4u8; 300 * 1024], "内容保真")?;
        Ok(())
    })
}

fn s19_ledger_lost_resume() -> Result<(), String> {
    with_sandbox("s19", |base| {
        let (root, ledger, manifest) = setup(base)?;
        let payload = vec![9u8; 1024 * 1024];
        let action = Action::Write(WriteAction::bytes("lost.dat", payload.clone()));
        let flow = Arc::new(FlowControl::new());
        {
            let mut t = InterruptTarget::new(target(&root, ledger.clone()), flow.clone(), 3);
            let mut eng = Engine::new(&mut t, &manifest, Limits::default(), flow.clone());
            let r = eng.run(&[action.clone()]);
            check(r.cancelled, "第一段应取消")?;
        }
        // 服务端账本丢失：全新账本，但磁盘临时文件还在 → 凭磁盘重建位图续传
        let fresh_ledger = Arc::new(ServerLedger::open(&base.join("ledger2.redb")).map_err(|e| e.to_string())?);
        let mut t2 = LocalFsTarget::new(root.clone(), fresh_ledger, "sim-session", BLOCK);
        let mut eng2 = Engine::new(&mut t2, &manifest, Limits::default(), Arc::new(FlowControl::new()));
        let r2 = eng2.run(&[action]);
        check(r2.all_succeeded(), &format!("账本丢失仍应续传成功，实际 {r2:?}"))?;
        check(eng2.stats.blocks_sent == 5, &format!("应凭磁盘临时只补 5 块，实际 {}", eng2.stats.blocks_sent))?;
        check(fs::read(root.join("lost.dat")).map_err(|e| e.to_string())? == payload, "内容保真")?;
        Ok(())
    })
}

fn s20_verify_mismatch() -> Result<(), String> {
    with_sandbox("s20", |base| {
        let (root, ledger, manifest) = setup(base)?;
        let mut t = target(&root, ledger);
        let mut eng = Engine::new(&mut t, &manifest, Limits::default(), Arc::new(FlowControl::new()));
        let data = b"verify-me".to_vec();
        let r0 = eng.run(&[Action::Write(WriteAction::bytes("v.txt", data.clone()))]);
        check(r0.all_succeeded(), "写入应成功")?;
        let good = eng.run(&[Action::Verify { path: "v.txt".into(), size: data.len() as u64, hash: hash_bytes(&data) }]);
        check(good.all_succeeded(), &format!("正确哈希应通过，实际 {good:?}"))?;
        let bad = eng.run(&[Action::Verify { path: "v.txt".into(), size: data.len() as u64, hash: hash_bytes(b"wrong") }]);
        check(bad.failed == 1, &format!("错误哈希应失败，实际 {bad:?}"))?;
        check(bad.items.iter().any(|i| i.code == status::CHECKSUM), "失败码应为 CHECKSUM")?;
        Ok(())
    })
}