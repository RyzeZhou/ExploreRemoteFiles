// ERF 协议混合 Provider：浏览/属性/元数据操作委托内部 SftpFileSystem（行为与 SFTP 完全一致），
// 上传走 ERF-Proto（小文件组帧 / 大文件块路径 + 原子落地 + xxh3 校验）。
// 下载走 ERF-Proto READ 推流（READ_OPEN→服务端推 DATA→RESULT{size,hash,complete}，xxh3 校验，支持 offset 续传）。
using ExplorerRemoteFs.Config;
using ErfProto;

namespace ExplorerRemoteFs.Providers;

public sealed class ErfFileSystem : IRemoteFileSystem, ITreeTransfer
{
    private const long SmallThreshold = 64 * 1024;   // 与引擎 SMALL_FILE_THRESHOLD 一致
    private static readonly DateTime UnixEpoch = DateTimeOffset.UnixEpoch.UtcDateTime;

    private readonly ConnectionConfig _config;
    private readonly SftpFileSystem _sftp;
    private readonly ErfAgentManager _mgr;
    private long _aid;

    public ErfFileSystem(ConnectionConfig config)
    {
        _config = config;
        _sftp = new SftpFileSystem(config);
        _mgr = new ErfAgentManager(config);
    }

    public string DisplayName => $"ERF {_config.Username}@{_config.Host}:{_config.EffectivePort}";

    // 浏览只需 SFTP；agent 惰性在首次上传时拉起，不拖慢翻目录。
    public void EnsureConnected() => _sftp.EnsureConnected();

    // ── 浏览 / 元数据 / 操作：全部委托 SFTP（行为不变）──────────────────────
    public IReadOnlyList<RemoteEntry> List(string path) => _sftp.List(path);
    public RemoteEntry? Stat(string path) => _sftp.Stat(path);
    public RemoteEntry? Stat(string path, TimeSpan probeBudget) => _sftp.Stat(path, probeBudget);
    public void SetTimes(string path, DateTime utcLastWrite) => _sftp.SetTimes(path, utcLastWrite);
    public int? ProbeServerUtcOffset() => _sftp.ProbeServerUtcOffset();
    public void Delete(string path) => _sftp.Delete(path);
    public void Rename(string from, string to) => _sftp.Rename(from, to);
    public void CreateDirectory(string path) => _sftp.CreateDirectory(path);
    public void CreateEmptyFile(string path) => _sftp.CreateEmptyFile(path);
    public void SetPermissions(string path, int mode) => _sftp.SetPermissions(path, mode);
    public ChmodRecursiveResult SetPermissionsRecursive(string path, int mode, Action<string>? onItem = null, CancellationToken cancellation = default)
        => _sftp.SetPermissionsRecursive(path, mode, onItem, cancellation);
    public void SetOwner(string path, string? user, string? group) => _sftp.SetOwner(path, user, group);
    public void Copy(string from, string to) => _sftp.Copy(from, to);

    // ── 下载：走 ERF-Proto READ 推流（独立于 SFTP）────────────────────
    public void Download(string remotePath, string localPath, Action<long, long>? progress = null, bool resume = false, CancellationToken token = default)
    {
        var client = _mgr.EnsureClient();
        string rel = remotePath.TrimStart('/');
        long size = QuerySize(client, rel);
        long offset = 0;
        if (resume) { try { offset = new FileInfo(localPath).Length; } catch { } if (offset >= size) offset = 0; }
        ulong aid = (ulong)Interlocked.Increment(ref _aid);
        using var fs = new FileStream(localPath, offset > 0 ? FileMode.Open : FileMode.Create, FileAccess.Write,
                                      FileShare.Read | FileShare.Write | FileShare.Delete);
        if (offset > 0) fs.Seek(offset, SeekOrigin.Begin);
        try
        {
            var r = client.ReadAsync(rel, (ulong)offset, fs, aid,
                d => progress?.Invoke(offset + d, size), token).GetAwaiter().GetResult();
            if (!r.IsOk) throw new IOException($"ERF 下载失败 {remotePath}: [0x{r.Code:X4}] {r.Message}");
        }
        catch
        {
            if (offset == 0) { try { fs.Dispose(); File.Delete(localPath); } catch { } }
            throw;
        }
        progress?.Invoke(size, size);
        Utils.ShellLog.Write($"[ERFPROTO] get {remotePath} -> {localPath} ({size}B, offset={offset})");
    }

