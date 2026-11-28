//! TCP 远端目标（客户端侧）：把 Target 动作映射成 ERF-Proto 帧，经 TCP 发给 agent。
//! 复用 wire 的帧编解码与 action 载荷定义，绝不另写一套 JSON 结构（与 agent 同源）。
//! 本卡是 happy-path 客户端种子：DATA 流式发出（不逐块等应答），WRITE_CLOSE 收整文件校验结果。
//! SSH direct-tcpip 承载（D2）由上层 transport 负责——这里只认一条字节流。
use std::io::{BufReader, Write};
use std::net::TcpStream;

use erfproto_wire::action::*;
use erfproto_wire::frame::{status, types, DataHeader, FrameHeader, ProtocolError, VERSION};
use erfproto_wire::hello::{HelloAck, HelloRequest, Limits};
use erfproto_wire::session::format_caps;
use erfproto_wire::{encode_data, read_frame, write_frame};

use crate::target::{DataReply, Target};

/// 读应答用的宽上限（STAT_BATCH 大清单可能超 DEFAULT_MAX_FRAME）；发送仍受 max_frame 约束。
const READ_LIMIT: u32 = 64 * 1024 * 1024;
/// 动作流统一用 stream_id=1：引擎逐文件 write_open→data→write_close 顺序执行，
/// agent 按 stream_id 归属 DATA，单流即可（多流并行是后续优化）。
const STREAM: u32 = 1;

pub struct TcpTarget {
    r: BufReader<TcpStream>,
    w: TcpStream,
    session_id: String,
    seq: u64,
}

fn to_payload_err(action_id: u64, e: ProtocolError) -> ResultPayload {
    ResultPayload::err(action_id, e.code, e.message)
}

impl TcpTarget {
    /// 连接 + HELLO 握手，返回（目标，协商结果）。 caps 全要，服务端取交集。
    pub fn connect(addr: &str, client_name: &str) -> std::io::Result<(Self, HelloAck)> {
        let stream = TcpStream::connect(addr)?;
        stream.set_nodelay(true).ok();
        let mut r = BufReader::new(stream.try_clone()?);
        let mut w = stream;
        let req = HelloRequest {
            v: vec![1, 0],
            client: client_name.into(),
            caps_want: format_caps(0x3FFFF),
            limits: Limits::default(),
        };
        let payload = serde_json::to_vec(&req).unwrap();
        let h = FrameHeader { version: VERSION, frame_type: types::HELLO, flags: 0, reserved: 0, stream_id: 0, payload_len: payload.len() as u32, seq: 1 };
        write_frame(&mut w, &h, &payload).map_err(|e| std::io::Error::new(std::io::ErrorKind::Other, e.to_string()))?;
        let (ah, ap) = read_frame(&mut r, READ_LIMIT).map_err(|e| std::io::Error::new(std::io::ErrorKind::Other, e.to_string()))?;
        if ah.frame_type != types::HELLO_ACK {
            return Err(std::io::Error::new(std::io::ErrorKind::Other, format!("握手未回 HELLO_ACK，得 0x{:02X}", ah.frame_type)));
        }
        let ack: HelloAck = serde_json::from_slice(&ap).map_err(|e| std::io::Error::new(std::io::ErrorKind::Other, e.to_string()))?;
        let session_id = ack.session_id.clone();
        Ok((Self { r, w, session_id, seq: 2 }, ack))
    }

    fn send_frame(&mut self, t: u8, payload: &[u8]) -> Result<(), ProtocolError> {
        let h = FrameHeader { version: VERSION, frame_type: t, flags: 0, reserved: 0, stream_id: STREAM, payload_len: payload.len() as u32, seq: self.seq };
        self.seq += 1;
        write_frame(&mut self.w, &h, payload)
    }

    fn read_result(&mut self, action_id: u64) -> ResultPayload {
        match read_frame(&mut self.r, READ_LIMIT) {
            Ok((h, p)) => {
                if h.frame_type == types::ERROR {
                    match serde_json::from_slice::<erfproto_wire::hello::ErrorPayload>(&p) {
                        Ok(e) => ResultPayload::err(action_id, e.code, e.message),
                        Err(e) => ResultPayload::err(action_id, status::PROTOCOL, format!("ERROR 载荷非法: {e}")),
                    }
                } else if h.frame_type == types::RESULT {
                    serde_json::from_slice(&p).unwrap_or_else(|e| ResultPayload::err(action_id, status::PROTOCOL, format!("RESULT 载荷非法: {e}")))
                } else {
                    ResultPayload::err(action_id, status::PROTOCOL, format!("期望 RESULT，得 0x{:02X}", h.frame_type))
                }
            }
            Err(e) => to_payload_err(action_id, e),
        }
    }

