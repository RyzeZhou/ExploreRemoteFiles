using System.Collections.Concurrent;
using ExplorerRemoteFs.Config;
using FluentFTP;

namespace ExplorerRemoteFs.Providers;

/// <summary>
/// FTP / FTPS Provider（基于 FluentFTP，MIT）。
/// capability-based 降级：FTP server 元数据支持差异大，mode/owner/group 仅在 Unix 风格服务器提供时显示。
/// </summary>
public sealed class FtpFileSystem : IRemoteFileSystem
{
    private readonly ConnectionConfig _config;
    private FtpClient? _client;
    private readonly object _connLock = new();

    /// <summary>批量下载时**每条工作线程一条独立 FTP 控制连接**。
    ///
    /// FluentFTP 的 FtpClient 不是线程安全的：一个 client 同时开多路数据流会互相踩
    /// PASV/EPSV 协商与控制命令，表现是 "No connection to the server exists"、
    /// "Failed to get the EPSV port"、连接被服务器重置、甚至另一线程把 client Dispose 掉。
    /// 2026-12-05 的 wrt 站点诊断包里 38 个文件失败、整批 0/21 就是这个原因：
    /// 默认 4 路并发共用一个 FtpFileSystem（也就共用一个 _client）。
    ///
    /// 官方给的档位就是 Clone()（"Clones the FTP client control connection. Used for
    /// opening multiple data streams"）。按线程 ID 缓存，一个 worker 处理多个文件时复用
    /// 同一条连接，避免每个文件都重新登录一次。键是线程 ID 而不是任务 ID：BatchFileRunner
    /// 为每个 worker 建固定线程，天然一一对应。</summary>
    private readonly ConcurrentDictionary<int, FtpClient> _transferClients = new();

    /// <summary>传输档标记：true = 这个实例专供传输（整目录递归枚举 + 批量下载）。
    /// 与浏览实例的唯一差别是**超时预算**——浏览要快速失败（15s），传输允许慢
    /// （大目录一次 LIST 可能几十秒）。语义上的严格/宽容由 ListList 与 ListStrict 区分，
    /// 不靠这个标记（2026-12-05 用户拍板：传输不要被浏览的宽容策略影响）。</summary>
    private readonly bool _transferProfile;

    public FtpFileSystem(ConnectionConfig config, bool transferProfile = false)
    {
        _config = config;
        _transferProfile = transferProfile;
    }

    public string DisplayName => $"{_config.Type.ToUpperInvariant()} {_config.Username}@{_config.Host}:{_config.EffectivePort}";

    public void EnsureConnected()
    {
        // 连接可能被多线程同时用到（批量下载的工作线程 + 浏览线程）。原来的无锁实现
        // 会出现"A 线程正在用、B 线程 Dispose 掉重建"的竞态，日志里那个
        // "This FtpClient object has been disposed" 就是这么来的。
        lock (_connLock)
        {
        if (_client is { IsConnected: true }) return;

        _client?.Dispose();

        _client = new FtpClient(_config.Host, _config.Username, _config.Password ?? "", _config.EffectivePort)
        {
            Config =
            {
                ConnectTimeout = 10_000,
                // 浏览 15s 快速失败；传输档给足预算（大目录 LIST / 慢盘），可用站点配置
                // FtpTransferTimeoutSeconds 覆盖，未配置时默认 120s。
                ReadTimeout = _transferProfile
                    ? (_config.FtpTransferTimeoutSeconds ?? 120) * 1000
                    : 15_000,
                DataConnectionConnectTimeout = 10_000
            }
        };
        if (_config.Type.Equals("ftps", StringComparison.OrdinalIgnoreCase))
        {
            _client.Config.EncryptionMode = FtpEncryptionMode.Explicit;
            _client.Config.ValidateAnyCertificate = false;
        }
        else
        {
            // FluentFTP 默认 Auto 会先尝试 AUTH TLS；纯 FTP 服务器（如 pyftpdlib 无 TLS）
            // 握手会失败。显式设为 None 走明文。
            _client.Config.EncryptionMode = FtpEncryptionMode.None;
        }
        // Many Unix FTP servers store Chinese names as UTF-8 but do not advertise
        // UTF8 in FEAT. The site setting deliberately overrides auto-detection.
        if (_config.FtpUseUtf8) _client.Encoding = System.Text.Encoding.UTF8;
        _client.Connect();
        Utils.ShellLog.Write($"FTP connected: {DisplayName}; encoding={_client.Encoding.WebName}");
        }
    }

