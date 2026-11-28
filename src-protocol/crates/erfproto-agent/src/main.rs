//! ERF-Proto 参考 agent：loopback 监听 + HELLO 握手 + 本地文件系统动作帧执行。
//! 拓扑＝草案 D2 方案 A：只监听 127.0.0.1 随机端口，客户端经 SSH direct-tcpip 转发进来，外部零暴露。
//!
//! 本卡实现：MKDIR / WRITE_OPEN→DATA→WRITE_CLOSE 原子落地 / BATCH_WRITE 组帧 burst /
//! RENAME / SET_ATTR / DELETE（前置复核 + 逐目录删除门）/ VERIFY / STAT_BATCH / COMMIT / RECONNECT /
//! THROTTLE / STATS。落地逻辑复用 erfproto-transfer::LocalFsTarget，与引擎侧同一份实现。
//!
//! 明确 UNSUPPORTED（不静默假装支持，草案 §9）：
//! - PAUSE / FLOW_RESUME 的**即时生效**需要独立控制通道（§3）。单连接骨架里阻塞读循环会导致
//!   FLOW_RESUME 永远读不到（死锁），所以这里如实拒绝，客户端按 L0 口径停调度。
//! - SPACE / BLOCK_HAVE / SWEEP / CDC：本卡不做。READ_OPEN 下载推流已实现。
use std::io::BufReader;
use std::net::{TcpListener, TcpStream};
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::thread;

use erfproto_state::ServerLedger;
use erfproto_transfer::{platform_semantic, BatchReadEvent, BdpEstimator, CreditWindow, FlowControl, LocalFsTarget, Target, INITIAL_WINDOW};
use erfproto_wire::*;

fn main() {
    let args: Vec<String> = std::env::args().collect();
    let mut listen = "127.0.0.1:0".to_string();
    let mut root = PathBuf::from(".");
    let mut ledger_path = default_ledger();
    let mut block_size = Limits::default().block_size;
    let mut pidfile: Option<PathBuf> = None;
    let mut portfile: Option<PathBuf> = None;
    let mut i = 1;
    while i < args.len() {
        let need_value = i + 1 < args.len();
        match args[i].as_str() {
            "--listen" if need_value => { listen = args[i + 1].clone(); i += 2; }
            "--root" if need_value => { root = PathBuf::from(&args[i + 1]); i += 2; }
            "--ledger" if need_value => { ledger_path = PathBuf::from(&args[i + 1]); i += 2; }
            "--pidfile" if need_value => { pidfile = Some(PathBuf::from(&args[i + 1])); i += 2; }
            "--portfile" if need_value => { portfile = Some(PathBuf::from(&args[i + 1])); i += 2; }
            "--block-size" if need_value => {
                block_size = args[i + 1].parse().unwrap_or_else(|_| { eprintln!("# --block-size 必须是整数"); std::process::exit(2) });
                i += 2;
            }
            other => { eprintln!("# 未知或缺值参数: {other}"); std::process::exit(2); }
        }
    }
    if block_size == 0 {
        eprintln!("# block-size 不能为 0");
        std::process::exit(2);
    }

    let listener = TcpListener::bind(&listen).unwrap_or_else(|e| { eprintln!("# bind {listen} 失败: {e}"); std::process::exit(1) });
    let bound = listener.local_addr().unwrap();
    std::fs::create_dir_all(&root).unwrap_or_else(|e| { eprintln!("# root {} 不可用: {e}", root.display()); std::process::exit(1) });
    // 账本损坏 → 报告并保留原件，绝不当空账本覆盖（草案 §6.4）
    let ledger = match ServerLedger::open(&ledger_path) {
        Ok(l) => Arc::new(l),
        Err(e) => { eprintln!("# 会话账本打不开: {e}"); std::process::exit(1); }
    };

    // pidfile/portfile 由**拿到账本锁的幸存者**在绑定后写：启动器（SSH RunCommand）可能
    // 把后台命令跑两遍，shell 侧提前写 pid 会指向因账本锁退出的短命进程，复用检查永远误判死亡。
    if let Some(p) = &pidfile {
        if let Err(e) = std::fs::write(p, format!("{}\n", std::process::id())) {
            eprintln!("# pidfile {} 写入失败: {e}", p.display());
        }
    }
    if let Some(p) = &portfile {
        if let Err(e) = std::fs::write(p, format!("{}\n", bound.port())) {
            eprintln!("# portfile {} 写入失败: {e}", p.display());
        }
    }

    println!("LISTENING {} {}", bound.ip(), bound.port()); // 客户端拿这行去开 direct-tcpip
    eprintln!(
        "# erf-xfer-agent v{} pid={} 监听 {}（仅 loopback）root={} ledger={} block_size={}",
        env!("CARGO_PKG_VERSION"), std::process::id(), bound, root.display(), ledger_path.display(), block_size
    );
    for stream in listener.incoming() {
        if let Ok(s) = stream {
            let root = root.clone();
            let ledger = ledger.clone();
            thread::spawn(move || {
                let _ = handle(s, root, ledger, block_size); // 每连接一个会话；账本共享，硬杀不留脏
            });
        }
    }
}

