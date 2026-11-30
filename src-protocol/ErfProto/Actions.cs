// 动作帧载荷（草案 §4.2 / §6 / §7），镜像 Rust erfproto-wire::action。
// 键名即 JSON 字段（snake_case），与 agent 同源；这里是客户端侧请求/应答定义。
using System.Text.Json.Serialization;

namespace ErfProto;

public sealed record Precondition(
    [property: JsonPropertyName("mtime_ns")] ulong? MtimeNs,
    [property: JsonPropertyName("size")] ulong? Size,
    [property: JsonPropertyName("expect_absent")] bool ExpectAbsent = false);

public sealed record WriteFlags(
    [property: JsonPropertyName("overwrite")] bool Overwrite = false,
    [property: JsonPropertyName("staged")] bool Staged = false);

public sealed record MkdirReq(
    [property: JsonPropertyName("action_id")] ulong ActionId,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("mode")] uint Mode);

public sealed record WriteOpenReq(
    [property: JsonPropertyName("action_id")] ulong ActionId,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("size")] ulong? Size,
    [property: JsonPropertyName("mode")] uint Mode,
    [property: JsonPropertyName("mtime_ns")] ulong MtimeNs,
    [property: JsonPropertyName("flags")] WriteFlags Flags,
    [property: JsonPropertyName("precondition")] Precondition? Precondition = null);

public sealed record WriteCloseReq(
    [property: JsonPropertyName("action_id")] ulong ActionId,
    [property: JsonPropertyName("expected_hash")] string ExpectedHash,
    [property: JsonPropertyName("expected_size")] ulong ExpectedSize);

// FSY 对接补齐的四个动作帧请求载荷：字段与 erfproto-wire::action 同源（snake_case），
// 缺失字段走 Rust 侧 serde(default)，不擅自扩写语义。
public sealed record RenameReq(
    [property: JsonPropertyName("action_id")] ulong ActionId,
    [property: JsonPropertyName("from")] string From,
    [property: JsonPropertyName("to")] string To,
    [property: JsonPropertyName("overwrite")] bool Overwrite = false);

public sealed record SetAttrReq(
    [property: JsonPropertyName("action_id")] ulong ActionId,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("mtime_ns")] ulong? MtimeNs = null,
    [property: JsonPropertyName("mode")] uint? Mode = null,
    [property: JsonPropertyName("uid")] uint? Uid = null,
    [property: JsonPropertyName("gid")] uint? Gid = null);

public sealed record DeleteReq(
    [property: JsonPropertyName("action_id")] ulong ActionId,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("precondition")] Precondition? Precondition = null,
    // 逐目录删除门（§15.1）：客户端 attest 源侧扫描完整，false 会被服务端 fail-safe 拒绝。
    [property: JsonPropertyName("source_scan_complete")] bool SourceScanComplete = false);

public sealed record VerifyReq(
    [property: JsonPropertyName("action_id")] ulong ActionId,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("hash")] string Hash,
    [property: JsonPropertyName("size")] ulong Size);

/// <summary>READ_OPEN（下载）：从 Offset 起读;服务端推 DATA 帧＋结尾 RESULT{size,hash,complete}。</summary>
public sealed record ReadOpenReq(
    [property: JsonPropertyName("action_id")] ulong ActionId,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("offset")] ulong Offset = 0);

/// <summary>LIST_TREE（递归列表）：服务端推 TREE_CHUNK 帧（每帧一批 TreeEntry）＋结尾 RESULT{size=条目数,complete,issues}。
/// Path 相对 agent root;返回的 TreeEntry.Path 相对本次请求的 Path。MaxDepth=0 不限深。</summary>
public sealed record ListTreeReq(
    [property: JsonPropertyName("action_id")] ulong ActionId,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("max_depth")] uint MaxDepth = 0);

/// <summary>LIST_TREE 条目。Path 相对请求根;symlink 叶子化（IsDir=false、Size=0）。</summary>
public sealed record TreeEntry(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("is_dir")] bool IsDir,
    [property: JsonPropertyName("size")] ulong Size,
    [property: JsonPropertyName("mtime_ns")] ulong MtimeNs,
    [property: JsonPropertyName("mode")] uint Mode,
    [property: JsonPropertyName("is_symlink")] bool IsSymlink = false,
    [property: JsonPropertyName("symlink_dangling")] bool SymlinkDangling = false);

/// <summary>BATCH_READ（批量下载）：Path 相对 agent root（树根）;Files 相对 Path。
/// 服务端逐文件推 FILE_META(含 hash)＋DATA，跳过/失败推 FILE_ITEM，收尾 RESULT{size=成功数,complete,issues}。</summary>
public sealed record BatchReadReq(
    [property: JsonPropertyName("action_id")] ulong ActionId,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("files")] string[] Files);

/// <summary>FILE_META：一个待下载文件的元信息，随后是该文件的 DATA 帧（offset 相对文件起点）。
/// Path 相对 BATCH_READ 请求的 Path;Hash 为整文件 xxh3，收满 Size 后据此校验。</summary>
public sealed record FileMeta(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("size")] ulong Size,
    [property: JsonPropertyName("mtime_ns")] ulong MtimeNs,
    [property: JsonPropertyName("mode")] uint Mode,
    [property: JsonPropertyName("hash")] string Hash);