    /// <summary>当前线程专用的 FTP 连接（批量下载用）。</summary>
    private FtpClient TransferClient()
    {
        EnsureConnected();
        var template = _client ?? throw new System.IO.IOException("FTP 客户端未连接");
        int tid = Environment.CurrentManagedThreadId;
        var client = _transferClients.GetOrAdd(tid, _ =>
        {
            // Clone() 复制配置与凭据但不连接，需要手动 Connect（FluentFTP 文档原话）。
            // FluentFTP 53 的签名返回基类 BaseFtpClient（Connect 只在 FtpClient 上公开），
            // 实际对象仍是 FtpClient，这里显式转回来。
            var clone = (FtpClient)template.Clone();
            clone.Connect();
            return clone;
        });
        if (!client.IsConnected)
        {
            // 长时间批量时服务器可能主动断开空闲控制连接；重连后再用，
            // 否则 FluentFTP 会抛 "No connection to the server exists"。
            try { client.Disconnect(); } catch { }
            client.Connect();
        }
        return client;
    }

    /// <summary>浏览语义：宽容。读不到就返回空（浏览入口会把 FAIL 提示给 Explorer）。
    /// **不要用它做传输的目录枚举** —— 传递失败会被当成空目录，见 <see cref="ListStrict"/>。</summary>
    public IReadOnlyList<RemoteEntry> List(string path)
    {
        EnsureConnected();
        if (_client is null) return Array.Empty<RemoteEntry>();
        try
        {
            return ListCore(path, _client);
        }
        catch (System.IO.IOException ex)
        {
            // 保留原先"浏览不打扰"的行为，但把日志写清楚是浏览语义。
            Utils.ShellLog.Write($"FTP List(浏览) failed {path}: {ex.Message}");
            return Array.Empty<RemoteEntry>();
        }
    }

    /// <summary>传输语义：严格。断连重连重试一次，仍失败**必须抛出**，绝不返回空列表冒充空目录。
    /// 这是 2026-12-05"目录建了、文件没下、诊断还没异常"的根因修复：旧实现把 IOException
    /// 吞成空列表，递归到那一层就静默截断整棵子树。</summary>
    public IReadOnlyList<RemoteEntry> ListStrict(string path)
    {
        EnsureConnected();
        if (_client is null) throw new System.IO.IOException("FTP 客户端未连接");
        try
        {
            return ListCore(path, _client);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception first)
        {
            // 捕获范围必须宽：FluentFTP 的读超时抛的是 **TimeoutException**（不是 IOException），
            // 连接被重置才走 IOException。只看 IOException 会让超时直接穿透、连重连都做不到。
            // IsConnected 会滞后（socket 早断了标志还是 true），所以主动断开重连再试一次。
            Utils.ShellLog.Write($"FTP List(传输) 首次失败 {path}: {first.GetType().Name}: {first.Message}；重连后重试一次");
            try { _client.Disconnect(); } catch { }
            try { EnsureConnected(); } catch { }
            if (_client is null) throw new System.IO.IOException($"FTP 列举失败 {path}: 重连后仍无连接", first);
            try
            {
                return ListCore(path, _client);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception second)
            {
                throw new System.IO.IOException(
                    $"FTP 列举失败 {path}（已重连重试一次）: {second.GetType().Name}: {second.Message}", second);
            }
        }
    }

