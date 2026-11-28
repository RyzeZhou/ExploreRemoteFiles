//! 24 字节定长帧头（小端）+ 载荷（草案 §4）。截断/非法即 PROTOCOL，绝不交出半个动作。
use std::io::{self, Read, Write};

pub const MAGIC: u16 = 0x5450; // "TP"，中性
pub const VERSION: u8 = 1;
pub const HEADER_SIZE: usize = 24;
pub const DEFAULT_MAX_FRAME: u32 = 262_144; // 256 KiB，HELLO limits 可协商

/// 帧类型码（草案 §4.2）。0x40–0xEF 保留；0xF0–0xFF 实验。
pub mod types {
    pub const HELLO: u8 = 0x01;
    pub const HELLO_ACK: u8 = 0x02;
    pub const GOODBYE: u8 = 0x03;
    pub const PING: u8 = 0x04;
    pub const PONG: u8 = 0x05;
    pub const ERROR: u8 = 0x06;
    pub const RESULT: u8 = 0x07;
    pub const RECONNECT: u8 = 0x10;
    pub const RECONNECT_ACK: u8 = 0x11;
    pub const COMMIT: u8 = 0x12;
    pub const COMMIT_ACK: u8 = 0x13;
    pub const MKDIR: u8 = 0x20;
    pub const WRITE_OPEN: u8 = 0x21;
    pub const DATA: u8 = 0x22;
    pub const WRITE_CLOSE: u8 = 0x23;
    pub const READ_OPEN: u8 = 0x24;
    pub const READ_CLOSE: u8 = 0x25;
    pub const RENAME: u8 = 0x26;
    pub const SET_ATTR: u8 = 0x27;
    pub const DELETE: u8 = 0x28;
    pub const VERIFY: u8 = 0x29;
    pub const STAT_BATCH: u8 = 0x2A;
    pub const BATCH_WRITE: u8 = 0x2B;
    pub const BLOCK_HAVE: u8 = 0x2C;
    pub const SPACE: u8 = 0x2D;
    pub const LIST_TREE: u8 = 0x2E;
    pub const TREE_CHUNK: u8 = 0x2F;
    pub const PAUSE: u8 = 0x30;
    pub const FLOW_RESUME: u8 = 0x31;
    pub const THROTTLE: u8 = 0x32;
    pub const WINDOW_UPDATE: u8 = 0x33;
    pub const STATS: u8 = 0x34;
    pub const SWEEP: u8 = 0x35;
    pub const BATCH_READ: u8 = 0x36;
    pub const FILE_META: u8 = 0x37;
    pub const FILE_ITEM: u8 = 0x38;

    pub fn is_known(t: u8) -> bool {
        matches!(
            t,
            HELLO | HELLO_ACK | GOODBYE | PING | PONG | ERROR | RESULT
                | RECONNECT | RECONNECT_ACK | COMMIT | COMMIT_ACK
                | MKDIR | WRITE_OPEN | DATA | WRITE_CLOSE | READ_OPEN | READ_CLOSE
                | RENAME | SET_ATTR | DELETE | VERIFY | STAT_BATCH | BATCH_WRITE
                | BLOCK_HAVE | SPACE | LIST_TREE | TREE_CHUNK | PAUSE | FLOW_RESUME | THROTTLE | WINDOW_UPDATE
                | STATS | SWEEP | BATCH_READ | FILE_META | FILE_ITEM
        )
    }
}