    public void DownloadToStream(string remotePath, Stream output, Action<long, long>? progress = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var client = _mgr.EnsureClient();
        string rel = remotePath.TrimStart('/');
        long size = QuerySize(client, rel);
        ulong aid = (ulong)Interlocked.Increment(ref _aid);
        var r = client.ReadAsync(rel, 0, output, aid, d => progress?.Invoke(d, size), token).GetAwaiter().GetResult();
        if (!r.IsOk) throw new IOException($"ERF 下载失败 {remotePath}: [0x{r.Code:X4}] {r.Message}");
        Utils.ShellLog.Write($"[ERFPROTO] stream {remotePath} ({size}B)");
    }

    private long QuerySize(ErfProtoClient client, string rel)
    {
        ulong aid = (ulong)Interlocked.Increment(ref _aid);
        var r = client.StatBatchAsync(new[] { rel }, aid).GetAwaiter().GetResult();
        if (!r.IsOk || r.Entries is null || r.Entries.Length == 0 || !r.Entries[0].Exists)
            throw new IOException($"ERF 下载源不存在: {rel}");
        return (long)r.Entries[0].Size;
    }

    // ── 整树下载：LIST_TREE 一次拉清单 + BATCH_READ 聚合推流（大文件回落 READ）──
    private const long BatchFileMax = 4 * 1024 * 1024;   // 与 agent read_batch 单文件上限一致

    public (int Ok, int Failed) DownloadTree(string remoteDir, string localDir, Action<int, int>? onProgress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var client = _mgr.EnsureClient();
        string rel = remoteDir.TrimStart('/');
        ulong aid = (ulong)Interlocked.Increment(ref _aid);
        var (lst, entries) = client.ListTreeAsync(rel, 0, aid, null, token).GetAwaiter().GetResult();
        if (!lst.IsOk) throw new IOException($"ERF 整树列表失败 {remoteDir}: [0x{lst.Code:X4}] {lst.Message}");

        Directory.CreateDirectory(localDir);
        // 目录（含空目录）先建出来;symlink 目录叶子化建空占位（与通用路径同规则）
        foreach (var e in entries.Where(e => e.IsDir))
            Directory.CreateDirectory(Path.Combine(localDir, e.Path.Replace('/', Path.DirectorySeparatorChar)));

        var small = entries.Where(e => !e.IsDir && !e.IsSymlink && (long)e.Size <= BatchFileMax).Select(e => e.Path).ToArray();
        var large = entries.Where(e => !e.IsDir && !e.IsSymlink && (long)e.Size > BatchFileMax).ToList();
        int total = small.Length + large.Count;
        int ok = 0, failed = 0;

        if (small.Length > 0)
        {
            aid = (ulong)Interlocked.Increment(ref _aid);
            var (res, failures, written, _) = client.BatchReadAsync(rel, small, localDir, aid, null, token).GetAwaiter().GetResult();
            ok += (int)written;
            failed += failures.Count;
            foreach (var f in failures) Utils.ShellLog.Write($"[ERFPROTO] gettree item failed {f.Path}: [0x{f.Code:X4}] {f.Message}");
            if (!res.IsOk && failures.Count == 0) throw new IOException($"ERF 批量下载失败 {remoteDir}: [0x{res.Code:X4}] {res.Message}");
        }
        onProgress?.Invoke(ok + failed, total);

        foreach (var e in large)
        {
            token.ThrowIfCancellationRequested();
            string remotePath = remoteDir.TrimEnd('/') + "/" + e.Path;
            string localPath = Path.Combine(localDir, e.Path.Replace('/', Path.DirectorySeparatorChar));
            try { Download(remotePath, localPath, null, false, token); ok++; }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { failed++; Utils.ShellLog.Write($"[ERFPROTO] gettree large failed {remotePath}: {ex.Message}"); }
            onProgress?.Invoke(ok + failed, total);
        }
        Utils.ShellLog.Write($"[ERFPROTO] gettree {remoteDir} -> {localDir} (ok={ok} failed={failed} small={small.Length} large={large.Count})");
        return (ok, failed);
    }

