// ERF-Proto 线格式：24 字节定长帧头（小端）+ 载荷。
// 规范见 docs/ERF_PROTOCOL_M0_DRAFT.md §4。类型码/状态码/能力位中性命名，保留值见草案。
using System.Buffers.Binary;

namespace ErfProto;

public enum FrameType : byte
{
    Hello = 0x01, HelloAck = 0x02, Goodbye = 0x03,
    Ping = 0x04, Pong = 0x05, Error = 0x06, Result = 0x07,
    Reconnect = 0x10, ReconnectAck = 0x11, Commit = 0x12, CommitAck = 0x13,
    Mkdir = 0x20, WriteOpen = 0x21, Data = 0x22, WriteClose = 0x23,
    ReadOpen = 0x24, ReadClose = 0x25, Rename = 0x26, SetAttr = 0x27,
    Delete = 0x28, Verify = 0x29, StatBatch = 0x2A, BatchWrite = 0x2B,
    BlockHave = 0x2C, Space = 0x2D, ListTree = 0x2E, TreeChunk = 0x2F,
    Pause = 0x30, FlowResume = 0x31, Throttle = 0x32, WindowUpdate = 0x33,
    Stats = 0x34, Sweep = 0x35, BatchRead = 0x36, FileMeta = 0x37, FileItem = 0x38,
    // 0x40–0xEF 保留（未来分配）；0xF0–0xFF 实验（不进一致性向量）
}

public enum StatusCode : ushort
{
    Ok = 0x0000, NotFound = 0x0001, Permission = 0x0002, Exists = 0x0003,
    IsDir = 0x0004, NotDir = 0x0005, NotEmpty = 0x0006, NameTooLong = 0x0007,
    CaseCollision = 0x0008, NoSpace = 0x0009, NoInode = 0x000A, Quota = 0x000B,
    RetryLater = 0x000C, Unsupported = 0x000D, Partial = 0x000E, Cancelled = 0x000F,
    IoError = 0x0010, Protocol = 0x0011, Auth = 0x0012, SessionExpired = 0x0013,
    Checksum = 0x0014, Precondition = 0x0015, Busy = 0x0016,
    // 0x0017–0x7FFF 保留；0x8000+ 厂商自定义
}

[Flags]
public enum FrameFlags : ushort
{
    None = 0,
    Ignorable = 1,      // 未知类型可跳过
    Compressed = 2,     // M0 保留，必须 0
    NeedsAck = 4,       // 控制帧
}

[Flags]
public enum Capability : ulong
{
    BatchStat = 1UL << 0, BatchWrite = 1UL << 1, AtomicRename = 1UL << 2,
    SetMtime = 1UL << 3, Symlink = 1UL << 4, Hardlink = 1UL << 5,
    ServerCopy = 1UL << 6, BlockHash = 1UL << 7, Cdc = 1UL << 8,
    ByteResume = 1UL << 9, ChangeEvents = 1UL << 10, SpaceQuery = 1UL << 11,
    MultiStream = 1UL << 12, Pause = 1UL << 13, Throttle = 1UL << 14,
    PosixPerm = 1UL << 15, MtimeNs = 1UL << 16, Trash = 1UL << 17,
    ListTree = 1UL << 18, BatchRead = 1UL << 19,
    // bit 20–63 保留；未知位一律掩掉忽略
}

public sealed class ProtocolException : Exception
{
    public StatusCode Code { get; }
    public ProtocolException(StatusCode code, string message) : base(message) => Code = code;
}

public readonly record struct FrameHeader(
    byte Version, FrameType Type, FrameFlags Flags, ushort Reserved,
    uint StreamId, uint PayloadLen, ulong Seq)
{
    public const ushort Magic = 0x5450;   // "TP"，中性，不带项目代号
    public const int HeaderSize = 24;
}

public static class FrameCodec
{
    public const uint DefaultMaxFrame = 262144;   // 256 KiB，HELLO limits 可协商

    public static async Task WriteAsync(Stream s, FrameHeader h, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        if (payload.Length != h.PayloadLen)
            throw new ProtocolException(StatusCode.Protocol, "payload_len 与实际载荷不符");
        if (h.PayloadLen > DefaultMaxFrame)
            throw new ProtocolException(StatusCode.Protocol, "超 max_frame");
        if (h.Reserved != 0 || (h.Flags & FrameFlags.Compressed) != 0)
            throw new ProtocolException(StatusCode.Protocol, "M0 保留位必须 0");

        var buf = new byte[FrameHeader.HeaderSize];
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0), FrameHeader.Magic);
        buf[2] = h.Version;
        buf[3] = (byte)h.Type;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4), (ushort)h.Flags);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6), h.Reserved);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8), h.StreamId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12), h.PayloadLen);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(16), h.Seq);
        await s.WriteAsync(buf, ct);
        if (payload.Length > 0) await s.WriteAsync(payload, ct);
        await s.FlushAsync(ct);
    }

    public static async Task<(FrameHeader h, byte[] payload)> ReadAsync(Stream s, uint maxFrame = DefaultMaxFrame, CancellationToken ct = default)
    {
        var buf = await ReadExactAsync(s, FrameHeader.HeaderSize, ct);
        if (BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(0)) != FrameHeader.Magic)
            throw new ProtocolException(StatusCode.Protocol, "magic 不符");
        var version = buf[2];
        if (version != 1)
            throw new ProtocolException(StatusCode.Protocol, $"version {version} 不支持");
        var flags = (FrameFlags)BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(4));
        var reserved = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(6));
        var streamId = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(8));
        var len = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(12));
        var seq = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(16));
        if (reserved != 0 || (flags & FrameFlags.Compressed) != 0)
            throw new ProtocolException(StatusCode.Protocol, "保留位非 0");
        if (len > maxFrame)
            throw new ProtocolException(StatusCode.Protocol, "超 max_frame");
        var payload = len == 0 ? Array.Empty<byte>() : await ReadExactAsync(s, (int)len, ct);
        return (new FrameHeader(version, (FrameType)buf[3], flags, reserved, streamId, len, seq), payload);
    }

    public static bool IsKnown(FrameType t) => Enum.IsDefined(t);

    // 未知类型处置（草案 §4.2）：IGNORABLE 跳过，否则 PROTOCOL 断开。
    public static void RequireKnownOrIgnorable(FrameHeader h)
    {
        if (!IsKnown(h.Type) && (h.Flags & FrameFlags.Ignorable) == 0)
            throw new ProtocolException(StatusCode.Protocol, $"未知帧类型 0x{(byte)h.Type:X2} 且非 IGNORABLE");
    }

    // 截断即 PROTOCOL：绝不把半个动作交出去（草案 §4.1）。
    private static async Task<byte[]> ReadExactAsync(Stream s, int n, CancellationToken ct)
    {
        var buf = new byte[n];
        var off = 0;
        while (off < n)
        {
            var r = await s.ReadAsync(buf.AsMemory(off, n - off), ct);
            if (r == 0) throw new ProtocolException(StatusCode.Protocol, "帧截断");
            off += r;
        }
        return buf;
    }
}