//! M0/M1 一致性向量 C 组（动作与原子性）+ D 组（续传与事务），草案 §10。
//! 只在 Windows 本地临时目录跑：不声称测过 Linux 或真实远程（SSH 远端留主机侧 WSL）。
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::thread;
use std::time::{Duration, Instant, UNIX_EPOCH};

use erfproto_state::{ClientManifest, EntryState, ManifestEntry, ServerLedger};
use erfproto_transfer::hash::{hash_bytes, hash_file_blocks};
use erfproto_transfer::{Action, Engine, FlowControl, LocalFsTarget, Scheduler, Target, WriteAction};
use erfproto_wire::*;

const BS: u32 = 131_072;

struct Env {
    base: PathBuf,
}

impl Env {
    fn new(tag: &str) -> Self {
        let mut base = std::env::temp_dir();
        let nanos = now_nanos();
        base.push(format!("erfcd-{tag}-{}-{nanos}", std::process::id()));
        fs::create_dir_all(base.join("root")).unwrap();
        Self { base }
    }
    fn root(&self) -> PathBuf {
        self.base.join("root")
    }
    fn ledger_path(&self) -> PathBuf {
        self.base.join("ledger.redb")
    }
    fn manifest_path(&self) -> PathBuf {
        self.base.join("manifest.redb")
    }
    fn target(&self, sid: &str) -> LocalFsTarget {
        self.target_at(sid, &self.ledger_path())
    }
    fn target_at(&self, sid: &str, ledger: &Path) -> LocalFsTarget {
        LocalFsTarget::new(self.root(), Arc::new(ServerLedger::open(ledger).unwrap()), sid, BS)
    }
    fn man(&self) -> ClientManifest {
        ClientManifest::open(&self.manifest_path()).unwrap()
    }
    fn mkdir(&self, rel: &str) {
        fs::create_dir_all(self.root().join(rel)).unwrap();
    }
}

impl Drop for Env {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.base);
    }
}

fn now_nanos() -> u128 {
    std::time::SystemTime::now().duration_since(UNIX_EPOCH).unwrap().as_nanos()
}

fn pattern(n: usize) -> Vec<u8> {
    (0..n).map(|i| ((i * 31 + (i >> 7) * 7 + (i >> 13) * 13) % 251) as u8).collect()
}

/// 递归收集保留命名空间的临时文件（相对 root，'/' 分隔）。零残留是原子纪律的验收点。
fn temps(root: &Path) -> Vec<String> {
    fn walk(dir: &Path, root: &Path, out: &mut Vec<String>) {
        for e in fs::read_dir(dir).unwrap().flatten() {
            let p = e.path();
            let name = e.file_name().to_string_lossy().into_owned();
            if p.is_dir() {
                walk(&p, root, out);
            } else if name.starts_with(".erf-part-") {
                out.push(p.strip_prefix(root).unwrap().to_string_lossy().replace('\\', "/"));
            }
        }
    }
    let mut out = Vec::new();
    walk(root, root, &mut out);
    out.sort();
    out
}

fn mtime_of(p: &Path) -> u64 {
    fs::metadata(p).unwrap().modified().unwrap().duration_since(UNIX_EPOCH).unwrap().as_nanos() as u64
}

fn open_req(aid: u64, path: &str, size: u64) -> WriteOpenReq {
    WriteOpenReq {
        action_id: aid,
        path: path.into(),
        size: Some(size),
        mode: 0o644,
        mtime_ns: 0,
        flags: WriteFlags { overwrite: true, staged: false },
        precondition: None,
    }
}

fn send_blocks(tgt: &mut LocalFsTarget, aid: u64, data: &[u8], from: u32, to: u32) {
    for i in from..to {
        let lo = i as usize * BS as usize;
        let hi = (lo + BS as usize).min(data.len());
        let h = DataHeader { offset: lo as u64, block_index: i };
        assert!(tgt.data(aid, &h, &data[lo..hi]).is_none(), "块 {i} 应正常收下");
    }
}

// ===================== C 组：动作与原子性 =====================