/// 状态码（草案 §4.3）。0x0017–0x7FFF 保留；0x8000+ 厂商自定义。
pub mod status {
    pub const OK: u16 = 0x0000;
    pub const NOT_FOUND: u16 = 0x0001;
    pub const PERMISSION: u16 = 0x0002;
    pub const EXISTS: u16 = 0x0003;
    pub const IS_DIR: u16 = 0x0004;
    pub const NOT_DIR: u16 = 0x0005;
    pub const NOT_EMPTY: u16 = 0x0006;
    pub const NAME_TOO_LONG: u16 = 0x0007;
    pub const CASE_COLLISION: u16 = 0x0008;
    pub const NO_SPACE: u16 = 0x0009;
    pub const NO_INODE: u16 = 0x000A;
    pub const QUOTA: u16 = 0x000B;
    pub const RETRY_LATER: u16 = 0x000C;
    pub const UNSUPPORTED: u16 = 0x000D;
    pub const PARTIAL: u16 = 0x000E;
    pub const CANCELLED: u16 = 0x000F;
    pub const IO_ERROR: u16 = 0x0010;
    pub const PROTOCOL: u16 = 0x0011;
    pub const AUTH: u16 = 0x0012;
    pub const SESSION_EXPIRED: u16 = 0x0013;
    pub const CHECKSUM: u16 = 0x0014;
    pub const PRECONDITION: u16 = 0x0015;
    pub const BUSY: u16 = 0x0016;
}

/// 能力位 u64（草案 §5.2）。bit 18–63 保留；未知位一律掩掉忽略。
pub mod caps {
    pub const BATCH_STAT: u64 = 1 << 0;
    pub const BATCH_WRITE: u64 = 1 << 1;
    pub const ATOMIC_RENAME: u64 = 1 << 2;
    pub const SET_MTIME: u64 = 1 << 3;
    pub const SYMLINK: u64 = 1 << 4;
    pub const HARDLINK: u64 = 1 << 5;
    pub const SERVER_COPY: u64 = 1 << 6;
    pub const BLOCK_HASH: u64 = 1 << 7;
    pub const CDC: u64 = 1 << 8;
    pub const BYTE_RESUME: u64 = 1 << 9;
    pub const CHANGE_EVENTS: u64 = 1 << 10;
    pub const SPACE_QUERY: u64 = 1 << 11;
    pub const MULTI_STREAM: u64 = 1 << 12;
    pub const PAUSE: u64 = 1 << 13;
    pub const THROTTLE: u64 = 1 << 14;
    pub const POSIX_PERM: u64 = 1 << 15;
    pub const MTIME_NS: u64 = 1 << 16;
    pub const TRASH: u64 = 1 << 17;
    pub const LIST_TREE: u64 = 1 << 18;
    pub const BATCH_READ: u64 = 1 << 19;
}

pub mod flags {
    pub const IGNORABLE: u16 = 1; // 未知类型可跳过
    pub const COMPRESSED: u16 = 2; // M0 保留，必须 0
    pub const NEEDS_ACK: u16 = 4; // 控制帧
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct FrameHeader {
    pub version: u8,
    pub frame_type: u8,
    pub flags: u16,
    pub reserved: u16,
    pub stream_id: u32,
    pub payload_len: u32,
    pub seq: u64,
}

#[derive(Debug)]
pub struct ProtocolError {
    pub code: u16,
    pub message: String,
}

impl ProtocolError {
    pub fn new(code: u16, message: impl Into<String>) -> Self {
        Self { code, message: message.into() }
    }
}

impl std::fmt::Display for ProtocolError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "[0x{:04X}] {}", self.code, self.message)
    }
}

impl std::error::Error for ProtocolError {}

pub type Result<T> = std::result::Result<T, ProtocolError>;

pub fn io_to_proto(e: io::Error) -> ProtocolError {
    if e.kind() == io::ErrorKind::UnexpectedEof {
        ProtocolError::new(status::PROTOCOL, "帧截断")
    } else {
        ProtocolError::new(status::IO_ERROR, e.to_string())
    }
}

