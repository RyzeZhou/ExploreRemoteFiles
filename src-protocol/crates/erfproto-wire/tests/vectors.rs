//! M0 一致性向量 A/B 组（草案 §10）。与 C# ErfProto.Vectors 同一套黄金字节，证明线格式语言无关。
use erfproto_wire::*;

fn hex(s: &str) -> Vec<u8> {
    (0..s.len())
        .step_by(2)
        .map(|i| u8::from_str_radix(&s[i..i + 2], 16).unwrap())
        .collect()
}

fn write(h: FrameHeader, payload: &[u8]) -> Result<Vec<u8>> {
    let mut buf = Vec::new();
    write_frame(&mut buf, &h, payload)?;
    Ok(buf)
}

fn hdr(t: u8, flags: u16, stream: u32, len: u32, seq: u64) -> FrameHeader {
    FrameHeader { version: 1, frame_type: t, flags, reserved: 0, stream_id: stream, payload_len: len, seq }
}

fn req(caps: &str) -> HelloRequest {
    HelloRequest { v: vec![1, 0], client: "vectors/1".into(), caps_want: caps.into(), limits: Limits::default() }
}

#[test]
fn a1_hello_golden_bytes() {
    let bytes = write(hdr(types::HELLO, 0, 0, 2, 1), b"{}").unwrap();
    assert_eq!(bytes, hex("5054010100000000000000000200000001000000000000007B7D"));
}

#[test]
fn a2_data_subheader_u64() {
    let h = DataHeader { offset: 0x1_0000_0000, block_index: 7 };
    let enc = encode_data(&h, &[1, 2, 3]);
    assert_eq!(enc.len(), 19);
    assert_eq!(u64::from_le_bytes(enc[0..8].try_into().unwrap()), 0x1_0000_0000);
    let (dec, data) = decode_data(&enc).unwrap();
    assert_eq!(dec, h);
    assert_eq!(data, vec![1, 2, 3]);
    assert!(decode_data(&[0u8; 15]).is_err());
}

#[test]
fn a3_error_json_roundtrip() {
    let err = ErrorPayload { code: status::PRECONDITION, message: "目标已变".into(), action_id: Some(42) };
    let back: ErrorPayload = serde_json::from_slice(&serde_json::to_vec(&err).unwrap()).unwrap();
    assert_eq!(back, err);
    let no_action = serde_json::to_string(&ErrorPayload { code: 1, message: "x".into(), action_id: None }).unwrap();
    assert!(!no_action.contains("action_id"));
}

#[test]
fn a4_little_endian_fields() {
    let bytes = write(hdr(types::PING, flags::NEEDS_ACK, 0x1234, 0, 0xAABB), &[]).unwrap();
    assert_eq!(&bytes[0..2], &[0x50, 0x54]);
    assert_eq!(&bytes[4..6], &[0x04, 0x00]);
    assert_eq!(&bytes[8..10], &[0x34, 0x12]);
    assert_eq!(&bytes[16..18], &[0xBB, 0xAA]);
    let (h, _) = read_frame(&mut bytes.as_slice(), DEFAULT_MAX_FRAME).unwrap();
    assert_eq!(h.stream_id, 0x1234);
    assert_eq!(h.seq, 0xAABB);
    assert_eq!(h.flags, flags::NEEDS_ACK);
}

#[test]
fn a5_unknown_type_ignorable() {
    let unknown = 0x42;
    assert!(require_known_or_ignorable(&hdr(unknown, flags::IGNORABLE, 0, 0, 1)).is_ok());
    assert!(require_known_or_ignorable(&hdr(unknown, 0, 0, 0, 1)).is_err());
}

#[test]
fn a6_max_frame_enforced() {
    let big = vec![0u8; (DEFAULT_MAX_FRAME + 1) as usize];
    assert!(write(hdr(types::DATA, 0, 0, DEFAULT_MAX_FRAME + 1, 1), &big).is_err());
    let mut forged = write(hdr(types::DATA, 0, 0, 0, 1), &[]).unwrap();
    forged[12..16].copy_from_slice(&(DEFAULT_MAX_FRAME + 1).to_le_bytes());
    assert!(read_frame(&mut forged.as_slice(), DEFAULT_MAX_FRAME).is_err());
}

#[test]
fn a7_seq_preserved() {
    let bytes = write(hdr(types::PONG, 0, 3, 0, 0xDEAD_BEEF_CAFE), &[]).unwrap();
    let (h, _) = read_frame(&mut bytes.as_slice(), DEFAULT_MAX_FRAME).unwrap();
    assert_eq!(h.seq, 0xDEAD_BEEF_CAFE);
    assert_eq!(h.stream_id, 3);
}

#[test]
fn a8_truncated_is_protocol() {
    let head = [0u8; 10];
    assert!(read_frame(&mut head.as_slice(), DEFAULT_MAX_FRAME).is_err());
    let full = write(hdr(types::DATA, 0, 0, 2, 1), &[1, 2]).unwrap();
    let mut trunc = &full[..full.len() - 1];
    assert!(read_frame(&mut trunc, DEFAULT_MAX_FRAME).is_err());
}

#[test]
fn b1_caps_intersection() {
    let ack = accept(&req("0x3FFFF"), 0x1FFFF, Semantic::unix_default(), &Limits::default(), "s").unwrap();
    assert_eq!(parse_caps(&ack.caps).unwrap(), 0x1FFFF);
}

