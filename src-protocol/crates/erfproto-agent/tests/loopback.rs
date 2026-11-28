//! agent 端到端向量：真实 TCP loopback + 真实进程硬杀（草案 §10 C/D 组的线格式侧验证）。
//! 只在 Windows 本机跑：SSH 远端与 Linux 交叉编译留主机侧（WSL），本卡不涉及。
use std::fs;
use std::io::{BufRead, BufReader, Write};
use std::net::TcpStream;
use std::path::{Path, PathBuf};
use std::process::{Child, ChildStdout, Command, Stdio};
use std::time::Duration;

use erfproto_transfer::hash::{hash_bytes, hash_file};
use erfproto_wire::*;

const BS: u32 = 131_072;

struct Agent {
    child: Child,
    port: u16,
    base: PathBuf,
    _stdout: BufReader<ChildStdout>,
}

impl Agent {
    fn spawn(tag: &str) -> Agent {
        let mut base = std::env::temp_dir();
        let nanos = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap().as_nanos();
        base.push(format!("erfagent-{tag}-{}-{nanos}", std::process::id()));
        fs::create_dir_all(base.join("root")).unwrap();
        let (child, port, stdout) = start(&base);
        Agent { child, port, base, _stdout: stdout }
    }

    fn root(&self) -> PathBuf {
        self.base.join("root")
    }

    /// 真硬杀：Windows 上是 TerminateProcess，不给任何清理机会（等价 kill -9）。
    fn kill(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }

    fn respawn(&mut self) {
        self.kill();
        let (child, port, stdout) = start(&self.base);
        self.child = child;
        self.port = port;
        self._stdout = stdout;
    }
}

fn start(base: &Path) -> (Child, u16, BufReader<ChildStdout>) {
    let root = base.join("root");
    let ledger = base.join("ledger.redb");
    let mut child = Command::new(env!("CARGO_BIN_EXE_erf-xfer-agent"))
        .arg("--listen").arg("127.0.0.1:0")
        .arg("--root").arg(root.to_str().unwrap())
        .arg("--ledger").arg(ledger.to_str().unwrap())
        .stdout(Stdio::piped())
        .stderr(Stdio::inherit())
        .spawn()
        .expect("agent 启动失败");
    let stdout = child.stdout.take().unwrap();
    let mut lines = BufReader::new(stdout);
    let mut first = String::new();
    lines.read_line(&mut first).expect("读 LISTENING 行失败（agent 可能已退出）");
    let parts: Vec<&str> = first.split_whitespace().collect();
    assert_eq!(parts.first(), Some(&"LISTENING"), "agent 首行应是 LISTENING，实际: {first}");
    let port: u16 = parts[2].parse().unwrap();
    (child, port, lines)
}

impl Drop for Agent {
    fn drop(&mut self) {
        self.kill();
        let _ = fs::remove_dir_all(&self.base);
    }
}

struct Client {
    r: BufReader<TcpStream>,
    w: TcpStream,
    seq: u64,
}

impl Client {
    fn connect(port: u16) -> Client {
        let s = TcpStream::connect(("127.0.0.1", port)).expect("连不上 agent");
        s.set_read_timeout(Some(Duration::from_secs(30))).unwrap();
        s.set_nodelay(true).unwrap();
        Client { r: BufReader::new(s.try_clone().unwrap()), w: s, seq: 1 }
    }

    fn send(&mut self, t: u8, payload: &[u8], stream: u32) {
        let h = FrameHeader { version: VERSION, frame_type: t, flags: 0, reserved: 0, stream_id: stream, payload_len: payload.len() as u32, seq: self.seq };
        write_frame(&mut self.w, &h, payload).unwrap();
        self.w.flush().unwrap();
        self.seq += 1;
    }

    fn recv(&mut self) -> (FrameHeader, Vec<u8>) {
        read_frame(&mut self.r, DEFAULT_MAX_FRAME).expect("读帧失败")
    }

    fn hello(&mut self) -> HelloAck {
        let req = HelloRequest { v: vec![1, 0], client: "loopback-test/1".into(), caps_want: format_caps(u64::MAX), limits: Limits::default() };
        self.send(types::HELLO, &serde_json::to_vec(&req).unwrap(), 0);
        let (h, p) = self.recv();
        assert_eq!(h.frame_type, types::HELLO_ACK);
        serde_json::from_slice(&p).unwrap()
    }