/// 账本放连接用户家目录（草案 §6.4），普通用户即可，无需 root。
fn default_ledger() -> PathBuf {
    let home = std::env::var("USERPROFILE").or_else(|_| std::env::var("HOME")).unwrap_or_else(|_| ".".into());
    PathBuf::from(home).join(".erf-proto").join("ledger.redb")
}

/// 只声明真实现了的能力（草案 §5.2）。没实现的一律不声明，客户端据此标灰降级。
fn server_caps() -> u64 {
    let mut c = caps::BATCH_STAT | caps::BATCH_WRITE | caps::ATOMIC_RENAME | caps::SET_MTIME | caps::BLOCK_HASH | caps::BYTE_RESUME | caps::THROTTLE | caps::LIST_TREE | caps::BATCH_READ;
    if cfg!(unix) {
        c |= caps::POSIX_PERM | caps::MTIME_NS;
    }
    c
}

fn handle(stream: TcpStream, root: PathBuf, ledger: Arc<ServerLedger>, block_size: u32) -> Result<()> {
    let mut r = BufReader::new(stream.try_clone().map_err(io_to_proto)?);
    let w = Arc::new(Mutex::new(stream));
    let mut sid = [0u8; 16];
    getrandom::getrandom(&mut sid).map_err(|e| ProtocolError::new(status::IO_ERROR, e.to_string()))?;
    let session_id: String = sid.iter().map(|b| format!("{b:02X}")).collect();
    let mut target = LocalFsTarget::new(root, ledger, session_id.clone(), block_size);
    let flow = FlowControl::new();
    let mut bytes_in = 0u64;
    let mut actions_done = 0u64;
    // DATA 帧载荷里没有 action_id（草案 §4.4），归属靠 stream_id（§4.1 逻辑流）：
    // WRITE_OPEN 在哪条流上发，后续该流的 DATA 就属于那个动作。
    let mut stream_action: std::collections::HashMap<u32, u64> = std::collections::HashMap::new();

    let (h, payload) = read_frame(&mut r, DEFAULT_MAX_FRAME)?;
    if h.frame_type != types::HELLO {
        send_error(&w, status::PROTOCOL, "首帧必须 HELLO", 0, 0)?;
        return Ok(());
    }
    let req: HelloRequest = de(&payload)?;
    let server_limits = Limits { block_size, ..Limits::default() };
    let ack = accept(&req, server_caps(), platform_semantic(), &server_limits, &session_id)?;
    let lim = ack.limits.clone();
    let max_frame = lim.max_frame;
    let max_inflight = (lim.max_inflight_bytes as u64).max(block_size as u64);
    send(&w, types::HELLO_ACK, &serde_json::to_vec(&ack).unwrap(), h.stream_id, 1)?;

    // 下载背压（草案 §3）：信用在途窗口 + BDP 自适应天花板。
    // 常驻读线程分流控制帧（WINDOW_UPDATE 回填信用 / PONG 测 RTT / PING 回声），
    // 其余帧转主循环。于是 READ 推流阻塞等信用时，读线程仍能收 WINDOW_UPDATE 回填——
    // 不会像单阻塞读循环那样死锁（这正是 PAUSE 被拒的根因，此处用独立读线程化解）。
    let window = Arc::new(CreditWindow::new(max_inflight));
    let cancel = Arc::new(AtomicBool::new(false));
    let bdp = Arc::new(Mutex::new(BdpEstimator::new(INITIAL_WINDOW)));
    let credit_track = Arc::new(Mutex::new(CreditTrack::default()));
    let (tx, rx) = std::sync::mpsc::channel::<(FrameHeader, Vec<u8>)>();
    let reader = {
        let w = w.clone();
        let window = window.clone();
        let cancel = cancel.clone();
        let bdp = bdp.clone();
        let credit_track = credit_track.clone();
        let mut r = r;
        thread::spawn(move || loop {
            let (fh, fp) = match read_frame(&mut r, max_frame) {
                Ok(x) => x,
                Err(_) => { cancel.store(true, Ordering::SeqCst); break; }
            };
            match fh.frame_type {
                types::WINDOW_UPDATE => {
                    if let Ok(wu) = serde_json::from_slice::<WindowUpdate>(&fp) {
                        window.release(wu.credit_bytes);
                        let mut b = bdp.lock().unwrap();
                        let mut ct = credit_track.lock().unwrap();
                        if let Some((bytes, ns)) = ct.on_credit(wu.credit_bytes) {
                            b.on_ack(bytes, ns);
                            window.set_max(b.budget(max_inflight, block_size as u64));
                        }
                    }
                }
                types::PONG => {
                    if let Ok(pp) = serde_json::from_slice::<PingPong>(&fp) {
                        let rtt = now_ns().saturating_sub(pp.timestamp_ns);
                        let mut b = bdp.lock().unwrap();
                        b.on_rtt(rtt);
                        window.set_max(b.budget(max_inflight, block_size as u64));
                    }
                }
                types::PING => { let _ = send(&w, types::PONG, &fp, fh.stream_id, fh.seq); }
                _ => { if tx.send((fh, fp)).is_err() { break; } }
            }
        })
    };

    let mut seq = 2u64;
    while let Ok((fh, fp)) = rx.recv() {
        // 未知类型且非 IGNORABLE：先回 ERROR(PROTOCOL) 再断开（草案 §4.2），不能闷声断连
        if let Err(e) = require_known_or_ignorable(&fh) {
            let _ = send_error(&w, e.code, &e.message, fh.stream_id, seq);
            cancel.store(true, Ordering::SeqCst);
            let _ = reader.join();
            return Err(e);
        }
        if !types::is_known(fh.frame_type) {
            continue; // IGNORABLE 未知帧：跳过
        }
        match fh.frame_type {
            types::GOODBYE => { cancel.store(true, Ordering::SeqCst); let _ = reader.join(); return Ok(()); }
            types::STATS => {
                let b = bdp.lock().unwrap();
                let stats = serde_json::json!({
                    "session_id": target.session_id(), "streams": [],
                    "rtt_ms": b.rtt_ns() / 1_000_000, "throughput_bps": b.bandwidth_bps(),
                    "paused": flow.is_paused(), "throttle_bps": flow.throttle(),
                    "bytes_received": bytes_in, "actions_done": actions_done,
                    "inflight_bytes": window.inflight(), "window_bytes": window.max()
                });
                send(&w, types::STATS, &serde_json::to_vec(&stats).unwrap(), fh.stream_id, seq)?;
            }
            types::THROTTLE => {
                let v: serde_json::Value = de(&fp)?;
                let bps = v.get("bytes_per_sec").and_then(|x| x.as_u64()).unwrap_or(0);
                flow.set_throttle(bps);
                send(&w, types::RESULT, &json_result(ResultPayload::ok(0)), fh.stream_id, seq)?;
            }
            types::PAUSE | types::FLOW_RESUME => {
                let out = ResultPayload::err(0, status::UNSUPPORTED, "即时暂停需独立控制通道（草案 §3）；单连接骨架不支持，请客户端停调度");
                send(&w, types::RESULT, &json_result(out), fh.stream_id, seq)?;
            }
            types::DATA => {
                let aid = match stream_action.get(&fh.stream_id) {
                    Some(a) => *a,
                    None => {
                        let out = ResultPayload::err(0, status::PROTOCOL, "该流上没有 WRITE_OPEN，DATA 无从归属");
                        send(&w, types::RESULT, &json_result(out), fh.stream_id, seq)?;
                        seq += 1;
                        continue;
                    }
                };
                // 调速：处理前按令牌桶等（有限等待，不会像 PAUSE 那样把读循环堵死）
                if !flow.wait(fp.len() as u64) {
                    let out = ResultPayload::err(aid, status::CANCELLED, "已取消");
                    send(&w, types::RESULT, &json_result(out), fh.stream_id, seq)?;
                    cancel.store(true, Ordering::SeqCst); let _ = reader.join();
                    return Ok(());
                }
                let (dh, bytes) = decode_data(&fp)?;
                bytes_in += bytes.len() as u64;
                if let Some(err) = target.data(aid, &dh, &bytes) {
                    send(&w, types::RESULT, &json_result(err), fh.stream_id, seq)?;
                }
            }
            types::BATCH_WRITE => {
                let req: BatchWriteReq = de(&fp)?;
                if req.files.len() > lim.max_batch_files as usize || req.total_bytes > lim.max_batch_bytes as u64 {
                    let out = ResultPayload::err(req.action_id, status::PROTOCOL, "超 max_batch_files / max_batch_bytes");
                    send(&w, types::RESULT, &json_result(out), fh.stream_id, seq)?;
                    continue;
                }
                // burst：头帧之后是纯字节拼接的 DATA 帧（草案 §7.1），收满 total_bytes 才执行，整批一个 RESULT
                let mut blob: Vec<u8> = Vec::with_capacity(req.total_bytes as usize);
                let mut burst_err = None;
                while (blob.len() as u64) < req.total_bytes {
                    let (bh, bp) = match rx.recv() {
                        Ok(x) => x,
                        Err(_) => { burst_err = Some("burst 中连接中断".into()); break; }
                    };
                    if bh.frame_type != types::DATA {
                        burst_err = Some(format!("burst 中只允许 DATA 帧，收到 0x{:02X}", bh.frame_type));
                        break;
                    }
                    if !flow.wait(bp.len() as u64) {
                        burst_err = Some("已取消".into());
                        break;
                    }
                    bytes_in += bp.len() as u64;
                    blob.extend_from_slice(&bp);
                }
                let out = match burst_err {
                    Some(m) => ResultPayload::err(req.action_id, status::PROTOCOL, m),
                    None if blob.len() as u64 != req.total_bytes => {
                        ResultPayload::err(req.action_id, status::PROTOCOL, "burst 字节数与清单不符")
                    }
                    None => {
                        actions_done += 1;
                        target.batch_write(&req, &blob)
                    }
                };
                send(&w, types::RESULT, &json_result(out), fh.stream_id, seq)?;
            }
            types::RECONNECT => {
                let req: ReconnectReq = de(&fp)?;
                let out = target.reconnect(&req);
                send(&w, types::RESULT, &json_result(out), fh.stream_id, seq)?;
            }
            types::READ_OPEN => {
                // 下载：服务端推 DATA 帧＋结尾 RESULT{size,hash,complete}。
                // 每块先占信用（在途 ≤ BDP 自适应窗口），读线程收 WINDOW_UPDATE 回填——背压流水线。
                let req: ReadOpenReq = de(&fp)?;
                let stream_id = fh.stream_id;
                let mut dseq = seq;
                let mut ping_counter = 0u32;
                let res = target.read_stream(&req.path, req.offset, &mut |off, idx, bytes| {
                    if !window.acquire_blocking(bytes.len() as u64, &cancel) {
                        return Err((status::CANCELLED, "下载取消（连接中断）".into()));
                    }
                    let payload = encode_data(&DataHeader { offset: off, block_index: idx }, bytes);
                    send(&w, types::DATA, &payload, stream_id, dseq).map_err(|e| (e.code, e.message))?;
                    dseq += 1;
                    // 周期性 PING 测 RTT，驱动 BDP 自适应（客户端回声 PONG，读线程采样）
                    ping_counter += 1;
                    if ping_counter % 64 == 0 {
                        let pp = PingPong { timestamp_ns: now_ns() };
                        let _ = send(&w, types::PING, &serde_json::to_vec(&pp).unwrap(), stream_id, dseq);
                        dseq += 1;
                    }
                    Ok(())
                });
                seq = dseq;
                let out = match res {
                    Ok((size, hash)) => {
                        let mut r = ResultPayload::ok(req.action_id);
                        r.size = Some(size);
                        r.hash = Some(hash);
                        r.complete = Some(true);
                        r
                    }
                    Err((code, msg)) => ResultPayload::err(req.action_id, code, msg),
                };
                send(&w, types::RESULT, &json_result(out), fh.stream_id, seq)?;
            }
            types::LIST_TREE => {
                // 递归列表：服务端推 TREE_CHUNK 帧（每帧一批条目 JSON 数组）＋收尾 RESULT{size=条目数,complete,issues}。
                let req: ListTreeReq = de(&fp)?;
                let stream_id = fh.stream_id;
                let mut dseq = seq;
                let res = target.list_tree(&req.path, req.max_depth, &mut |entries| {
                    let payload = serde_json::to_vec(entries).map_err(|e| (status::PROTOCOL, e.to_string()))?;
                    send(&w, types::TREE_CHUNK, &payload, stream_id, dseq).map_err(|e| (e.code, e.message))?;
                    dseq += 1;
                    Ok(())
                });
                seq = dseq;
                let out = match res {
                    Ok((count, issues)) => {
                        let complete = issues.is_empty();
                        let mut r = ResultPayload::ok(req.action_id);
                        r.size = Some(count);
                        r.complete = Some(complete);
                        r.issues = Some(issues);
                        if !complete {
                            r.code = status::PARTIAL;
                            r.message = Some("列表不完整：planner 禁止进入删除阶段".into());
                        }
                        r
                    }
                    Err((code, msg)) => ResultPayload::err(req.action_id, code, msg),
                };
                send(&w, types::RESULT, &json_result(out), fh.stream_id, seq)?;
            }
            types::BATCH_READ => {
                // 批量下载：逐文件推 FILE_META(含 hash)＋DATA，跳过/失败推 FILE_ITEM，收尾 RESULT{size=成功数,complete,issues}。
                let req: BatchReadReq = de(&fp)?;
                let stream_id = fh.stream_id;
                let mut dseq = seq;
                let res = target.read_batch(req.action_id, &req.path, &req.files, &mut |ev| {
                    let (t, payload) = match ev {
                        BatchReadEvent::Meta(m) => (types::FILE_META, serde_json::to_vec(&m).map_err(|e| (status::PROTOCOL, e.to_string()))?),
                        BatchReadEvent::Data(off, idx, bytes) => (types::DATA, encode_data(&DataHeader { offset: off, block_index: idx }, bytes)),
                        BatchReadEvent::Item(it) => (types::FILE_ITEM, serde_json::to_vec(&it).map_err(|e| (status::PROTOCOL, e.to_string()))?),
                    };
                    send(&w, t, &payload, stream_id, dseq).map_err(|e| (e.code, e.message))?;
                    dseq += 1;
                    Ok(())
                });
                seq = dseq;
                let out = match res {
                    Ok((count, issues)) => {
                        let complete = issues.is_empty();
                        let mut r = ResultPayload::ok(req.action_id);
                        r.size = Some(count);
                        r.complete = Some(complete);
                        r.issues = Some(issues);
                        if !complete {
                            r.code = status::PARTIAL;
                            r.message = Some("批量下载部分失败，按项报告".into());
                        }
                        r
                    }
                    Err((code, msg)) => ResultPayload::err(req.action_id, code, msg),
                };
                send(&w, types::RESULT, &json_result(out), fh.stream_id, seq)?;
            }
            t => {
                let out = dispatch(&mut target, t, &fp)?;
                if t == types::WRITE_OPEN && out.is_ok() {
                    if let Ok(req) = de::<WriteOpenReq>(&fp) {
                        stream_action.insert(fh.stream_id, req.action_id);
                    }
                }
                if t == types::WRITE_CLOSE {
                    stream_action.remove(&fh.stream_id);
                }
                actions_done += 1;
                send(&w, types::RESULT, &json_result(out), fh.stream_id, seq)?;
            }
        }
        seq += 1;
    }
    cancel.store(true, Ordering::SeqCst);
    let _ = reader.join();
    Ok(())
}

