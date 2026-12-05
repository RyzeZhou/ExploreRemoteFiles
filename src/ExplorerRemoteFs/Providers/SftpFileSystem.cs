using ExplorerRemoteFs.Config;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
using System.IO;

namespace ExplorerRemoteFs.Providers;

/// <summary>
/// SFTP Provider（基于 SSH.NET，MIT）。提供 POSIX 语义：mode / uid / gid / symlink。
///
/// 线程安全（2026-11-15 海量树复制崩溃修复）：SSH.NET 的 SftpClient **非线程安全**，
/// 原来单连接被并发共打（getr 的 Parallel.ForEach / 并发 LIST）会损坏运行时状态
/// （CLR 0x80131506 / native AV）。现拆成两条独立连接 + 各自的锁：
///   · 元数据连接 _client  + _metaLock：List/Stat/改名/删除/权限等短操作;
///   · 传输连接   _xferClient + _xferLock：Upload/Download/Copy 等长操作。
/// 同类操作串行（不再共打一个 client），元数据与传输互不阻塞（不同连接），
/// 每实例连接数有界（2），不再随并发膨胀成连接风暴。锁可重入（Monitor），
/// 故公开方法与其内部 helper 嵌套加同一把锁不会死锁。
/// </summary>
public sealed class SftpFileSystem : IRemoteFileSystem
{
    private readonly ConnectionConfig _config;
    private readonly object _metaLock = new();
    private readonly object _xferLock = new();

    /// <summary>
    /// 进目录时同步判定"符号链接是不是目录"的预算。正常链接几毫秒就回来；目标在
    /// 另一块盘、或挂在不可达的挂载点上时会一直等到 OperationTimeout（15s），
    /// 把整次列目录拖成 20 秒（2026-12-05 实测：AIprotein/冷盘归档 = 19.7s，
    /// 同目录普通文件 0.37s）。
    ///
    /// 现在的口径**不是"超时就当坏链接"**，而是"先退化为文件、标记未解析、后台再补"
    /// （用户 2026-12-05 拍板：决定权交给用户，别替他把链接判死）。250ms 是给局域网
    /// 正常链接的余量（实测正常链接 1-5ms）；网络更慢可以用环境变量 ERF_SYMLINK_PROBE_MS
    /// 放大（运维后门），但记住这个预算是**每条慢链接**都要付的。
    /// </summary>
    private static readonly TimeSpan SymlinkProbeTimeout = ReadSymlinkProbeTimeout();

    private static TimeSpan ReadSymlinkProbeTimeout()
    {
        const int DefaultMs = 250;
        try
        {
            string? raw = Environment.GetEnvironmentVariable("ERF_SYMLINK_PROBE_MS");
            if (int.TryParse(raw, out int ms) && ms >= 50 && ms <= 60000) return TimeSpan.FromMilliseconds(ms);
        }
        catch { /* 环境变量读不到就用默认值 */ }
        return TimeSpan.FromMilliseconds(DefaultMs);
    }
    private SftpClient? _client;
    private SftpClient? _xferClient;

    public SftpFileSystem(ConnectionConfig config)
    {
        _config = config;
    }

    public string DisplayName => $"SFTP {_config.Username}@{_config.Host}:{_config.EffectivePort}";

    public void EnsureConnected()
    {
        lock (_metaLock)
        {
            if (_client is { IsConnected: true }) return;

            _client?.Dispose();

            _client = CreateClient();
            _client.ConnectionInfo.Timeout = TimeSpan.FromSeconds(10);
            _client.OperationTimeout = TimeSpan.FromSeconds(15);
            _client.Connect();
            Utils.ShellLog.Write($"SFTP connected: {DisplayName}");
        }
    }

    /// <summary>传输专用连接：与元数据连接隔离，下载/上传期间不阻塞浏览。</summary>
    private void EnsureXferConnected()
    {
        lock (_xferLock)
        {
            if (_xferClient is { IsConnected: true }) return;

            _xferClient?.Dispose();

            _xferClient = CreateClient();
            _xferClient.ConnectionInfo.Timeout = TimeSpan.FromSeconds(10);
            // 传输连接的逐操作超时可配置（默认 300s）：NAS 侧中途停顿 >15s 不能让大文件
            // 下载直接失败（2026-11-28 修复 502MB "Operation has timed out"）。
            // 元数据连接 _client 仍保持 15s，浏览/Stat 该快速失败时就快速失败。
            _xferClient.OperationTimeout = TimeSpan.FromSeconds(
                _config.SftpTransferTimeoutSeconds ?? 300);
            _xferClient.Connect();
            Utils.ShellLog.Write($"SFTP xfer connected: {DisplayName}");
        }
    }

    private SftpClient CreateClient()
    {
        if (!string.IsNullOrEmpty(_config.PrivateKeyPath))
        {
            var keyFile = new PrivateKeyFile(_config.PrivateKeyPath);
            return new SftpClient(_config.Host, _config.EffectivePort, _config.Username, keyFile);
        }

        return new SftpClient(_config.Host, _config.EffectivePort, _config.Username, _config.Password ?? "");
    }

