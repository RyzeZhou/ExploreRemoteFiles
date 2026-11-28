// M0 一致性向量 A/B 组（草案 §10）。零依赖控制台跑器：逐条 PASS/FAIL，任一失败 exit 1。
// 对内是回归基线，对外是第三方验证自己实现的依据。
using ErfProto;

var tests = new (string Name, Action Run)[]
{
    ("A1 HELLO 黄金字节", A1),
    ("A2 DATA 子头 u64 边界", A2),
    ("A3 ERROR JSON 往返", A3),
    ("A4 小端序逐字段", A4),
    ("A5 未知类型 IGNORABLE 规则", A5),
    ("A6 超 max_frame 拒收", A6),
    ("A7 seq 保真", A7),
    ("A8 截断帧即 PROTOCOL", A8),
    ("B1 能力交集", B1),
    ("B2 未知能力位掩掉", B2),
    ("B3 major 不符断开", B3),
    ("B4 minor 向前兼容", B4),
    ("B5 L0 显式禁用清单", B5),
    ("B6 语义声明保真", B6),
    ("B7 limits 取小", B7),
};

var fail = 0;
foreach (var (name, run) in tests)
{
    try { run(); Console.WriteLine($"PASS  {name}"); }
    catch (Exception ex) { fail++; Console.WriteLine($"FAIL  {name}: {ex.Message}"); }
}
Console.WriteLine($"{tests.Length - fail}/{tests.Length} PASS");
return fail == 0 ? 0 : 1;

static void Check(bool ok, string why)
{
    if (!ok) throw new Exception(why);
}

static void ThrowsProtocol(Action a)
{
    try { a(); }
    catch (ProtocolException) { return; }
    throw new Exception("未抛 ProtocolException");
}

static byte[] Write(FrameHeader h, byte[] payload)
{
    var ms = new MemoryStream();
    FrameCodec.WriteAsync(ms, h, payload).GetAwaiter().GetResult();
    return ms.ToArray();
}

static (FrameHeader h, byte[] payload) Read(byte[] bytes, uint maxFrame = FrameCodec.DefaultMaxFrame)
{
    var ms = new MemoryStream(bytes);
    return FrameCodec.ReadAsync(ms, maxFrame).GetAwaiter().GetResult();
}

static void A1()
{
    var payload = "{}"u8.ToArray();
    var bytes = Write(new FrameHeader(1, FrameType.Hello, FrameFlags.None, 0, 0, (uint)payload.Length, 1), payload);
    // 黄金字节：magic 5054 | ver 01 | type 01 | flags 0000 | rsv 0000 | stream 0 | len 2 | seq 1 | "{}"
    var expected = Convert.FromHexString("5054010100000000000000000200000001000000000000007B7D");
    Check(bytes.SequenceEqual(expected), "黄金字节不符");
}

static void A2()
{
    var h = new DataHeader(0x1_0000_0000UL, 7);   // offset > 4 GiB
    var enc = DataPayload.Encode(h, new byte[] { 1, 2, 3 });
    Check(enc.Length == 19, "子头长度");
    Check(BitConverter.ToUInt64(enc, 0) == 0x1_0000_0000UL, "offset 小端");
    var (dec, data) = DataPayload.Decode(enc);
    Check(dec == h && data.SequenceEqual(new byte[] { 1, 2, 3 }), "往返不一致");
    ThrowsProtocol(() => DataPayload.Decode(new byte[15]));
}

static void A3()
{
    var err = new ErrorPayload((ushort)StatusCode.Precondition, "目标已变", 42);
    var back = ProtoJson.FromBytes<ErrorPayload>(ProtoJson.ToBytes(err));
    Check(back == err, "ERROR 往返");
    var noAction = ProtoJson.ToBytes(new ErrorPayload(1, "x", null));
    Check(!System.Text.Encoding.UTF8.GetString(noAction).Contains("action_id"), "null 应省略");
}

static void A4()
{
    var bytes = Write(new FrameHeader(1, FrameType.Ping, FrameFlags.NeedsAck, 0, 0x1234, 0, 0xAABB), Array.Empty<byte>());
    Check(bytes[0] == 0x50 && bytes[1] == 0x54, "magic 字节序");
    Check(bytes[4] == 0x04 && bytes[5] == 0x00, "flags 小端");
    Check(bytes[8] == 0x34 && bytes[9] == 0x12, "stream 小端");
    Check(bytes[16] == 0xBB && bytes[17] == 0xAA, "seq 小端");
    var (h, _) = Read(bytes);
    Check(h.StreamId == 0x1234 && h.Seq == 0xAABB && h.Flags == FrameFlags.NeedsAck, "读回字段");
}

