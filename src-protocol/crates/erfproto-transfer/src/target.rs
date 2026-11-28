//! 传输目标抽象（草案 §15：上传/下载/同步共用一个引擎，引擎只执行动作帧）。
//! 所有方法默认回 UNSUPPORTED——「不静默假装支持」是硬纪律：
//! 实现方只覆盖自己真能做的动作，没覆盖的自动落到明确降级码，而不是假装成功。
use erfproto_wire::action::*;
use erfproto_wire::frame::{status, DataHeader};

/// DATA 帧的应答：None＝正常收块无需应答（流式，不逐块往返）；Some＝要回给客户端的结果/错误。
pub type DataReply = Option<ResultPayload>;

pub fn unsupported(action_id: u64, what: &str) -> ResultPayload {
    ResultPayload::err(action_id, status::UNSUPPORTED, format!("{what} 未实现（能力不足，走降级路径）"))
}

pub trait Target {
    fn session_id(&self) -> String;

    fn mkdir(&mut self, r: &MkdirReq) -> ResultPayload {
        unsupported(r.action_id, "MKDIR")
    }
    fn write_open(&mut self, r: &WriteOpenReq) -> ResultPayload {
        unsupported(r.action_id, "WRITE_OPEN")
    }
    fn data(&mut self, action_id: u64, h: &DataHeader, bytes: &[u8]) -> DataReply {
        let _ = (h, bytes);
        Some(unsupported(action_id, "DATA"))
    }
    fn write_close(&mut self, r: &WriteCloseReq) -> ResultPayload {
        unsupported(r.action_id, "WRITE_CLOSE")
    }
    fn rename(&mut self, r: &RenameReq) -> ResultPayload {
        unsupported(r.action_id, "RENAME")
    }
    fn set_attr(&mut self, r: &SetAttrReq) -> ResultPayload {
        unsupported(r.action_id, "SET_ATTR")
    }
    fn delete(&mut self, r: &DeleteReq) -> ResultPayload {
        unsupported(r.action_id, "DELETE")
    }
    fn verify(&mut self, r: &VerifyReq) -> ResultPayload {
        unsupported(r.action_id, "VERIFY")
    }
    fn stat_batch(&mut self, r: &StatBatchReq) -> ResultPayload {
        unsupported(r.action_id, "STAT_BATCH")
    }
    /// blob＝burst 内 DATA 帧拼起来的纯字节（草案 §7.1），按清单 payload_offset 切分。
    fn batch_write(&mut self, r: &BatchWriteReq, blob: &[u8]) -> ResultPayload {
        let _ = blob;
        unsupported(r.action_id, "BATCH_WRITE")
    }
    fn block_have(&mut self, r: &BlockHaveReq) -> ResultPayload {
        unsupported(r.action_id, "BLOCK_HAVE")
    }
    fn commit(&mut self, r: &CommitReq) -> ResultPayload {
        unsupported(r.action_id, "COMMIT")
    }
    fn reconnect(&mut self, r: &ReconnectReq) -> ResultPayload {
        let _ = r;
        unsupported(0, "RECONNECT")
    }
}