#[test]
fn c1_write_verify_rename_no_temp_leftover() {
    let env = Env::new("c1");
    let big = pattern(300 * 1024); // 3 块，走大文件路径
    let man = env.man();
    let mut tgt = env.target("S1");
    let mut eng = Engine::new(&mut tgt, &man, Limits::default(), Arc::new(FlowControl::new()));
    let rep = eng.run(&[
        Action::Mkdir { path: "d".into(), mode: 0o755 },
        Action::Write(WriteAction::bytes("d/small.txt", b"hello".to_vec())),
        Action::Write(WriteAction::bytes("d/big.bin", big.clone())),
    ]);
    assert!(rep.all_succeeded(), "{rep:?}");
    assert_eq!(fs::read(env.root().join("d/small.txt")).unwrap(), b"hello");
    assert_eq!(fs::read(env.root().join("d/big.bin")).unwrap(), big);
    assert!(temps(&env.root()).is_empty(), "临时名零残留");
    for p in ["d/small.txt", "d/big.bin"] {
        assert_eq!(man.get(p).unwrap().unwrap().state, EntryState::Committed);
    }
    assert_eq!(eng.stats.batches, 1, "小文件应组帧成一批");
    assert_eq!(eng.stats.blocks_sent, 3, "大文件应走块路径");
}

#[test]
fn c2_checksum_mismatch_keeps_temp_and_resumes() {
    let env = Env::new("c2");
    env.mkdir("d");
    let mut tgt = env.target("S1");
    let data = pattern(200 * 1024);
    let aid = 11;
    let open = tgt.write_open(&open_req(aid, "d/a.bin", data.len() as u64));
    assert!(open.is_ok(), "{open:?}");
    let temp = open.temp_name.clone().unwrap();
    // 故意写错第一块
    assert!(tgt.data(aid, &DataHeader { offset: 0, block_index: 0 }, &vec![0u8; BS as usize]).is_none());
    let close = tgt.write_close(&WriteCloseReq { action_id: aid, expected_hash: hash_hex(hash_bytes(&data)), expected_size: data.len() as u64 });
    assert_eq!(close.code, status::CHECKSUM, "{close:?}");
    assert!(env.root().join("d").join(&temp).exists(), "哈希不符必须保留临时文件可续传");
    assert!(!env.root().join("d/a.bin").exists(), "校验不过绝不改名");

    // 重开同一动作 → 补正确数据 → 校验通过 → 落地
    let open2 = tgt.write_open(&open_req(aid, "d/a.bin", data.len() as u64));
    assert!(open2.is_ok(), "{open2:?}");
    send_blocks(&mut tgt, aid, &data, 0, 2);
    let close2 = tgt.write_close(&WriteCloseReq { action_id: aid, expected_hash: hash_hex(hash_bytes(&data)), expected_size: data.len() as u64 });
    assert!(close2.is_ok(), "{close2:?}");
    assert_eq!(fs::read(env.root().join("d/a.bin")).unwrap(), data);
    assert!(temps(&env.root()).is_empty());
}

#[test]
fn c3_precondition_mismatch_does_not_overwrite() {
    let env = Env::new("c3");
    env.mkdir("d");
    let victim = env.root().join("d/a.txt");
    fs::write(&victim, b"original").unwrap();
    let mt = mtime_of(&victim);
    let mut tgt = env.target("S1");

    let mut req = open_req(1, "d/a.txt", 8);
    req.precondition = Some(Precondition { mtime_ns: Some(mt + 1_000_000), size: Some(8), expect_absent: false });
    let r = tgt.write_open(&req);
    assert_eq!(r.code, status::PRECONDITION, "{r:?}");
    assert_eq!(fs::read(&victim).unwrap(), b"original", "前置不符绝不覆盖");
    assert!(temps(&env.root()).is_empty(), "前置不符不该留下临时文件");

    let mut req2 = open_req(2, "d/a.txt", 8);
    req2.precondition = Some(Precondition { mtime_ns: None, size: None, expect_absent: true });
    assert_eq!(tgt.write_open(&req2).code, status::PRECONDITION, "EXPECT_ABSENT 但目标存在");

    let mut req3 = open_req(3, "d/a.txt", 8);
    req3.flags.overwrite = false;
    assert_eq!(tgt.write_open(&req3).code, status::EXISTS, "未声明 OVERWRITE");

    // 前置相符 → 放行并覆盖
    let mut req4 = open_req(4, "d/a.txt", 3);
    req4.precondition = Some(Precondition { mtime_ns: Some(mt), size: Some(8), expect_absent: false });
    let o = tgt.write_open(&req4);
    assert!(o.is_ok(), "{o:?}");
    assert!(tgt.data(4, &DataHeader { offset: 0, block_index: 0 }, b"new").is_none());
    let c = tgt.write_close(&WriteCloseReq { action_id: 4, expected_hash: hash_hex(hash_bytes(b"new")), expected_size: 3 });
    assert!(c.is_ok(), "{c:?}");
    assert_eq!(fs::read(&victim).unwrap(), b"new");
    assert!(temps(&env.root()).is_empty());
}

