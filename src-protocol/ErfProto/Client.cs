// ERF-Proto 客户端：在一条字节流上 HELLO 握手 + 动作帧调用。
// 镜像 Rust erfproto-transfer::remote::TcpTarget 的口径：DATA 流式发出（不逐块等应答），
// WRITE_CLOSE 收整文件校验结果；BATCH_WRITE 头帧 + 纯字节 burst，整批一个 RESULT。
// 承载流可以是普通 TCP，也可以是 SSH direct-tcpip / 端口转发（D2）——这里只认 Stream。
using System.Net.Sockets;

namespace ErfProto;

public sealed class ErfProtoClient : IDisposable
{
    private const uint StreamId = 1;          // 动作流统一 stream 1（agent 按 stream 归属 DATA）
    private const uint ReadLimit = 64 * 1024 * 1024;  // 应答宽上限（大 STAT_BATCH）
    private readonly Stream _s;
    private readonly bool _ownsStream;
    private ulong _seq = 2;

    public HelloAck? Ack { get; private set; }
    public string SessionId => Ack?.SessionId ?? "";
    public Limits Limits => Ack?.Limits ?? Limits.Default;

    public ErfProtoClient(Stream s, bool ownsStream = false)
    {
        _s = s;
        _ownsStream = ownsStream;
    }

    public static async Task<ErfProtoClient> ConnectAsync(string host, int port, string clientName, CancellationToken ct = default)
    {
        var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(host, port, ct);
        var c = new ErfProtoClient(tcp.GetStream(), ownsStream: true);
        await c.HelloAsync(clientName, ct);
        return c;
    }

    public async Task<HelloAck> HelloAsync(string clientName, CancellationToken ct = default)
    {
        var req = new HelloRequest(new[] { 1, 0 }, clientName, "0x00000000000FFFFF", Limits.Default);
        await SendAsync(FrameType.Hello, ProtoJson.ToBytes(req), 0, ct);
        var (h, p) = await FrameCodec.ReadAsync(_s, ReadLimit, ct);
        if (h.Type != FrameType.HelloAck)
            throw new ProtocolException(StatusCode.Protocol, $"握手未回 HELLO_ACK，得 {h.Type}");
        Ack = ProtoJson.FromBytes<HelloAck>(p);
        return Ack;
    }

    private async Task SendAsync(FrameType t, byte[] payload, uint streamId, CancellationToken ct)
    {
        var h = new FrameHeader(1, t, FrameFlags.None, 0, streamId, (uint)payload.Length, _seq++);
        await FrameCodec.WriteAsync(_s, h, payload, ct);
    }

    private async Task<ResultPayload> ReadResultAsync(ulong actionId, CancellationToken ct)
    {
        var (h, p) = await FrameCodec.ReadAsync(_s, ReadLimit, ct);
        if (h.Type == FrameType.Error)
        {
            var e = ProtoJson.FromBytes<ErrorPayload>(p);
            return new ResultPayload(actionId, e.Code, e.Message);
        }
        if (h.Type != FrameType.Result)
            throw new ProtocolException(StatusCode.Protocol, $"期望 RESULT，得 {h.Type}");
        return ProtoJson.FromBytes<ResultPayload>(p);
    }

    private async Task<ResultPayload> CallAsync(FrameType t, ulong actionId, byte[] payload, CancellationToken ct)
    {
        await SendAsync(t, payload, StreamId, ct);
        return await ReadResultAsync(actionId, ct);
    }

    public Task<ResultPayload> MkdirAsync(string path, uint mode, ulong actionId, CancellationToken ct = default)
        => CallAsync(FrameType.Mkdir, actionId, ProtoJson.ToBytes(new MkdirReq(actionId, path, mode)), ct);

    public Task<ResultPayload> WriteOpenAsync(WriteOpenReq req, CancellationToken ct = default)
        => CallAsync(FrameType.WriteOpen, req.ActionId, ProtoJson.ToBytes(req), ct);

    /// <summary>重连握手（草案 §6.3）：新连接 HELLO 后带旧 session_id 发 RECONNECT，
    /// 服务端回整个会话账本（actions=已收块位图+临时文件真实长度）。
    /// 注意 agent 的 RECONNECT 应答走 RESULT 帧（不是独立的 RECONNECT_ACK 帧），action_id=0。
    /// 成功后把 SessionId 换成挂回的旧会话——临时名锚点含旧 session8，换回来才能命中原临时文件。</summary>
    public async Task<ResultPayload> ReconnectAsync(string oldSessionId, ReconnectEntry[] entries, CancellationToken ct = default)
    {
        var r = await CallAsync(FrameType.Reconnect, 0, ProtoJson.ToBytes(new ReconnectReq(oldSessionId, entries)), ct);
        if (r.IsOk && r.SessionId is { Length: > 0 } && Ack is not null)
            Ack = Ack with { SessionId = r.SessionId };   // HelloAck 是 record，改会话 id 供后续 WRITE_OPEN 锚点使用
        return r;
    }

