// DATA 帧载荷子头（草案 §4.4）：offset u64 + block_index u32 + reserved u32，共 16 字节。
// 同一文件内 offset 递增发出；乱序仅出现在续传补齐。
using System.Buffers.Binary;

namespace ErfProto;

public readonly record struct DataHeader(ulong Offset, uint BlockIndex);

public static class DataPayload
{
    public const int SubHeaderSize = 16;

    public static byte[] Encode(DataHeader h, ReadOnlySpan<byte> data)
    {
        var buf = new byte[SubHeaderSize + data.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(0), h.Offset);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8), h.BlockIndex);
        // 12..16 reserved 保持 0
        data.CopyTo(buf.AsSpan(SubHeaderSize));
        return buf;
    }

    public static (DataHeader h, byte[] data) Decode(byte[] payload)
    {
        if (payload.Length < SubHeaderSize)
            throw new ProtocolException(StatusCode.Protocol, "DATA 子头不足 16 字节");
        var offset = BinaryPrimitives.ReadUInt64LittleEndian(payload.AsSpan(0));
        var block = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(8));
        var data = payload.AsSpan(SubHeaderSize).ToArray();
        return (new DataHeader(offset, block), data);
    }
}