/// 信用回填带宽采样：累计回填字节，每 ≥100ms 产出一个 (bytes, elapsed_ns) 样本喂 BdpEstimator。
#[derive(Default)]
struct CreditTrack {
    last: Option<std::time::Instant>,
    accum: u64,
}

impl CreditTrack {
    fn on_credit(&mut self, n: u64) -> Option<(u64, u64)> {
        self.accum += n;
        let now = std::time::Instant::now();
        match self.last {
            None => { self.last = Some(now); None }
            Some(t) => {
                let elapsed = now.duration_since(t);
                // 跨文件空闲间隙（QuerySize+开文件+下一次 READ_OPEN）会把首个样本的 elapsed 拉大、
                // bytes 却很小 → 带宽估计暴跌 → BDP 预算夹到 1 块下限。丢弃这种跨间隙样本（重置计时
                // 与累计），保住上一段活跃流的有效带宽，避免窗口塌成停等（2026-11-18）。
                if elapsed.as_millis() > 250 {
                    self.accum = 0;
                    self.last = Some(now);
                    return None;
                }
                if elapsed.as_millis() >= 100 && self.accum > 0 {
                    let bytes = self.accum;
                    self.accum = 0;
                    self.last = Some(now);
                    Some((bytes, elapsed.as_nanos() as u64))
                } else {
                    None
                }
            }
        }
    }
}