    /// <summary>流式发 DATA（带 16 字节子头），不逐块等应答；错误在 WRITE_CLOSE 体现。</summary>
    public Task DataAsync(ulong actionId, DataHeader h, byte[] bytes, CancellationToken ct = default)
        => SendAsync(FrameType.Data, DataPayload.Encode(h, bytes), StreamId, ct);

    public Task<ResultPayload> WriteCloseAsync(ulong actionId, string hash, ulong size, CancellationToken ct = default)
        => CallAsync(FrameType.WriteClose, actionId, ProtoJson.ToBytes(new WriteCloseReq(actionId, hash, size)), ct);

    // FSY 对接补齐的四个动作帧：客户端只做组帧/收 RESULT，不内嵌"该不该删/该不该传"的判断。
    public Task<ResultPayload> RenameAsync(string from, string to, bool overwrite, ulong actionId, CancellationToken ct = default)
        => CallAsync(FrameType.Rename, actionId, ProtoJson.ToBytes(new RenameReq(actionId, from, to, overwrite)), ct);

    public Task<ResultPayload> SetAttrAsync(SetAttrReq req, CancellationToken ct = default)
        => CallAsync(FrameType.SetAttr, req.ActionId, ProtoJson.ToBytes(req), ct);

    public Task<ResultPayload> DeleteAsync(DeleteReq req, CancellationToken ct = default)
        => CallAsync(FrameType.Delete, req.ActionId, ProtoJson.ToBytes(req), ct);

    public Task<ResultPayload> VerifyAsync(VerifyReq req, CancellationToken ct = default)
        => CallAsync(FrameType.Verify, req.ActionId, ProtoJson.ToBytes(req), ct);

