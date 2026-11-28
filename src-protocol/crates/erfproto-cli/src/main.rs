//! ERF-Proto 客户端 CLI（M1 种子）：连 agent → HELLO → 走源目录生成 Mkdir+Write 动作流 →
//! 统一引擎上传 → 报告。复用引擎/线格式/哈希，与 agent 同源。上传 only（下载路径后续卡）。
//! 用法：erfproto-cli --agent 127.0.0.1:PORT --src <目录> --dest <相对子目录> [--manifest PATH] [--limit N]
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::Instant;

use erfproto_state::ClientManifest;
use erfproto_transfer::{Action, Engine, FlowControl, TcpTarget, WriteAction};

fn main() {
    let args: Vec<String> = std::env::args().collect();
    let mut agent = "127.0.0.1:47823".to_string();
    let mut src = String::new();
    let mut dest = "copy".to_string();
    let mut manifest = std::env::temp_dir().join("erfproto-cli-manifest.redb");
    let mut limit: usize = 0;
    let mut i = 1;
    while i < args.len() {
        let need = i + 1 < args.len();
        match args[i].as_str() {
            "--agent" if need => { agent = args[i + 1].clone(); i += 2; }
            "--src" if need => { src = args[i + 1].clone(); i += 2; }
            "--dest" if need => { dest = args[i + 1].clone(); i += 2; }
            "--manifest" if need => { manifest = PathBuf::from(&args[i + 1]); i += 2; }
            "--limit" if need => { limit = args[i + 1].parse().unwrap_or(0); i += 2; }
            other => { eprintln!("# 未知或缺值参数: {other}"); std::process::exit(2); }
        }
    }
    if src.is_empty() {
        eprintln!("# 需要 --src <目录>");
        std::process::exit(2);
    }
    let src_path = PathBuf::from(&src);
    if !src_path.is_dir() {
        eprintln!("# --src 必须是目录: {src}");
        std::process::exit(2);
    }

    let (mut target, ack) = match TcpTarget::connect(&agent, "erfproto-cli/0.1") {
        Ok(x) => x,
        Err(e) => { eprintln!("# 连接/握手失败: {e}"); std::process::exit(1); }
    };
    eprintln!("# 握手成功 session={} caps={} block_size={} max_inflight={}", ack.session_id, ack.caps, ack.limits.block_size, ack.limits.max_inflight_bytes);

    let mut actions = Vec::new();
    let mut count = 0usize;
    walk(&src_path, &dest, &mut actions, &mut count, limit);
    eprintln!("# 动作 {} 个（文件 {} 个）→ {dest}", actions.len(), count);

    let manifest = match ClientManifest::open(&manifest) {
        Ok(m) => m,
        Err(e) => { eprintln!("# manifest 打不开: {e}"); std::process::exit(1); }
    };
    let flow = Arc::new(FlowControl::new());
    let mut eng = Engine::new(&mut target, &manifest, ack.limits.clone(), flow);
    let t0 = Instant::now();
    let report = eng.run(&actions);
    let elapsed = t0.elapsed();
    let bytes = eng.stats.bytes_sent;
    let mbps = if elapsed.as_secs_f64() > 0.0 { bytes as f64 / elapsed.as_secs_f64() / 1e6 } else { 0.0 };
    println!("成功 {} 失败 {} 跳过 {} 取消 {}", report.succeeded, report.failed, report.skipped, report.cancelled);
    println!("字节 {} 块 {} 批 {} 耗时 {:.2}s 吞吐 {:.2} MB/s", bytes, eng.stats.blocks_sent, eng.stats.batches, elapsed.as_secs_f64(), mbps);
    if report.failed > 0 || report.skipped > 0 {
        for it in report.items.iter().filter(|i| i.code != 0).take(10) {
            println!("  非OK [0x{:04X}] {} {:?}", it.code, it.path, it.message);
        }
    }
    target.goodbye();
    std::process::exit(if report.all_succeeded() { 0 } else { 1 });
}

/// 递归走源目录：每个目录先 Mkdir，再逐文件 Write（保证父目录先于内容）。
fn walk(dir: &Path, dest: &str, actions: &mut Vec<Action>, count: &mut usize, limit: usize) {
    actions.push(Action::Mkdir { path: dest.to_string(), mode: 0o755 });
    let rd = match std::fs::read_dir(dir) {
        Ok(rd) => rd,
        Err(e) => { eprintln!("# 读目录 {} 失败: {e}", dir.display()); return; }
    };
    let mut entries: Vec<_> = rd.flatten().collect();
    entries.sort_by_key(|e| e.file_name());
    for e in entries {
        if limit > 0 && *count >= limit {
            return;
        }
        let p = e.path();
        let name = e.file_name().to_string_lossy().into_owned();
        let d = format!("{dest}/{name}");
        let ft = match e.file_type() { Ok(ft) => ft, Err(_) => continue };
        if ft.is_dir() {
            walk(&p, &d, actions, count, limit);
        } else if ft.is_file() {
            actions.push(Action::Write(WriteAction::file(d, p)));
            *count += 1;
        }
    }
}