    /// <summary>真正干活的部分：**不吞异常**。出口语义（宽容/严格）由 List / ListStrict 各自决定。
    /// client 由调用方传入，是为了重连重试后能用**新的** client 实例。</summary>
    private IReadOnlyList<RemoteEntry> ListCore(string path, FtpClient client)
    {
        // ForceList：MLSD 不携带 unix.mode/owner/group fact，必须用 LIST 才能拿到 Unix 权限。
        // AllFiles：FluentFTP 默认过滤 . 开头的隐藏文件；FTP 服务器（如 pyftpdlib）LIST 会
        // 返回它们，Linux 语义下必须显示（与 WSL \\wsl$ 行为一致）。
        FtpListItem[] items = client.GetListing(path, FtpListOption.ForceList | FtpListOption.AllFiles);

        EnsureServerOffset(items);

        var result = new List<RemoteEntry>();

        // 链接指向目录时 LIST 给的是**链接自身**（lstat 语义）→ 会被显示成"没有扩展名的文件"：
        // 没有 SFGAO_FOLDER、类型走文件分支、图标按扩展名。
        // 逐个 stat 试过，代价与效果都不成立：/usr/bin 的 524 个链接让一次列目录从 0.4s 涨到
        // 9.1s，而且 FluentFTP 的 GetObjectInfo 对目标路径也不返回 Directory（2026-10-11 实测）。
        // MLSD 一次就把所有条目的真实类型带回来（type=OS.unix=slink2dir → SubType=SubDirectory），
        // 所以只在"这个目录里确实有链接"时补**一次** MLSD —— 1 次往返，不是 N 次。
        Dictionary<string, bool>? linkDir = null;
        foreach (var probe in items)
            if (probe.Type == FtpObjectType.Link) { linkDir = MlsdLinkDirFlags(path); break; }

        foreach (var item in items)
        {
            if (item.Name is "." or "..") continue;
            var isDir = item.Type == FtpObjectType.Directory;
            bool isLink = item.Type == FtpObjectType.Link;
            // FTP 的链接目录性：只在 MLSD 认得这个名字时改判，认不得就维持 LIST 的结论。
            if (isLink && linkDir is not null && linkDir.TryGetValue(item.Name, out var targetIsDir))
                isDir = targetIsDir;
            result.Add(new RemoteEntry
            {
                Name = item.Name,
                Path = item.FullName,
                IsDirectory = isDir,
                IsSymlink = isLink,
                Mode = FormatMode(item.OwnerPermissions, item.GroupPermissions, item.OthersPermissions, isDir, isLink),
                Owner = string.IsNullOrEmpty(item.RawOwner) ? null : item.RawOwner,
                Group = string.IsNullOrEmpty(item.RawGroup) ? null : item.RawGroup,
                Size = item.Size,
                LastWriteTime = item.Modified == DateTime.MinValue ? null : ToUtc(item.Modified, ServerOffsetMinutes),
                ServerUtcOffsetMinutes = ServerOffsetMinutes,
                SymlinkTarget = string.IsNullOrEmpty(item.LinkTarget) ? null : item.LinkTarget
            });
        }

        return result;
    }

    /// <summary>
    /// FTP 的 LIST 只给"服务器本地时间"的字面值，**协议不带时区**（RFC 3659 只规定 MDTM 用 UTC），
    /// 所以必须用站点偏移把它解释成绝对时刻。偏移未探测到时按"服务器时区 = 本地时区"处理
    /// （与改造前的行为一致，不引入新的错误），探测到之后就是精确值。
    /// </summary>
    private static DateTime ToUtc(DateTime value, int? serverOffsetMinutes)
    {
        if (value.Kind == DateTimeKind.Utc) return value;
        var offset = serverOffsetMinutes ?? (int)TimeZoneInfo.Local.GetUtcOffset(value).TotalMinutes;
        return DateTime.SpecifyKind(value.AddMinutes(-offset), DateTimeKind.Utc);
    }