    /// <summary>下载：READ_OPEN 后服务端推 DATA 帧直到 RESULT{size,hash,complete}。
    /// 从 offset 续传;收到的字节顺序写入 output，并校验**所收范围** xxh3。onBytes 上报本次已收字节。
    /// 信用背压（草案 §3）：按消费增量回 WINDOW_UPDATE，服务端在途量受 BDP 自适应窗口约束;
    /// 服务端 PING 原样回声 PONG 供其测 RTT。</summary>
    public async Task<ResultPayload> ReadAsync(string path, ulong offset, Stream output, ulong actionId,
                                               Action<long>? onBytes = null, CancellationToken ct = default)
    {
        await SendAsync(FrameType.ReadOpen, ProtoJson.ToBytes(new ReadOpenReq(actionId, path, offset)), StreamId, ct);
        var hasher = new System.IO.Hashing.XxHash3();
        long received = 0;
        long pendingCredit = 0;
        // 必须 < 服务端单块（block_size=128KiB）：BDP 下限会把窗口夹到恰好 1 块，
        // 若阈值 ≥ 1 块，客户端收满 1 块仍不回填信用 → 服务端 acquire 等信用、客户端等 DATA → 死锁。
        // 取 64KiB 保证每收 1 块立即回填，结构上杜绝停等死锁（2026-11-18 PRRSV 大文件 READ 卡死根因）。
        const long creditFlush = 64 * 1024;
        async Task FlushCredit()
        {
            if (pendingCredit > 0)
            {
                await SendAsync(FrameType.WindowUpdate, ProtoJson.ToBytes(new WindowUpdate(0, (ulong)pendingCredit)), StreamId, ct);
                pendingCredit = 0;
            }
        }
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (h, p) = await FrameCodec.ReadAsync(_s, ReadLimit, ct);
            if (h.Type == FrameType.Data)
            {
                var (_, bytes) = DataPayload.Decode(p);
                output.Write(bytes, 0, bytes.Length);
                hasher.Append(bytes);
                received += bytes.Length;
                onBytes?.Invoke(received);
                pendingCredit += bytes.Length;
                if (pendingCredit >= creditFlush) await FlushCredit();
                continue;
            }
            if (h.Type == FrameType.Ping)
            {
                await SendAsync(FrameType.Pong, p, StreamId, ct);   // 原样回声时间戳
                continue;
            }
            if (h.Type == FrameType.Error)
            {
                await FlushCredit();
                var e = ProtoJson.FromBytes<ErrorPayload>(p);
                return new ResultPayload(actionId, e.Code, e.Message);
            }
            if (h.Type != FrameType.Result)
                throw new ProtocolException(StatusCode.Protocol, $"READ 期望 DATA/RESULT，得 {h.Type}");
            await FlushCredit();
            var r = ProtoJson.FromBytes<ResultPayload>(p);
            if (r.IsOk && r.Hash is { Length: > 0 })
            {
                string got = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                if (!string.Equals(got, r.Hash, StringComparison.OrdinalIgnoreCase))
                    return new ResultPayload(actionId, (ushort)StatusCode.Checksum, $"READ 哈希不符 got={got} want={r.Hash}");
            }
            return r;
        }
    }

    /// <summary>递归列表：LIST_TREE 后服务端推 TREE_CHUNK 帧（每帧一批 TreeEntry）直到 RESULT{size=条目数,complete,issues}。
    /// 返回收尾 RESULT 与累积条目;onEntry 逐条上报（供进度/流式处理）。path 相对 agent root。</summary>
    public async Task<(ResultPayload Result, List<TreeEntry> Entries)> ListTreeAsync(
        string path, uint maxDepth, ulong actionId, Action<TreeEntry>? onEntry = null, CancellationToken ct = default)
    {
        await SendAsync(FrameType.ListTree, ProtoJson.ToBytes(new ListTreeReq(actionId, path, maxDepth)), StreamId, ct);
        var entries = new List<TreeEntry>();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (h, p) = await FrameCodec.ReadAsync(_s, ReadLimit, ct);
            if (h.Type == FrameType.TreeChunk)
            {
                var batch = ProtoJson.FromBytes<TreeEntry[]>(p);
                foreach (var e in batch) { entries.Add(e); onEntry?.Invoke(e); }
                continue;
            }
            if (h.Type == FrameType.Error)
            {
                var e = ProtoJson.FromBytes<ErrorPayload>(p);
                return (new ResultPayload(actionId, e.Code, e.Message), entries);
            }
            if (h.Type != FrameType.Result)
                throw new ProtocolException(StatusCode.Protocol, $"LIST_TREE 期望 TREE_CHUNK/RESULT，得 {h.Type}");
            return (ProtoJson.FromBytes<ResultPayload>(p), entries);
        }
    }

    /// <summary>批量下载：BATCH_READ 后服务端逐文件推 FILE_META(含 hash)＋DATA，跳过/失败推 FILE_ITEM，收尾 RESULT。
    /// 客户端解包：每文件收满 Size 后校 xxh3、设 mtime、落地；哈希不符删半截并记失败。
    /// 文件清单按 max_frame 自动分块（海量小文件清单本身可能超一帧），逐块发 BATCH_READ 再聚合。
    /// root 相对 agent root;files 相对 root;落地到 localRoot 下按 meta.Path 还原目录结构。
    /// 返回聚合 RESULT、失败/跳过项、成功文件数、总字节数。onBytes 上报累计已收字节。</summary>
    public async Task<(ResultPayload Result, List<ItemResult> Failures, long FilesWritten, long BytesWritten)> BatchReadAsync(
        string root, string[] files, string localRoot, ulong actionId,
        Action<long>? onBytes = null, CancellationToken ct = default)
    {
        // 清单分块：每块载荷 ≤200KiB（留余量给 JSON 结构，硬上限 max_frame=256KiB）
        var chunks = new List<string[]>();
        var bucket = new List<string>();
        int bucketBytes = 0;
        foreach (var f in files)
        {
            int sz = f.Length + 4;
            if (bucketBytes + sz > 200_000 && bucket.Count > 0)
            { chunks.Add(bucket.ToArray()); bucket.Clear(); bucketBytes = 0; }
            bucket.Add(f); bucketBytes += sz;
        }
        if (bucket.Count > 0) chunks.Add(bucket.ToArray());
        if (chunks.Count == 0) chunks.Add(Array.Empty<string>());

        var failures = new List<ItemResult>();
        long filesWritten = 0, bytesWritten = 0;
        bool allComplete = true, allOk = true;
        var issues = new List<string>();
        ulong aid = actionId;

        foreach (var chunk in chunks)
        {
            await SendAsync(FrameType.BatchRead, ProtoJson.ToBytes(new BatchReadReq(aid, root, chunk)), StreamId, ct);
            FileStream? cur = null;
            FileMeta? meta = null;
            var hasher = new System.IO.Hashing.XxHash3();
            long received = 0;
            string curPath = "";

            void Finish()
            {
                if (cur is null || meta is null) return;
                cur.Dispose();
                cur = null;
                string got = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                if (!string.Equals(got, meta.Hash, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(curPath); } catch { }
                    failures.Add(new ItemResult(meta.Path, 0, (ushort)StatusCode.Checksum, $"哈希不符 got={got} want={meta.Hash}"));
                }
                else
                {
                    try { File.SetLastWriteTimeUtc(curPath, DateTimeOffset.FromUnixTimeMilliseconds((long)(meta.MtimeNs / 1_000_000)).UtcDateTime); } catch { }
                    filesWritten++;
                }
                meta = null;
            }

            ResultPayload res;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var (h, p) = await FrameCodec.ReadAsync(_s, ReadLimit, ct);
                if (h.Type == FrameType.FileMeta)
                {
                    Finish();
                    meta = ProtoJson.FromBytes<FileMeta>(p);
                    string rel = meta.Path.Replace('/', Path.DirectorySeparatorChar);
                    curPath = Path.Combine(localRoot, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(curPath)!);
                    cur = new FileStream(curPath, FileMode.Create, FileAccess.Write, FileShare.Read);
                    hasher = new System.IO.Hashing.XxHash3();
                    received = 0;
                    if (meta.Size == 0) Finish();
                    continue;
                }
                if (h.Type == FrameType.Data)
                {
                    if (cur is null || meta is null)
                        throw new ProtocolException(StatusCode.Protocol, "BATCH_READ DATA 没有对应的 FILE_META");
                    var (_, bytes) = DataPayload.Decode(p);
                    cur.Write(bytes, 0, bytes.Length);
                    hasher.Append(bytes);
                    received += bytes.Length;
                    bytesWritten += bytes.Length;
                    onBytes?.Invoke(bytesWritten);
                    if (received == (long)meta.Size) Finish();
                    continue;
                }
                if (h.Type == FrameType.FileItem)
                {
                    var it = ProtoJson.FromBytes<ItemResult>(p);
                    if (it.Code != (ushort)StatusCode.Ok) failures.Add(it);
                    continue;
                }
                if (h.Type == FrameType.Error)
                {
                    Finish();
                    var e = ProtoJson.FromBytes<ErrorPayload>(p);
                    res = new ResultPayload(aid, e.Code, e.Message);
                    break;
                }
                if (h.Type != FrameType.Result)
                    throw new ProtocolException(StatusCode.Protocol, $"BATCH_READ 期望 FILE_META/DATA/FILE_ITEM/RESULT，得 {h.Type}");
                Finish();
                res = ProtoJson.FromBytes<ResultPayload>(p);
                break;
            }

            if (!res.IsOk) allOk = false;
            if (res.Complete == false) allComplete = false;
            if (res.Issues is { Length: > 0 }) issues.AddRange(res.Issues);
            aid++;
        }

        var agg = new ResultPayload(actionId, allOk ? (ushort)StatusCode.Ok : (ushort)StatusCode.Partial,
            allOk ? null : "批量下载部分失败，按项报告")
        { Complete = allComplete, Issues = issues.ToArray(), Size = (ulong)filesWritten };
        return (agg, failures, filesWritten, bytesWritten);
    }

    /// <summary>头帧 + 纯字节 burst（DATA 不带子头），整批一个 RESULT。</summary>
    public async Task<ResultPayload> BatchWriteAsync(BatchWriteReq req, byte[] blob, CancellationToken ct = default)
    {
        await SendAsync(FrameType.BatchWrite, ProtoJson.ToBytes(req), StreamId, ct);
        const int chunk = 200 * 1024;   // 每帧 ≤ max_frame(256KiB)，留余量
        for (int off = 0; off < blob.Length; off += chunk)
        {
            var seg = new byte[Math.Min(chunk, blob.Length - off)];
            Array.Copy(blob, off, seg, 0, seg.Length);
            await SendAsync(FrameType.Data, seg, StreamId, ct);
        }
        return await ReadResultAsync(req.ActionId, ct);
    }

    public Task<ResultPayload> StatBatchAsync(string[] paths, ulong actionId, CancellationToken ct = default)
        => CallAsync(FrameType.StatBatch, actionId, ProtoJson.ToBytes(new StatBatchReq(actionId, paths)), ct);

    public Task GoodbyeAsync(CancellationToken ct = default)
        => SendAsync(FrameType.Goodbye, Array.Empty<byte>(), StreamId, ct);

    /// <summary>STATS 快照（含 inflight_bytes/window_bytes/rtt_ms/throughput_bps），返回原始 JSON。</summary>
    public async Task<string> StatsAsync(CancellationToken ct = default)
    {
        await SendAsync(FrameType.Stats, Array.Empty<byte>(), StreamId, ct);
        var (h, p) = await FrameCodec.ReadAsync(_s, ReadLimit, ct);
        if (h.Type != FrameType.Stats)
            throw new ProtocolException(StatusCode.Protocol, $"期望 STATS，得 {h.Type}");
        return System.Text.Encoding.UTF8.GetString(p);
    }

    public void Dispose()
    {
        if (_ownsStream) _s.Dispose();
    }
}