#[test]
fn c4_mkdir_idempotent_replay() {
    let env = Env::new("c4");
    let mut tgt = env.target("S1");
    let r = MkdirReq { action_id: 1, path: "d".into(), mode: 0o755 };
    assert!(tgt.mkdir(&r).is_ok());
    assert!(tgt.mkdir(&r).is_ok(), "同一 action_id 重放");
    assert!(tgt.mkdir(&MkdirReq { action_id: 2, path: "d".into(), mode: 0o755 }).is_ok(), "已存在且是目录 → OK");
    assert!(env.root().join("d").is_dir());
    fs::write(env.root().join("f"), b"x").unwrap();
    assert_eq!(tgt.mkdir(&MkdirReq { action_id: 3, path: "f".into(), mode: 0o755 }).code, status::EXISTS);
    assert_eq!(tgt.mkdir(&MkdirReq { action_id: 4, path: "nope/deep".into(), mode: 0o755 }).code, status::NOT_FOUND, "单级 MKDIR，父目录不存在如实报错");
}

#[test]
fn c5_delete_rechecks_precondition() {
    let env = Env::new("c5");
    env.mkdir("d");
    let gone = env.root().join("d/gone.txt");
    fs::write(&gone, b"bye").unwrap();
    let mut tgt = env.target("S1");

    // 未 attest 源侧扫描完整 → 删除门挡住
    let r = tgt.delete(&DeleteReq { action_id: 1, path: "d/gone.txt".into(), precondition: None, source_scan_complete: false });
    assert_eq!(r.code, status::PRECONDITION, "{r:?}");
    assert!(gone.exists());

    // 前置 size 不符 → 挡住
    let r = tgt.delete(&DeleteReq {
        action_id: 2,
        path: "d/gone.txt".into(),
        precondition: Some(Precondition { mtime_ns: None, size: Some(999), expect_absent: false }),
        source_scan_complete: true,
    });
    assert_eq!(r.code, status::PRECONDITION);
    assert!(gone.exists(), "前置不符不删");

    // EXPECT_ABSENT 但存在 → 挡住
    let r = tgt.delete(&DeleteReq {
        action_id: 3,
        path: "d/gone.txt".into(),
        precondition: Some(Precondition { mtime_ns: None, size: None, expect_absent: true }),
        source_scan_complete: true,
    });
    assert_eq!(r.code, status::PRECONDITION);

    // 前置相符 → 删
    let r = tgt.delete(&DeleteReq {
        action_id: 4,
        path: "d/gone.txt".into(),
        precondition: Some(Precondition { mtime_ns: Some(mtime_of(&gone)), size: Some(3), expect_absent: false }),
        source_scan_complete: true,
    });
    assert!(r.is_ok(), "{r:?}");
    assert!(!gone.exists());
    assert_eq!(tgt.delete(&DeleteReq { action_id: 5, path: "d/gone.txt".into(), precondition: None, source_scan_complete: true }).code, status::NOT_FOUND);

    // 非空目录不递归删
    fs::write(env.root().join("d/keep"), b"k").unwrap();
    let r = tgt.delete(&DeleteReq { action_id: 6, path: "d".into(), precondition: None, source_scan_complete: true });
    assert_eq!(r.code, status::NOT_EMPTY, "{r:?}");
    assert!(env.root().join("d/keep").exists());
}

#[test]
fn c7_batch_write_single_result_per_file_status() {
    let env = Env::new("c7");
    env.mkdir("d");
    let mut tgt = env.target("S1");
    let a = b"aaa".to_vec();
    let b = pattern(1000);
    let c = b"ccc".to_vec();
    let mut blob = Vec::new();
    let mut files = Vec::new();
    for (i, (name, data)) in [("d/a", &a), ("d/b", &b), ("d/c", &c)].iter().enumerate() {
        let off = blob.len() as u64;
        blob.extend_from_slice(data);
        // 第二个文件故意给错哈希
        let h = if i == 1 { hash_hex(hash_bytes(b"wrong")) } else { hash_hex(hash_bytes(data)) };
        files.push(BatchFile {
            path: (*name).into(),
            mode: 0o644,
            mtime_ns: 0,
            size: data.len() as u64,
            payload_offset: off,
            hash: h,
            flags: WriteFlags { overwrite: true, staged: false },
            precondition: None,
        });
    }
    let r = tgt.batch_write(&BatchWriteReq { action_id: 100, files, total_bytes: blob.len() as u64 }, &blob);
    assert_eq!(r.code, status::PARTIAL, "有失败就不能报成功");
    let items = r.items.unwrap();
    assert_eq!(items.len(), 3, "整批一个 RESULT，逐文件状态");
    assert_eq!(items[0].code, status::OK);
    assert_eq!(items[1].code, status::CHECKSUM);
    assert_eq!(items[2].code, status::OK);
    assert_eq!(fs::read(env.root().join("d/a")).unwrap(), a);
    assert_eq!(fs::read(env.root().join("d/c")).unwrap(), c);
    assert!(!env.root().join("d/b").exists(), "校验不过的绝不落地");
    assert_eq!(temps(&env.root()).len(), 1, "只保留失败项的临时文件");
    assert!(temps(&env.root())[0].ends_with(&format!("-{:08x}", batch_item_id(100, 1) as u32)));
}