    // ── 服务器时区偏移：站点里手工填的优先，其次进程内探测到的 ────────────────
    private int? _serverOffset;
    private bool _offsetProbed;

    private int? ServerOffsetMinutes => _config.ServerUtcOffsetMinutes ?? _serverOffset;

    /// <inheritdoc />
    public int? ProbeServerUtcOffset()
    {
        if (_config.ServerUtcOffsetMinutes.HasValue) return _config.ServerUtcOffsetMinutes;
        if (_offsetProbed) return _serverOffset;
        EnsureConnected();
        if (_client is null) return null;
        _offsetProbed = true;
        try
        {
            var items = _client.GetListing(
                string.IsNullOrWhiteSpace(_config.StartPath) ? "/" : _config.StartPath,
                FtpListOption.ForceList | FtpListOption.AllFiles);
            _serverOffset = ProbeFromListing(items);
        }
        catch { _serverOffset = null; }
        if (_serverOffset.HasValue) ServerOffsetStore.Persist(_config, _serverOffset.Value);
        return _serverOffset;
    }

    /// <summary>首次 List 时顺手探测 —— 复用已有的 LIST 结果，只多一次 MDTM。</summary>
    private void EnsureServerOffset(FtpListItem[] items)
    {
        if (_config.ServerUtcOffsetMinutes.HasValue || _offsetProbed) return;
        _offsetProbed = true;
        _serverOffset = ProbeFromListing(items);
        if (_serverOffset.HasValue) ServerOffsetStore.Persist(_config, _serverOffset.Value);
    }

    /// <summary>
    /// MDTM 按 RFC 3659 返回 UTC，LIST 给的是服务器本地时间字面值 —— 两者之差就是服务器时区偏移。
    /// 只用文件样本（目录的 MDTM 支持度不一），结果抹到最近的 15 分钟
    /// （现实中的时区偏移都是 15 分钟的整数倍），超出 ±14 小时的样本判为异常丢弃。
    /// </summary>
    private int? ProbeFromListing(FtpListItem[] items)
    {
        foreach (var item in items)
        {
            if (item.Type != FtpObjectType.File) continue;
            if (item.Modified == DateTime.MinValue) continue;
            try
            {
                var mdtm = _client?.GetModifiedTime(item.FullName) ?? DateTime.MinValue;
                if (mdtm == DateTime.MinValue) continue;
                var utc = DateTime.SpecifyKind(mdtm, DateTimeKind.Unspecified);
                var serverLocal = DateTime.SpecifyKind(item.Modified, DateTimeKind.Unspecified);
                var minutes = (int)(Math.Round((serverLocal - utc).TotalMinutes / 15.0) * 15);
                if (Math.Abs(minutes) <= 14 * 60) return minutes;
            }
            catch { /* 单个样本失败就试下一个 */ }
        }
        return null;
    }