static void A5()
{
    var unknown = (FrameType)0x42;
    FrameCodec.RequireKnownOrIgnorable(new FrameHeader(1, unknown, FrameFlags.Ignorable, 0, 0, 0, 1));
    ThrowsProtocol(() => FrameCodec.RequireKnownOrIgnorable(new FrameHeader(1, unknown, FrameFlags.None, 0, 0, 0, 1)));
}

static void A6()
{
    var big = new byte[FrameCodec.DefaultMaxFrame + 1];
    ThrowsProtocol(() => Write(new FrameHeader(1, FrameType.Data, FrameFlags.None, 0, 0, (uint)big.Length, 1), big));
    var hdr = Write(new FrameHeader(1, FrameType.Data, FrameFlags.None, 0, 0, 0, 1), Array.Empty<byte>());
    BitConverter.GetBytes(FrameCodec.DefaultMaxFrame + 1).CopyTo(hdr, 12);   // 伪造 len
    ThrowsProtocol(() => Read(hdr));
}

static void A7()
{
    var bytes = Write(new FrameHeader(1, FrameType.Pong, FrameFlags.None, 0, 3, 0, 0xDEADBEEFCAFE), Array.Empty<byte>());
    var (h, _) = Read(bytes);
    Check(h.Seq == 0xDEADBEEFCAFE && h.StreamId == 3, "seq/stream 保真");
}

static void A8()
{
    ThrowsProtocol(() => Read(new byte[10]));                       // 头截断
    var full = Write(new FrameHeader(1, FrameType.Data, FrameFlags.None, 0, 0, 2, 1), new byte[] { 1, 2 });
    ThrowsProtocol(() => Read(full[..^1]));                          // 载荷截断
}

static HelloRequest Req(string caps, Limits? limits = null, int[]? v = null) =>
    new(v ?? new[] { 1, 0 }, "vectors/1", caps, limits ?? Limits.Default);

static void B1()
{
    var ack = Negotiator.Accept(Req("0x3FFFF"), (Capability)0x1FFFF, Semantic.UnixDefault, Limits.Default, "s");
    Check(Convert.ToUInt64(ack.Caps, 16) == 0x1FFFF, "交集");
}

static void B2()
{
    var ack = Negotiator.Accept(Req("0x" + ((1UL << 40) | 1).ToString("X")), (Capability)1, Semantic.UnixDefault, Limits.Default, "s");
    Check(Convert.ToUInt64(ack.Caps, 16) == 1, "未知位应掩掉");
}

static void B3() => ThrowsProtocol(() => Negotiator.Accept(Req("0x1", v: new[] { 2, 0 }), 0, Semantic.UnixDefault, Limits.Default, "s"));

static void B4()
{
    var ack = Negotiator.Accept(Req("0x1", v: new[] { 1, 5 }), 0, Semantic.UnixDefault, Limits.Default, "s");
    Check(ack.V[0] == 1 && ack.V[1] == 5, "minor 容忍");
}

static void B5()
{
    Check(TierPolicy.L0Disabled.ContainsKey(Capability.ByteResume), "块续传应禁用");
    Check(TierPolicy.L0Disabled.ContainsKey(Capability.Cdc), "CDC 应禁用");
    Check(TierPolicy.L0Disabled.ContainsKey(Capability.ChangeEvents), "同步应禁用");
    Check((TierPolicy.L0Caps & Capability.BatchWrite) == 0, "L0 不应有组帧");
}

static void B6()
{
    var ack = Negotiator.Accept(Req("0x1"), 0, Semantic.UnixDefault, Limits.Default, "s");
    Check(ack.Semantic.CollisionPolicy == "error" && ack.Semantic.CaseSensitive, "语义保真");
    Check(ack.TempNamespace == ".erf-part-", "保留命名空间");
}

static void B7()
{
    var client = new Limits(1048576, 16, 512, 16777216, 262144);
    var ack = Negotiator.Accept(Req("0x1", client), 0, Semantic.UnixDefault, Limits.Default, "s");
    Check(ack.Limits.MaxFrame == 262144 && ack.Limits.MaxStreams == 8 && ack.Limits.BlockSize == 131072, "limits 取小");
}