#[test]
fn c7_engine_batches_many_small_files() {
    let env = Env::new("c7big");
    let man = env.man();
    let mut tgt = env.target("S1");
    let mut eng = Engine::new(&mut tgt, &man, Limits::default(), Arc::new(FlowControl::new()));
    let mut actions = vec![Action::Mkdir { path: "many".into(), mode: 0o755 }];
    for i in 0..200 {
        actions.push(Action::Write(WriteAction::bytes(format!("many/f{i:04}"), pattern(64))));
    }
    let rep = eng.run(&actions);
    assert!(rep.all_succeeded(), "{:?}", rep.items.iter().filter(|i| i.code != 0).collect::<Vec<_>>());
    assert_eq!(rep.items.len(), 201);
    assert_eq!(eng.stats.batches, 1, "200 个小文件应合成一批（max_batch_files=256）");
    for i in 0..200 {
        assert_eq!(fs::read(env.root().join(format!("many/f{i:04}"))).unwrap(), pattern(64));
    }
    assert!(temps(&env.root()).is_empty());
}

#[test]
fn c_path_traversal_and_reserved_name_rejected() {
    let env = Env::new("csec");
    let mut tgt = env.target("S1");
    assert_eq!(tgt.mkdir(&MkdirReq { action_id: 1, path: "../escape".into(), mode: 0o755 }).code, status::PERMISSION);
    assert_eq!(tgt.mkdir(&MkdirReq { action_id: 2, path: "/abs".into(), mode: 0o755 }).code, status::PERMISSION);
    env.mkdir("d");
    assert_eq!(tgt.write_open(&open_req(3, "d/.erf-part-00000000-00000003", 1)).code, status::PERMISSION, "保留命名空间不可当正式目标");
}

#[test]
fn c_stat_batch_unreadable_is_not_empty() {
    let env = Env::new("cstat");
    env.mkdir("d");
    fs::write(env.root().join("d/f"), b"x").unwrap();
    let mut tgt = env.target("S1");
    // 超长分量：Windows 与 Linux 都会 stat 失败（不是 NotFound），是真正「读不到」的路径。
    // 不用「文件/子路径」当不可读样本：实测 Windows 把它报成 NotFound，Linux 报 NotADirectory，口径不一致。
    let unreadable = format!("d/{}", "x".repeat(300));
    let r = tgt.stat_batch(&StatBatchReq { action_id: 1, paths: vec!["d".into(), "d/f".into(), unreadable.clone(), "d/absent".into()] });
    assert_eq!(r.complete, Some(false), "{r:?}");
    assert!(!r.issues.clone().unwrap().is_empty());
    let entries = r.entries.unwrap();
    assert_eq!(entries.len(), 3, "不可读的进 issues，不当空目录");
    assert!(entries.iter().any(|e| e.path == "d/absent" && !e.exists), "不存在是正常答案");
    assert_eq!(r.code, status::PARTIAL);

    let ok = tgt.stat_batch(&StatBatchReq { action_id: 2, paths: vec!["d".into(), "d/f".into()] });
    assert_eq!(ok.complete, Some(true));
    assert!(ok.is_ok());
}

// ===================== D 组：续传与事务 =====================