    /// <summary>用 MLSD 一次拿全"每个链接的目标是不是目录"（<c>type=OS.unix=slink2dir</c>
    /// 在 FluentFTP 里就是 <c>SubType=SubDirectory</c>）。
    /// 服务器不支持 MLSD、或一个链接都没报回来时返回 null，调用方维持 LIST 的原结论 ——
    /// 宁可少判一个目录，也不要为了判类型把整页拖慢甚至搞挂。</summary>
    private Dictionary<string, bool>? MlsdLinkDirFlags(string path)
    {
        try
        {
            // 不带 ForceList = 让 FluentFTP 走 MLSD；AllFiles 是为了 dot 开头的条目
            // 也能对上名字，否则隐藏链接在 MAP 里缺席、又退回"当文件"。
            var items = _client!.GetListing(path, FtpListOption.AllFiles);
            var map = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var i in items)
                if (i.Type == FtpObjectType.Link)
                    map[i.Name] = i.SubType == FtpObjectSubType.SubDirectory;
            if (map.Count == 0) return null;
            int dirs = 0;
            foreach (var v in map.Values) if (v) dirs++;
            Utils.ShellLog.Write($"FTP MLSD 链接类型 {path}: 链接={map.Count} 指向目录={dirs}");
            return map;
        }
        catch (Exception ex)
        {
            Utils.ShellLog.Write($"FTP MLSD 不可用，链接目录性维持 LIST 结论 {path}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Owner/Group/Others 三组 FtpPermission → "drwxr-xr-x"（Unix 服务器解析才有值，否则返回 null）。
    /// 首字符是**类型位**：链接必须是 `l` —— 原来只有 d/-，链接的 mode 会被写成 "-rwxrwxrwx"，
    /// 于是"权限列看着是个普通文件"，与 IsSymlink 自相矛盾。</summary>
    private static string? FormatMode(FtpPermission owner, FtpPermission group, FtpPermission others,
                                      bool isDir, bool isLink = false)
    {
        if (owner == FtpPermission.None && group == FtpPermission.None && others == FtpPermission.None) return null;
        var sb = new System.Text.StringBuilder(10);
        sb.Append(isLink ? 'l' : isDir ? 'd' : '-');
        sb.Append(owner.HasFlag(FtpPermission.Read) ? 'r' : '-');
        sb.Append(owner.HasFlag(FtpPermission.Write) ? 'w' : '-');
        sb.Append(owner.HasFlag(FtpPermission.Execute) ? 'x' : '-');
        sb.Append(group.HasFlag(FtpPermission.Read) ? 'r' : '-');
        sb.Append(group.HasFlag(FtpPermission.Write) ? 'w' : '-');
        sb.Append(group.HasFlag(FtpPermission.Execute) ? 'x' : '-');
        sb.Append(others.HasFlag(FtpPermission.Read) ? 'r' : '-');
        sb.Append(others.HasFlag(FtpPermission.Write) ? 'w' : '-');
        sb.Append(others.HasFlag(FtpPermission.Execute) ? 'x' : '-');
        return sb.ToString();
    }

    public void Delete(string path)
    {
        EnsureConnected();
        if (_client is null) return;
        // Idempotent delete: Explorer deletes a directory recursively (single
        // DELETE recursive=1) and THEN, as a side channel of IFileOperation,
        // removes each child individually.  By the time those per-child requests
        // arrive, the entry is already gone — FluentFTP's DeleteFile would throw
        // a 550 and surface as a bogus "file delete failed" dialog.  A missing
        // target on a delete is "already deleted", i.e. success.  Only propagate
        // a real error (auth / permission / IO), never the already-gone case.
        // Files are probed first: the post-recursive-delete per-child payloads
        // queued by IFileOperation are overwhelmingly individual files.
        if (_client.FileExists(path)) { _client.DeleteFile(path); Utils.ShellLog.Write($"FTP deleted: {path}"); return; }
        if (_client.DirectoryExists(path)) { _client.DeleteDirectory(path); Utils.ShellLog.Write($"FTP deleted: {path}"); return; }
        Utils.ShellLog.Write($"FTP delete: already gone, treated as success: {path}");
    }

    public void Rename(string from, string to)
    {
        EnsureConnected();
        if (_client is null) return;
        _client.Rename(from, to);
        Utils.ShellLog.Write($"FTP renamed: {from} -> {to}");
    }

    public void CreateDirectory(string path)
    {
        EnsureConnected();
        if (_client is null) return;
        _client.CreateDirectory(path);
        Utils.ShellLog.Write($"FTP mkdir: {path}");
    }

    public void CreateEmptyFile(string path)
    {
        EnsureConnected();
        if (_client is null) return;
        // FTP has no O_EXCL equivalent.  FluentFTP's Skip mode performs the
        // best available no-overwrite operation; a simultaneous competing
        // creator still wins safely because we never request Overwrite.
        var local = Path.GetTempFileName();
        try
        {
            // UploadFile has the stable FtpStatus return contract across the
            // FluentFTP version used by this product; UploadStream's return
            // type changed between major releases.
            var result = _client.UploadFile(local, path, FtpRemoteExists.Skip, true, FtpVerify.None, null);
            if (result != FtpStatus.Success)
                throw new InvalidOperationException($"Remote file already exists or could not be created: {path}");
            Utils.ShellLog.Write($"FTP touch: {path}");
        }
        finally
        {
            try { File.Delete(local); } catch { }
        }
    }

    public void Download(string remotePath, string localPath, Action<long, long>? progress = null, bool resume = false,
                         CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        // 每条工作线程一条独立连接，绝不和别的线程共用 _client（见字段注释）。
        var client = TransferClient();
        // 取消检查放在进度回调里（FluentFTP 在下载循环中调用它）：抛异常即中断下载，
        // 否则服务侧的取消对一个正在下的大文件完全无效。
        Action<FtpProgress>? fp = p =>
        {
            token.ThrowIfCancellationRequested();
            if (progress is null) return;
            // FluentFTP exposes no TotalBytes; derive it from the percentage.
            long total = p.Progress > 0 ? (long)(p.TransferredBytes / (p.Progress / 100.0)) : 0;
            progress(p.TransferredBytes, total);
        };
        // Resume uses the FTP REST command (FluentFTP handles it): the server
        // continues from the existing local file's size. Only requested when we
        // know a previous attempt of this transfer was interrupted.
        // 与 SFTP 同一纪律：只在"本地已有文件且比远端短"时才接上。本地不比远端短
        // （相等或更长）说明远端文件换过、或者上一轮其实写完了 —— 重下更安全，
        // 也避免对着满长度文件发 REST 得到 4xx、每次重试都失败还永远留着记录的死循环。
        var mode = FtpLocalExists.Overwrite;
        if (resume)
        {
            long localLen = 0;
            try { localLen = new FileInfo(localPath).Length; } catch { }
            if (localLen > 0)
            {
                long remoteLen = -1;
                try { remoteLen = client.GetFileSize(remotePath); } catch { }
                if (remoteLen < 0 || localLen < remoteLen)
                    mode = FtpLocalExists.Resume;
            }
        }
        bool resumed = mode == FtpLocalExists.Resume;
        FtpStatus result;
        try
        {
            result = client.DownloadFile(localPath, remotePath, mode, FtpVerify.None, fp);
        }
        catch
        {
            // 中断/失败：全量下载删掉半截文件，别让它被当成"下载完成"；
            // 续传下载必须**保留** —— 那半截文件正是下一次续传的依据
            //（与 SFTP DownloadResumed 同一纪律；此前这里无条件删除，
            //  导致 FTP 的 Resume 实际永远从 0 开始）。
            if (!resumed) { try { File.Delete(localPath); } catch { } }
            throw;
        }
        if (result == FtpStatus.Failed)
        {
            if (!resumed) { try { File.Delete(localPath); } catch { } }
            throw new InvalidOperationException($"FTP download failed: {remotePath}");
        }
        progress?.Invoke(new FileInfo(localPath).Length, new FileInfo(localPath).Length);
        Utils.ShellLog.Write($"FTP get: {remotePath} -> {localPath}");
    }

    /// <summary>直传流：把远程文件直接写进给定输出流（服务侧往命名管道吐，不落本地文件）。
    ///
    /// 注意：FluentFTP 的 `DownloadStream` 对**不可 seek 的输出流**（命名管道）实测会
    /// 写一小段后返回 false（SFTP 的异步下载没有这个问题）。所以 FTP 这条退化为
    /// "下到服务侧临时文件再喂流" —— Shell 侧仍然没有任何中转，只是服务侧多一份临时文件；
    /// 拷完立刻删除。</summary>
    public void DownloadToStream(string remotePath, Stream output, Action<long, long>? progress = null,
                                 CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        string tmp = Path.Combine(Path.GetTempPath(), "rfs-stream-" + Guid.NewGuid().ToString("N") + ".part");
        try
        {
            Download(remotePath, tmp, progress, false, token);
            using (var src = File.OpenRead(tmp))
                src.CopyTo(output);
            output.Flush();
            Utils.ShellLog.Write($"FTP stream: {remotePath}");
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    public RemoteEntry? Stat(string path)
    {
        EnsureConnected();
        if (_client is null) return null;
        FtpListItem? item;
        try { item = _client.GetObjectInfo(path); }
        catch { return null; }
        if (item is null) return null;

        bool isDir = item.Type == FtpObjectType.Directory;
        bool isLink = item.Type == FtpObjectType.Link;
        string trimmed = path.TrimEnd('/');
        int slash = trimmed.LastIndexOf('/');

        return new RemoteEntry
        {
            Name = string.IsNullOrEmpty(item.Name)
                     ? (slash >= 0 ? trimmed[(slash + 1)..] : trimmed)
                     : item.Name,
            Path = path,
            IsDirectory = isDir,
            IsSymlink = isLink,
            Mode = item.RawPermissions?.ToString(),
            Owner = string.IsNullOrEmpty(item.RawOwner) ? null : item.RawOwner,
            Group = string.IsNullOrEmpty(item.RawGroup) ? null : item.RawGroup,
            Size = item.Size,
            LastWriteTime = item.Modified == DateTime.MinValue
                            ? null
                            : ToUtc(item.Modified, ServerOffsetMinutes),
            ServerUtcOffsetMinutes = ServerOffsetMinutes,
            SymlinkTarget = string.IsNullOrEmpty(item.LinkTarget) ? null : item.LinkTarget
        };
    }

    public void SetTimes(string path, DateTime utcLastWrite)
    {
        EnsureConnected();
        if (_client is null) return;
        // MFMT（RFC 3659）—— 相当多的 FTP 服务器并不实现它。
        // 不支持时必须**明确抛出**：静默成功会让同步以为时间已经设好，
        // 于是两端永远"看起来不一致"，反复重传。
        // 手工发 MFMT 而不是用 FluentFTP 的 SetModifiedTime：后者返回 void，
        // 服务器拒绝了也无从得知，正好会变成上面说的那种"静默成功"。
        string stamp = utcLastWrite.ToString("yyyyMMddHHmmss");
        var resp = _client.Execute($"MFMT {stamp} {path}");
        if (IsError(resp))
            throw new InvalidOperationException(
                $"FTP server rejected MFMT (cannot set modification time): {path} ({resp.Code} {resp.Message})");
        Utils.ShellLog.Write($"FTP settime: {path} = {utcLastWrite:O}");
    }

    public void Upload(string localPath, string remotePath, Action<long, long>? progress = null, bool resume = false,
                       CancellationToken token = default, Action? waitWhilePaused = null)
    {
        token.ThrowIfCancellationRequested();
        EnsureConnected();
        if (_client is null) return;

        // 原子上传：与 SFTP 同一条纪律 —— 半截文件绝不叫正式名。
        // （中断时留下 .erf-part，对端扫描不会把它当成"完整的新版本"。）
        string partPath = remotePath + ".erf-part";
        try
        {
            UploadCore(localPath, partPath, progress, resume, token, waitWhilePaused);
            try { _client.DeleteFile(remotePath); } catch { /* 本来就不存在 */ }
            _client.Rename(partPath, remotePath);
        }
        catch
        {
            try { _client.DeleteFile(partPath); } catch { }
            throw;
        }
        Utils.ShellLog.Write($"FTP put: {localPath} -> {remotePath}");
    }

    private void UploadCore(string localPath, string remotePath, Action<long, long>? progress, bool resume,
                            CancellationToken token, Action? waitWhilePaused)
    {
        long total = 0;
        try { total = new FileInfo(localPath).Length; } catch { }
        Action<FtpProgress>? fp = null;
        if (progress is not null || token.CanBeCanceled || waitWhilePaused is not null)
            // FluentFTP 在传输线程上调用 fp：在这里暂停/取消都只影响这次上传，不会卡住别的东西。
            fp = p => { token.ThrowIfCancellationRequested(); waitWhilePaused?.Invoke(); progress?.Invoke(p.TransferredBytes, total); };
        // FtpRemoteExists.Resume makes FluentFTP issue REST and continue from
        // the remote file's current size.
        var mode = resume ? FtpRemoteExists.Resume : FtpRemoteExists.Overwrite;
        var result = _client!.UploadFile(localPath, remotePath, mode, true, FtpVerify.None, fp);
        if (result == FtpStatus.Failed)
            throw new InvalidOperationException($"FTP upload failed: {remotePath}");
        progress?.Invoke(total, total);
    }

    public void SetPermissions(string path, int mode)
    {
        EnsureConnected();
        if (_client is null) return;
        // Some servers (e.g. pyftpdlib) expect "SITE CHMOD <mode> <path>" — mode FIRST.
        // FluentFTP's SetFilePermissions may emit the opposite order and get 550.
        string modeStr = Convert.ToString(mode, 8).PadLeft(3, '0');
        // Servers disagree on argument order: try "<mode> <path>" first (pyftpdlib),
        // fall back to "<path> <mode>" (some vsftpd-style servers).
        var resp = _client.Execute($"SITE CHMOD {modeStr} {path}");
        if (IsError(resp))
            resp = _client.Execute($"SITE CHMOD {path} {modeStr}");
        if (IsError(resp))
            throw new InvalidOperationException($"SITE CHMOD failed ({resp.Code} {resp.Message})");
        Utils.ShellLog.Write($"FTP chmod: {path} = {modeStr}");
    }

    public void SetOwner(string path, string? user, string? group)
    {
        // FTP 协议没有标准的 chown/chgrp；SITE CHOWN 只有极少数服务器实现。
        throw new InvalidOperationException("FTP does not support changing owner/group (SFTP only)");
    }

    private static bool IsError(FluentFTP.FtpReply resp)
        => resp.Code is { } c && (c.StartsWith("4") || c.StartsWith("5"));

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
        Utils.ShellLog.Write($"FTP chmod -R: {path} mode={Convert.ToString(mode, 8)} dirs={dirs} files={files} failed={failures.Count}");
        return new ChmodRecursiveResult(dirs, files, failures);
    }

    // 与 SFTP 实现同形：目录与文件都改，符号链接跳过，单项失败只记录。
    // FTP 的 SITE CHMOD 支持度因服务器而异，失败清单因此尤其重要——
    // 用户必须能看出"哪些条目没改成"，而不是拿到一个笼统的成功。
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
                // 同 SFTP：目录自身改成与否都要继续下探，否则一棵子树会被静默跳过。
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
        EnsureConnected();
        if (_client is null) return;
        using var ms = new MemoryStream();
        bool dl = _client.DownloadStream(ms, from, 0, null, 0);
        if (!dl) throw new InvalidOperationException($"FTP download failed: {from}");
        ms.Position = 0;
        _client.UploadStream(ms, to, FtpRemoteExists.Overwrite, true, null);
        Utils.ShellLog.Write($"FTP dup: {from} -> {to}");
    }

    public void Dispose()
    {
        // 批量下载的每条工作连接都要关掉，只关主连接会把 clone 留在服务器上挂到超时。
        foreach (var c in _transferClients.Values)
        {
            try { c.Disconnect(); } catch { /* ignore */ }
            try { c.Dispose(); } catch { /* ignore */ }
        }
        _transferClients.Clear();
        try
        {
            _client?.Disconnect();
        }
        catch
        {
            // ignore
        }
        _client?.Dispose();
        _client = null;
    }
}