    fn action<T: serde::Serialize>(&mut self, t: u8, req: &T, stream: u32) -> ResultPayload {
        self.send(t, &serde_json::to_vec(req).unwrap(), stream);
        let (h, p) = self.recv();
        assert_eq!(h.frame_type, types::RESULT, "期望 RESULT，实际 0x{:02X}: {}", h.frame_type, String::from_utf8_lossy(&p));
        serde_json::from_slice(&p).unwrap()
    }

    fn data(&mut self, stream: u32, offset: u64, idx: u32, bytes: &[u8]) {
        self.send(types::DATA, &encode_data(&DataHeader { offset, block_index: idx }, bytes), stream);
    }

    fn block(&mut self, stream: u32, data: &[u8], i: u32) {
        let lo = i as usize * BS as usize;
        let hi = (lo + BS as usize).min(data.len());
        self.data(stream, lo as u64, i, &data[lo..hi]);
    }
}

fn pattern(n: usize) -> Vec<u8> {
    (0..n).map(|i| ((i * 31 + (i >> 7) * 7 + (i >> 13) * 13) % 251) as u8).collect()
}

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

fn open_req(aid: u64, path: &str, size: u64, staged: bool) -> WriteOpenReq {
    WriteOpenReq {
        action_id: aid,
        path: path.into(),
        size: Some(size),
        mode: 0o644,
        mtime_ns: 0,
        flags: WriteFlags { overwrite: true, staged },
        precondition: None,
    }
}

fn temp_name(sid: &str, aid: u64) -> String {
    format!(".erf-part-{}-{:08x}", &sid[..8], aid as u32)
}

#[test]
fn hello_caps_and_atomic_write_over_tcp() {
    let agent = Agent::spawn("hello");
    let mut c = Client::connect(agent.port);
    let ack = c.hello();
    let caps = parse_caps(&ack.caps).unwrap();
    assert_ne!(caps & caps::BATCH_WRITE, 0, "组帧能力应声明");
    assert_ne!(caps & caps::BYTE_RESUME, 0, "块位图续传应声明");
    assert_ne!(caps & caps::ATOMIC_RENAME, 0);
    assert_eq!(caps & caps::CDC, 0, "没实现的能力绝不声明");
    assert_eq!(caps & caps::SPACE_QUERY, 0);
    assert_eq!(ack.session_id.len(), 32);
    assert_eq!(ack.temp_namespace, ".erf-part-");
    assert_eq!(ack.limits.block_size, BS);
    if cfg!(windows) {
        assert_eq!(ack.semantic.backend, "ntfs");
        assert_eq!(ack.semantic.permission_model, "none", "Windows 上不假装 POSIX 权限");
        assert_eq!(ack.semantic.mtime_precision_ns, 100);
    }

    let data = pattern(300 * 1024); // 3 块
    assert!(c.action(types::MKDIR, &MkdirReq { action_id: 1, path: "d".into(), mode: 0o755 }, 1).is_ok());
    let o = c.action(types::WRITE_OPEN, &open_req(2, "d/a.bin", data.len() as u64, false), 1);
    assert!(o.is_ok(), "{o:?}");
    assert_eq!(o.temp_name.as_deref(), Some(temp_name(&ack.session_id, 2).as_str()));
    for i in 0..3 {
        c.block(1, &data, i);
    }
    let cl = c.action(types::WRITE_CLOSE, &WriteCloseReq { action_id: 2, expected_hash: hash_hex(hash_bytes(&data)), expected_size: data.len() as u64 }, 1);
    assert!(cl.is_ok(), "{cl:?}");
    assert_eq!(fs::read(agent.root().join("d/a.bin")).unwrap(), data);
    assert!(temps(&agent.root()).is_empty(), "临时名零残留");

    let v = c.action(types::VERIFY, &VerifyReq { action_id: 3, path: "d/a.bin".into(), hash: hash_hex(hash_bytes(&data)), size: data.len() as u64 }, 1);
    assert!(v.is_ok(), "{v:?}");
    let st = c.action(types::STAT_BATCH, &StatBatchReq { action_id: 4, paths: vec!["d".into(), "d/a.bin".into()] }, 0);
    assert_eq!(st.complete, Some(true));
    assert_eq!(st.entries.unwrap().len(), 2);

    // PING/PONG 与 STATS 仍可用
    c.send(types::PING, &1234u64.to_le_bytes(), 0);
    let (h, p) = c.recv();
    assert_eq!(h.frame_type, types::PONG);
    assert_eq!(p, 1234u64.to_le_bytes());
    c.send(types::STATS, b"{}", 0);
    let (h, p) = c.recv();
    assert_eq!(h.frame_type, types::STATS);
    let s: serde_json::Value = serde_json::from_slice(&p).unwrap();
    assert_eq!(s["session_id"], ack.session_id);
    assert!(s["bytes_received"].as_u64().unwrap() >= data.len() as u64);

    c.send(types::GOODBYE, b"{}", 0);
}