#[test]
fn d1_hard_stop_resumes_by_temp_len_and_bitmap() {
    let env = Env::new("d1");
    env.mkdir("d");
    let data = pattern(1024 * 1024); // 8 块
    let src = env.base.join("src.bin");
    fs::write(&src, &data).unwrap();
    let mt = mtime_of(&src);
    let aid = 42;

    // 第一段：只收前 4 块，然后「硬杀」——不 WRITE_CLOSE，直接丢掉目标与句柄
    {
        let man = env.man();
        let mut tgt = env.target("SESSD1");
        let hashes = hash_file_blocks(&src, BS).unwrap();
        let mut e = ManifestEntry::new("d/big.bin", aid, data.len() as u64, mt, BS, hashes);
        e.state = EntryState::Transferring;
        man.put(&e).unwrap();
        let o = tgt.write_open(&open_req(aid, "d/big.bin", data.len() as u64));
        assert!(o.is_ok());
        send_blocks(&mut tgt, aid, &data, 0, 4);
        man.mark_blocks("d/big.bin", &[0, 1, 2, 3]).unwrap();
    }
    let temp = format!(".erf-part-SESSD1-{:08x}", aid as u32);
    assert_eq!(fs::metadata(env.root().join("d").join(&temp)).unwrap().len(), 4 * BS as u64);
    assert!(!env.root().join("d/big.bin").exists(), "中断时不该有正式名");

    // 第二段：重开账本与 manifest，引擎对账后只补缺块
    let man = env.man();
    let mut tgt = env.target("SESSD1");
    let mut eng = Engine::new(&mut tgt, &man, Limits::default(), Arc::new(FlowControl::new()));
    let rep = eng.run(&[Action::Write(WriteAction::file("d/big.bin", &src))]);
    assert!(rep.all_succeeded(), "{rep:?}");
    assert_eq!(eng.stats.blocks_sent, 4, "只补后 4 块，绝不从头传");
    assert_eq!(fs::read(env.root().join("d/big.bin")).unwrap(), data, "逐字节一致");
    assert_eq!(hash_bytes(&fs::read(env.root().join("d/big.bin")).unwrap()), hash_bytes(&data));
    assert!(temps(&env.root()).is_empty());
    assert_eq!(man.get("d/big.bin").unwrap().unwrap().state, EntryState::Committed);
}

#[test]
fn d1_server_ledger_lost_still_resumes_from_disk() {
    let env = Env::new("d1lost");
    env.mkdir("d");
    let data = pattern(300 * 1024); // 3 块
    let aid = 7;
    {
        let mut tgt = env.target("SESSX");
        assert!(tgt.write_open(&open_req(aid, "d/a.bin", data.len() as u64)).is_ok());
        send_blocks(&mut tgt, aid, &data, 0, 2);
    }
    // 服务端账本整个丢了（换一个空账本），但磁盘临时文件还在
    let man = env.man();
    let fresh_ledger = env.base.join("ledger-fresh.redb");
    let mut tgt = env.target_at("SESSX", &fresh_ledger);
    let hashes = erfproto_transfer::hash::hash_bytes_blocks(&data, BS);
    man.put(&ManifestEntry::new("d/a.bin", aid, data.len() as u64, 0, BS, hashes)).unwrap();
    man.mark_blocks("d/a.bin", &[0, 1]).unwrap();
    let mut eng = Engine::new(&mut tgt, &man, Limits::default(), Arc::new(FlowControl::new()));
    let rep = eng.run(&[Action::Write(WriteAction::bytes("d/a.bin", data.clone()))]);
    assert!(rep.all_succeeded(), "{rep:?}");
    assert_eq!(eng.stats.blocks_sent, 1, "账本丢了也要能从磁盘临时文件重建位图，只补 1 块");
    assert_eq!(fs::read(env.root().join("d/a.bin")).unwrap(), data);
    assert!(temps(&env.root()).is_empty());
}

#[test]
fn d3_staged_crash_before_commit_leaves_only_temp() {
    let env = Env::new("d3");
    let data = pattern(200 * 1024);
    let aid;
    {
        let man = env.man();
        let mut tgt = env.target("SESSD3");
        let mut eng = Engine::new(&mut tgt, &man, Limits::default(), Arc::new(FlowControl::new()));
        let mut w = WriteAction::bytes("d/staged.bin", data.clone());
        w.staged = true;
        let rep = eng.run(&[Action::Mkdir { path: "d".into(), mode: 0o755 }, Action::Write(w)]);
        assert!(rep.all_succeeded(), "{rep:?}");
        aid = rep.items.iter().find(|i| i.path == "d/staged.bin").unwrap().action_id;
        assert_eq!(man.get("d/staged.bin").unwrap().unwrap().state, EntryState::Verified);
    } // 崩溃：COMMIT 之前进程没了

    assert!(!env.root().join("d/staged.bin").exists(), "COMMIT 前绝不能有正式名半成品");
    assert_eq!(temps(&env.root()).len(), 1, "只有临时名");

    // 重连后 COMMIT 才落定
    let man = env.man();
    let mut tgt = env.target("SESSD3");
    let mut eng = Engine::new(&mut tgt, &man, Limits::default(), Arc::new(FlowControl::new()));
    let rep = eng.commit(&[aid]);
    assert!(rep.all_succeeded(), "{rep:?}");
    assert_eq!(fs::read(env.root().join("d/staged.bin")).unwrap(), data);
    assert!(temps(&env.root()).is_empty());
    assert_eq!(man.get("d/staged.bin").unwrap().unwrap().state, EntryState::Committed);
}