    /// 发一个动作帧并收 RESULT。
    fn call(&mut self, t: u8, action_id: u64, payload: &[u8]) -> ResultPayload {
        if let Err(e) = self.send_frame(t, payload) {
            return to_payload_err(action_id, e);
        }
        self.read_result(action_id)
    }

    pub fn goodbye(&mut self) {
        let _ = self.send_frame(types::GOODBYE, b"");
        let _ = self.w.flush();
    }
}

impl Target for TcpTarget {
    fn session_id(&self) -> String {
        self.session_id.clone()
    }

    fn mkdir(&mut self, r: &MkdirReq) -> ResultPayload {
        self.call(types::MKDIR, r.action_id, &serde_json::to_vec(r).unwrap())
    }

    fn write_open(&mut self, r: &WriteOpenReq) -> ResultPayload {
        self.call(types::WRITE_OPEN, r.action_id, &serde_json::to_vec(r).unwrap())
    }

    fn data(&mut self, action_id: u64, h: &DataHeader, bytes: &[u8]) -> DataReply {
        // 流式：发出 DATA（带 16 字节子头），不逐块等应答；错误在 WRITE_CLOSE 体现。
        let payload = encode_data(h, bytes);
        match self.send_frame(types::DATA, &payload) {
            Ok(()) => None,
            Err(e) => Some(to_payload_err(action_id, e)),
        }
    }

    fn write_close(&mut self, r: &WriteCloseReq) -> ResultPayload {
        self.call(types::WRITE_CLOSE, r.action_id, &serde_json::to_vec(r).unwrap())
    }

    fn rename(&mut self, r: &RenameReq) -> ResultPayload {
        self.call(types::RENAME, r.action_id, &serde_json::to_vec(r).unwrap())
    }

    fn set_attr(&mut self, r: &SetAttrReq) -> ResultPayload {
        self.call(types::SET_ATTR, r.action_id, &serde_json::to_vec(r).unwrap())
    }

    fn delete(&mut self, r: &DeleteReq) -> ResultPayload {
        self.call(types::DELETE, r.action_id, &serde_json::to_vec(r).unwrap())
    }

    fn verify(&mut self, r: &VerifyReq) -> ResultPayload {
        self.call(types::VERIFY, r.action_id, &serde_json::to_vec(r).unwrap())
    }

    fn stat_batch(&mut self, r: &StatBatchReq) -> ResultPayload {
        self.call(types::STAT_BATCH, r.action_id, &serde_json::to_vec(r).unwrap())
    }

    fn batch_write(&mut self, r: &BatchWriteReq, blob: &[u8]) -> ResultPayload {
        // 头帧 + 纯字节 burst（DATA 帧不带子头），整批一个 RESULT。
        if let Err(e) = self.send_frame(types::BATCH_WRITE, &serde_json::to_vec(r).unwrap()) {
            return to_payload_err(r.action_id, e);
        }
        // 每帧载荷 ≤ max_frame（256 KiB），留余量用 200 KiB 切块。
        const CHUNK: usize = 200 * 1024;
        for chunk in blob.chunks(CHUNK) {
            if let Err(e) = self.send_frame(types::DATA, chunk) {
                return to_payload_err(r.action_id, e);
            }
        }
        self.read_result(r.action_id)
    }

    /// RECONNECT（草案 §6.3）：新连接 HELLO 后带旧 session_id 挂回原会话账本。
    /// agent 回的 actions 是账本实况（已收块位图 + 临时文件当前长度），客户端据此只补缺块。
    /// 必须把本地 session_id 换成挂回的旧 id：后续 WRITE_OPEN/WRITE_CLOSE 要沿用同一 session
    /// 才能命中旧账本动作，否则续传对账落空、临时名锚点也对不上（2026-11-28 补）。
    fn reconnect(&mut self, r: &ReconnectReq) -> ResultPayload {
        // agent 的 do_reconnect 回 action_id=0（不是请求字段），这里传 0 与之一致。
        let out = self.call(types::RECONNECT, 0, &serde_json::to_vec(r).unwrap());
        if out.code == status::OK {
            if let Some(sid) = &out.session_id {
                self.session_id = sid.clone();
            }
        }
        out
    }

    fn commit(&mut self, r: &CommitReq) -> ResultPayload {
        self.call(types::COMMIT, r.action_id, &serde_json::to_vec(r).unwrap())
    }
}