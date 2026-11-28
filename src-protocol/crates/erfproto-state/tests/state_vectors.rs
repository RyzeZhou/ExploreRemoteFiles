//! erfproto-state 集成测试：崩溃安全、损坏保留原件、账本与删除门判据。
//! 只在本地临时目录跑（Windows loopback 纪律：不声称测过 Linux/真实远程）。
use std::fs;
use std::path::PathBuf;

use erfproto_state::*;

struct Tmp(PathBuf);
impl Tmp {
    fn new(tag: &str) -> Self {
        let mut p = std::env::temp_dir();
        let nanos = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap().as_nanos();
        p.push(format!("erfstate-{tag}-{}-{nanos}", std::process::id()));
        fs::create_dir_all(&p).unwrap();
        Self(p)
    }
    fn join(&self, name: &str) -> PathBuf {
        self.0.join(name)
    }
}
impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}

fn entry(path: &str, aid: u64) -> ManifestEntry {
    ManifestEntry::new(path, aid, 3 * 128, 1_700_000_000_000_000_000, 128, vec![11, 22, 33])
}

#[test]
fn manifest_survives_reopen() {
    let t = Tmp::new("reopen");
    let db = t.join("manifest.redb");
    let mut e = entry("dir/a.bin", 7);
    e.done.set(0);
    e.temp_name = Some(".erf-part-00000000-00000007".into());
    {
        let m = ClientManifest::open(&db).unwrap();
        m.put(&e).unwrap();
        m.set_meta("session_id", "ABCD1234").unwrap();
    } // drop＝进程退出；提交即持久，重开必须还在
    let m = ClientManifest::open(&db).unwrap();
    assert_eq!(m.get("dir/a.bin").unwrap(), Some(e));
    assert_eq!(m.meta("session_id").unwrap().as_deref(), Some("ABCD1234"));
    assert_eq!(m.len().unwrap(), 1);
}

#[test]
fn uncommitted_transaction_is_not_visible() {
    let t = Tmp::new("rollback");
    let db = t.join("m.redb");
    let m = ClientManifest::open(&db).unwrap();
    m.put(&entry("kept", 1)).unwrap();
    drop(m); // 释放 redb 的文件锁，才能用裸事务模拟崩溃
    {
        let raw = redb::Database::open(&db).unwrap();
        let txn = raw.begin_write().unwrap();
        {
            let mut tbl = txn.open_table(redb::TableDefinition::<&str, &[u8]>::new("entries")).unwrap();
            tbl.insert("ghost", serde_json::to_vec(&entry("ghost", 2)).unwrap().as_slice()).unwrap();
        }
        // 不 commit，直接 drop＝硬杀时未提交的写入
    }
    let m2 = ClientManifest::open(&db).unwrap();
    assert!(m2.get("ghost").unwrap().is_none(), "未提交的写入绝不能出现");
    assert!(m2.get("kept").unwrap().is_some());
}

#[test]
fn mark_blocks_accumulates() {
    let t = Tmp::new("mark");
    let m = ClientManifest::open(&t.join("m.redb")).unwrap();
    m.put(&entry("a", 1)).unwrap();
    m.mark_blocks("a", &[0, 2]).unwrap();
    m.mark_blocks("a", &[1]).unwrap();
    let e = m.get("a").unwrap().unwrap();
    assert_eq!(e.done.indices(), vec![0, 1, 2]);
    assert!(e.is_complete());
    m.set_state("a", EntryState::Verified, Some(".erf-part-x".into())).unwrap();
    let e = m.get("a").unwrap().unwrap();
    assert_eq!(e.state, EntryState::Verified);
    assert_eq!(e.temp_name.as_deref(), Some(".erf-part-x"));
}

#[test]
fn corrupt_db_is_reported_and_preserved() {
    let t = Tmp::new("corruptdb");
    let db = t.join("m.redb");
    let garbage = b"this is not a redb file, do not overwrite me".to_vec();
    fs::write(&db, &garbage).unwrap();
    let err = match ClientManifest::open(&db) {
        Err(e) => e,
        Ok(_) => panic!("损坏的库必须报错，绝不能当空库打开"),
    };
    assert!(matches!(err, StateError::Corrupt { .. }), "损坏要报 Corrupt，实际: {err}");
    assert_eq!(fs::read(&db).unwrap(), garbage, "原件必须一字节不动，绝不当空库覆盖");
}

#[test]
fn token_roundtrip_and_atomic_replace() {
    let t = Tmp::new("token");
    let p = t.join("resume.json");
    let tok = ResumeToken::new("root", "SESS0001", vec![entry("a", 1)]);
    save_token(&p, &tok).unwrap();
    assert_eq!(load_token(&p).unwrap(), Some(tok.clone()));
    // 再存一次＝安全替换，且不留临时文件
    let tok2 = ResumeToken::new("root", "SESS0001", vec![entry("a", 1), entry("b", 2)]);
    save_token(&p, &tok2).unwrap();
    assert_eq!(load_token(&p).unwrap(), Some(tok2));
    let leftovers: Vec<_> = fs::read_dir(&t.0).unwrap().filter_map(|e| e.ok()).map(|e| e.file_name().to_string_lossy().into_owned()).filter(|n| n.starts_with(".erf-state-tmp-")).collect();
    assert!(leftovers.is_empty(), "临时文件零残留: {leftovers:?}");
}

#[test]
fn d6_corrupt_token_reported_not_overwritten() {
    let t = Tmp::new("d6");
    let p = t.join("resume.json");
    let broken = b"{ \"format\": 1, \"entries\": [ truncated".to_vec();
    fs::write(&p, &broken).unwrap();
    let err = load_token(&p).unwrap_err();
    assert!(matches!(err, StateError::Corrupt { .. }));
    assert_eq!(fs::read(&p).unwrap(), broken, "损坏 token 原件保留");
    // 调用方报告后重试仍是同一错误——不会被悄悄当成空集合
    assert!(load_token(&p).is_err());
}