#[test]
fn d4_commit_partial_failure_reports_per_item_no_rollback() {
    let env = Env::new("d4");
    let a = pattern(150 * 1024);
    let b = pattern(150 * 1024);
    let (aid_a, aid_b);
    {
        let man = env.man();
        let mut tgt = env.target("SESSD4");
        let mut eng = Engine::new(&mut tgt, &man, Limits::default(), Arc::new(FlowControl::new()));
        let mut wa = WriteAction::bytes("d/a.bin", a.clone());
        wa.staged = true;
        let mut wb = WriteAction::bytes("d/b.bin", b.clone());
        wb.staged = true;
        let rep = eng.run(&[Action::Mkdir { path: "d".into(), mode: 0o755 }, Action::Write(wa), Action::Write(wb)]);
        assert!(rep.all_succeeded(), "{rep:?}");
        aid_a = rep.items.iter().find(|i| i.path == "d/a.bin").unwrap().action_id;
        aid_b = rep.items.iter().find(|i| i.path == "d/b.bin").unwrap().action_id;
    }
    // 外部把 b 的临时文件弄丢（模拟磁盘/清理事故）
    let temp_b = format!(".erf-part-SESSD4-{:08x}", aid_b as u32);
    fs::remove_file(env.root().join("d").join(&temp_b)).unwrap();

    let man = env.man();
    let mut tgt = env.target("SESSD4");
    let mut eng = Engine::new(&mut tgt, &man, Limits::default(), Arc::new(FlowControl::new()));
    let rep = eng.commit(&[aid_a, aid_b]);
    assert!(!rep.all_succeeded(), "部分失败必须可见");
    assert_eq!(rep.items.len(), 2);
    let ia = rep.items.iter().find(|i| i.action_id == aid_a).unwrap();
    let ib = rep.items.iter().find(|i| i.action_id == aid_b).unwrap();
    assert_eq!(ia.code, status::OK);
    assert_eq!(ib.code, status::NOT_FOUND);
    // 不回滚已改名项
    assert_eq!(fs::read(env.root().join("d/a.bin")).unwrap(), a);
    assert!(!env.root().join("d/b.bin").exists());
    // 客户端 manifest 按项提交：失败项保留旧状态，不当整批成功
    assert_eq!(man.get("d/a.bin").unwrap().unwrap().state, EntryState::Committed);
    assert_eq!(man.get("d/b.bin").unwrap().unwrap().state, EntryState::Verified, "失败项的 manifest 不提交");
}

#[test]
fn d_gate_incomplete_source_blocks_target_delete() {
    let env = Env::new("dgate");
    env.mkdir("d");
    fs::write(env.root().join("d/gone.txt"), b"old").unwrap();
    let man = env.man();
    let mut tgt = env.target("SESSG");
    let mut eng = Engine::new(&mut tgt, &man, Limits::default(), Arc::new(FlowControl::new()));
    let mut s = Scheduler::new();
    s.extend([
        Action::Write(WriteAction::bytes("d/keep.txt", b"new".to_vec())),
        Action::Delete { path: "d/gone.txt".into(), precondition: None },
    ]);
    s.gate.set_scan("d", false); // 源侧该目录没扫完
    let rep = eng.run_stream(&mut s);
    assert_eq!(rep.skipped, 1, "删除必须被挡并如实报告");
    assert!(!rep.all_succeeded());
    assert!(env.root().join("d/gone.txt").exists(), "源侧不完整 → 绝不删");
    assert_eq!(fs::read(env.root().join("d/keep.txt")).unwrap(), b"new", "加性动作照常流水线执行");

    // 扫完了再跑同一批，删除放行
    s.gate.set_scan("d", true);
    let rep2 = eng.run_stream(&mut s);
    assert!(rep2.all_succeeded(), "{rep2:?}");
    assert!(!env.root().join("d/gone.txt").exists());
}