    // ── 上传：走 ERF-Proto ─────────────────────────────────────────────────
    public void Upload(string localPath, string remotePath, Action<long, long>? progress = null, bool resume = false,
                       CancellationToken token = default, Action? waitWhilePaused = null)
    {
        token.ThrowIfCancellationRequested();
        var client = _mgr.EnsureClient();
        string rel = remotePath.TrimStart('/');   // agent root=/，绝对路径去前导 /
        var fi = new FileInfo(localPath);
        long size = fi.Length;
        ulong mtime = (ulong)(fi.LastWriteTimeUtc - UnixEpoch).Ticks * 100;
        EnsureParentDirs(client, rel);
        ulong aid = (ulong)Interlocked.Increment(ref _aid);

        if (size <= SmallThreshold)
        {
            byte[] data = File.ReadAllBytes(localPath);
            var req = new BatchWriteReq(aid,
                new[] { new BatchFile(rel, 420, mtime, (ulong)size, 0, Hashing.Xxh3Hex(data), new WriteFlags(true, false)) },
                (ulong)size);
            var r = client.BatchWriteAsync(req, data, token).GetAwaiter().GetResult();
            if (!r.IsOk) throw new IOException($"ERF 上传失败 {remotePath}: [0x{r.Code:X4}] {r.Message}");
        }
        else
        {
            UploadLarge(client, rel, localPath, size, mtime, aid, progress, token, waitWhilePaused);
        }
        progress?.Invoke(size, size);
        Utils.ShellLog.Write($"[ERFPROTO] put {localPath} -> {remotePath} ({size}B)");
    }