#[test]
fn d1_hard_kill_agent_resumes_from_ledger_and_temp() {
    let mut agent = Agent::spawn("kill");
    let data = pattern(1024 * 1024); // 8 块
    let sid1;
    {
        let mut c = Client::connect(agent.port);
        let ack = c.hello();
        sid1 = ack.session_id.clone();
        assert!(c.action(types::MKDIR, &MkdirReq { action_id: 1, path: "d".into(), mode: 0o755 }, 1).is_ok());
        assert!(c.action(types::WRITE_OPEN, &open_req(9, "d/big.bin", data.len() as u64, false), 1).is_ok());
        for i in 0..4 {
            c.block(1, &data, i);
        }
        // 确保服务端已处理完前 4 块：用一次 STATS 往返做屏障
        c.send(types::STATS, b"{}", 0);
        let (h, _) = c.recv();
        assert_eq!(h.frame_type, types::STATS);
    }
    agent.kill(); // 真硬杀，不走 GOODBYE

    let temp = agent.root().join("d").join(temp_name(&sid1, 9));
    assert_eq!(fs::metadata(&temp).unwrap().len(), 4 * BS as u64, "中断处保留临时长度");
    assert!(!agent.root().join("d/big.bin").exists(), "中断时不该有正式名");

    // 重启 agent（同一 root + 同一账本），新会话 HELLO 后 RECONNECT 挂回旧会话
    agent.respawn();
    let mut c = Client::connect(agent.port);
    let ack2 = c.hello();
    assert_ne!(ack2.session_id, sid1);
    let rc = c.action(types::RECONNECT, &ReconnectReq {
        session_id: sid1.clone(),
        entries: vec![ReconnectEntry { path: "d/big.bin".into(), action_id: 9, temp_name: None }],
    }, 0);
    assert!(rc.is_ok(), "{rc:?}");
    assert_eq!(rc.session_id.as_deref(), Some(sid1.as_str()));
    let views = rc.actions.unwrap();
    // 账本回的是整个会话的动作（含 MKDIR），按 action_id 找我们要的那个
    let v = views.iter().find(|v| v.action_id == 9).expect("账本里应有 action 9");
    assert_eq!(v.temp_len, 4 * BS as u64, "以磁盘实际长度为准");
    assert_eq!(v.received, vec![0, 1, 2, 3]);
    assert_eq!(v.state, "open");

    // 只补后 4 块
    assert!(c.action(types::WRITE_OPEN, &open_req(9, "d/big.bin", data.len() as u64, false), 1).is_ok());
    for i in 4..8 {
        c.block(1, &data, i);
    }
    let cl = c.action(types::WRITE_CLOSE, &WriteCloseReq { action_id: 9, expected_hash: hash_hex(hash_bytes(&data)), expected_size: data.len() as u64 }, 1);
    assert!(cl.is_ok(), "{cl:?}");
    let landed = agent.root().join("d/big.bin");
    assert_eq!(fs::read(&landed).unwrap(), data, "逐字节一致");
    assert_eq!(hash_file(&landed).unwrap(), hash_bytes(&data));
    assert!(temps(&agent.root()).is_empty());
}