pub fn write_frame<W: Write>(w: &mut W, h: &FrameHeader, payload: &[u8]) -> Result<()> {
    if payload.len() as u64 != h.payload_len as u64 {
        return Err(ProtocolError::new(status::PROTOCOL, "payload_len 与实际载荷不符"));
    }
    if h.payload_len > DEFAULT_MAX_FRAME {
        return Err(ProtocolError::new(status::PROTOCOL, "超 max_frame"));
    }
    if h.reserved != 0 || h.flags & flags::COMPRESSED != 0 {
        return Err(ProtocolError::new(status::PROTOCOL, "M0 保留位必须 0"));
    }
    let mut buf = [0u8; HEADER_SIZE];
    buf[0..2].copy_from_slice(&MAGIC.to_le_bytes());
    buf[2] = h.version;
    buf[3] = h.frame_type;
    buf[4..6].copy_from_slice(&h.flags.to_le_bytes());
    buf[6..8].copy_from_slice(&h.reserved.to_le_bytes());
    buf[8..12].copy_from_slice(&h.stream_id.to_le_bytes());
    buf[12..16].copy_from_slice(&h.payload_len.to_le_bytes());
    buf[16..24].copy_from_slice(&h.seq.to_le_bytes());
    w.write_all(&buf).map_err(io_to_proto)?;
    w.write_all(payload).map_err(io_to_proto)?;
    w.flush().map_err(io_to_proto)?;
    Ok(())
}

pub fn read_frame<R: Read>(r: &mut R, max_frame: u32) -> Result<(FrameHeader, Vec<u8>)> {
    let mut buf = [0u8; HEADER_SIZE];
    r.read_exact(&mut buf).map_err(io_to_proto)?;
    if u16::from_le_bytes([buf[0], buf[1]]) != MAGIC {
        return Err(ProtocolError::new(status::PROTOCOL, "magic 不符"));
    }
    let version = buf[2];
    if version != VERSION {
        return Err(ProtocolError::new(status::PROTOCOL, format!("version {version} 不支持")));
    }
    let flags = u16::from_le_bytes([buf[4], buf[5]]);
    let reserved = u16::from_le_bytes([buf[6], buf[7]]);
    let stream_id = u32::from_le_bytes([buf[8], buf[9], buf[10], buf[11]]);
    let len = u32::from_le_bytes([buf[12], buf[13], buf[14], buf[15]]);
    let seq = u64::from_le_bytes([buf[16], buf[17], buf[18], buf[19], buf[20], buf[21], buf[22], buf[23]]);
    if reserved != 0 || flags & flags::COMPRESSED != 0 {
        return Err(ProtocolError::new(status::PROTOCOL, "保留位非 0"));
    }
    if len > max_frame {
        return Err(ProtocolError::new(status::PROTOCOL, "超 max_frame"));
    }
    let mut payload = vec![0u8; len as usize];
    r.read_exact(&mut payload).map_err(io_to_proto)?;
    Ok((
        FrameHeader { version, frame_type: buf[3], flags, reserved, stream_id, payload_len: len, seq },
        payload,
    ))
}

/// 未知类型处置（草案 §4.2）：IGNORABLE 跳过，否则 PROTOCOL。
pub fn require_known_or_ignorable(h: &FrameHeader) -> Result<()> {
    if !types::is_known(h.frame_type) && h.flags & flags::IGNORABLE == 0 {
        return Err(ProtocolError::new(
            status::PROTOCOL,
            format!("未知帧类型 0x{:02X} 且非 IGNORABLE", h.frame_type),
        ));
    }
    Ok(())
}

/// DATA 帧载荷子头（草案 §4.4）：offset u64 + block_index u32 + reserved u32，共 16 字节。
pub const DATA_SUBHEADER: usize = 16;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct DataHeader {
    pub offset: u64,
    pub block_index: u32,
}

pub fn encode_data(h: &DataHeader, data: &[u8]) -> Vec<u8> {
    let mut buf = vec![0u8; DATA_SUBHEADER + data.len()];
    buf[0..8].copy_from_slice(&h.offset.to_le_bytes());
    buf[8..12].copy_from_slice(&h.block_index.to_le_bytes());
    buf[DATA_SUBHEADER..].copy_from_slice(data);
    buf
}

pub fn decode_data(payload: &[u8]) -> Result<(DataHeader, Vec<u8>)> {
    if payload.len() < DATA_SUBHEADER {
        return Err(ProtocolError::new(status::PROTOCOL, "DATA 子头不足 16 字节"));
    }
    let offset = u64::from_le_bytes(payload[0..8].try_into().unwrap());
    let block_index = u32::from_le_bytes(payload[8..12].try_into().unwrap());
    Ok((DataHeader { offset, block_index }, payload[DATA_SUBHEADER..].to_vec()))
}