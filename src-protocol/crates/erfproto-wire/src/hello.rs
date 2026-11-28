//! HELLO / HELLO_ACK 控制帧载荷（JSON，草案 §5.1）。字段名即 JSON 键（snake_case）。
use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct Limits {
    pub max_frame: u32,
    pub max_streams: u32,
    pub max_batch_files: u32,
    pub max_batch_bytes: u32,
    pub block_size: u32,
    /// 在途（已发未确认）DATA 字节上限——信用窗口的天花板（草案 §3）。
    /// 实际发送预算由 BDP 自适应在 [64 KiB, 64 MiB] 内取值，再夹到此协商上限。
    /// 取双方较小：服务端按自身内存/落盘能力设限，客户端不得超发。
    #[serde(default = "default_max_inflight")]
    pub max_inflight_bytes: u32,
}

fn default_max_inflight() -> u32 {
    16_777_216
}

impl Default for Limits {
    fn default() -> Self {
        Self { max_frame: 262_144, max_streams: 8, max_batch_files: 256, max_batch_bytes: 8_388_608, block_size: 131_072, max_inflight_bytes: default_max_inflight() }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct NameConstraints {
    pub max_bytes: u32,
    pub forbidden: Vec<String>,
    pub reserved_names: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct Semantic {
    pub backend: String,
    pub case_sensitive: bool,
    pub permission_model: String,
    pub mtime_precision_ns: u32,
    pub uid_mapping: String,
    pub name_constraints: NameConstraints,
    pub collision_policy: String,
}

impl Semantic {
    pub fn unix_default() -> Self {
        Self {
            backend: "unix".into(),
            case_sensitive: true,
            permission_model: "posix".into(),
            mtime_precision_ns: 1,
            uid_mapping: "numeric".into(),
            name_constraints: NameConstraints {
                max_bytes: 255,
                forbidden: vec!["\0".into(), "/".into()],
                reserved_names: vec![],
            },
            collision_policy: "error".into(),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct HelloRequest {
    pub v: Vec<u32>,
    pub client: String,
    pub caps_want: String,
    pub limits: Limits,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct HelloAck {
    pub v: Vec<u32>,
    pub server: String,
    pub caps: String,
    pub semantic: Semantic,
    pub limits: Limits,
    pub session_id: String,
    pub temp_namespace: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct ErrorPayload {
    pub code: u16,
    pub message: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub action_id: Option<u64>,
}