#[test]
fn d3_staged_kill_before_commit_then_commit_over_tcp() {
    let mut agent = Agent::spawn("staged");
    let data = pattern(200 * 1024);
    let sid;
    {
        let mut c = Client::connect(agent.port);
        let ack = c.hello();
        sid = ack.session_id.clone();
        assert!(c.action(types::MKDIR, &MkdirReq { action_id: 1, path: "d".into(), mode: 0o755 }, 1).is_ok());
        assert!(c.action(types::WRITE_OPEN, &open_req(5, "d/s.bin", data.len() as u64, true), 1).is_ok());
        for i in 0..2 {
            c.block(1, &data, i);
        }
        let cl = c.action(types::WRITE_CLOSE, &WriteCloseReq { action_id: 5, expected_hash: hash_hex(hash_bytes(&data)), expected_size: data.len() as u64 }, 1);
        assert!(cl.is_ok(), "{cl:?}");
        assert!(cl.temp_name.is_some(), "STAGED 应回临时名");
    }
    agent.kill(); // COMMIT 前崩溃
    assert!(!agent.root().join("d/s.bin").exists(), "COMMIT 前只有临时名，无正式名半成品");
    assert_eq!(temps(&agent.root()), vec![format!("d/{}", temp_name(&sid, 5))]);

    agent.respawn();
    let mut c = Client::connect(agent.port);
    c.hello();
    let rc = c.action(types::RECONNECT, &ReconnectReq { session_id: sid.clone(), entries: vec![] }, 0);
    assert!(rc.is_ok());
    let views = rc.actions.unwrap();
    let v = views.iter().find(|v| v.action_id == 5).expect("账本里应有 action 5");
    assert_eq!(v.state, "staged");
    let cm = c.action(types::COMMIT, &CommitReq { action_id: 100, action_ids: vec![5] }, 0);
    assert!(cm.is_ok(), "{cm:?}");
    assert_eq!(cm.items.unwrap()[0].code, status::OK);
    assert_eq!(fs::read(agent.root().join("d/s.bin")).unwrap(), data);
    assert!(temps(&agent.root()).is_empty());
}

#[test]
fn batch_write_burst_single_result_over_tcp() {
    let agent = Agent::spawn("burst");
    let mut c = Client::connect(agent.port);
    c.hello();
    assert!(c.action(types::MKDIR, &MkdirReq { action_id: 1, path: "d".into(), mode: 0o755 }, 1).is_ok());

    let payloads: Vec<Vec<u8>> = vec![b"one".to_vec(), pattern(5000), b"three".to_vec()];
    let mut blob = Vec::new();
    let mut files = Vec::new();
    for (i, p) in payloads.iter().enumerate() {
        files.push(BatchFile {
            path: format!("d/f{i}"),
            mode: 0o644,
            mtime_ns: 0,
            size: p.len() as u64,
            payload_offset: blob.len() as u64,
            hash: hash_hex(hash_bytes(p)),
            flags: WriteFlags { overwrite: true, staged: false },
            precondition: None,
        });
        blob.extend_from_slice(p);
    }
    let req = BatchWriteReq { action_id: 50, files, total_bytes: blob.len() as u64 };
    c.send(types::BATCH_WRITE, &serde_json::to_vec(&req).unwrap(), 1);
    // burst 内 DATA 是纯字节拼接（草案 §7.1），分两帧发，验证跨帧拼装
    let cut = blob.len() / 2;
    c.send(types::DATA, &blob[..cut], 1);
    c.send(types::DATA, &blob[cut..], 1);
    let (h, p) = c.recv();
    assert_eq!(h.frame_type, types::RESULT, "整批只应有一个 RESULT");
    let r: ResultPayload = serde_json::from_slice(&p).unwrap();
    assert!(r.is_ok(), "{r:?}");
    let items = r.items.unwrap();
    assert_eq!(items.len(), 3);
    assert!(items.iter().all(|i| i.code == status::OK));
    for (i, p) in payloads.iter().enumerate() {
        assert_eq!(fs::read(agent.root().join(format!("d/f{i}"))).unwrap(), *p);
    }
    assert!(temps(&agent.root()).is_empty());
    // 批之后连接仍可用
    let (h2, _) = { c.send(types::PING, &7u64.to_le_bytes(), 0); c.recv() };
    assert_eq!(h2.frame_type, types::PONG);
}

#[test]
fn delete_gate_and_precondition_over_tcp() {
    let agent = Agent::spawn("del");
    let mut c = Client::connect(agent.port);
    c.hello();
    assert!(c.action(types::MKDIR, &MkdirReq { action_id: 1, path: "d".into(), mode: 0o755 }, 1).is_ok());
    let data = b"victim".to_vec();
    assert!(c.action(types::WRITE_OPEN, &open_req(2, "d/v.txt", data.len() as u64, false), 1).is_ok());
    c.data(1, 0, 0, &data);
    assert!(c.action(types::WRITE_CLOSE, &WriteCloseReq { action_id: 2, expected_hash: hash_hex(hash_bytes(&data)), expected_size: data.len() as u64 }, 1).is_ok());

    // 未 attest 源侧扫描完整 → 挡住
    let r = c.action(types::DELETE, &DeleteReq { action_id: 3, path: "d/v.txt".into(), precondition: None, source_scan_complete: false }, 1);
    assert_eq!(r.code, status::PRECONDITION, "{r:?}");
    assert!(agent.root().join("d/v.txt").exists());

    // 前置 size 不符 → 挡住
    let r = c.action(types::DELETE, &DeleteReq {
        action_id: 4,
        path: "d/v.txt".into(),
        precondition: Some(Precondition { mtime_ns: None, size: Some(999), expect_absent: false }),
        source_scan_complete: true,
    }, 1);
    assert_eq!(r.code, status::PRECONDITION);
    assert!(agent.root().join("d/v.txt").exists());

    // 前置相符 → 删
    let r = c.action(types::DELETE, &DeleteReq {
        action_id: 5,
        path: "d/v.txt".into(),
        precondition: Some(Precondition { mtime_ns: None, size: Some(6), expect_absent: false }),
        source_scan_complete: true,
    }, 1);
    assert!(r.is_ok(), "{r:?}");
    assert!(!agent.root().join("d/v.txt").exists());
}