#[test]
fn d_gate_additive_failure_blocks_delete_server_side() {
    let env = Env::new("dgate2");
    env.mkdir("d");
    fs::write(env.root().join("d/gone.txt"), b"old").unwrap();
    let mut tgt = env.target("SESSG2");
    // 该目录里一个加性动作失败（哈希不符）
    let data = pattern(1000);
    assert!(tgt.write_open(&open_req(1, "d/bad.bin", data.len() as u64)).is_ok());
    assert!(tgt.data(1, &DataHeader { offset: 0, block_index: 0 }, &data).is_none());
    let c = tgt.write_close(&WriteCloseReq { action_id: 1, expected_hash: hash_hex(hash_bytes(b"nope")), expected_size: data.len() as u64 });
    assert_eq!(c.code, status::CHECKSUM);
    // 即使客户端 attest 扫描完整，服务端账本门也挡住（防御纵深）
    let r = tgt.delete(&DeleteReq { action_id: 2, path: "d/gone.txt".into(), precondition: None, source_scan_complete: true });
    assert_eq!(r.code, status::PRECONDITION, "{r:?}");
    assert!(env.root().join("d/gone.txt").exists());
    // 邻目录不受影响
    env.mkdir("e");
    fs::write(env.root().join("e/gone.txt"), b"old").unwrap();
    assert!(tgt.delete(&DeleteReq { action_id: 3, path: "e/gone.txt".into(), precondition: None, source_scan_complete: true }).is_ok());
}

#[test]
fn d_reconnect_reports_temp_reality_and_orphans() {
    let env = Env::new("drecon");
    env.mkdir("d");
    let data = pattern(200 * 1024);
    {
        let mut tgt = env.target("SESSR");
        assert!(tgt.write_open(&open_req(9, "d/a.bin", data.len() as u64)).is_ok());
        send_blocks(&mut tgt, 9, &data, 0, 1);
        // 一个不属于任何账本记录的孤儿临时文件
        fs::write(env.root().join("d/.erf-part-DEADBEEF-00000063"), b"orphan").unwrap();
    }
    let mut tgt = env.target("NEWSESS");
    let r = tgt.reconnect(&ReconnectReq { session_id: "SESSR".into(), entries: vec![ReconnectEntry { path: "d/a.bin".into(), action_id: 9, temp_name: None }] });
    assert!(r.is_ok(), "{r:?}");
    assert_eq!(r.session_id.as_deref(), Some("SESSR"), "重新挂回旧会话");
    let views = r.actions.unwrap();
    assert_eq!(views.len(), 1);
    assert_eq!(views[0].temp_len, BS as u64, "以磁盘实际长度为准");
    assert_eq!(views[0].received, vec![0]);
    assert_eq!(views[0].state, "open");
    let orphans = r.orphan_temps.unwrap();
    assert_eq!(orphans, vec!["d/.erf-part-DEADBEEF-00000063".to_string()]);
    assert_eq!(tgt.session_id(), "SESSR");
}

#[test]
fn d_client_manifest_lost_is_reported_not_assumed() {
    let env = Env::new("dlost");
    env.mkdir("d");
    let data = pattern(150 * 1024);
    {
        let mut tgt = env.target("SESSL");
        assert!(tgt.write_open(&open_req(5, "d/a.bin", data.len() as u64)).is_ok());
        send_blocks(&mut tgt, 5, &data, 0, 1);
    }
    // 客户端 manifest 是空的（丢了），服务端账本还在
    let man = env.man();
    let mut tgt = env.target("SESSL");
    let r = tgt.reconnect(&ReconnectReq { session_id: "SESSL".into(), entries: vec![] });
    let views = r.actions.unwrap();
    let rec = erfproto_state::reconcile(&man.all().unwrap(), &views);
    assert_eq!(rec.server_only, vec![5], "客户端丢了状态要如实报告，可从服务端账本恢复");
    assert!(rec.completed.is_empty(), "绝不能凭空认定已完成");
}

// ===================== 控制面钩子 =====================

#[test]
fn pause_stops_engine_and_resume_finishes() {
    let env = Env::new("pause");
    let root = env.root();
    let lp = env.ledger_path();
    let mp = env.manifest_path();
    let data = pattern(600 * 1024);
    let flow = Arc::new(FlowControl::new());
    flow.pause();
    let f2 = flow.clone();
    let root2 = root.clone();
    let h = thread::spawn(move || {
        fs::create_dir_all(root2.join("d")).unwrap();
        let man = ClientManifest::open(&mp).unwrap();
        let mut tgt = LocalFsTarget::new(&root2, Arc::new(ServerLedger::open(&lp).unwrap()), "SESSP", BS);
        let mut eng = Engine::new(&mut tgt, &man, Limits::default(), f2);
        eng.run(&[Action::Write(WriteAction::bytes("d/big.bin", data))])
    });
    thread::sleep(Duration::from_millis(200));
    assert!(!root.join("d/big.bin").exists(), "暂停期间不该落地");
    assert!(temps(&root).len() <= 1);
    flow.resume();
    let rep = h.join().unwrap();
    assert!(rep.all_succeeded(), "{rep:?}");
    assert_eq!(fs::read(root.join("d/big.bin")).unwrap().len(), 600 * 1024);
    assert!(temps(&root).is_empty());
}