#[test]
fn d6_future_version_token_rejected() {
    let t = Tmp::new("d6ver");
    let p = t.join("resume.json");
    let mut tok = ResumeToken::new("root", "S", vec![]);
    tok.format = TOKEN_FORMAT + 1;
    fs::write(&p, serde_json::to_vec(&tok).unwrap()).unwrap();
    let err = load_token(&p).unwrap_err();
    assert!(matches!(err, StateError::Corrupt { .. }));
    assert!(load_token(&t.join("absent.json")).unwrap().is_none(), "不存在＝首次传输，不是错误");
}

#[test]
fn d6_inconsistent_token_rejected() {
    let t = Tmp::new("d6bad");
    let p = t.join("resume.json");
    let mut e = entry("a", 1);
    e.block_hashes.pop(); // 哈希数与 size/block_size 不符
    let tok = ResumeToken::new("root", "S", vec![e]);
    fs::write(&p, serde_json::to_vec(&tok).unwrap()).unwrap();
    assert!(matches!(load_token(&p).unwrap_err(), StateError::Corrupt { .. }));
}

#[test]
fn ledger_blocks_committed_and_log() {
    let t = Tmp::new("ledger");
    let l = ServerLedger::open(&t.join("ledger.redb")).unwrap();
    let a = LedgerAction {
        session_id: "S1".into(),
        action_id: 5,
        path: "d/a.bin".into(),
        temp_name: ".erf-part-00000001-00000005".into(),
        expected_size: Some(3 * 128),
        block_size: 128,
        mtime_ns: 0,
        mode: 0o644,
        staged: false,
        blocks: [(0u32, 11u64), (2, 33)].into_iter().collect(),
        state: ActionState::Open,
        code: None,
    };
    l.put_action(&a).unwrap();
    l.update_action("S1", 5, |x| {
        x.blocks.insert(1, 22);
    })
    .unwrap();
    let got = l.action("S1", 5).unwrap().unwrap();
    assert_eq!(got.received().indices(), vec![0, 1, 2]);
    assert_eq!(got.blocks.len(), 3);

    l.commit_file(&CommittedFile { session_id: "S1".into(), path: "d/a.bin".into(), size: 384, mtime_ns: 0, hash: 999, action_id: 5 }).unwrap();
    assert_eq!(l.committed("S1", "d/a.bin").unwrap().unwrap().hash, 999);
    assert_eq!(l.committed_all("S1").unwrap().len(), 1);

    let s1 = l.append_log(&LogRecord { seq: 0, session_id: "S1".into(), action_id: 5, kind: "write_close".into(), path: "d/a.bin".into(), code: 0, detail: "ok".into() }).unwrap();
    let s2 = l.append_log(&LogRecord { seq: 0, session_id: "S1".into(), action_id: 6, kind: "delete".into(), path: "d/b.bin".into(), code: 0x15, detail: "precondition".into() }).unwrap();
    assert_eq!((s1, s2), (1, 2), "日志 seq 单调");
    // 重开仍在（崩溃安全）
    drop(l);
    let l2 = ServerLedger::open(&t.join("ledger.redb")).unwrap();
    assert_eq!(l2.log().unwrap().len(), 2);
    assert_eq!(l2.actions("S1").unwrap().len(), 1);
    assert!(l2.actions("S2").unwrap().is_empty(), "会话之间不串");
}

#[test]
fn delete_gate_needs_all_additive_ok() {
    let t = Tmp::new("gate");
    let l = ServerLedger::open(&t.join("l.redb")).unwrap();
    let mk = |aid: u64, path: &str, state: ActionState, code: Option<u16>| LedgerAction {
        session_id: "S".into(),
        action_id: aid,
        path: path.into(),
        temp_name: String::new(),
        expected_size: Some(0),
        block_size: 128,
        mtime_ns: 0,
        mode: 0o755,
        staged: false,
        blocks: Default::default(),
        state,
        code,
    };
    l.put_action(&mk(1, "d", ActionState::Committed, Some(0))).unwrap();
    l.put_action(&mk(2, "d/a", ActionState::Committed, Some(0))).unwrap();
    assert!(l.additive_all_ok("S", "d").unwrap());

    // 一个未收尾的写 → 挡住该目录删除
    l.put_action(&mk(3, "d/b", ActionState::Open, None)).unwrap();
    assert!(!l.additive_all_ok("S", "d").unwrap());
    // 邻目录不受影响
    assert!(l.additive_all_ok("S", "other").unwrap());

    l.update_action("S", 3, |a| {
        a.state = ActionState::Failed;
        a.code = Some(erfproto_wire::status::CHECKSUM);
    })
    .unwrap();
    assert!(!l.additive_all_ok("S", "d").unwrap(), "失败也挡");

    l.update_action("S", 3, |a| {
        a.state = ActionState::Committed;
        a.code = Some(0);
    })
    .unwrap();
    assert!(l.additive_all_ok("S", "d").unwrap());
    assert!(l.additive_all_ok("S", "").unwrap(), "根目录口径");
}

#[test]
fn path_helpers() {
    assert!(erfproto_state::ledger::path_in_dir("d/a", "d"));
    assert!(erfproto_state::ledger::path_in_dir("d", "d"));
    assert!(!erfproto_state::ledger::path_in_dir("de/a", "d"), "前缀相同但不是子目录");
    assert!(erfproto_state::ledger::path_in_dir("anything", ""));
    assert_eq!(erfproto_state::ledger::parent_dir("d/a"), "d");
    assert_eq!(erfproto_state::ledger::parent_dir("a"), "");
}