    public IReadOnlyList<RemoteEntry> List(string path)
    {
        lock (_metaLock)
        {
            EnsureConnected();
            if (_client is null) return Array.Empty<RemoteEntry>();

            EnsureServerOffset();

            var result = new List<RemoteEntry>();
            IEnumerable<ISftpFile> files;
            try
            {
                files = _client.ListDirectory(path);
            }
            catch (SftpPathNotFoundException)
            {
                return result;
            }

            // 一条链接把预算耗光之后，这条连接上可能还挂着一个没回来的响应；继续用它去问
            // 下一条链接，会把"上一个的迟到应答"当成"这一个的答案"。所以一旦超时就停止探测，
            // 后面的链接一律按未解析出屏，这次请求结束后再丢弃连接（下次 EnsureConnected 重建）。
            bool probePoisoned = false;
            foreach (var f in files)
            {
                if (f.Name is "." or "..") continue;

                var isDir = f.IsDirectory;
                bool isLink = f.IsSymbolicLink;
                bool dangling = false;
                bool unresolved = false;
                if (isLink && probePoisoned)
                {
                    unresolved = true;   // 本轮不再问，交给后台/双击
                }
                else if (isLink)
                {
                    // **链接的 isdir 来自链接自身的 lstat，永远是 false** —— 于是"链接到目录"
                    // 在列里变成一个没有扩展名的普通文件：没有 SFGAO_FOLDER、类型走文件分支、
                    // 图标按扩展名查（用户 2026-10-11 报的现象）。Explorer 与 WinSCP 的语义都是
                    // **跟随目标**，所以这里对链接补一次 stat（SSH_FXP_STAT 跟随符号链接）。
                    // 只有链接多这一趟往返，普通条目一次 LIST 就够。
                    //
                    // 但跟随可能极慢（见 SymlinkProbeTimeout 的注释）：单独用短超时；一旦超时，
                    // 那条请求可能还挂在服务端，继续复用连接会让**下一个**请求读到迟到的响应
                    // （序号错位），所以干脆丢弃并重连 —— 0.3s 的代价换整个目录能立刻打开。
                    var savedTimeout = _client.OperationTimeout;
                    try
                    {
                        _client.OperationTimeout = SymlinkProbeTimeout;
                        isDir = _client.GetAttributes(f.FullName).IsDirectory;
                    }
                    catch (SshOperationTimeoutException)
                    {
                        // 预算内问不出来：**不判死**，标记"未解析"先当文件出屏。
                        // 后台（服务侧）会用一条独立连接以正常超时再试一次，
                        // 成功就把缓存改回目录；用户双击时也会被问"要不要继续解析"。
                        // 这里不重连：重连一次 SSH 握手 ~1.3s，比省下的探测还贵，
                        // 反而让"打开目录"更慢。连接标记为污染，本轮不再用。
                        unresolved = true;
                        probePoisoned = true;
                    }
                    catch { dangling = true; /* 断链：保持"文件"，与 Windows 显示坏链接的口径一致 */ }
                    finally
                    {
                        if (_client is not null)
                        {
                            try { _client.OperationTimeout = savedTimeout; } catch { }
                        }
                    }
                }
                result.Add(new RemoteEntry
                {
                    Name = f.Name,
                    Path = f.FullName,
                    IsDirectory = isDir,
                    IsSymlink = f.IsSymbolicLink,
                    SymlinkDangling = dangling,
                    SymlinkUnresolved = unresolved,
                    Mode = FormatMode(f, isDir, f.IsSymbolicLink),
                    // SSH.NET 只给数字 UserId/GroupId（协议本身就是这样），账户名要自己解析：
                    // 读 /etc/passwd 与 /etc/group 建 uid/gid → 名字 的映射（带缓存），
                    // 取不到名字就留空，由 OwnerDisplay 退回显示数字。
                    Owner = LookupUser(f.UserId),
                    Group = LookupGroup(f.GroupId),
                    Uid = f.UserId >= 0 ? f.UserId : -1,
                    Gid = f.GroupId >= 0 ? f.GroupId : -1,
                    Size = f.Length,
                    LastWriteTime = ToUtc(f.LastWriteTime),
                    ServerUtcOffsetMinutes = ServerOffsetMinutes,
                    SymlinkTarget = null
                });
            }

            if (probePoisoned)
            {
                // 迟到响应可能还在路上，这条连接不能再给别人用；下次 EnsureConnected 重建。
                // Dispose 放到后台：SSH.NET 断开时要等 socket 收尾，实测同步 Dispose 会让
                // 这次列目录多等约 1 秒（50ms 探测预算 → 1.42s，无链接目录 0.33s）。
                // 列表内容已经取全，没理由为了关一条连接再拖住一次打开。
                var dead = _client;
                _client = null;
                _ = System.Threading.Tasks.Task.Run(() =>
                {
                    try { dead?.Dispose(); } catch { /* ignore */ }
                });
            }
            return result;
        }
    }

    // 链接目标（readlink）：SSH.NET 2026.0.0.1 既没有 SftpClient.GetLink、SftpFile 也不暴露
    // LinkPath —— 想要目标文本得下沉到 ISftpSession。目前全链没有任何地方读 SymlinkTarget
    //（属性页将来显示链接目标时再补），所以两处都填 null。
    // 注意别再往里填 f.FullName —— 那是链接**自己**的路径，不是目标（原来就是这么错的）。

    /// <summary>
    /// SSH.NET 的 <c>SftpFileAttributes.LastWriteTime</c> 实测是**本地时间的字面值**
    /// （Kind=Local/Unspecified，值已经由 SSH.NET 从协议里的 Unix 秒本地化过），
    /// 这里统一成 UTC 时刻：否则下游 <c>ToUniversalTime()</c> 会按 Kind 各自解释，
    /// 同一条链路（CLI 直出 vs 桥接转 epoch 再由 DLL 本地化）会得出两种结果。
    /// </summary>
    private static DateTime ToUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc
            ? value
            : DateTime.SpecifyKind(value, DateTimeKind.Local).ToUniversalTime();