    private void UploadLarge(ErfProtoClient client, string rel, string localPath, long size, ulong mtime, ulong aid,
                             Action<long, long>? progress, CancellationToken token, Action? waitWhilePaused)
    {
        // 断点续传握手：WRITE_OPEN 幂等回 view（磁盘临时文件真实长度 + 已收块位图），
        // 只需补发缺块。中途连接断/agent 重启时 RECONNECT 挂回旧账本，取最新 view 再续。
        // 幂等锚点是临时名 .erf-part-<session8>-<action8>——RECONNECT 沿用旧 session_id 才命中同一文件。
        const int MaxReconnects = 2;   // 连续中断上限，避免网络长期不可用时无限重连
        int reconnects = 0;
        var received = new HashSet<uint>();   // 服务端已落盘的块下标（来自 view）

        // WRITE_OPEN 在重连后要重发（agent 的 do_data 明确要求 "重连后须重新 WRITE_OPEN"：
        // 新连接没有该 action 的打开句柄）。幂等返回同一 view，不会重传已收块。
        ResultPayload OpenWrite()
        {
            var r = client.WriteOpenAsync(new WriteOpenReq(aid, rel, (ulong)size, 420, mtime, new WriteFlags(true, false)), token)
                .GetAwaiter().GetResult();
            if (!r.IsOk) throw new IOException($"ERF WRITE_OPEN 失败 {rel}: [0x{r.Code:X4}] {r.Message}");
            if (r.View is not null)
            {
                received.Clear();
                foreach (var b in r.View.Received) received.Add(b);
                Utils.ShellLog.Write($"[ERFPROTO] resume {rel} action={aid} temp_len={r.View.TempLen} blocks={received.Count}");
            }
            return r;
        }

        var open = OpenWrite();
        uint bs = client.Limits.BlockSize;
        using var fs = File.OpenRead(localPath);
        var buf = new byte[bs];
        ulong off = 0; uint idx = 0;

        while (off < (ulong)size)
        {
            token.ThrowIfCancellationRequested();
            waitWhilePaused?.Invoke();
            int n = fs.Read(buf, 0, (int)Math.Min(bs, (ulong)size - off));
            if (n <= 0) break;

            if (received.Contains(idx))
            {
                // 该块服务端已落盘且账本记着：跳过，不重发（重发也幂等但浪费带宽）。
                off += (ulong)n; idx++;
                progress?.Invoke((long)off, size);
                continue;
            }

            try
            {
                client.DataAsync(aid, new DataHeader(off, idx), buf[..n], token).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not OperationCanceledException && reconnects < MaxReconnects)
            {
                // 连接中断：挂回旧账本，拿服务端真实已收块，重建打开句柄后续发。
                string oldSession = client.SessionId;
                Utils.ShellLog.Write($"[ERFPROTO] upload interrupted {rel} action={aid}: {ex.Message}; reconnect #{reconnects + 1} session={oldSession}");
                try
                {
                    var (newClient, ledger) = _mgr.ReconnectAfterInterrupt(oldSession);
                    client = newClient;
                    reconnects++;
                    // 账本里若该 action 已收尾（committed/staged），无需再发——直接进校验。
                    var view = ledger.Actions?.FirstOrDefault(v => v.ActionId == aid);
                    if (view is not null && view.State is "committed" or "staged") break;
                    OpenWrite();   // 重连后必须先重新 WRITE_OPEN 拿打开句柄
                    // 从账本真实长度回退偏移：避免客户端以为发出去的块其实没落盘。
                    ulong resumeLen = view?.TempLen ?? 0;
                    idx = (uint)(resumeLen / bs);
                    off = resumeLen;
                    fs.Seek((long)off, SeekOrigin.Begin);
                    progress?.Invoke((long)off, size);
                    continue;
                }
                catch (Exception rex)
                {
                    throw new IOException($"ERF 上传重连失败 {rel}: {rex.Message}", rex);
                }
            }
            off += (ulong)n; idx++;
            progress?.Invoke((long)off, size);
        }

        fs.Seek(0, SeekOrigin.Begin);
        string hash = Hashing.Xxh3Hex(fs);
        try
        {
            var close = client.WriteCloseAsync(aid, hash, (ulong)size, token).GetAwaiter().GetResult();
            if (!close.IsOk) throw new IOException($"ERF 校验失败 {rel}: [0x{close.Code:X4}] {close.Message}");
        }
        catch (IOException) when (reconnects < MaxReconnects)
        {
            // WRITE_CLOSE 也可能因连接断而失败：同样挂回旧账本重试一次。
            string oldSession = client.SessionId;
            var (newClient, _) = _mgr.ReconnectAfterInterrupt(oldSession);
            client = newClient; reconnects++;
            var close = client.WriteCloseAsync(aid, hash, (ulong)size, token).GetAwaiter().GetResult();
            if (!close.IsOk) throw new IOException($"ERF 校验失败（重连后）{rel}: [0x{close.Code:X4}] {close.Message}");
        }
    }

    private void EnsureParentDirs(ErfProtoClient client, string rel)
    {
        int slash = rel.LastIndexOf('/');
        if (slash <= 0) return;
        string cur = "";
        foreach (var p in rel[..slash].Split('/'))
        {
            cur = cur.Length == 0 ? p : cur + "/" + p;
            ulong aid = (ulong)Interlocked.Increment(ref _aid);
            var r = client.MkdirAsync(cur, 493, aid).GetAwaiter().GetResult();   // 幂等：已存在回 OK
            if (!r.IsOk) throw new IOException($"ERF 建目录失败 {cur}: [0x{r.Code:X4}] {r.Message}");
        }
    }

    public void Dispose()
    {
        _mgr.Dispose();
        _sftp.Dispose();
    }
}