fn now_ns() -> u64 {
    std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_nanos() as u64).unwrap_or(0)
}

fn dispatch(target: &mut LocalFsTarget, t: u8, fp: &[u8]) -> Result<ResultPayload> {
    Ok(match t {
        types::MKDIR => target.mkdir(&de::<MkdirReq>(fp)?),
        types::WRITE_OPEN => target.write_open(&de::<WriteOpenReq>(fp)?),
        types::WRITE_CLOSE => target.write_close(&de::<WriteCloseReq>(fp)?),
        types::RENAME => target.rename(&de::<RenameReq>(fp)?),
        types::SET_ATTR => target.set_attr(&de::<SetAttrReq>(fp)?),
        types::DELETE => target.delete(&de::<DeleteReq>(fp)?),
        types::VERIFY => target.verify(&de::<VerifyReq>(fp)?),
        types::STAT_BATCH => target.stat_batch(&de::<StatBatchReq>(fp)?),
        types::COMMIT => target.commit(&de::<CommitReq>(fp)?),
        _ => ResultPayload::err(0, status::UNSUPPORTED, format!("动作帧 0x{t:02X} 本卡未实现")),
    })
}

fn de<T: serde::de::DeserializeOwned>(fp: &[u8]) -> Result<T> {
    serde_json::from_slice(fp).map_err(|e| ProtocolError::new(status::PROTOCOL, format!("载荷 JSON 非法: {e}")))
}

fn json_result(r: ResultPayload) -> Vec<u8> {
    serde_json::to_vec(&r).unwrap()
}

fn send(w: &Arc<Mutex<TcpStream>>, t: u8, payload: &[u8], stream_id: u32, seq: u64) -> Result<()> {
    let h = FrameHeader { version: VERSION, frame_type: t, flags: 0, reserved: 0, stream_id, payload_len: payload.len() as u32, seq };
    let mut g = w.lock().unwrap();
    write_frame(&mut *g, &h, payload)
}

fn send_error(w: &Arc<Mutex<TcpStream>>, code: u16, msg: &str, stream_id: u32, seq: u64) -> Result<()> {
    let p = serde_json::to_vec(&ErrorPayload { code, message: msg.into(), action_id: None }).unwrap();
    send(w, types::ERROR, &p, stream_id, seq)
}