    // ── 服务器时区偏移（站点里手工填的优先，其次进程内探测到的）────────────────
    private int? _serverOffset;
    private bool _offsetProbed;

    private int? ServerOffsetMinutes => _config.ServerUtcOffsetMinutes ?? _serverOffset;

    /// <inheritdoc />
    public int? ProbeServerUtcOffset()
    {
        lock (_metaLock)
        {
            if (_config.ServerUtcOffsetMinutes.HasValue) return _config.ServerUtcOffsetMinutes;
            if (_offsetProbed) return _serverOffset;
            _offsetProbed = true;
            _serverOffset = ProbeTimeZoneFile();
            if (_serverOffset.HasValue) ServerOffsetStore.Persist(_config, _serverOffset.Value);
            return _serverOffset;
        }
    }

    private void EnsureServerOffset() => ProbeServerUtcOffset();

    /// <summary>
    /// SFTP 协议本身不传服务器时区。Debian/Ubuntu（含 WSL）的 /etc/timezone 是纯文本 IANA 名，
    /// .NET 6+ 在 Windows 上也能直接解析 IANA id。取不到就返回 null —— 由用户在站点里手工填。
    /// 注意：SFTP 的时间正确性**不依赖**这个值（协议给的是 Unix 秒，绝对时刻），
    /// 它只影响「按服务器时区显示」这一口径。
    /// </summary>
    private int? ProbeTimeZoneFile()
    {
        EnsureConnected();
        if (_client is null) return null;
        try
        {
            using var buffer = new MemoryStream();
            _client.DownloadFile("/etc/timezone", buffer);
            var name = System.Text.Encoding.UTF8.GetString(buffer.ToArray()).Trim();
            if (string.IsNullOrWhiteSpace(name)) return null;
            return (int)TimeZoneInfo.FindSystemTimeZoneById(name).GetUtcOffset(DateTime.UtcNow).TotalMinutes;
        }
        catch { return null; }
    }

    // ── uid/gid → 账户名映射 ────────────────────────────────────────────────
    // SFTP 协议只传数字 uid/gid（SSH.NET 的 UserId/GroupId），账户名必须自己解析。
    // 做法：读远端的 /etc/passwd 与 /etc/group（都是几 KB 的小文件），解析成映射表并缓存。
    // 失败一律静默（列里退回显示数字），绝不让"拿不到名字"影响目录列举本身。
    private Dictionary<int, string>? _userNames;
    private Dictionary<int, string>? _groupNames;
    private DateTime _idMapLoadedUtc = DateTime.MinValue;
    private static readonly TimeSpan IdMapTtl = TimeSpan.FromMinutes(10);

    private static string? Lookup(Dictionary<int, string>? map, int id)
    {
        if (map is null || id < 0) return null;
        return map.TryGetValue(id, out var name) ? name : null;
    }

    private string? LookupUser(int uid)
    {
        EnsureIdMaps();
        return Lookup(_userNames, uid);
    }

    private string? LookupGroup(int gid)
    {
        EnsureIdMaps();
        return Lookup(_groupNames, gid);
    }

    private void EnsureIdMaps()
    {
        if (_userNames is not null && DateTime.UtcNow - _idMapLoadedUtc < IdMapTtl) return;
        var users = new Dictionary<int, string>();
        var groups = new Dictionary<int, string>();
        try { ParseIdFile("/etc/passwd", users, nameIndex: 0, idIndex: 3); }
        catch (Exception ex) { Utils.ShellLog.Write($"SFTP /etc/passwd map failed: {ex.Message}"); }
        try { ParseIdFile("/etc/group", groups, nameIndex: 0, idIndex: 2); }
        catch (Exception ex) { Utils.ShellLog.Write($"SFTP /etc/group map failed: {ex.Message}"); }
        _userNames = users;
        _groupNames = groups;
        _idMapLoadedUtc = DateTime.UtcNow;
        Utils.ShellLog.Write($"SFTP id map: users={users.Count} groups={groups.Count}");
    }

