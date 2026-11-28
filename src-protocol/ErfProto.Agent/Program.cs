// ERF-Proto 参考 agent 骨架（M0 第一卡）：loopback 监听 + HELLO 握手 + PING/PONG + STATS。
// 拓扑＝草案 D2 推荐 A：只监听 127.0.0.1 随机端口，客户端经 SSH direct-tcpip 转发进来，外部零暴露。
// 数据动作帧 M1 才实现——这里对已知动作帧明确回 UNSUPPORTED，不静默假装支持。
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using ErfProto;

var listen = "127.0.0.1:0";
for (var i = 0; i < args.Length - 1; i++)
    if (args[i] == "--listen") listen = args[i + 1];
var hp = listen.Split(':');
var listener = new TcpListener(new IPEndPoint(IPAddress.Parse(hp[0]), int.Parse(hp[1])));
listener.Start();
var bound = (IPEndPoint)listener.LocalEndpoint;
Console.WriteLine($"LISTENING {bound.Address} {bound.Port}");   // 客户端拿这行去开 direct-tcpip
Console.Error.WriteLine($"# erf-xfer-agent M0-skeleton pid={Environment.ProcessId} 监听 {bound}（仅 loopback）");

var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
try
{
    while (!cts.IsCancellationRequested)
    {
        var client = await listener.AcceptTcpClientAsync(cts.Token);
        _ = Task.Run(() => HandleAsync(client, cts.Token));   // 每连接一个会话；agent 无状态，硬杀不留脏
    }
}
catch (OperationCanceledException) { }

static async Task HandleAsync(TcpClient client, CancellationToken ct)
{
    using var _ = client;
    var s = client.GetStream();
    var sessionId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    try
    {
        var (h, payload) = await FrameCodec.ReadAsync(s, ct: ct);
        if (h.Type != FrameType.Hello)
        {
            await SendErrorAsync(s, StatusCode.Protocol, "首帧必须 HELLO");
            return;
        }
        var req = ProtoJson.FromBytes<HelloRequest>(payload);
        // M0 骨架不声明数据能力（caps=0）：握手/流控可验，动作能力 M1 逐卡点亮。
        var ack = Negotiator.Accept(req, 0, Semantic.UnixDefault, Limits.Default, sessionId);
        await SendAsync(s, FrameType.HelloAck, ProtoJson.ToBytes(ack), h.StreamId, 1);

        ulong seq = 2;
        while (!ct.IsCancellationRequested)
        {
            var (fh, fp) = await FrameCodec.ReadAsync(s, ct: ct);
            FrameCodec.RequireKnownOrIgnorable(fh);
            if (!FrameCodec.IsKnown(fh.Type)) continue;   // IGNORABLE 未知帧：跳过
            switch (fh.Type)
            {
                case FrameType.Ping:
                    await SendAsync(s, FrameType.Pong, fp, fh.StreamId, seq++);
                    break;
                case FrameType.Goodbye:
                    return;
                case FrameType.Stats:
                    var stats = new
                    {
                        session_id = sessionId,
                        streams = Array.Empty<object>(),
                        rtt_ms = 0,
                        throughput_bps = 0,
                        paused = false,
                        throttle_bps = 0,
                    };
                    await SendAsync(s, FrameType.Stats, ProtoJson.ToBytes(stats), fh.StreamId, seq++);
                    break;
                default:
                    await SendErrorAsync(s, StatusCode.Unsupported, $"M0 骨架未实现动作帧 {fh.Type}", fh.StreamId, seq++);
                    break;
            }
        }
    }
    catch (ProtocolException ex)
    {
        try { await SendErrorAsync(s, ex.Code, ex.Message); } catch { /* 对端已走 */ }
    }
    catch (OperationCanceledException) { }
    catch (IOException) { /* 对端断开：无状态 agent 不留脏状态 */ }
}

static Task SendAsync(Stream s, FrameType type, byte[] payload, uint streamId, ulong seq) =>
    FrameCodec.WriteAsync(s, new FrameHeader(1, type, FrameFlags.None, 0, streamId, (uint)payload.Length, seq), payload);

static Task SendErrorAsync(Stream s, StatusCode code, string message, uint streamId = 0, ulong seq = 0) =>
    SendAsync(s, FrameType.Error, ProtoJson.ToBytes(new ErrorPayload((ushort)code, message, null)), streamId, seq);