#[test]
fn b2_unknown_bits_masked() {
    let want = format!("0x{:X}", (1u64 << 40) | 1);
    let ack = accept(&req(&want), 1, Semantic::unix_default(), &Limits::default(), "s").unwrap();
    assert_eq!(parse_caps(&ack.caps).unwrap(), 1);
}

#[test]
fn b3_major_mismatch_rejected() {
    let mut r = req("0x1");
    r.v = vec![2, 0];
    assert!(accept(&r, 0, Semantic::unix_default(), &Limits::default(), "s").is_err());
}

#[test]
fn b4_minor_forward_compat() {
    let mut r = req("0x1");
    r.v = vec![1, 5];
    let ack = accept(&r, 0, Semantic::unix_default(), &Limits::default(), "s").unwrap();
    assert_eq!(ack.v, vec![1, 5]);
}

#[test]
fn b5_l0_disabled_list() {
    let disabled = session::tier::l0_disabled();
    let has = |c: u64| disabled.iter().any(|(k, _)| *k == c);
    assert!(has(caps::BYTE_RESUME));
    assert!(has(caps::CDC));
    assert!(has(caps::CHANGE_EVENTS));
    assert_eq!(session::tier::L0_CAPS & caps::BATCH_WRITE, 0);
}

#[test]
fn b6_semantic_preserved() {
    let ack = accept(&req("0x1"), 0, Semantic::unix_default(), &Limits::default(), "s").unwrap();
    assert_eq!(ack.semantic.collision_policy, "error");
    assert!(ack.semantic.case_sensitive);
    assert_eq!(ack.temp_namespace, ".erf-part-");
}

#[test]
fn b7_limits_min() {
    let mut r = req("0x1");
    r.limits = Limits { max_frame: 1_048_576, max_streams: 16, max_batch_files: 512, max_batch_bytes: 16_777_216, block_size: 262_144, max_inflight_bytes: 33_554_432 };
    let ack = accept(&r, 0, Semantic::unix_default(), &Limits::default(), "s").unwrap();
    assert_eq!(ack.limits.max_frame, 262_144);
    assert_eq!(ack.limits.max_streams, 8);
    assert_eq!(ack.limits.block_size, 131_072);
    // 在途上限取双方较小：客户端要 32 MiB，服务端默认 16 MiB → 16 MiB
    assert_eq!(ack.limits.max_inflight_bytes, 16_777_216);
}

#[test]
fn b8_inflight_min_client_lower() {
    let mut r = req("0x1");
    r.limits.max_inflight_bytes = 262_144; // 客户端只要 256 KiB
    let ack = accept(&r, 0, Semantic::unix_default(), &Limits::default(), "s").unwrap();
    assert_eq!(ack.limits.max_inflight_bytes, 262_144);
}

#[test]
fn b9_inflight_default_when_absent() {
    // 老客户端不带 max_inflight_bytes 字段 → serde 默认 16 MiB，协商不报错（加性兼容）
    let json = r#"{"v":[1,0],"client":"old/1","caps_want":"0x1","limits":{"max_frame":262144,"max_streams":8,"max_batch_files":256,"max_batch_bytes":8388608,"block_size":131072}}"#;
    let r: HelloRequest = serde_json::from_str(json).unwrap();
    assert_eq!(r.limits.max_inflight_bytes, 16_777_216);
    let ack = accept(&r, 0, Semantic::unix_default(), &Limits::default(), "s").unwrap();
    assert_eq!(ack.limits.max_inflight_bytes, 16_777_216);
}

#[test]
fn a9_window_update_frame_roundtrip() {
    let w = WindowUpdate { stream_id: 2, credit_bytes: 1_048_576 };
    let payload = serde_json::to_vec(&w).unwrap();
    let bytes = write(hdr(types::WINDOW_UPDATE, flags::NEEDS_ACK, 2, payload.len() as u32, 9), &payload).unwrap();
    let (h, back) = read_frame(&mut bytes.as_slice(), DEFAULT_MAX_FRAME).unwrap();
    assert_eq!(h.frame_type, types::WINDOW_UPDATE);
    assert_eq!(h.stream_id, 2);
    let decoded: WindowUpdate = serde_json::from_slice(&back).unwrap();
    assert_eq!(decoded, w);
}

#[test]
fn a10_ping_pong_rtt_echo() {
    let ping = PingPong { timestamp_ns: 5_000_000 };
    let payload = serde_json::to_vec(&ping).unwrap();
    let bytes = write(hdr(types::PING, flags::NEEDS_ACK, 0, payload.len() as u32, 1), &payload).unwrap();
    let (h, back) = read_frame(&mut bytes.as_slice(), DEFAULT_MAX_FRAME).unwrap();
    assert_eq!(h.frame_type, types::PING);
    let decoded: PingPong = serde_json::from_slice(&back).unwrap();
    // PONG 原样回声时间戳；RTT 由接收方本地时钟差算出（这里模拟 41 ms）
    let pong = PingPong { timestamp_ns: decoded.timestamp_ns };
    let recv_ns = 5_000_000 + 41_000_000;
    assert_eq!(recv_ns - pong.timestamp_ns, 41_000_000);
}