#[test]
fn pause_is_honest_and_throttle_is_real() {
    let agent = Agent::spawn("flow");
    let mut c = Client::connect(agent.port);
    c.hello();
    // 单连接骨架做不到即时暂停：如实 UNSUPPORTED，不假装成功
    let r = c.action(types::PAUSE, &serde_json::json!({}), 0);
    assert_eq!(r.code, status::UNSUPPORTED, "{r:?}");
    assert!(r.message.unwrap().contains("控制通道"));

    let r = c.action(types::THROTTLE, &serde_json::json!({"bytes_per_sec": 1048576, "burst": 65536}), 0);
    assert!(r.is_ok(), "{r:?}");
    c.send(types::STATS, b"{}", 0);
    let (h, p) = c.recv();
    assert_eq!(h.frame_type, types::STATS);
    let s: serde_json::Value = serde_json::from_slice(&p).unwrap();
    assert_eq!(s["throttle_bps"], 1048576);
    assert_eq!(s["paused"], false);
}

#[test]
fn checksum_failure_over_tcp_keeps_temp() {
    let agent = Agent::spawn("bad");
    let mut c = Client::connect(agent.port);
    let ack = c.hello();
    assert!(c.action(types::MKDIR, &MkdirReq { action_id: 1, path: "d".into(), mode: 0o755 }, 1).is_ok());
    let data = pattern(1000);
    assert!(c.action(types::WRITE_OPEN, &open_req(2, "d/b.bin", data.len() as u64, false), 1).is_ok());
    c.data(1, 0, 0, &vec![0u8; 1000]); // 内容错
    let cl = c.action(types::WRITE_CLOSE, &WriteCloseReq { action_id: 2, expected_hash: hash_hex(hash_bytes(&data)), expected_size: data.len() as u64 }, 1);
    assert_eq!(cl.code, status::CHECKSUM, "{cl:?}");
    assert!(!agent.root().join("d/b.bin").exists());
    assert_eq!(temps(&agent.root()), vec![format!("d/{}", temp_name(&ack.session_id, 2))]);
}

#[test]
fn unknown_frame_and_truncation_are_protocol_errors() {
    let agent = Agent::spawn("proto");
    let mut c = Client::connect(agent.port);
    c.hello();
    // 未知类型 + IGNORABLE → 跳过，连接不断
    let h = FrameHeader { version: VERSION, frame_type: 0x42, flags: flags::IGNORABLE, reserved: 0, stream_id: 0, payload_len: 2, seq: 900 };
    let mut buf = Vec::new();
    write_frame(&mut buf, &h, b"{}").unwrap();
    c.w.write_all(&buf).unwrap();
    c.w.flush().unwrap();
    c.send(types::PING, &5u64.to_le_bytes(), 0);
    let (h, _) = c.recv();
    assert_eq!(h.frame_type, types::PONG, "IGNORABLE 未知帧应被跳过");

    // 未知类型 + 非 IGNORABLE → PROTOCOL 并断开
    let h = FrameHeader { version: VERSION, frame_type: 0x43, flags: 0, reserved: 0, stream_id: 0, payload_len: 2, seq: 901 };
    let mut buf = Vec::new();
    write_frame(&mut buf, &h, b"{}").unwrap();
    c.w.write_all(&buf).unwrap();
    c.w.flush().unwrap();
    let (h, p) = c.recv();
    assert_eq!(h.frame_type, types::ERROR);
    let e: ErrorPayload = serde_json::from_slice(&p).unwrap();
    assert_eq!(e.code, status::PROTOCOL);
}