    /// <summary>解析 passwd/group 这类 "name:x:id:..." 的冒号分隔文件。</summary>
    private void ParseIdFile(string remotePath, Dictionary<int, string> into, int nameIndex, int idIndex)
    {
        EnsureConnected();
        if (_client is null) return;
        using var ms = new MemoryStream();
        _client.DownloadFile(remotePath, ms);         // 几 KB；不存在会抛，由调用方吞掉
        if (ms.Length == 0 || ms.Length > 4 * 1024 * 1024) return;   // 防御：异常大的文件不解析
        ms.Position = 0;
        using var reader = new StreamReader(ms, System.Text.Encoding.UTF8);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0 || line[0] == '#') continue;
            var parts = line.Split(':');
            if (parts.Length <= Math.Max(nameIndex, idIndex)) continue;
            if (!int.TryParse(parts[idIndex], out int id)) continue;
            var name = parts[nameIndex];
            if (name.Length > 0) into[id] = name;
        }
    }

    /// <summary>ISftpFile 权限布尔属性 → "drwxr-xr-x" 风格字符串。</summary>
    private static string FormatMode(ISftpFile f, bool isDir, bool isSymlink)
    {
        var sb = new System.Text.StringBuilder(10);
        sb.Append(isSymlink ? 'l' : isDir ? 'd' : '-');
        sb.Append(f.OwnerCanRead ? 'r' : '-');
        sb.Append(f.OwnerCanWrite ? 'w' : '-');
        sb.Append(f.OwnerCanExecute ? 'x' : '-');
        sb.Append(f.GroupCanRead ? 'r' : '-');
        sb.Append(f.GroupCanWrite ? 'w' : '-');
        sb.Append(f.GroupCanExecute ? 'x' : '-');
        sb.Append(f.OthersCanRead ? 'r' : '-');
        sb.Append(f.OthersCanWrite ? 'w' : '-');
        sb.Append(f.OthersCanExecute ? 'x' : '-');
        return sb.ToString();
    }

    public void Delete(string path)
    {
        lock (_metaLock)
        {
            EnsureConnected();
            if (_client is null) return;
            // **unlink 优先，失败才 rmdir** —— 这才是 Linux 的删除语义（不跟随符号链接）。
            // 原来先 GetAttributes 判目录/文件，而那个调用是**跟随**语义（2026-10-11 实测：
            // 链接指向目录时它返回 IsDirectory=true），于是删一个软链接会被送去
            // SSH_FXP_RMDIR —— 轻则报 ENOTDIR 删不掉，重则语义完全跑偏。
            // unlink 对"符号链接本身"永远是正确答案：删的是链接，不是目标。
            // 真目录走 unlink 必然失败，落回 rmdir；空/非空由 rmdir 自己报错，不吞。
            try { _client.DeleteFile(path); }
            catch { _client.DeleteDirectory(path); }
            Utils.ShellLog.Write($"SFTP deleted: {path}");
        }
    }

    public void Rename(string from, string to)
    {
        lock (_metaLock)
        {
            EnsureConnected();
            if (_client is null) return;
            _client.RenameFile(from, to);
            Utils.ShellLog.Write($"SFTP renamed: {from} -> {to}");
        }
    }

    public void CreateDirectory(string path)
    {
        lock (_metaLock)
        {
            EnsureConnected();
            if (_client is null) return;
            _client.CreateDirectory(path);
            Utils.ShellLog.Write($"SFTP mkdir: {path}");
        }
    }

    public void CreateEmptyFile(string path)
    {
        lock (_metaLock)
        {
            EnsureConnected();
            if (_client is null) return;
            // CreateNew asks the SFTP server to reject an existing path.  This is
            // intentionally not UploadFile: a new-file command must never
            // truncate an existing remote document.
            using var stream = _client.Open(path, FileMode.CreateNew, FileAccess.Write);
            Utils.ShellLog.Write($"SFTP touch: {path}");
        }
    }

    // SFTP 断点续传：resume=true 且本地已有比远端短的半截文件时走 DownloadResumed
    //（带偏移随机读）；否则全量重下。参见下方两个 Download 分支的注释。
    public void Download(string remotePath, string localPath, Action<long, long>? progress = null, bool resume = false,
                         CancellationToken token = default)
    {
        lock (_xferLock)
        {
            token.ThrowIfCancellationRequested();
            EnsureXferConnected();
            if (_xferClient is null) return;
            long total = 0;
            try { total = _xferClient.GetAttributes(remotePath).Size; } catch { }

            // 断点续传：只有在"本地已有半截文件"且"它比远端短"时才接上。
            // 本地不比远端短（相等或更长）说明远端文件换过、或者上一轮其实写完了 —— 重下更安全。
            // 注意 SFTP 与 FTP 的差别：FTP 靠 REST 让服务器从头跳到断点，SFTP 没有这个命令，
            // 靠的是协议本身支持带偏移的随机读（SftpFileStream.Seek）。
            long offset = 0;
            if (resume)
            {
                try { offset = new FileInfo(localPath).Length; } catch { }
                if (offset >= total) offset = 0;
            }

            if (offset > 0)
                DownloadResumed(remotePath, localPath, offset, total, progress, token);
            else
                DownloadFresh(remotePath, localPath, total, progress, token);

            progress?.Invoke(new FileInfo(localPath).Length, new FileInfo(localPath).Length);
            Utils.ShellLog.Write($"SFTP get: {remotePath} -> {localPath}" +
                                 (offset > 0 ? $" (resumed at {offset})" : ""));
        }
    }

    /// <summary>全量下载：交给 SSH.NET 自己的异步实现（这条路已经过实机验证）。</summary>
    private void DownloadFresh(string remotePath, string localPath, long total,
                               Action<long, long>? progress, CancellationToken token)
    {
        // 本地临时文件必须以**共享读**方式打开：Shell 扩展在下载进行中就要读它
        // （边下边读）。File.Create 默认 FileShare.None，扩展侧会拿到
        // ERROR_SHARING_VIOLATION(32)，表现为"磁盘操作失败"。
        using var fs = new FileStream(localPath, FileMode.Create, FileAccess.Write,
                                      FileShare.Read | FileShare.Write | FileShare.Delete);
        try
        {
            // 取消走 API 自己的 CancellationToken，**绝不能**在进度回调里抛异常：
            // SSH.NET 的同步 DownloadFile 把回调丢到线程池执行（内部 ThreadPoolProgress
            // + 写死 CancellationToken.None），回调里抛 OperationCanceledException 会变成
            // 线程池未处理异常、直接终止常驻服务进程（2026-09-20 用户实测："点取消后服务
            // 程序崩溃"），而且那个回调也取消不了下载、只会炸进程。
            // 异步重载把 token 交给 SFTP 请求本身：取消时 ReadAsync/WriteAsync 抛出的 OCE
            // 回到 GetResult() 的调用线程，由上层按"用户取消"处理；进度回调只负责上报
            // （以及服务侧的暂停闸门），经 SafeProgress 包装后永不抛出。
            IProgress<DownloadFileProgressReport>? reporter = progress is null
                ? null
                : new SafeProgress<DownloadFileProgressReport>(r => progress((long)r.TotalBytesDownloaded, total));
            _xferClient!.DownloadFileAsync(remotePath, fs, reporter, token).GetAwaiter().GetResult();
        }
        catch
        {
            // 中断/失败：删掉半截文件，别让它被当成"下载完成"
            try { fs.Dispose(); File.Delete(localPath); } catch { }
            throw;
        }
    }

    /// <summary>断点续传：SFTP 支持带偏移的随机读，从本地已有长度处接上。
    ///
    /// 与全量下载的关键差别：**失败时不删本地文件** —— 那半截文件正是下一次续传的依据。
    /// 上层用 <c>ResumeStore</c> 记录"这次传输被打断过"，所以它不会被误当成"下载完成"；
    /// 这也正是 FTP 那条路当前存在的矛盾（FTP 在 catch 里无条件 File.Delete，
    /// 于是 Resume 模式实际上永远从 0 开始）—— 这里不重复那个错误。</summary>
    private void DownloadResumed(string remotePath, string localPath, long offset, long total,
                                 Action<long, long>? progress, CancellationToken token)
    {
        using var remote = _xferClient!.OpenRead(remotePath);
        remote.Seek(offset, SeekOrigin.Begin);
        using var fs = new FileStream(localPath, FileMode.Open, FileAccess.Write,
                                      FileShare.Read | FileShare.Write | FileShare.Delete);
        fs.Seek(offset, SeekOrigin.Begin);

        byte[] buffer = new byte[81920];
        long done = offset;
        int n;
        while ((n = remote.Read(buffer, 0, buffer.Length)) > 0)
        {
            // 取消检查放在**读写循环**里，而不是进度回调里 —— 回调抛异常会变成线程池
            // 未处理异常、直接带走常驻服务进程（见 DownloadFresh 的长注释）。
            token.ThrowIfCancellationRequested();
            fs.Write(buffer, 0, n);
            done += n;
            progress?.Invoke(done, total > 0 ? total : done);
        }
        fs.Flush();
    }

    /// <summary>直传流：把远程文件**直接**写进给定的输出流（服务侧往命名管道里吐，
    /// 不再落本地临时文件）。目标文件由 Explorer 直接写 —— 省掉一次完整拷贝和一份磁盘占用。</summary>
    public void DownloadToStream(string remotePath, Stream output, Action<long, long>? progress = null,
                                 CancellationToken token = default)
    {
        lock (_xferLock)
        {
            token.ThrowIfCancellationRequested();
            EnsureXferConnected();
            if (_xferClient is null) return;
            long total = 0;
            try { total = _xferClient.GetAttributes(remotePath).Size; } catch { }
            IProgress<DownloadFileProgressReport>? reporter = progress is null
                ? null
                : new SafeProgress<DownloadFileProgressReport>(r => progress((long)r.TotalBytesDownloaded, total));
            _xferClient.DownloadFileAsync(remotePath, output, reporter, token).GetAwaiter().GetResult();
            Utils.ShellLog.Write($"SFTP stream: {remotePath}");
        }
    }

    /// <summary>正常 Stat：链接跟随用连接自身的 OperationTimeout（15s）。</summary>
    public RemoteEntry? Stat(string path) => StatCore(path, null);

    /// <summary>带预算的 Stat：双击前"这个链接到底能不能打开"的快判（见接口注释）。</summary>
    public RemoteEntry? Stat(string path, TimeSpan probeBudget) => StatCore(path, probeBudget);

    private RemoteEntry? StatCore(string path, TimeSpan? probeBudget)
    {
        long t0 = Environment.TickCount64;
        lock (_metaLock)
        {
            EnsureConnected();
            if (_client is null) return null;

            // 预算要罩住**两次**调用，不只是跟随那一次。
            // 实测（2026-12-05，WSL-ERF:/home/zhou/AI_work/AIprotein/冷盘归档）：
            // 第一次 GetAttributes 就要 9.4 秒 —— SSH.NET 发的是跟随语义的 STAT，
            // 服务器在 lstat 阶段就卡在那块没挂上的盘上。只给"跟随"设预算等于没设：
            // 用户双击后仍要干等十几秒。普通文件这一趟是 0ms，所以预算不影响正常路径。
            var savedTimeout = _client.OperationTimeout;
            if (probeBudget is { } budget) _client.OperationTimeout = budget;
            try
            {
                SftpFileAttributes a;
                try { a = _client.GetAttributes(path); }
                catch (SftpPathNotFoundException) { return null; }
                catch (SshOperationTimeoutException)
                {
                    // 连"这是什么"都问不出来。如实报未解析，不谎报成文件、也不判成断链：
                    // 双击路径据此把决定权交给用户（open -> 问一句 -> 才用 15s 去等）。
                    return UnresolvedEntry(path);
                }
                long t1 = Environment.TickCount64;

                EnsureServerOffset();
                long t2 = Environment.TickCount64;
                bool isDir = a.IsDirectory;
                bool isLink = a.IsSymbolicLink;
                bool dangling = false;
                bool unresolved = false;
                // 与 List 同一条纪律：链接自身 lstat 的 isdir 恒假，要跟随目标才知道它指向目录还是文件。
                // 默认用正常超时（15s）——"用户主动等我一个结果"配得上这个等待；
                // 双击前的快判则传 budget 进来（见上）。
                if (isLink)
                {
                    try { isDir = _client.GetAttributes(path).IsDirectory; }
                    catch (SshOperationTimeoutException) { unresolved = true; }
                    catch { dangling = true; }
                }
                string trimmed = path.TrimEnd('/');
                if (Environment.GetEnvironmentVariable("ERF_STAT_TRACE") == "1")
                {
                    try
                    {
                        File.AppendAllText(Path.Combine(Path.GetTempPath(), "rfs-open.log"),
                            $"STAT '{path}' lstat={t1 - t0}ms offset={t2 - t1}ms follow={Environment.TickCount64 - t2}ms budget={probeBudget?.TotalMilliseconds ?? 15000:N0}{Environment.NewLine}");
                    }
                    catch { }
                }
                int slash = trimmed.LastIndexOf('/');

                return new RemoteEntry
                {
                    Name = slash >= 0 ? trimmed[(slash + 1)..] : trimmed,
                    Path = path,
                    IsDirectory = isDir,
                    IsSymlink = isLink,
                    SymlinkDangling = dangling,
                    SymlinkUnresolved = unresolved,
                    Mode = FormatMode(a, isDir, isLink),
                    Owner = LookupUser(a.UserId),
                    Group = LookupGroup(a.GroupId),
                    Uid = a.UserId,
                    Gid = a.GroupId,
                    Size = (long)a.Size,
                    // 与 List 走同一条归一：SSH.NET 的时间戳实测是"本地时间的字面值"，
                    // 这里若直接用会让同一条链路出现两种结果。
                    LastWriteTime = ToUtc(a.LastWriteTime),
                    ServerUtcOffsetMinutes = ServerOffsetMinutes,
                    SymlinkTarget = null
                };
            }
            finally
            {
                if (_client is not null) _client.OperationTimeout = savedTimeout;
            }
        }
    }

    /// <summary>连属性都问不出来时的兜底条目：名字/路径确定，类型未知。</summary>
    private static RemoteEntry UnresolvedEntry(string path)
    {
        string trimmed = path.TrimEnd('/');
        int slash = trimmed.LastIndexOf('/');
        return new RemoteEntry
        {
            Name = slash >= 0 ? trimmed[(slash + 1)..] : trimmed,
            Path = path,
            IsSymlink = true,          // 只有链接会这样卡住；标上让双击去问，而不是直接下载
            SymlinkUnresolved = true,
            Uid = -1,
            Gid = -1
        };
    }

    public void SetTimes(string path, DateTime utcLastWrite)
    {
        lock (_metaLock)
        {
            EnsureConnected();
            if (_client is null) return;
            var a = _client.GetAttributes(path);
            a.LastWriteTimeUtc = utcLastWrite;
            _client.SetAttributes(path, a);
            Utils.ShellLog.Write($"SFTP settime: {path} = {utcLastWrite:O}");
        }
    }

    /// <summary>与 FormatMode(ISftpFile,...) 同一套规则。两份重载存在的原因：
    /// List 拿到的是 ISftpFile、Stat 拿到的是 SftpFileAttributes，两者属性同名但类型无关。</summary>
    private static string FormatMode(SftpFileAttributes a, bool isDir, bool isLink)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(isLink ? 'l' : isDir ? 'd' : '-');
        sb.Append(a.OwnerCanRead ? 'r' : '-');
        sb.Append(a.OwnerCanWrite ? 'w' : '-');
        sb.Append(a.OwnerCanExecute ? 'x' : '-');
        sb.Append(a.GroupCanRead ? 'r' : '-');
        sb.Append(a.GroupCanWrite ? 'w' : '-');
        sb.Append(a.GroupCanExecute ? 'x' : '-');
        sb.Append(a.OthersCanRead ? 'r' : '-');
        sb.Append(a.OthersCanWrite ? 'w' : '-');
        sb.Append(a.OthersCanExecute ? 'x' : '-');
        return sb.ToString();
    }

    public void Upload(string localPath, string remotePath, Action<long, long>? progress = null, bool resume = false,
                       CancellationToken token = default, Action? waitWhilePaused = null)
    {
        lock (_xferLock)
        {
            token.ThrowIfCancellationRequested();
            EnsureXferConnected();
            if (_xferClient is null) return;

            // 原子上传：先写 <name>.erf-part，成功后再改名成正式名。
            // 为什么必须这样 —— 中断会留下一个**半截文件**；如果它就叫正式名，对端
            // （尤其是同步扫描）会把它当成"完整的新版本"，那比直接失败更糟。
            // 顺带：断点续传写在 .part 上语义也更自然 —— 半成品永远不叫正式名。
            string partPath = remotePath + ".erf-part";
            long resumedAt = 0;
            try
            {
                resumedAt = UploadCore(localPath, partPath, progress, resume, token, waitWhilePaused);
                // 落地：SSH_FXP_RENAME 在多数服务器上**拒绝覆盖已存在的目标**，
                // 所以先删再改名（中间有一瞬目标不存在，这是该协议下的常规做法）。
                try { _xferClient.DeleteFile(remotePath); } catch { /* 本来就不存在 */ }
                _xferClient.RenameFile(partPath, remotePath);
            }
            catch
            {
                // **不删** .erf-part：那半截文件正是下次续传的依据（与 DownloadResumed 同一条理由）。
                // 它不叫正式名，对端/同步扫描不会把它当成"完整的新版本"，原子上传的初衷仍然成立；
                // 下次若是全量重传，FileMode.Create 会把它截断，不会串味。
                throw;
            }
            Utils.ShellLog.Write($"SFTP put: {localPath} -> {remotePath}" +
                                 (resumedAt > 0 ? $" (resumed at {resumedAt})" : ""));
        }
    }

    /// <summary>上传，返回本次实际续传的字节数（0 = 全量）。</summary>
    private long UploadCore(string localPath, string remotePath, Action<long, long>? progress, bool resume,
                            CancellationToken token, Action? waitWhilePaused)
    {
        long total = 0;
        try { total = new FileInfo(localPath).Length; } catch { }

        // SFTP 没有 FTP 的 REST 命令：续传靠的是 SSH_FXP_WRITE **本身就带 offset**，
        // 所以远端流 seek 到已有长度、本地流 seek 到同一处，接着拷就是续传
        //（与下载侧同理：FTP 让服务器跳，SFTP 客户端自己定位）。
        // 只在"远端确实有半截、且比源文件短"时接上；不比源文件短就说明源换过了，全量更安全。
        long offset = 0;
        if (resume)
        {
            try { offset = _xferClient!.GetAttributes(remotePath)?.Size ?? 0; } catch { offset = 0; }
            if (offset <= 0 || offset >= total) offset = 0;
        }
        if (offset > 0)
        {
            UploadResumed(localPath, remotePath, offset, total, progress, token, waitWhilePaused);
            progress?.Invoke(total, total);
            return offset;
        }

        using Stream fs = new PausableReadStream(File.OpenRead(localPath), waitWhilePaused);
        // 与 Download 同理：同步 UploadFile 把回调丢到线程池执行、写死 CancellationToken.None，
        // 回调里抛异常会终止宿主进程。改走带 token 的异步重载；进度回调经 SafeProgress 永不抛出。
        IProgress<UploadFileProgressReport>? reporter = progress is null
            ? null
            : new SafeProgress<UploadFileProgressReport>(r => progress((long)r.TotalBytesUploaded, total));
        _xferClient!.UploadFileAsync(fs, remotePath, true /* canOverride */, reporter, token)
                .GetAwaiter().GetResult();
        progress?.Invoke(total, total);
        return 0;
    }

    /// <summary>断点续传：从远端 <c>.erf-part</c> 已有长度处接着写。</summary>
    private void UploadResumed(string localPath, string remotePath, long offset, long total,
                               Action<long, long>? progress, CancellationToken token, Action? waitWhilePaused)
    {
        // OpenOrCreate 而不是 Create —— Create 会截断远端文件，半截成果就白留了。
        using var remote = _xferClient!.Open(remotePath, FileMode.OpenOrCreate, FileAccess.Write);
        remote.Seek(offset, SeekOrigin.Begin);
        // 暂停闸门照旧挂在**输入流**上（进度回调里等会卡死会话消息线程，见 PausableReadStream）。
        using Stream fs = new PausableReadStream(File.OpenRead(localPath), waitWhilePaused);
        fs.Seek(offset, SeekOrigin.Begin);

        byte[] buffer = new byte[81920];
        long done = offset;
        int n;
        while ((n = fs.Read(buffer, 0, buffer.Length)) > 0)
        {
            // 取消检查放在读写循环里，不放进度回调（回调抛异常会带走常驻服务进程）。
            token.ThrowIfCancellationRequested();
            remote.Write(buffer, 0, n);
            done += n;
            progress?.Invoke(done, total);
        }
    }

    public void SetPermissions(string path, int mode)
    {
        lock (_metaLock)
        {
            EnsureConnected();
            if (_client is null) return;
            // mode 是八进制数值（如 0640 的数值 416）。SSH.NET 的 ChangePermissions 把
            // 传入值按十进制 ToString 发给服务器（服务器按八进制解释），
            // 所以这里必须还原为"八进制字符串的十进制形式"（640 → 传 640）。
            short wire = (short)int.Parse(Convert.ToString(mode, 8));
            _client.ChangePermissions(path, wire);
            Utils.ShellLog.Write($"SFTP chmod: {path} = {Convert.ToString(mode, 8)}");
        }
    }

    public void SetOwner(string path, string? user, string? group)
    {
        lock (_metaLock)
        {
            EnsureConnected();
            if (_client is null) return;
            // SFTP 协议（SSH_FXP_SETSTAT）只能写数字 uid/gid，所以**名字必须自己解析**：
            // 用 /etc/passwd、/etc/group 反查（与列里显示的 Owner/Group 用的是同一张缓存表）。
            // 纯数字一律原样透传：root 可以指定一个在 passwd 里还没有名字的 ID。
            var attrs = _client.GetAttributes(path)
                ?? throw new InvalidOperationException($"No such file: {path}");
            bool changed = false;
            if (!string.IsNullOrEmpty(user))
            {
                attrs.UserId = (int)ResolveOwnerId(user!, isUser: true);
                changed = true;
            }
            if (!string.IsNullOrEmpty(group))
            {
                attrs.GroupId = (int)ResolveOwnerId(group!, isUser: false);
                changed = true;
            }
            if (changed) _client.SetAttributes(path, attrs);
            Utils.ShellLog.Write($"SFTP chown: {path} user={user} group={group}");
        }
    }

    /// <summary>
    /// 名字或数字 → uid/gid。数字直接返回；名字用远端 /etc/passwd、/etc/group 反查，
    /// 查不到就抛出**可读**错误（而不是丢一个 "UID must be numeric"）。
    /// </summary>
    private uint ResolveOwnerId(string token, bool isUser)
    {
        if (uint.TryParse(token, out uint numeric)) return numeric;

        EnsureIdMaps();                                  // 首次调用时拉 /etc/passwd、/etc/group
        var map = isUser ? _userNames : _groupNames;
        if (map is not null)
        {
            foreach (var kv in map)
                if (string.Equals(kv.Value, token, StringComparison.Ordinal))
                    return (uint)kv.Key;
        }
        throw new InvalidOperationException(isUser
            ? $"没有名为 '{token}' 的用户（可改填数字 UID，如 1000）"
            : $"没有名为 '{token}' 的组（可改填数字 GID，如 1000）");
    }

    public ChmodRecursiveResult SetPermissionsRecursive(string path, int mode,
        Action<string>? onItem = null, CancellationToken cancellation = default)
    {
        var failures = new List<string>();
        int dirs = 0, files = 0;

        // 起点本身也在范围内（chmod -R 的语义包含根目录）。
        cancellation.ThrowIfCancellationRequested();
        onItem?.Invoke(path);
        try { SetPermissions(path, mode); dirs++; }
        catch (Exception ex) { failures.Add($"{path}: {ex.Message}"); }

        ChmodWalk(path, mode, failures, ref dirs, ref files, onItem, cancellation);
        Utils.ShellLog.Write($"SFTP chmod -R: {path} mode={Convert.ToString(mode, 8)} dirs={dirs} files={files} failed={failures.Count}");
        return new ChmodRecursiveResult(dirs, files, failures);
    }

    // 目录与**文件**都要改；符号链接一律跳过（不通过链接去改它目标的权限）。
    // 单项失败只记录、不抛出：树里一个不可写条目不该让整次递归半途而废，
    // 更不该让调用方看到一个"成功"的部分结果。
    // onItem 用于进度显示；cancellation 用于「取消」——取消点放在每个条目之前，
    // 已改过的条目保持已改（不做回滚，与 chmod -R 语义一致）。
    private void ChmodWalk(string path, int mode, List<string> failures, ref int dirs, ref int files,
                           Action<string>? onItem, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        IReadOnlyList<RemoteEntry> entries;
        try { entries = List(path); }
        catch (Exception ex) { failures.Add($"{path}: {ex.Message}"); return; }

        foreach (var e in entries)
        {
            cancellation.ThrowIfCancellationRequested();
            if (e.IsSymlink) continue;
            if (e.IsDirectory)
            {
                // 自身改成与否，都必须继续往下走：服务器可能只拒绝目录上的 setstat，
                // 却允许改文件；若在此 return，整棵子树会被静默跳过并从失败清单里消失。
                onItem?.Invoke(e.Path);
                try { SetPermissions(e.Path, mode); dirs++; }
                catch (Exception ex) { failures.Add($"{e.Path}: {ex.Message}"); }
                ChmodWalk(e.Path, mode, failures, ref dirs, ref files, onItem, cancellation);
            }
            else
            {
                onItem?.Invoke(e.Path);
                try { SetPermissions(e.Path, mode); files++; }
                catch (Exception ex) { failures.Add($"{e.Path}: {ex.Message}"); }
            }
        }
    }

    public void Copy(string from, string to)
    {
        lock (_xferLock)
        {
            EnsureXferConnected();
            if (_xferClient is null) return;
            // 先问服务器自己能不能 cp —— 同站点复制的字节根本不该过两趟网络。
            if (ServerSideCopy(from, to)) return;
            using var ms = new MemoryStream();
            _xferClient.DownloadFile(from, ms);
            ms.Position = 0;
            _xferClient.UploadFile(ms, to);
            Utils.ShellLog.Write($"SFTP dup: {from} -> {to}");
        }
    }

    /// <summary>POSIX shell 的单引号转义：整段包进 '…'，里面每个 ' 换成 '\''。
    /// SSH.NET 只有 <c>RunCommand(string)</c> 这一个重载（没有"传参数数组帮你转义"的那种），
    /// 命令串是我们自己拼的 —— 远程文件名里带空格、<c>;</c>、<c>$( )</c> 都是现实存在的，
    /// 少一次转义就是一次命令注入。</summary>
    internal static string ShQuote(string s) => "'" + s.Replace("'", "'\\''") + "'";

    /// <summary>让服务器自己 cp（一次 exec，零字节过网）。返回 false 表示做不到，
    /// 调用方退回"下载+上传"中转 —— 很多服务器是 forced-sftp / chroot，压根不给 exec，
    /// 那是**预期内的降级**，不是错误，所以只记一行日志、不抛。</summary>
    private bool ServerSideCopy(string from, string to)
    {
        try
        {
            using var ssh = string.IsNullOrEmpty(_config.PrivateKeyPath)
                ? new SshClient(_config.Host, _config.EffectivePort, _config.Username, _config.Password ?? "")
                : new SshClient(_config.Host, _config.EffectivePort, _config.Username,
                                new PrivateKeyFile(_config.PrivateKeyPath!));
            ssh.ConnectionInfo.Timeout = TimeSpan.FromSeconds(10);
            ssh.Connect();
            using var cmd = ssh.RunCommand("cp -f -- " + ShQuote(from) + " " + ShQuote(to));
            cmd.Execute();
            if (cmd.ExitStatus != 0)
            {
                Utils.ShellLog.Write($"SFTP server-side cp exit={cmd.ExitStatus} '{cmd.Error.Trim()}' -> 中转 {from} -> {to}");
                return false;
            }
            Utils.ShellLog.Write($"SFTP dup (server-side cp): {from} -> {to}");
            return true;
        }
        catch (Exception ex)
        {
            Utils.ShellLog.Write($"SFTP server-side cp 不可用（{ex.Message}）-> 中转 {from} -> {to}");
            return false;
        }
    }

    public void Dispose()
    {
        lock (_metaLock)
        {
            try { _client?.Disconnect(); } catch { /* ignore */ }
            _client?.Dispose();
            _client = null;
        }
        lock (_xferLock)
        {
            try { _xferClient?.Disconnect(); } catch { /* ignore */ }
            _xferClient?.Dispose();
            _xferClient = null;
        }
    }
}