/// <summary>WINDOW_UPDATE（信用回填，草案 §3）：stream_id=0 表会话共享预算;credit_bytes 为增量信用。
/// 下载时客户端按消费回填，服务端据此滑动在途窗口（背压流水线）。</summary>
public sealed record WindowUpdate(
    [property: JsonPropertyName("stream_id")] uint StreamId,
    [property: JsonPropertyName("credit_bytes")] ulong CreditBytes);

/// <summary>PING/PONG 共用载荷：携带发送方时间戳(ns)，PONG 原样回声测 RTT。</summary>
public sealed record PingPong(
    [property: JsonPropertyName("timestamp_ns")] ulong TimestampNs);

public sealed record BatchFile(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("mode")] uint Mode,
    [property: JsonPropertyName("mtime_ns")] ulong MtimeNs,
    [property: JsonPropertyName("size")] ulong Size,
    [property: JsonPropertyName("payload_offset")] ulong PayloadOffset,
    [property: JsonPropertyName("hash")] string Hash,
    [property: JsonPropertyName("flags")] WriteFlags Flags,
    [property: JsonPropertyName("precondition")] Precondition? Precondition = null);

public sealed record BatchWriteReq(
    [property: JsonPropertyName("action_id")] ulong ActionId,
    [property: JsonPropertyName("files")] BatchFile[] Files,
    [property: JsonPropertyName("total_bytes")] ulong TotalBytes);

public sealed record StatBatchReq(
    [property: JsonPropertyName("action_id")] ulong ActionId,
    [property: JsonPropertyName("paths")] string[] Paths);

public sealed record StatEntry(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("exists")] bool Exists,
    [property: JsonPropertyName("is_dir")] bool IsDir,
    [property: JsonPropertyName("size")] ulong Size,
    [property: JsonPropertyName("mtime_ns")] ulong MtimeNs,
    [property: JsonPropertyName("mode")] uint Mode);

public sealed record ItemResult(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("action_id")] ulong ActionId,
    [property: JsonPropertyName("code")] ushort Code,
    [property: JsonPropertyName("message")] string? Message = null);

public sealed record ActionView(
    [property: JsonPropertyName("action_id")] ulong ActionId,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("temp_name")] string TempName,
    [property: JsonPropertyName("temp_len")] ulong TempLen,
    [property: JsonPropertyName("block_size")] uint BlockSize,
    [property: JsonPropertyName("received")] uint[] Received,
    [property: JsonPropertyName("block_hashes")] string[] BlockHashes,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("code")] ushort? Code = null);

/// <summary>RECONNECT（草案 §6.3）：带 resume token 摘要重连，服务端回整个会话账本实况。
/// session_id 沿用旧会话——跨会话幂等锚点是临时文件名 .erf-part-&lt;session8&gt;-&lt;action8&gt;，
/// 沿用同一 session_id 才能指向同一个临时文件（与 Rust erfproto-wire::action::ReconnectReq 同源）。</summary>
public sealed record ReconnectReq(
    [property: JsonPropertyName("session_id")] string SessionId,
    [property: JsonPropertyName("entries")] ReconnectEntry[] Entries);

public sealed record ReconnectEntry(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("action_id")] ulong ActionId,
    [property: JsonPropertyName("temp_name")] string? TempName = null);

public sealed record ResultPayload(
    [property: JsonPropertyName("action_id")] ulong ActionId,
    [property: JsonPropertyName("code")] ushort Code,
    [property: JsonPropertyName("message")] string? Message = null,
    [property: JsonPropertyName("temp_name")] string? TempName = null,
    [property: JsonPropertyName("hash")] string? Hash = null,
    [property: JsonPropertyName("size")] ulong? Size = null,
    [property: JsonPropertyName("items")] ItemResult[]? Items = null,
    [property: JsonPropertyName("entries")] StatEntry[]? Entries = null,
    [property: JsonPropertyName("complete")] bool? Complete = null,
    [property: JsonPropertyName("issues")] string[]? Issues = null,
    [property: JsonPropertyName("view")] ActionView? View = null,
    [property: JsonPropertyName("session_id")] string? SessionId = null,
    // RECONNECT 应答：账本里整个会话的动作实况（草案 §6.3，与 Rust ResultPayload.actions 对齐）。
    [property: JsonPropertyName("actions")] ActionView[]? Actions = null,
    // 账本未记但磁盘存在的孤儿临时名（供客户端决定认领 / SWEEP）。
    [property: JsonPropertyName("orphan_temps")] string[]? OrphanTemps = null)
{
    public bool IsOk => Code == (ushort)StatusCode.Ok;
}

public static class Hashing
{
    /// <summary>xxh3-64（与 Rust xxhash-rust 同源，默认 seed 0），十六进制 16 位小写。</summary>
    public static string Xxh3Hex(ReadOnlySpan<byte> data) =>
        System.IO.Hashing.XxHash3.HashToUInt64(data).ToString("x16");

    public static string Xxh3Hex(Stream s)
    {
        var h = new System.IO.Hashing.XxHash3();
        var buf = new byte[65536];
        int n;
        while ((n = s.Read(buf, 0, buf.Length)) > 0) h.Append(buf.AsSpan(0, n));
        return h.GetCurrentHashAsUInt64().ToString("x16");
    }
}