#[test]
fn throttle_actually_slows_transfer() {
    let env = Env::new("throttle");
    env.mkdir("d");
    let man = env.man();
    let mut tgt = env.target("SESST");
    let flow = Arc::new(FlowControl::new());
    flow.set_throttle(256 * 1024); // 256 KiB/s
    let mut eng = Engine::new(&mut tgt, &man, Limits::default(), flow);
    let data = pattern(768 * 1024); // 3 倍 burst → 至少要等约 2 秒
    let t = Instant::now();
    let rep = eng.run(&[Action::Write(WriteAction::bytes("d/t.bin", data.clone()))]);
    let elapsed = t.elapsed();
    assert!(rep.all_succeeded(), "{rep:?}");
    assert!(elapsed >= Duration::from_millis(1500), "限速应生效，实际 {elapsed:?}");
    assert_eq!(fs::read(env.root().join("d/t.bin")).unwrap(), data);
}

#[test]
fn batch_and_large_ids_never_share_temp_names() {
    let env = Env::new("ids");
    let big = pattern(300 * 1024);
    let mut actions = vec![Action::Mkdir { path: "d".into(), mode: 0o755 }];
    for i in 0..200 {
        actions.push(Action::Write(WriteAction::bytes(format!("d/f{i:04}"), pattern(64))));
    }
    actions.push(Action::Write(WriteAction::bytes("d/big.bin", big.clone())));

    let man = env.man();
    let mut tgt = env.target("S1");
    let mut eng = Engine::new(&mut tgt, &man, Limits::default(), Arc::new(FlowControl::new()));
    let rep = eng.run(&actions);
    assert!(rep.all_succeeded(), "{rep:?}");
    let ids1: Vec<u64> = man.all().unwrap().iter().map(|e| e.action_id).collect();
    // 同一目录里临时名只取低 32 位：低 32 位必须互不相同，否则会互相覆盖半成品
    let low: std::collections::HashSet<u32> = ids1.iter().map(|i| *i as u32).collect();
    assert_eq!(low.len(), ids1.len(), "临时名撞号");
    let bids1: Vec<u64> = ids1.iter().map(|i| i >> 32).filter(|b| *b > 0).collect();
    assert!(!bids1.is_empty());
    drop(eng);

    // 续跑（新引擎＝新进程）：水位要认得批 id，不能重复分配已用过的号
    let mut eng2 = Engine::new(&mut tgt, &man, Limits::default(), Arc::new(FlowControl::new()));
    let rep2 = eng2.run(&actions);
    assert!(rep2.all_succeeded(), "{rep2:?}");
    let ids2: Vec<u64> = man.all().unwrap().iter().map(|e| e.action_id).collect();
    let bids2: Vec<u64> = ids2.iter().map(|i| i >> 32).filter(|b| *b > 0).collect();
    assert!(bids2.iter().all(|b| !bids1.contains(b)), "续跑重复使用了批 id: {bids1:?} → {bids2:?}");
    let low2: std::collections::HashSet<u32> = ids2.iter().map(|i| *i as u32).collect();
    assert_eq!(low2.len(), ids2.len(), "续跑后临时名撞号");
    for i in 0..200 {
        assert_eq!(fs::read(env.root().join(format!("d/f{i:04}"))).unwrap(), pattern(64));
    }
    assert_eq!(fs::read(env.root().join("d/big.bin")).unwrap(), big);
    assert!(temps(&env.root()).is_empty());
}

#[test]
fn ssh_target_is_honest_stub() {
    let mut s = erfproto_transfer::SshTarget::new("user@host:22", "S");
    assert_eq!(s.session_id(), "S");
    assert_eq!(s.mkdir(&MkdirReq { action_id: 1, path: "d".into(), mode: 0o755 }).code, status::UNSUPPORTED);
    assert_eq!(s.write_open(&open_req(2, "d/a", 1)).code, status::UNSUPPORTED);
    assert!(s.data(2, &DataHeader { offset: 0, block_index: 0 }, b"x").is_some());
    assert_eq!(s.delete(&DeleteReq { action_id: 3, path: "d/a".into(), precondition: None, source_scan_complete: true }).code, status::UNSUPPORTED);
}