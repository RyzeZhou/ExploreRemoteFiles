using System.IO;
using System.IO.Pipes;
using System.Text;
using ExplorerRemoteFs.Config;
using ExplorerRemoteFs.Providers;
using ExplorerRemoteFs.Utils;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace RemoteFsClient.Services;

/// <summary>
/// 本地命名管道桥接。ProviderFactory 位于常驻进程，目录浏览可复用 SFTP/FTP 会话。
/// 请求为三行 UTF-8：LIST、站点名、远程路径；响应沿用 CLI 的 ITEM\t... 格式。
/// </summary>
public sealed class RemoteBridgeService : IDisposable
{
    public const string PipeName = "ExplorerRemoteFs.Bridge.v1";
    private readonly Func<ErfNavigationRequest, Task>? _navigationHandler;
    private readonly RemoteOperationQueueService? _operationQueue;
    private readonly RemoteStatusService? _status;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _providerGate = new(1, 1);
    private readonly object _listingCacheGate = new();
    private readonly Dictionary<string, ListingCacheEntry> _listingCache = new(StringComparer.Ordinal);
    private readonly TransferTaskService? _transfers;   // 传输队列（上传/下载），与操作队列分开
    private Task? _listener;
    private static readonly TimeSpan CompletedListingCacheLifetime = TimeSpan.FromSeconds(3);

    // ── 站点名大小写语义（2026-09-24）──────────────────────────────────────
    // WSL 与 wsl 是**两个不同的站点**。此前 FindConnection 用 OrdinalIgnoreCase、
    // 列表缓存键用 ToUpperInvariant —— 大小写同名并存时输入哪个都会串到另一个站点，
    // 且两站点的列表共享同一个缓存键（互相污染）。现在：
    //   1) 精确匹配优先；
    //   2) 无精确命中且大小写不敏感命中**恰好一个**时才回退（打 wsl 找到唯一的 WSL 仍可用）；
    //   3) ≥2 个不敏感命中 = 有歧义，按"找不到"处理，绝不猜。
    private static ConnectionConfig? FindConnection(string name, out string canonicalName)
    {
        canonicalName = name;
        var connections = ConnectionStore.Load();
        var exact = connections.FirstOrDefault(c => c.Name.Equals(name, StringComparison.Ordinal));
        if (exact is not null)
        {
            canonicalName = exact.Name;
            return WithCredentials(exact);
        }
        var insensitive = connections.Where(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (insensitive.Count == 1)
        {
            canonicalName = insensitive[0].Name;
            return WithCredentials(insensitive[0]);
        }
        return null;
    }

    private static ConnectionConfig WithCredentials(ConnectionConfig connection)
    {
        if (string.IsNullOrEmpty(connection.Password) && CredentialManager.TryRead(connection.Name, out _, out var secret))
            connection.Password = secret;
        return connection;
    }

    public RemoteBridgeService(Func<ErfNavigationRequest, Task>? navigationHandler = null,
                               RemoteOperationQueueService? operationQueue = null,
                               RemoteStatusService? status = null,
                               TransferTaskService? transfers = null)
    {
        _navigationHandler = navigationHandler;
        _operationQueue = operationQueue;
        _status = status;
        _transfers = transfers;
    }

    public void Start() => _listener ??= Task.WhenAll(
        Enumerable.Range(0, 4).Select(_ => Task.Run(() => ListenAsync(_stop.Token))));

    private TransferTicketService? _tickets;

    /// <summary>票据服务在 App 里创建（它反过来要引用本对象来入队），随后挂到这里。</summary>
    public void AttachTickets(TransferTicketService tickets) => _tickets = tickets;

    /// <summary>票据路径：按"我们自己的队列任务"启动一次下载（因此真暂停可用）。
    /// 文件走 <c>&lt;目标&gt;.rfs-part</c> → 原子改名；目录下到目标目录下、以远程目录名为子目录。</summary>
    public void StartTicketDownload(string site, string remote, string target, bool isFolder, string batchId)
    {
        string local = target;
        bool atomic = false;
        if (isFolder)
            local = System.IO.Path.GetDirectoryName(target) ?? target;   // FetchDirAsync 会在其下建 <name>
        else
            atomic = true;
        var job = new FetchJob
        {
            Id = Guid.NewGuid().ToString("N"),
            Site = site, Remote = remote, Local = local, BatchId = batchId, AtomicLocal = atomic,
        };
        _fetchJobs[job.Id] = job;
        Log($"ticket download queued id='{job.Id}' site='{site}' remote='{remote}' target='{target}' kind={(isFolder ? "dir" : "file")}");
        _ = Task.Run(async () =>
        {
            try
            {
                FetchResult result = isFolder ? await FetchDirAsync(job) : await FetchAsync(job);
                job.Message = result.Message;
                Volatile.Write(ref job.State, (int)result.State);
                Log($"ticket download terminal id='{job.Id}' state={result.State} message='{result.Message}'");
            }
            catch (Exception ex)
            {
                job.Message = SanitizeBridgeError(ex.Message);
                Volatile.Write(ref job.State, (int)FetchJobState.Failed);
                Log($"ticket download unhandled id='{job.Id}' exception='{SanitizeBridgeError(ex.ToString())}'");
            }
            finally
            {
                _ = Task.Delay(TimeSpan.FromMinutes(5)).ContinueWith(t => _fetchJobs.TryRemove(job.Id, out var _));
            }
        });
    }

    private async Task ListenAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                // Explorer may ask for the target directory and its item data in
                // parallel. Keep several pipe instances available; backend I/O is
                // still serialized below because a provider session is not thread-safe.
                await using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 8,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await pipe.WaitForConnectionAsync(token);
                await HandleRequestAsync(pipe, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch { }
        }
    }

    private async Task HandleRequestAsync(Stream stream, CancellationToken token)
    {
        using var reader = new StreamReader(stream, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
        string? operation = await reader.ReadLineAsync(token);

        // ERF-NAVIGATE is deliberately handled by the resident process.  The
        // short-lived URL-protocol process only forwards the original Explorer
        // HWND and exits; it must not create providers or open its own window.
        if (string.Equals(operation, "ERF-NAVIGATE", StringComparison.Ordinal))
        {
            var sourceWindowText = await reader.ReadLineAsync(token);
            var address = await reader.ReadLineAsync(token);
            if (_navigationHandler is null ||
                !long.TryParse(sourceWindowText, out var sourceWindow) ||
                string.IsNullOrWhiteSpace(address))
            {
                await writer.WriteLineAsync("FAIL: invalid ERF navigation request");
                return;
            }

            try
            {
                // Resolve the complete directory chain before touching the
                // Explorer window.  GetListingAsync first uses the resident
                // cache and only asks the remote provider for a cache miss.
                // The warmed responses are then reused by NSE PIDL parsing.
                await WarmErfNavigationAsync(address);
                await _navigationHandler(new ErfNavigationRequest(address, sourceWindow));
            }
            catch (Exception ex)
            {
                await writer.WriteLineAsync($"FAIL: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
                return;
            }
            await writer.WriteLineAsync("QUEUED");
            return;
        }

        // CACHE-CLEAR: the Explorer extension invalidates its own metadata
        // cache after a successful remote mutation and asks the bridge to drop
        // the matching listing cache too — otherwise a refresh right after an
        // operation would still serve the stale listing from here.
        // Read only the site line (the 2-line form is the canonical one); do
        // NOT wait for a 3rd line here — that would deadlock with the old DLL.
        if (string.Equals(operation, "CACHE-CLEAR", StringComparison.Ordinal))
        {
            string? site = await reader.ReadLineAsync(token);
            ClearListingCache(site);
            await writer.WriteLineAsync("OK");
            return;
        }

        // STAT：只问"这一个路径现在是什么"，不列它的父目录。
        // 直达深层路径时必需：父目录可以是"可穿越、不可列"的（/mnt/sdb1 这类 711），
        // 逐段 LIST 祖先会在第一个这样的祖先上失败（用户看到的 Permission Denied 就是这么
        // 来的），而目标本身完全可访问。WinSCP 的做法是直接 stat 全路径，不碰祖先的列表。
        if (string.Equals(operation, "STAT", StringComparison.Ordinal))
        {
            string? statSite = await reader.ReadLineAsync(token);
            string? statPath = await reader.ReadLineAsync(token);
            if (string.IsNullOrWhiteSpace(statSite) || string.IsNullOrWhiteSpace(statPath))
            {
                await writer.WriteLineAsync("FAIL: invalid stat request");
                return;
            }
            await writer.WriteAsync(await BuildStatAsync(statSite, statPath));
            return;
        }

        // DELETE is deliberately synchronous at this boundary: IFileOperation
        // must not be told an item is deleted until the remote service has
        // actually completed (or failed) the mutation.  The work itself runs
        // on the resident service and reuses its ProviderFactory session.
        if (string.Equals(operation, "DELETE", StringComparison.Ordinal))
        {
            string? site = await reader.ReadLineAsync(token);
            string? deleteRemotePath = await reader.ReadLineAsync(token);
            string? recursiveText = await reader.ReadLineAsync(token);
            if (string.IsNullOrWhiteSpace(site) || string.IsNullOrWhiteSpace(deleteRemotePath) ||
                (recursiveText is not "0" and not "1"))
            {
                await writer.WriteLineAsync("FAIL: invalid delete request");
                return;
            }

            var result = await DeleteAsync(site, deleteRemotePath, recursiveText == "1");
            _status?.ReportSite(site, result.StartsWith("OK", StringComparison.Ordinal));   // R 字母颜色
            await writer.WriteLineAsync(result);
            return;
        }

        // CHMOD：递归修改权限。与 DELETE 同形——桥接边界同步等待，但真正的遍历跑在
        // 常驻服务里（自带进度窗口与「取消」）。此前 Explorer 属性页在 UI 线程同步等
        // CLI，树一大就卡死，而且 RunCli 的 30 秒超时会把 CLI 直接杀掉。
        if (string.Equals(operation, "CHMOD", StringComparison.Ordinal))
        {
            string? chmodSite = await reader.ReadLineAsync(token);
            string? chmodPath = await reader.ReadLineAsync(token);
            string? modeText = await reader.ReadLineAsync(token);
            string? chmodRecursiveText = await reader.ReadLineAsync(token);
            // 模式串是**八进制**（与 CLI 的 `chmod <site> <path> <mode>` 约定一致，
            // C++ 侧用 %03o 格式化）。按十进制解析会把 700 变成 0o1274 —— 实测会把目录
            // 改成 d-w-rwxr-T 并让后续遍历 Permission denied。
            int chmodMode = 0;
            bool modeOk = !string.IsNullOrWhiteSpace(modeText);
            if (modeOk)
            {
                try { chmodMode = Convert.ToInt32(modeText!.Trim(), 8); }
                catch { modeOk = false; }
            }
            if (string.IsNullOrWhiteSpace(chmodSite) || string.IsNullOrWhiteSpace(chmodPath) ||
                !modeOk || chmodMode <= 0 || chmodMode > 0xFFF ||
                (chmodRecursiveText is not "0" and not "1"))
            {
                await writer.WriteLineAsync("FAIL: invalid chmod request");
                return;
            }
            var chmodResult = await ChmodAsync(chmodSite, chmodPath, chmodMode, chmodRecursiveText == "1");
            _status?.ReportSite(chmodSite, chmodResult.StartsWith("OK", StringComparison.Ordinal));
            await writer.WriteLineAsync(chmodResult);
            return;
        }

        // FETCH：把远程文件下载到本地临时文件（复制 / 拖拽的下载方向）。
        //
        // 与 DELETE / CHMOD 完全同形，也是架构约束要求的形态：Shell DLL 只负责
        // Shell/PIDL/视图/菜单，会话、连接、缓存、传输队列都归常驻服务。
        // 以前是 Shell DLL 自己 CreateProcess(cli get) + WaitForSingleObject(INFINITE)：
        // 每个文件一个进程、一次全新登录，"一次复制 10 个文件"就是 10 个进程 10 次握手，
        // 而且复制期间 Explorer 全程卡着。现在复用 ProviderFactory 会话，下载进传输队列
        //（有进度、可取消），桥接边界只等最终 OK/FAIL。
        //
        // batchId 把"同一次用户复制操作"的所有文件归到一组，队列 UI 据此折叠显示。
        if (string.Equals(operation, "FETCH", StringComparison.Ordinal))
        {
            string? fetchSite = await reader.ReadLineAsync(token);
            string? fetchRemote = await reader.ReadLineAsync(token);
            string? fetchLocal = await reader.ReadLineAsync(token);
            string? fetchBatch = await reader.ReadLineAsync(token);
            if (string.IsNullOrWhiteSpace(fetchSite) || string.IsNullOrWhiteSpace(fetchRemote) ||
                string.IsNullOrWhiteSpace(fetchLocal))
            {
                await writer.WriteLineAsync("FAIL: invalid fetch request");
                return;
            }
            // 立即返回 jobId，下载在后台跑：绝不能让一个请求占着管道实例等到文件下完
            // （管道只有几个实例，占住就等于把 LIST 也堵死 —— 那正是"复制时更卡"的原因）。
            var fetchJob = StartFetchJob(fetchSite, fetchRemote, fetchLocal, fetchBatch ?? string.Empty, isDir: false);
            await writer.WriteLineAsync("STARTED " + fetchJob.Id);
            return;
        }

        // FETCHDIR：递归下载一个远程目录（拖拽/复制整个文件夹）。
        // 与 FETCH 同一套路，只是把"一个文件"换成"一棵树"：服务侧先扫一遍树拿到文件总数，
        // 再逐个下载并把进度聚合到一个队列条目上 —— 一个文件夹 = 一个任务（用户要求），
        // 同时拖多个文件夹时每个文件夹各自一组（扩展为每个顶层文件夹生成一个 batchId）。
        if (string.Equals(operation, "FETCHDIR", StringComparison.Ordinal))
        {
            string? dirSite = await reader.ReadLineAsync(token);
            string? dirRemote = await reader.ReadLineAsync(token);
            string? dirLocalRoot = await reader.ReadLineAsync(token);
            string? dirBatch = await reader.ReadLineAsync(token);
            if (string.IsNullOrWhiteSpace(dirSite) || string.IsNullOrWhiteSpace(dirRemote) ||
                string.IsNullOrWhiteSpace(dirLocalRoot))
            {
                await writer.WriteLineAsync("FAIL: invalid fetchdir request");
                return;
            }
            var dirJob = StartFetchJob(dirSite, dirRemote, dirLocalRoot, dirBatch ?? string.Empty, isDir: true);
            await writer.WriteLineAsync("STARTED " + dirJob.Id);
            return;
        }

        // PUT：把本地文件上传到远程（粘贴 / 编辑回写 / 跨站点复制的上传段）。
        // 与 FETCH 完全同形：立刻回 jobId，上传在后台跑，进传输队列（有进度、可取消）。
        if (string.Equals(operation, "PUT", StringComparison.Ordinal))
        {
            string? putSite = await reader.ReadLineAsync(token);
            string? putRemote = await reader.ReadLineAsync(token);
            string? putLocal = await reader.ReadLineAsync(token);
            string? putBatch = await reader.ReadLineAsync(token);
            if (string.IsNullOrWhiteSpace(putSite) || string.IsNullOrWhiteSpace(putRemote) ||
                string.IsNullOrWhiteSpace(putLocal))
            {
                await writer.WriteLineAsync("FAIL: invalid put request");
                return;
            }
            var putJob = StartFetchJob(putSite, putRemote, putLocal, putBatch ?? string.Empty, isDir: false, isPut: true);
            await writer.WriteLineAsync("STARTED " + putJob.Id);
            return;
        }

        // MKTICKET：扩展在 Ctrl+C 时登记"这次要传什么"。服务登记 jobId 并回它；
        // 票据文本（只有 magic/version/jobId）由扩展自己拼 —— 服务**不把路径写进票据**。
        if (string.Equals(operation, "MKTICKET", StringComparison.Ordinal))
        {
            string? tkSite = await reader.ReadLineAsync(token);
            string? tkCount = await reader.ReadLineAsync(token);
            if (_tickets is null || string.IsNullOrWhiteSpace(tkSite) ||
                !int.TryParse(tkCount, out int itemCount) || itemCount <= 0 || itemCount > 10000)
            {
                await writer.WriteLineAsync("FAIL: invalid mkticket request");
                return;
            }
            var items = new List<TicketItem>();
            for (int i = 0; i < itemCount; i++)
            {
                string? line = await reader.ReadLineAsync(token);
                if (line is null) break;
                var f = line.Split('\t');
                if (f.Length < 5) continue;
                items.Add(new TicketItem
                {
                    Site = tkSite!.Trim(),
                    Remote = f[0],
                    Name = f[1],
                    Size = long.TryParse(f[2], out long sz) ? sz : 0,
                    Mtime = long.TryParse(f[3], out long mt) ? mt : 0,
                    IsFolder = f[4] == "1",
                });
            }
            if (items.Count == 0) { await writer.WriteLineAsync("FAIL: no items"); return; }
            string jobId = _tickets.CreateTicket(items);
            await writer.WriteLineAsync("OK " + jobId);
            return;
        }

        // OPEN-TICKET：双击 .erfdl（或命令行）转到这里。**立刻回 OK**，解析/可能的询问/入队
        // 都放到后台 —— 否则会占着管道实例等用户点确认。
        if (string.Equals(operation, "OPEN-TICKET", StringComparison.Ordinal))
        {
            string? ticketPath = await reader.ReadLineAsync(token);
            if (_tickets is null || string.IsNullOrWhiteSpace(ticketPath))
            {
                await writer.WriteLineAsync("FAIL: invalid ticket");
                return;
            }
            string ticketFilePath = ticketPath!;
            await writer.WriteLineAsync("OK queued");
            _ = Task.Run(() => { string r = _tickets.OpenTicket(ticketFilePath); Log($"open-ticket result: {r}"); });
            return;
        }

        // FETCHSTREAM：把远程文件**直接以字节流**回给调用方（DLL 的 IStream），
        // 不再落 %TEMP% 临时文件 —— 目标文件由 Explorer 直接写，省掉一次完整拷贝
        // 和一份磁盘占用，失败/取消时半成品由 Explorer 自己删（等价 .part 语义）。
        // 协议：写 FETCHSTREAM/site/remote/batchId → 回一行 `OK <jobId>` → 随后同一
        // 管道上就是原始字节，直到服务关闭管道；失败在开头回 `FAIL: ...`。
        if (string.Equals(operation, "FETCHSTREAM", StringComparison.Ordinal))
        {
            string? stSite = await reader.ReadLineAsync(token);
            string? stRemote = await reader.ReadLineAsync(token);
            string? stBatch = await reader.ReadLineAsync(token);
            if (string.IsNullOrWhiteSpace(stSite) || string.IsNullOrWhiteSpace(stRemote))
            {
                await writer.WriteLineAsync("FAIL: invalid fetchstream request");
                return;
            }
            var stJob = new FetchJob
            {
                Id = Guid.NewGuid().ToString("N"),
                Site = stSite!, Remote = stRemote!, Local = "", BatchId = stBatch ?? string.Empty,
            };
            _fetchJobs[stJob.Id] = stJob;
            await writer.WriteLineAsync("OK " + stJob.Id);
            Log($"stream start id='{stJob.Id}' site='{stSite}' remote='{stRemote}' batch='{stBatch}'");
            await StreamFetchAsync(stJob, stream);
            _ = Task.Delay(TimeSpan.FromMinutes(5)).ContinueWith(t => _fetchJobs.TryRemove(stJob.Id, out var _));
            return;
        }

        // FETCHSTATUS：查询一个后台下载任务。短请求，秒回 —— 扩展侧靠它区分
        // "还在下" / "下完了" / "失败了" / "被用户取消了"。
        if (string.Equals(operation, "FETCHSTATUS", StringComparison.Ordinal))
        {
            var jobId = await reader.ReadLineAsync(token);
            if (jobId is not null && _fetchJobs.TryGetValue(jobId, out var job))
            {
                switch ((FetchJobState)Volatile.Read(ref job.State))
                {
                    case FetchJobState.Done: await writer.WriteLineAsync("DONE"); break;
                    case FetchJobState.Cancelled: await writer.WriteLineAsync("CANCELLED"); break;
                    case FetchJobState.Failed: await writer.WriteLineAsync("FAILED " + job.Message); break;
                    default: await writer.WriteLineAsync($"RUNNING {job.Done} {job.Total}"); break;
                }
            }
            else
            {
                await writer.WriteLineAsync("UNKNOWN");
            }
            return;
        }

        // WSLSTAT：wsl 混合站点（Type=wsl）的两段式第二段。
        // LIST 走 \\wsl$（9P，快，内容先出屏）；但 9P 的 POSIX 元数据全废（主机实测），
        // mode/owner/group/symlink 必须经 wsl.exe 批量 stat —— 一次调用拿全目录（~90ms）。
        // 扩展在 LIST 渲染后异步调这里，拿到就 patch 缓存并 UPDATEDIR：
        // 「内容先出来，元数据稍后接上」。无状态调用，不占 _providerGate。
        if (string.Equals(operation, "WSLSTAT", StringComparison.Ordinal))
        {
            string? wsSite = await reader.ReadLineAsync(token);
            string? wsPath = await reader.ReadLineAsync(token);
            if (string.IsNullOrWhiteSpace(wsSite) || wsPath is null)
            {
                await writer.WriteLineAsync("FAIL: invalid wslstat request");
                return;
            }
            try
            {
                var connection = FindConnection(wsSite);
                var fs = ProviderFactory.Get(connection);
                if (fs is not WslFileSystem wsl)
                {
                    await writer.WriteLineAsync("FAIL: not a wsl site");
                    return;
                }
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var items = wsl.ListPosixMetadata(NormalizeRemotePath(wsPath));
                // 一次 Write 而不是逐行 WriteLineAsync：扩展侧拿到的是单块数据，
                // 读循环一轮就能收完（逐行写会把每条目拖进一轮调度，74 条实测 2.4s）。
                var tail = NormalizeRemotePath(wsPath).TrimEnd('/');
                var outText = new System.Text.StringBuilder(items.Count * 64);
                foreach (var it in items)
                    outText.Append("POSIX\t").Append(it.Mode).Append('\t').Append(it.Owner).Append('\t')
                           .Append(it.Group).Append('\t').Append(tail).Append('/').Append(it.Name).Append('\n');
                outText.Append("WSLSTAT-END").Append('\n');
                await writer.WriteAsync(outText.ToString());
                await writer.FlushAsync();
                Log($"wslstat site={wsSite} path={wsPath} n={items.Count} elapsed={sw.ElapsedMilliseconds}ms");
                _status?.ReportSite(wsSite, true);
            }
            catch (Exception ex)
            {
                await writer.WriteLineAsync($"FAIL: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
                ProviderFactory.Invalidate(wsSite);
            }
            return;
        }

        // WSLDU：erf-agent（C2a）的 DU 统计，属性页「大小统计」页的数据源。
        // 直接走 WslAgentClient（不经 Provider，不占 _providerGate，与 WSLSTAT 同为
        // 无状态查询）；agent 不可达/令牌缺失 → FAIL，扩展侧属性页显示降级提示。
        if (string.Equals(operation, "WSLDU", StringComparison.Ordinal))
        {
            string? duSite = await reader.ReadLineAsync(token);
            string? duPath = await reader.ReadLineAsync(token);
            if (string.IsNullOrWhiteSpace(duSite) || duPath is null)
            {
                await writer.WriteLineAsync("FAIL: invalid wsldu request");
                return;
            }
            var duConn = FindConnection(duSite);
            if (duConn is null || !string.Equals(duConn.Type, "wsl", StringComparison.OrdinalIgnoreCase))
            {
                await writer.WriteLineAsync("FAIL: not a wsl site");
                return;
            }
            try
            {
                var agent = new WslAgentClient(duConn.Host.Trim());
                if (!agent.EnsureRunning())
                {
                    await writer.WriteLineAsync("FAIL: erf-agent 不可达（未安装或未启动；见 src-agent/install-agent.ps1）");
                    return;
                }
                var du = agent.Du(NormalizeRemotePath(duPath));
                await writer.WriteLineAsync($"DU\t{du.Files}\t{du.Dirs}\t{du.BytesDu}\t{du.SizeFiles}\t{du.AllocFiles}\t{du.AllocDedup}");
                await writer.WriteLineAsync("DU-END");
                _status?.ReportSite(duSite, true);
            }
            catch (Exception ex)
            {
                await writer.WriteLineAsync($"FAIL: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            }
            return;
        }

        // CANCEL：让常驻服务**真的停下**同一批（batchId）还在跑的传输。
        // 触发点有两个：用户在传输队列里点「取消」；以及 Explorer 的复制对话框被取消
        //（我们的流没读完就被释放了）。只"不再读流"不够 —— 服务侧照样会把整棵树下完。
        if (string.Equals(operation, "CANCEL", StringComparison.Ordinal))
        {
            var cancelBatch = await reader.ReadLineAsync(token) ?? string.Empty;
            // The bridge owns the actual work item. Cancelling only the UI row is
            // racy: a just-started FETCH may not have posted its row yet.
            int cancelledJobs = CancelFetchJobs(cancelBatch);
            int cancelledTasks = _transfers?.CancelBatch(cancelBatch) ?? 0;
            Log($"cancel request batch='{cancelBatch}' jobs={cancelledJobs} queueRows={cancelledTasks}");
            await writer.WriteLineAsync("OK " + cancelledJobs);
            return;
        }

        // RESOLVE：跟随符号链接问"目标是目录 / 文件 / 还是问不出来"。
        // 专供 Explorer 双击"未解析链接"时调用（用户 2026-12-05 拍板：把决定权交给用户）。
        // 这是用户主动在等答案，所以用正常超时（SFTP 15s），不是列目录那 600ms；
        // 用独立的 provider 实例，不占浏览连接池、不拿 _providerGate —— 一个慢链接
        // 不该把同一站点的其它浏览请求一起堵住。
        if (string.Equals(operation, "RESOLVE", StringComparison.Ordinal))
        {
            string? rsSite = await reader.ReadLineAsync(token);
            string? rsPath = await reader.ReadLineAsync(token);
            if (string.IsNullOrWhiteSpace(rsSite) || string.IsNullOrWhiteSpace(rsPath))
            {
                await writer.WriteLineAsync("FAIL: invalid resolve request");
                return;
            }
            try
            {
                var conn = FindConnection(rsSite);
                string verdict = await Task.Run(() =>
                {
                    using var probe = ProviderFactory.Create(conn);
                    var e = probe.Stat(NormalizeRemotePath(rsPath));
                    if (e is null) return "OK dangling";          // 明确不存在
                    if (e.SymlinkUnresolved) return "OK unresolved"; // 问了，但还是没答案
                    return e.IsDirectory ? "OK folder" : "OK file";
                });
                Log($"resolve site={rsSite} path='{rsPath}' -> {verdict}");
                await writer.WriteLineAsync(verdict);
            }
            catch (Exception ex)
            {
                await writer.WriteLineAsync($"FAIL: {SanitizeBridgeError(ex.Message)}");
                ProviderFactory.Invalidate(rsSite);
            }
            return;
        }

        string? siteName = await reader.ReadLineAsync(token);
        string? path = await reader.ReadLineAsync(token);
        if (!string.Equals(operation, "LIST", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(siteName))
        {
            await writer.WriteLineAsync("FAIL: invalid bridge request");
            return;
        }

        var remotePath = path ?? string.Empty;
        try
        {
            var response = await GetListingAsync(siteName, remotePath);
            _status?.ReportSite(siteName, true);      // 能列出内容 = 该站点连接正常
            await writer.WriteAsync(response);
            // 列表已经交给 Explorer 了，慢链接的"到底是不是目录"放到后台慢慢问（见方法注释）。
            ScheduleSymlinkResolve(siteName, remotePath, response);
        }
        catch (Exception ex)
        {
            await writer.WriteLineAsync($"FAIL: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            _status?.ReportSite(siteName, false);   // 列不出来 = 该站点连接不正常（R 变红）
            if (!string.IsNullOrWhiteSpace(siteName)) ProviderFactory.Invalidate(siteName);
        }
    }

    private void ClearListingCache(string? siteName)
    {
        int memory;
        lock (_listingCacheGate)
        {
            if (string.IsNullOrWhiteSpace(siteName) || siteName == "*")
            {
                memory = _listingCache.Count;
                _listingCache.Clear();
            }
            else
            {
                // 键不再折叠大小写：清除也按"已解析的规范站点名"算前缀。
                string canonical = siteName;
                try
                {
                    if (FindConnection(siteName, out var resolved) is not null || !string.IsNullOrEmpty(resolved))
                        canonical = resolved;
                }
                catch { /* 解析失败就用原样前缀，清不到也不致命 */ }
                var prefix = canonical + "\0";
                var doomed = _listingCache.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
                foreach (var key in doomed) _listingCache.Remove(key);
                memory = doomed.Length;
            }
        }
        // 磁盘快照的清除放在锁外：sqlite 带 4 秒 busy 超时，占着缓存锁做 I/O 会把
        // 同时进来的 LIST 一起堵死。
        // 只有"全清"（设置里那个「清空目录缓存」按钮）才动磁盘：单站点/单目录的失效
        // 是远程操作后的正常回收，不该顺手删掉别人的热快照。
        if (string.IsNullOrWhiteSpace(siteName) || siteName == "*")
        {
            int disk = 0;
            try
            {
                using var db = OpenCacheDb();
                if (db is not null)
                {
                    using var del = db.CreateCommand();
                    del.CommandText = "DELETE FROM bridge_listings";
                    disk += del.ExecuteNonQuery();
                    try
                    {
                        // dir_cache 是 DLL 写的表，服务这边不一定已经存在。
                        using var delDir = db.CreateCommand();
                        delDir.CommandText = "DELETE FROM dir_cache";
                        disk += delDir.ExecuteNonQuery();
                    }
                    catch { }
                }
            }
            catch (Exception ex) { Log($"清空磁盘目录缓存失败: {ex.Message}"); }
            Log($"目录缓存已清空 memory={memory} disk={disk}");
        }
    }

    // Explorer can ask for the same directory concurrently while it binds a
    // target and prepares its view.  Keep completed responses briefly as well:
    // ERF preflight warms every path component before the original Explorer
    // window navigates.  Remote mutations send CACHE-CLEAR, so a confirmed
    // write never leaves this cache authoritative.
    /// <summary>
    /// 列表缓存的键：规范站点名 + 远程路径。解析不到（不存在/歧义）时退回原名 ——
    /// 后续 BuildListingAsync 会产出 FAIL，失败从不缓存，所以这个键只是占位。
    /// 后台补解析也要用它才能改到同一条缓存，所以单独抽出来。
    /// </summary>
    private string ListingKey(string siteName, string remotePath)
    {
        try
        {
            return (FindConnection(siteName, out var canonical) is not null ? canonical : siteName)
                   + "\0" + remotePath;
        }
        catch { return siteName + "\0" + remotePath; }
    }

    private Task<string> GetListingAsync(string siteName, string remotePath)
    {
        // 键用**规范站点名**（配置里的拼写）：大小写同名站点绝不共享缓存条目。
        string key = ListingKey(siteName, remotePath);
        lock (_listingCacheGate)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var expired in _listingCache.Where(pair => pair.Value.ExpiresAt <= now).Select(pair => pair.Key).ToArray())
                _listingCache.Remove(expired);

            if (_listingCache.TryGetValue(key, out var existing))
                return existing.Response; // completed hit or in-flight coalescing

            var task = BuildListingAsync(siteName, remotePath);
            _listingCache[key] = new ListingCacheEntry(task, now + CompletedListingCacheLifetime);
            _ = task.ContinueWith(t =>
            {
                lock (_listingCacheGate)
                {
                    if (_listingCache.TryGetValue(key, out var cur) && ReferenceEquals(cur.Response, task) &&
                        (t.IsFaulted || t.IsCanceled || (t.Status == TaskStatus.RanToCompletion && t.Result.StartsWith("FAIL:", StringComparison.Ordinal))))
                        _listingCache.Remove(key); // failures are never cached
                }
            }, TaskScheduler.Default);
            return task;
        }
    }

    // 「这个链接刚问过、问不出来」的记忆：同一个链接连续超时的时候，后台每进一次目录
    // 都会再开一条连接等 15s，纯属空转。10 分钟内不重复问；挂载恢复后最多等 10 分钟。
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _symlinkProbeCooldown
        = new(StringComparer.Ordinal);
    private static readonly TimeSpan SymlinkProbeCooldown = TimeSpan.FromMinutes(10);

    /// <summary>
    /// 列表里出现"符号链接目标类型没判定出来"的条目时（跟随 STAT 超出 600ms 预算，通常是
    /// 目标在未挂载/不可达的盘上），在这里用**独立连接**、按正常超时补一次解析。
    /// 成功就把内存缓存里那几行的"是目录"改回来，并丢掉磁盘快照 —— 用户下次进目录/F5
    /// 看到的就是正确结果。不主动 SHChangeNotify：刷新时机交给资源管理器，服务不去戳
    /// 别人的窗口状态（这条路只在极少数慢链接上跑，失败了也静默）。
    /// </summary>
    private void ScheduleSymlinkResolve(string siteName, string remotePath, string response)
    {
        if (string.IsNullOrEmpty(response)) return;
        var lines = response.Split('\n');
        var pending = new List<(int Line, string Path)>();
        for (int i = 0; i < lines.Length; i++)
        {
            var f = lines[i].TrimEnd('\r').Split('\t');
            if (f.Length < 14 || !string.Equals(f[0], "ITEM", StringComparison.Ordinal)) continue;
            if (!string.Equals(f[7], "1", StringComparison.Ordinal)
                || !string.Equals(f[13], "1", StringComparison.Ordinal)) continue;   // 只补"链接 + 未解析"
            string parent = f[8];
            string child = parent.EndsWith("/", StringComparison.Ordinal) ? parent + f[9] : parent + "/" + f[9];
            pending.Add((i, child));
        }
        if (pending.Count == 0) return;

        _ = Task.Run(() =>
        {
            try
            {
                var conn = FindConnection(siteName);
                using var probe = ProviderFactory.Create(conn);   // 独立实例：不占浏览连接池
                var resolved = new Dictionary<int, bool>();
                foreach (var (line, linkPath) in pending)
                {
                    string cooldownKey = siteName + "\0" + linkPath;
                    if (_symlinkProbeCooldown.TryGetValue(cooldownKey, out var last)
                        && DateTimeOffset.UtcNow - last < SymlinkProbeCooldown) continue;
                    try
                    {
                        var e = probe.Stat(linkPath);   // 这里的 15s 是后台在等，不挡任何人
                        if (e is null || e.SymlinkUnresolved)
                        {
                            _symlinkProbeCooldown[cooldownKey] = DateTimeOffset.UtcNow;
                            continue;
                        }
                        resolved[line] = e.IsDirectory;
                        _symlinkProbeCooldown.TryRemove(cooldownKey, out _);
                    }
                    catch { _symlinkProbeCooldown[cooldownKey] = DateTimeOffset.UtcNow; }
                }
                if (resolved.Count == 0) return;

                foreach (var pair in resolved)
                {
                    var f = lines[pair.Key].TrimEnd('\r').Split('\t');
                    f[6] = pair.Value ? "1" : "0";
                    f[13] = "0";
                    lines[pair.Key] = string.Join('\t', f) + "\r";
                }
                string updated = string.Join('\n', lines);

                string key = ListingKey(siteName, remotePath);
                lock (_listingCacheGate)
                {
                    if (_listingCache.ContainsKey(key))
                        _listingCache[key] = new ListingCacheEntry(
                            Task.FromResult(updated), DateTimeOffset.UtcNow + CompletedListingCacheLifetime);
                }
                // 写回磁盘快照：下次 erf: 直达的首屏可以直接用这份（目录位已经修正），
                // 如果只是删掉，下次又会重新 LIST、再退化一次，白问。
                using (var db = OpenCacheDb())
                    StoreBridgeListing(db, FindCanonicalName(siteName), remotePath, updated);
                Log($"symlink resolve done site={siteName} path='{remotePath}' n={resolved.Count}");
            }
            catch (Exception ex)
            {
                Log($"symlink resolve skipped site={siteName} path='{remotePath}': {SanitizeBridgeError(ex.Message)}");
            }
        });
    }

    /// <summary>站点名规范化（缓存表里存的是配置里的拼写，大小写必须一致才能改到那一行）。</summary>
    private string FindCanonicalName(string siteName)
    {
        try { return FindConnection(siteName, out var canonical) is not null ? canonical : siteName; }
        catch { return siteName; }
    }

    private async Task<string> DeleteAsync(string siteName, string requestedPath, bool recursive)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        OperationHandle? progress = null;
        bool gateHeld = false;
        try
        {
            var connection = FindConnection(siteName);
            var root = NormalizeRemotePath(connection.StartPath);
            var path = NormalizeRemotePath(requestedPath);
            if (!IsAtOrBelow(path, root) || path == root)
                return "FAIL: refusing to delete the configured site root or a path outside it";

            progress = _operationQueue?.Begin(siteName, path,
                RemoteOperationQueueWindow.OperationKind.Delete,
                () => { try { cancellation.Cancel(); } catch { } });
            progress?.Update(0, 0, Ui.IsEnglish ? "Waiting for remote connection" : "等待远程连接");

            await _providerGate.WaitAsync(cancellation.Token);
            gateHeld = true;
            var fs = ProviderFactory.Get(connection);
            await Task.Run(() => ExecuteDelete(fs, path, recursive, cancellation.Token, progress), cancellation.Token);
            ClearListingCache(siteName);
            progress?.Complete(true, false, null);
            return "OK";
        }
        // 只有**我们自己的** token 被取消才算用户取消：SSH.NET 在超时/断连时
        // 也会抛 OperationCanceledException，那属于可重试的失败，不能回成 cancelled
        //（扩展侧对 cancelled 的语义是永久放弃、不再重试）。
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            progress?.Complete(false, true, null);
            return "FAIL: cancelled";
        }
        catch (Exception ex)
        {
            ProviderFactory.Invalidate(siteName);
            progress?.Complete(false, false, ex.Message);
            return $"FAIL: {SanitizeBridgeError(ex.Message)}";
        }
        finally
        {
            if (gateHeld) _providerGate.Release();
        }
    }

    /// <summary>一个后台下载任务（单文件或整棵目录树）。
    /// 存在的理由：桥接请求必须**立刻**返回，不能占着管道实例等下载完。</summary>
    // FETCHSTATUS is a typed protocol boundary. Do not infer a user cancel from
    // an exception message: cancellation is a terminal state owned by the job.
    private enum FetchJobState { Running, Done, Failed, Cancelled }
    private readonly record struct FetchResult(FetchJobState State, string Message);

    private sealed class FetchJob
    {
        public string Id = "";
        public string Site = "", Remote = "", Local = "", BatchId = "";
        public bool IsPut;              // true = 上传（PUT），false = 下载（FETCH/FETCHDIR）
        public bool AtomicLocal;        // true = 先下到 <Local>.rfs-part，完成后再原子改名（票据路径用）
        public long Done, Total;
        public int State = (int)FetchJobState.Running;
        public string Message = "";
        public readonly CancellationTokenSource Cts = new();
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, FetchJob> _fetchJobs = new();

    /// <summary>登记一个后台下载并立即返回（调用方把 job.Id 回给扩展）。</summary>
    private FetchJob StartFetchJob(string site, string remote, string local, string batchId, bool isDir, bool isPut = false)
    {
        var job = new FetchJob
        {
            Id = Guid.NewGuid().ToString("N"),
            Site = site, Remote = remote, Local = local, BatchId = batchId, IsPut = isPut,
        };
        _fetchJobs[job.Id] = job;
        Log($"fetch queued id='{job.Id}' site='{site}' remote='{remote}' temp='{local}' batch='{batchId}' kind={(isPut ? "put" : isDir ? "dir" : "file")} free={AvailableBytes(local)}");
        _ = Task.Run(async () =>
        {
            try
            {
                FetchResult result = isPut
                    ? await PutAsync(job)
                    : (isDir ? await FetchDirAsync(job) : await FetchAsync(job));
                job.Message = result.Message;
                Volatile.Write(ref job.State, (int)result.State);
                Log($"fetch terminal id='{job.Id}' batch='{job.BatchId}' state={result.State} message='{result.Message}'");
            }
            catch (Exception ex)
            {
                job.Message = SanitizeBridgeError(ex.Message);
                Volatile.Write(ref job.State, (int)FetchJobState.Failed);
                Log($"fetch unhandled id='{job.Id}' batch='{job.BatchId}' exception='{SanitizeBridgeError(ex.ToString())}'");
            }
            finally
            {
                // 任务留在字典里一会儿，让扩展来得及查到最终状态；之后由下次清理回收。
                _ = Task.Delay(TimeSpan.FromMinutes(5)).ContinueWith(t => _fetchJobs.TryRemove(job.Id, out var _));
            }
        });
        return job;
    }

    private int CancelFetchJobs(string batchId)
    {
        if (string.IsNullOrWhiteSpace(batchId)) return 0;
        int count = 0;
        foreach (FetchJob job in _fetchJobs.Values)
        {
            if (!string.Equals(job.BatchId, batchId, StringComparison.Ordinal) ||
                (FetchJobState)Volatile.Read(ref job.State) != FetchJobState.Running) continue;
            try
            {
                job.Cts.Cancel();
                count++;
                Log($"cancel requested id='{job.Id}' batch='{batchId}' temp='{job.Local}'");
            }
            catch (ObjectDisposedException) { }
        }
        return count;
    }

    private static bool DeleteIncompleteFetchOutput(string path)
    {
        try
        {
            if (!File.Exists(path)) return true;
            File.Delete(path);
            return !File.Exists(path);
        }
        catch { return false; }
    }
    private static long AvailableBytes(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) ? -1 : new DriveInfo(root).AvailableFreeSpace;
        }
        catch { return -1; }
    }
    /// <summary>诊断日志（%TEMP%/rfs-tasks.log，与 TransferTaskService / SshConfigReader 同一份）。</summary>
    private static void Log(string message)
    {
        try
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "rfs-tasks.log"),
                DateTime.Now.ToString("HH:mm:ss.fff") + " " + message + Environment.NewLine);
        }
        catch { }
    }

    /// <summary>下载一个远程文件到本地路径。
    ///
    /// 归属：**传输队列**（上传/下载属于传输；删除/改权限/改所有者才属于操作队列）。
    /// `BeginManagedTask` 正是为"不由 CLI 进程执行的传输"准备的：它的取消回调直接接
    /// 我们的 CancellationToken，所以取消能真正中断一个正在下载的大文件。</summary>
    private async Task<FetchResult> FetchAsync(FetchJob job)
    {
        var siteName = job.Site; var remotePath = job.Remote; var localPath = job.Local; var batchId = job.BatchId;
        // 票据路径：先下到 <目标>.rfs-part，完成后再原子改名（半成品不落成正式名）。
        string fetchPath = job.AtomicLocal ? localPath + ".rfs-part" : localPath;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, job.Cts.Token);
        TransferTask? task = null;
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            var connection = FindConnection(siteName);
            var remote = NormalizeRemotePath(remotePath);
            if (string.IsNullOrWhiteSpace(localPath)) return new(FetchJobState.Failed, "missing local path");
            var fileName = System.IO.Path.GetFileName(localPath);
            // Cancel runs inline on the UI thread when the user clicks 取消; hand the
            // actual token cancel to the thread pool so SSH.NET teardown never blocks
            // the UI thread, and never let a throwing registration escape.
            task = _transfers?.BeginManagedTask("download", siteName, fileName, remote,
                () => System.Threading.ThreadPool.QueueUserWorkItem(_ => { try { cancellation.Cancel(); } catch { } }), batchId);
            // 传输档：与浏览分开超时预算（2026-12-05）。浏览实例仍在 LIST 路径里走池。
            using var fs = ProviderFactory.CreateForTransfer(connection);
            await Task.Run(() =>
            {
                using var gate = SiteGate.Acquire(siteName, cancellation.Token);   // 站点级并发上限
                cancellation.Token.ThrowIfCancellationRequested();
                fs.EnsureConnected();
                cancellation.Token.ThrowIfCancellationRequested();
                fs.Download(remote, fetchPath, (done, total) =>
                {
                    job.Done = done; job.Total = total;
                    if (task is not null)
                    {
                        _transfers?.WaitWhilePaused(task, cancellation.Token);
                        _transfers?.UpdateManagedTask(task, done, total, fileName);
                    }
                }, false, cancellation.Token);
            }, cancellation.Token);
            // A CANCEL racing the final progress callback still wins over success.
            cancellation.Token.ThrowIfCancellationRequested();
            if (job.AtomicLocal)
            {
                // 同上传侧：刚下完就改名会撞 AV 实时扫描的共享冲突，退避重试让过扫描期。
                try { FileOps.MoveWithRetry(fetchPath, localPath, cancellation.Token); }
                catch (Exception ex)
                {
                    try { File.Delete(fetchPath); } catch { }
                    throw new IOException($"无法把 {fetchPath} 改名成 {localPath}: {ex.Message}", ex);
                }
            }
            if (task is not null) _transfers?.CompleteManagedTask(task, true, null);
            Log($"fetch done id='{job.Id}' site='{siteName}' remote='{remote}' temp='{localPath}' bytes={job.Total} free={AvailableBytes(localPath)} batch='{batchId}'");
            return new(FetchJobState.Done, "");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (task is not null) _transfers?.CompleteManagedTask(task, false, null, cancelled: true);
            bool cleaned = DeleteIncompleteFetchOutput(fetchPath);
            Log($"fetch cancelled id='{job.Id}' site='{siteName}' remote='{remotePath}' temp='{localPath}' cleaned={cleaned} bytes={job.Done}/{job.Total} free={AvailableBytes(localPath)} batch='{batchId}'");
            return new(FetchJobState.Cancelled, "");
        }
        catch (Exception ex)
        {
            string message = SanitizeBridgeError(ex.Message);
            if (task is not null) _transfers?.CompleteManagedTask(task, false, message);
            bool cleaned = DeleteIncompleteFetchOutput(fetchPath);
            Log($"fetch failed id='{job.Id}' site='{siteName}' remote='{remotePath}' temp='{localPath}' cleaned={cleaned} bytes={job.Done}/{job.Total} free={AvailableBytes(localPath)} batch='{batchId}' exception='{SanitizeBridgeError(ex.ToString())}'");
            // 高可读性诊断：失败当场记下站点/路径/进度/清理结果等上下文，供诊断页导出。
            DiagnosticLog.Failure("fetch", siteName, "download", remotePath, ex,
                ("任务ID", job.Id), ("本地临时", localPath), ("进度", $"{job.Done}/{job.Total}"),
                ("批次", batchId), ("残留清理", cleaned.ToString()), ("剩余空间", AvailableBytes(localPath).ToString()));
            return new(FetchJobState.Failed, message);
        }
    }

    /// <summary>直传流：把远程文件**直接**写进调用方的流（命名管道），不落本地临时文件。
    /// 暂停/取消都作用在这条流上；调用方关掉管道即视为取消。</summary>
    private async Task StreamFetchAsync(FetchJob job, Stream output)
    {
        var siteName = job.Site; var remotePath = job.Remote; var batchId = job.BatchId;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, job.Cts.Token);
        TransferTask? task = null;
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            var connection = FindConnection(siteName);
            var remote = NormalizeRemotePath(remotePath);
            var fileName = System.IO.Path.GetFileName(remote);
            // 复制对话框驱动的直传流：**不允许暂停**（暂停会让 Shell 的复制停滞、Explorer
            // 显示忙碌光标），只能等待或取消 —— 见 TransferTask.CanPause。
            task = _transfers?.BeginManagedTask("download", siteName, fileName, remote,
                () => System.Threading.ThreadPool.QueueUserWorkItem(_ => { try { cancellation.Cancel(); } catch { } }),
                batchId, canPause: false);
            using var fs = ProviderFactory.Create(connection);
            await Task.Run(() =>
            {
                using var gate = SiteGate.Acquire(siteName, cancellation.Token);   // 站点级并发上限
                cancellation.Token.ThrowIfCancellationRequested();
                fs.EnsureConnected();
                cancellation.Token.ThrowIfCancellationRequested();
                fs.DownloadToStream(remote, output, (done, total) =>
                {
                    job.Done = done; job.Total = total;
                    if (task is not null) _transfers?.UpdateManagedTask(task, done, total, fileName);
                }, cancellation.Token);
            }, cancellation.Token);
            Volatile.Write(ref job.State, (int)FetchJobState.Done);
            if (task is not null) _transfers?.CompleteManagedTask(task, true, null);
            Log($"stream done id='{job.Id}' site='{siteName}' remote='{remote}' bytes={job.Done} batch='{batchId}'");
        }
        catch (Exception ex)
        {
            // 调用方关掉管道（用户取消/放弃）也是取消：IOException / 断管 / OCE。
            bool cancelled = cancellation.IsCancellationRequested || ex is IOException ||
                             ex.InnerException is IOException || ex is OperationCanceledException;
            if (cancelled)
            {
                Volatile.Write(ref job.State, (int)FetchJobState.Cancelled);
                if (task is not null) _transfers?.CompleteManagedTask(task, false, null, cancelled: true);
                Log($"stream cancelled id='{job.Id}' site='{siteName}' remote='{remotePath}' bytes={job.Done} batch='{batchId}'");
            }
            else
            {
                string message = SanitizeBridgeError(ex.Message);
                job.Message = message;
                Volatile.Write(ref job.State, (int)FetchJobState.Failed);
                if (task is not null) _transfers?.CompleteManagedTask(task, false, message);
                Log($"stream failed id='{job.Id}' site='{siteName}' remote='{remotePath}' bytes={job.Done} exception='{SanitizeBridgeError(ex.ToString())}'");
            }
        }
    }

    /// <summary>目标目录里有没有与 <paramref name="remotePath"/> 文件名**只差大小写**的条目。
    /// 完全同名的返回 null（那是既有的覆盖语义，不归这道检查管）；列目录失败也不拦 ——
    /// 这是提示性检查，不能因为一个 LIST 失败就把上传整个堵死。</summary>
    private static string? FindCaseConflict(IRemoteFileSystem fs, string remotePath)
    {
        try
        {
            string trimmed = remotePath.TrimEnd('/');
            int slash = trimmed.LastIndexOf('/');
            string parent = slash > 0 ? trimmed[..slash] : "/";
            string name = slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
            foreach (var e in fs.List(parent))
                if (string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(e.Name, name, StringComparison.Ordinal))
                    return e.Name;
        }
        catch { }
        return null;
    }

    /// <summary>上传一个本地文件到远程（粘贴 / 编辑回写 / 跨站点复制）。
    /// 与 FetchAsync 同构：走**传输队列**、进度聚合到同一个任务上、取消是终态。</summary>
    private async Task<FetchResult> PutAsync(FetchJob job)
    {
        var siteName = job.Site; var remotePath = job.Remote; var localPath = job.Local; var batchId = job.BatchId;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, job.Cts.Token);
        TransferTask? task = null;
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            var connection = FindConnection(siteName);
            var remote = NormalizeRemotePath(remotePath);
            if (string.IsNullOrWhiteSpace(localPath))
                return new(FetchJobState.Failed, "missing local path");
            // 2026-09-25：拖放 / Ctrl+V 进来的**文件夹**此前被原样当文件上传，服务侧
            // File.Exists(目录) 恒为 false → 一律 "missing local file"，用户只看到
            // 「部分文件上传失败」，真因被盖住（中文路径是误会）。目录现在走递归上传。
            if (Directory.Exists(localPath))
                return await PutDirAsync(job);
            if (!File.Exists(localPath))
                return new(FetchJobState.Failed, $"local path not found: {localPath}");
            var fileName = System.IO.Path.GetFileName(localPath);
            task = _transfers?.BeginManagedTask("upload", siteName, fileName, remote,
                () => System.Threading.ThreadPool.QueueUserWorkItem(_ => { try { cancellation.Cancel(); } catch { } }), batchId);
            using var fs = ProviderFactory.CreateForTransfer(connection);
            await Task.Run(() =>
            {
                using var gate = SiteGate.Acquire(siteName, cancellation.Token);   // 站点级并发上限
                cancellation.Token.ThrowIfCancellationRequested();
                fs.EnsureConnected();
                cancellation.Token.ThrowIfCancellationRequested();
                // 大小写冲突检查（WinSCP 式）：目标目录里已有只差大小写的同名项时先问一声。
                // 大小写敏感的服务器上两者会并存 —— Windows 用户极易误以为会覆盖旧文件；
                // 不敏感的服务器上则会真的覆盖。无论哪种都值得先说一声，不静默替用户做主。
                string? caseConflict = FindCaseConflict(fs, remote);
                if (caseConflict is not null)
                {
                    Log($"put case-conflict id='{job.Id}' target='{remote}' existing='{caseConflict}'");
                    var choice = _transfers?.AskChoice(
                        Ui.IsEnglish ? "Upload: name differs only in case" : "上传：只差大小写的同名项",
                        Ui.IsEnglish
                            ? $"The remote folder already has \"{caseConflict}\", which differs from \"{fileName}\" only by letter case.\n\nOn a case-sensitive server both files will coexist; on a case-insensitive server the existing one will be replaced.\n\nUpload anyway?"
                            : $"远程目录已存在「{caseConflict}」，与要上传的「{fileName}」只差大小写。\n\n大小写敏感的服务器上两者会并存；不敏感的服务器上会覆盖原文件。\n\n仍要上传吗？",
                        Ui.IsEnglish ? "Upload anyway" : "仍要上传");
                    if (choice != RemoteFsClient.TicketChoice.Primary)
                    {
                        job.Cts.Cancel();   // 让 OCE 走"用户取消"分支，而不是"失败"
                        cancellation.Token.ThrowIfCancellationRequested();
                    }
                }
                fs.Upload(localPath, remote, (done, total) =>
                {
                    job.Done = done; job.Total = total;
                    if (task is not null) _transfers?.UpdateManagedTask(task, done, total, fileName);
                }, false, cancellation.Token,
                // 暂停闸门：SFTP 把它挂在**输入流**上（上传线程），不会卡住会话消息线程；
                // FTP 在传输线程的进度回调里调用。取消仍走 token。
                waitWhilePaused: task is null ? null : () => _transfers?.WaitWhilePaused(task, cancellation.Token));
            }, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (task is not null) _transfers?.CompleteManagedTask(task, true, null);
            Log($"put done id='{job.Id}' site='{siteName}' remote='{remote}' src='{localPath}' bytes={job.Total} batch='{batchId}'");
            return new(FetchJobState.Done, "");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (task is not null) _transfers?.CompleteManagedTask(task, false, null, cancelled: true);
            Log($"put cancelled id='{job.Id}' site='{siteName}' remote='{remotePath}' src='{localPath}' bytes={job.Done}/{job.Total} batch='{batchId}'");
            return new(FetchJobState.Cancelled, "");
        }
        catch (Exception ex)
        {
            string message = SanitizeBridgeError(ex.Message);
            if (task is not null) _transfers?.CompleteManagedTask(task, false, message);
            Log($"put failed id='{job.Id}' site='{siteName}' remote='{remotePath}' src='{localPath}' bytes={job.Done}/{job.Total} exception='{SanitizeBridgeError(ex.ToString())}'");
            // 高可读性诊断：上传失败（含 WSL 改名收尾 / ERF WRITE_CLOSE 校验）的上下文一次记全。
            DiagnosticLog.Failure("put", siteName, "upload", remotePath, ex,
                ("任务ID", job.Id), ("本地文件", localPath), ("进度", $"{job.Done}/{job.Total}"),
                ("批次", batchId));
            return new(FetchJobState.Failed, message);
        }
    }

    /// <summary>递归上传一个本地目录到远程（拖放 / Ctrl+V 里"文件夹"的那一项）。
    /// 与 FetchDirAsync 完全同构：先扫本地树拿文件总数，再建远程目录、逐个上传，
    /// 进度按**文件数**聚合到一个队列任务上，暂停/取消语义一致。
    /// 远程根 = remote（顶层文件夹名由扩展侧拼好，与下载侧的本地根对称）。</summary>
    private async Task<FetchResult> PutDirAsync(FetchJob job)
    {
        var siteName = job.Site; var remoteDir = job.Remote; var localRoot = job.Local; var batchId = job.BatchId;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, job.Cts.Token);
        TransferTask? task = null;
        int uploaded = 0, failed = 0;
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            var connection = FindConnection(siteName);
            var remote = NormalizeRemotePath(remoteDir);
            var folderName = System.IO.Path.GetFileName(localRoot.TrimEnd('\\', '/'));
            if (string.IsNullOrEmpty(folderName)) folderName = remote;
            task = _transfers?.BeginManagedTask("upload", siteName, folderName, remote,
                () => System.Threading.ThreadPool.QueueUserWorkItem(_ => { try { cancellation.Cancel(); } catch { } }), batchId);
            _transfers?.UpdateManagedTask(task!, 0, 0, Ui.IsEnglish ? "Scanning local folder" : "正在扫描本地目录");
            using var fs = ProviderFactory.CreateForTransfer(connection);
            await Task.Run(() =>
            {
                using var gate = SiteGate.Acquire(siteName, cancellation.Token);   // 站点级并发上限
                cancellation.Token.ThrowIfCancellationRequested();
                fs.EnsureConnected();
                cancellation.Token.ThrowIfCancellationRequested();
                var dirs = new List<string>();
                var files = new List<(string Local, string Remote)>();
                CollectLocalFiles(localRoot, remote, dirs, files, cancellation.Token);
                int total = files.Count;
                job.Done = 0; job.Total = total;
                if (task is not null)
                    task.ProgressInFiles = true;   // 目录任务：进度单位=文件数（K=千文件）
                    _transfers?.UpdateManagedTask(task, 0, total, Ui.IsEnglish ? $"0 / {total} files" : $"0 / {total} 个文件");
                // 目录先建（浅→深）。CreateDirectory 对**已存在**的目标会报错（SFTP mkdir），
                // 这里刻意吞掉：目标目录本来就可能已经存在，真问题留给随后的上传去暴露。
                foreach (var dir in dirs)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    try { fs.CreateDirectory(dir); } catch { }
                }
                // 文件级并发（与下载侧同一套语义，见 fetchdir 的注释）：目录已建完，
                // 下面只并发传文件。上传侧同样受设置「批量内并发文件数」控制。
                var upOk = new FileCounter();
                var upFail = new FileCounter();
                BatchFileRunner.Run(files, TransferConcurrency.MaxFilesPerBatch, file =>
                {
                    _transfers?.WaitWhilePaused(task, cancellation.Token);
                    try
                    {
                        fs.Upload(file.Local, file.Remote, null, false, cancellation.Token,
                            task is null ? null : () => _transfers?.WaitWhilePaused(task, cancellation.Token));
                        upOk.Increment();
                        return true;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        upFail.Increment();
                        Log($"putdir item failed id='{job.Id}' remote='{file.Remote}' src='{file.Local}' exception='{SanitizeBridgeError(ex.ToString())}'");
                        return false;
                    }
                }, _ =>
                {
                    int done = upOk.Value + upFail.Value;
                    job.Done = done;
                    if (task is not null)
                        _transfers?.UpdateManagedTask(task, done, total,
                            Ui.IsEnglish ? $"{done} / {total} files" : $"{done} / {total} 个文件");
                });
                uploaded = upOk.Value; failed = upFail.Value;
            }, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (task is not null) _transfers?.CompleteManagedTask(task, failed == 0, failed == 0 ? null : $"{failed} file(s) failed");
            string message = failed == 0 ? "" : $"{failed} file(s) failed";
            Log($"putdir done id='{job.Id}' site='{siteName}' remote='{remote}' src='{localRoot}' files={uploaded} failed={failed} batch='{batchId}'");
            return new(failed == 0 ? FetchJobState.Done : FetchJobState.Failed, message);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (task is not null) _transfers?.CompleteManagedTask(task, false, null, cancelled: true);
            Log($"putdir cancelled id='{job.Id}' site='{siteName}' remote='{remoteDir}' src='{localRoot}' files={uploaded}/{job.Total} batch='{batchId}'");
            return new(FetchJobState.Cancelled, "");
        }
        catch (Exception ex)
        {
            string message = SanitizeBridgeError(ex.Message);
            if (task is not null) _transfers?.CompleteManagedTask(task, false, message);
            Log($"putdir failed id='{job.Id}' site='{siteName}' remote='{remoteDir}' src='{localRoot}' files={uploaded}/{job.Total} batch='{batchId}' exception='{SanitizeBridgeError(ex.ToString())}'");
            DiagnosticLog.Failure("putdir", siteName, "upload", remoteDir, ex,
                ("任务ID", job.Id), ("本地根目录", localRoot), ("完成文件", $"{uploaded}/{job.Total}"), ("批次", batchId));
            return new(FetchJobState.Failed, message);
        }
    }

    /// <summary>把本地目录树摊平成 (本地, 远程) 文件列表，并收集需要创建的远程目录（浅→深）。
    /// 符号链接目录当**空目录**占位、不跟随目标 —— 与下载侧 CollectRemoteFiles 同一规则，
    /// 免得往服务器上灌一份链接目标的副本。</summary>
    private static void CollectLocalFiles(string localDir, string remoteDir,
                                          List<string> outDirs, List<(string Local, string Remote)> outFiles,
                                          CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        outDirs.Add(remoteDir);
        foreach (var entry in System.IO.Directory.EnumerateFileSystemEntries(localDir))
        {
            var name = System.IO.Path.GetFileName(entry);
            if (string.IsNullOrEmpty(name)) continue;
            var childRemote = remoteDir.TrimEnd('/') + "/" + name;
            var attrs = System.IO.File.GetAttributes(entry);
            if ((attrs & FileAttributes.Directory) != 0)
            {
                if ((attrs & FileAttributes.ReparsePoint) != 0) outDirs.Add(childRemote);
                else CollectLocalFiles(entry, childRemote, outDirs, outFiles, token);
            }
            else outFiles.Add((entry, childRemote));
        }
    }

    /// <summary>递归下载一个远程目录到本地根：**一个文件夹 = 一个队列任务**（用户要求），
    /// 同时拖多个文件夹时每个文件夹各自一组。
    ///
    /// 与 FetchAsync 一样进**传输队列**；先扫一遍树拿到文件总数，再逐个下载，
    /// 进度聚合到同一个任务上（与 DELETE 的"先列树再执行"同一套路）。</summary>
    private async Task<FetchResult> FetchDirAsync(FetchJob job)
    {
        var siteName = job.Site; var remoteDir = job.Remote; var localRoot = job.Local; var batchId = job.BatchId;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, job.Cts.Token);
        TransferTask? task = null;
        int downloaded = 0, failed = 0;
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            var connection = FindConnection(siteName);
            var remote = NormalizeRemotePath(remoteDir);
            if (string.IsNullOrWhiteSpace(localRoot)) return new(FetchJobState.Failed, "missing local root");
            var folderName = System.IO.Path.GetFileName(remote.TrimEnd('/'));
            if (string.IsNullOrEmpty(folderName)) folderName = remote;
            // 本地树**必须带顶层文件夹名**：Shell 扩展的 descriptor relPath 是
            // "small-5\\f-7723.txt"，LocalPath(rel) = <localRoot>\<rel>。旧实现
            // （CLI getr）也是这么落盘的（CmdGetR 里有明确注释）；搬到服务后一度丢掉
            // 这一层，导致 GetData(FILECONTENTS) 永远找不到文件（"fetch wait failed"）。
            var downloadRoot = System.IO.Path.Combine(localRoot, folderName);
            task = _transfers?.BeginManagedTask("download", siteName, folderName, remote,
                () => System.Threading.ThreadPool.QueueUserWorkItem(_ => { try { cancellation.Cancel(); } catch { } }), batchId);
            using var fs = ProviderFactory.CreateForTransfer(connection);
            await Task.Run(() =>
            {
                using var gate = SiteGate.Acquire(siteName, cancellation.Token);   // 站点级并发上限
                cancellation.Token.ThrowIfCancellationRequested();
                // 「扫描」状态拿到槽位后才显示：排队等槽位的任务不该误报「正在扫描远程目录」
                // （2026-11-18 用户反馈：并发设 4 却看到约 10 个同时显示扫描）。
                _transfers?.UpdateManagedTask(task!, 0, 0, Ui.IsEnglish ? "Scanning remote folder" : "正在扫描远程目录");
                fs.EnsureConnected();
                cancellation.Token.ThrowIfCancellationRequested();
                if (fs is ITreeTransfer tt)
                {
                    // erf：LIST_TREE 一次拉整树 + BATCH_READ 聚合推流（大文件回落 READ），
                    // 省逐目录 List 与逐文件下载往返。进度单位=文件数（K=千文件）。
                    if (task is not null) task.ProgressInFiles = true;
                    var (ok, fail) = tt.DownloadTree(remote, downloadRoot, (done, total) =>
                    {
                        job.Done = done; job.Total = total;
                        if (task is not null)
                            _transfers?.UpdateManagedTask(task, done, total,
                                Ui.IsEnglish ? $"{done} / {total} files" : $"{done} / {total} 个文件");
                    }, cancellation.Token);
                    downloaded = ok; failed = fail;
                }
                else
                {
                var files = new List<(string Remote, string Local)>();
                // 严格枚举：拿不到的目录会被记下来（而不是被当成空目录），最终计入任务失败。
                var listFailures = CollectRemoteFiles(fs, remote, downloadRoot, files, cancellation.Token);
                int total = files.Count;
                job.Done = 0; job.Total = total;
                if (task is not null) task.ProgressInFiles = true;   // 目录任务：进度单位=文件数（K=千文件）
                if (task is not null) _transfers?.UpdateManagedTask(task, 0, total,
                    Ui.IsEnglish ? $"0 / {total} files" : $"0 / {total} 个文件");
                // 文件级并发：单流跑不满带宽（延迟/Nagle 限制），这是批量吞吐的主要
                // 杠杆。并发度见设置「批量内并发文件数」（1 = 串行，历史行为）。
                // 语义与原串行版逐条对齐：单文件失败不中断整批、暂停/取消在文件之间
                // 仍生效、job.Done = 成功+失败。
                // 计数用 FileCounter（原 downloaded/failed 是普通 int，Interlocked
                // 不能作用于 ref 参数——闭包里也拿不到 ref 局部变量）。
                var dlOk = new FileCounter();
                var dlFail = new FileCounter();
                BatchFileRunner.Run(files, TransferConcurrency.MaxFilesPerBatch, file =>
                {
                    _transfers?.WaitWhilePaused(task, cancellation.Token);
                    try
                    {
                        var dir = System.IO.Path.GetDirectoryName(file.Local);
                        if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
                        fs.Download(file.Remote, file.Local,
                            (_, _) => _transfers?.WaitWhilePaused(task, cancellation.Token), false, cancellation.Token);
                        dlOk.Increment();
                        return true;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        dlFail.Increment();
                        Log($"fetchdir item failed id='{job.Id}' remote='{file.Remote}' exception='{SanitizeBridgeError(ex.ToString())}'");
                        // 单文件失败此前只写 rfs-tasks.log，诊断页看不到——补上高可读性记录。
                        DiagnosticLog.Failure("fetchdir-item", siteName, "download", file.Remote, ex,
                            ("任务ID", job.Id), ("本地目标", file.Local), ("批次", batchId));
                        return false;
                    }
                }, _ =>
                {
                    int done = dlOk.Value + dlFail.Value;
                    job.Done = done;
                    if (task is not null)
                        _transfers?.UpdateManagedTask(task, done, total,
                            Ui.IsEnglish ? $"{done} / {total} files" : $"{done} / {total} 个文件");
                });
                downloaded = dlOk.Value; failed = dlFail.Value;

                // 列举失败 = 整棵子树没拿到，必须计入失败，否则就是"目录建了文件没下还报成功"。
                if (listFailures.Count > 0)
                {
                    failed += listFailures.Count;
                    string detail = string.Join(" | ", listFailures.Take(20));
                    Log($"fetchdir list failed id='{job.Id}' site='{siteName}' dirs={listFailures.Count} detail='{SanitizeBridgeError(detail)}'");
                    DiagnosticLog.FailureText("fetchdir-list", siteName, "download", remote,
                        $"{listFailures.Count} 个目录列举失败（整棵子树未下载）: {detail}",
                        ("任务ID", job.Id), ("失败目录数", listFailures.Count.ToString()),
                        ("已下文件", downloaded.ToString()), ("计划文件", total.ToString()), ("批次", batchId));
                }
                }
            }, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (task is not null) _transfers?.CompleteManagedTask(task, failed == 0, failed == 0 ? null : $"{failed} file(s) failed");
            string message = failed == 0 ? "" : $"{failed} file(s) failed";
            Log($"fetchdir done id='{job.Id}' site='{siteName}' remote='{remote}' temp='{localRoot}' files={downloaded} failed={failed} free={AvailableBytes(localRoot)} batch='{batchId}'");
            return new(failed == 0 ? FetchJobState.Done : FetchJobState.Failed, message);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (task is not null) _transfers?.CompleteManagedTask(task, false, null, cancelled: true);
            Log($"fetchdir cancelled id='{job.Id}' site='{siteName}' remote='{remoteDir}' temp='{localRoot}' files={downloaded}/{job.Total} free={AvailableBytes(localRoot)} batch='{batchId}'");
            return new(FetchJobState.Cancelled, "");
        }
        catch (Exception ex)
        {
            string message = SanitizeBridgeError(ex.Message);
            if (task is not null) _transfers?.CompleteManagedTask(task, false, message);
            Log($"fetchdir failed id='{job.Id}' site='{siteName}' remote='{remoteDir}' temp='{localRoot}' files={downloaded}/{job.Total} free={AvailableBytes(localRoot)} batch='{batchId}' exception='{SanitizeBridgeError(ex.ToString())}'");
            DiagnosticLog.Failure("fetchdir", siteName, "download", remoteDir, ex,
                ("任务ID", job.Id), ("本地根目录", localRoot), ("完成文件", $"{downloaded}/{job.Total}"),
                ("批次", batchId), ("剩余空间", AvailableBytes(localRoot).ToString()));
            return new(FetchJobState.Failed, message);
        }
    }
    /// <summary>把远程目录树摊平成 (远程, 本地) 文件列表；本地目录顺手建出来。
    /// 符号链接当叶项目处理（不跟随目标），与 DELETE 的规则一致。</summary>
    /// <summary>递归枚举远程目录树（**传输语义**）。返回列举失败的目录清单。
    ///
    /// 2026-12-05 根因修复：旧实现调用浏览版 <c>fs.List</c>，FTP 会把 IOException 吞成
    /// 空列表 → 递归到那一层就静默截断整棵子树，而目录已在递归开头建好，于是用户看到
    /// "目录建了、文件没下、任务还成功"。现在改用 <c>ListStrict</c>，并在本层失败时
    /// **记下失败目录后继续**（不整体中断），由调用方把失败计入任务状态，做到"部分完成不报成功"。
    /// </summary>
    private static List<string> CollectRemoteFiles(IRemoteFileSystem fs, string remoteDir, string localDir,
                                                   List<(string Remote, string Local)> outFiles, CancellationToken token)
    {
        var listFailures = new List<string>();
        CollectRemoteFilesCore(fs, remoteDir, localDir, outFiles, listFailures, token);
        return listFailures;
    }

    private static void CollectRemoteFilesCore(IRemoteFileSystem fs, string remoteDir, string localDir,
                                               List<(string Remote, string Local)> outFiles,
                                               List<string> listFailures, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        System.IO.Directory.CreateDirectory(localDir);

        IReadOnlyList<ExplorerRemoteFs.Providers.RemoteEntry> entries;
        try
        {
            // 严格列举：真失败会抛（FTP 已重连重试一次），绝不返回空冒充空目录。
            entries = fs.ListStrict(remoteDir);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // 这一层拿不到 → 记下目录后继续其它分支，最终任务会因 listFailures 非空而报失败。
            listFailures.Add($"{remoteDir}: {ex.Message}");
            return;
        }

        foreach (var entry in entries)
        {
            if (entry.Name is "." or "..") continue;
            var childRemote = remoteDir.TrimEnd('/') + "/" + entry.Name;
            var childLocal = System.IO.Path.Combine(localDir, entry.Name);
            if (entry.IsDirectory && !entry.IsSymlink)
                CollectRemoteFilesCore(fs, childRemote, childLocal, outFiles, listFailures, token);
            else if (entry.IsDirectory)
                System.IO.Directory.CreateDirectory(childLocal);   // 符号链接目录：建个空目录占位
            else if (entry.IsSymlink && entry.SymlinkDangling)
                ExplorerRemoteFs.Utils.ShellLog.Write($"fetchdir skip dangling symlink: {childRemote}");   // 断链无内容，跳过不算失败
            else
                outFiles.Add((childRemote, childLocal));
        }
    }

    /// <summary>递归（或单个）修改远程权限：与删除同构——自带进度窗口、可取消，
    /// 完成后清掉该站点的目录缓存，并把结果回给 Explorer（OK / FAIL: …）。</summary>
    private async Task<string> ChmodAsync(string siteName, string requestedPath, int mode, bool recursive)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        OperationHandle? progress = null;
        bool gateHeld = false;
        try
        {
            var connection = FindConnection(siteName);
            var root = NormalizeRemotePath(connection.StartPath);
            var path = NormalizeRemotePath(requestedPath);
            if (!IsAtOrBelow(path, root))
                return "FAIL: refusing to change permissions outside the configured site root";
            if (path == root && !recursive)
                return "FAIL: refusing to change the configured site root itself";

            progress = _operationQueue?.Begin(siteName, path,
                RemoteOperationQueueWindow.OperationKind.Chmod,
                () => { try { cancellation.Cancel(); } catch { } });
            progress?.Update(0, 0, Ui.IsEnglish ? "Waiting for remote connection" : "等待远程连接");

            await _providerGate.WaitAsync(cancellation.Token);
            gateHeld = true;
            var fs = ProviderFactory.Get(connection);

            long seen = 0;
            DateTime lastUi = DateTime.MinValue;
            void OnItem(string current)
            {
                seen++;
                var now = DateTime.UtcNow;
                // 回报速率刻意压低（约 3 次/秒）：进度显示对后端只是开销，
                // 大树上百万条目时高频回报会让 UI 与遍历线程互相抢时间。
                if (now - lastUi < TimeSpan.FromMilliseconds(300)) return;
                lastUi = now;
                progress?.Update(seen, 0, current);
            }

            var result = await Task.Run(() => fs.SetPermissionsRecursive(path, mode, OnItem, cancellation.Token),
                                        cancellation.Token);

            ClearListingCache(siteName);
            if (result.Partial)
            {
                // 部分失败必须让用户看见，不能在进度窗口上显示"完成"了事。
                string detail = string.Join("; ", result.Failures.Take(5));
                if (result.Failures.Count > 5) detail += $" (+{result.Failures.Count - 5})";
                progress?.Complete(false, false,
                    Ui.IsEnglish
                        ? $"{result.Dirs} dirs / {result.Files} files updated, {result.Failures.Count} failed: {detail}"
                        : $"已修改 {result.Dirs} 个目录 / {result.Files} 个文件，{result.Failures.Count} 项失败：{detail}");
                return $"FAIL: partial ({result.Failures.Count} failed) {detail}";
            }
            progress?.Complete(true, false, null);
            return "OK";
        }
        // 只有**我们自己的** token 被取消才算用户取消：SSH.NET 在超时/断连时
        // 也会抛 OperationCanceledException，那属于可重试的失败，不能回成 cancelled
        //（扩展侧对 cancelled 的语义是永久放弃、不再重试）。
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            progress?.Complete(false, true, null);
            return "FAIL: cancelled";
        }
        catch (Exception ex)
        {
            ProviderFactory.Invalidate(siteName);
            progress?.Complete(false, false, ex.Message);
            return $"FAIL: {SanitizeBridgeError(ex.Message)}";
        }
        finally
        {
            if (gateHeld) _providerGate.Release();
        }
    }

    private void ExecuteDelete(IRemoteFileSystem fs, string path, bool recursive,
                               CancellationToken cancellation, OperationHandle? progress)
    {
        var plan = new List<DeletePlanItem>();
        var lastUiUpdate = DateTime.MinValue;
        void Report(long done, long total, string current, bool force = false)
        {
            var now = DateTime.UtcNow;
            // A tree can contain millions of entries.  Reporting every delete
            // would enqueue millions of Dispatcher work items and make the
            // control centre itself the bottleneck; 5 updates/sec is enough
            // for visible progress while the final item is always reported.
            if (!force && now - lastUiUpdate < TimeSpan.FromMilliseconds(200)) return;
            lastUiUpdate = now;
            progress?.Update(done, total, current);
        }
        if (recursive)
            BuildDeletePlan(fs, path, plan, cancellation, item =>
                Report(0, 0, Ui.IsEnglish ? "Scanning " + item : "正在扫描 " + item));
        else
            plan.Add(new DeletePlanItem(path, false));

        Report(0, plan.Count, Ui.IsEnglish ? "Deleting" : "正在删除", force: true);
        long completed = 0;
        foreach (var item in plan)
        {
            cancellation.ThrowIfCancellationRequested();
            Report(completed, plan.Count, item.Path);
            fs.Delete(item.Path);
            completed++;
            Report(completed, plan.Count, item.Path, force: completed == plan.Count);
        }
    }

    // Delete children before their parent.  Symlinks are leaf objects even if
    // their targets happen to be directories; never recurse through them.
    private static void BuildDeletePlan(IRemoteFileSystem fs, string directory,
                                        List<DeletePlanItem> plan, CancellationToken cancellation,
                                        Action<string> scanning)
    {
        cancellation.ThrowIfCancellationRequested();
        scanning(directory);
        // **入口先自查："要删的这个东西本身是不是软链接"。是就只删链接，绝不列它的内容。**
        // 为什么必须在这里判：链接指向目录时，列表把它标成了"文件夹"（那是为了双击能进去、
        // 图标与本地一致），于是删除按"文件夹"走递归；而 fs.List(链接路径) 会**跟随到目标**，
        // 把目标目录的内容当成这个项的子项一个个删掉 —— 目标被清空，链接反而留在原地。
        // 2026-10-15 用户在**普通 SFTP 站点**实测到的正是这个，根因是把目录性改成"跟随目标"
        // 时漏了这条：目录性可以跟随，**递归删除的依据绝不能跟随**。
        // 扩展侧的 PIDL 不带"是不是链接"这个信息（只有 fIsFolder），所以由持有真实列表的
        // 服务侧自己回查一次父目录；代价是每次递归删除多一趟父目录列表。
        if (IsSymlinkLeaf(fs, directory))
        {
            Log($"delete 目标是软链接，按叶子删（不跟随）: {directory}");
            plan.Add(new DeletePlanItem(directory, false));
            return;
        }
        foreach (var entry in fs.List(directory))
        {
            cancellation.ThrowIfCancellationRequested();
            if (entry.IsDirectory && !entry.IsSymlink)
                BuildDeletePlan(fs, entry.Path, plan, cancellation, scanning);
            else
                plan.Add(new DeletePlanItem(entry.Path, false));
        }
        plan.Add(new DeletePlanItem(directory, true));
    }

    /// <summary>这个路径本身是不是软链接 —— 只能问它的**父目录列表**（lstat 语义）。
    /// 不能用 fs.Stat/GetAttributes：那个是跟随语义，链接指向目录时它回答"是目录"。
    /// 查不到（父目录列不出来）时返回 false，按普通目录走原逻辑。</summary>
    private static bool IsSymlinkLeaf(IRemoteFileSystem fs, string path)
    {
        try
        {
            int slash = path.LastIndexOf('/');
            if (slash < 0) return false;
            string parent = slash == 0 ? "/" : path[..slash];
            string name = path[(slash + 1)..];
            if (name.Length == 0) return false;
            foreach (var e in fs.List(parent))
                if (string.Equals(e.Name, name, StringComparison.Ordinal)) return e.IsSymlink;
        }
        catch { }
        return false;
    }

    private static string SanitizeBridgeError(string message)
    {
        string clean = (message ?? "remote operation failed").Replace('\r', ' ').Replace('\n', ' ');
        // Diagnostic logs retain the exception chain but must never persist a
        // credential if a provider includes one in a connection-string error.
        return System.Text.RegularExpressions.Regex.Replace(
            clean, "(?i)\\b(password|pwd|passphrase)\\s*=\\s*[^\\s;,'\\\"]+", "$1=***");
    }

    private sealed record DeletePlanItem(string Path, bool IsDirectory);

    // ── 导航加速：本地持久缓存先行（2026-09-24）──────────────────────────────
    // 之前 erf: 直达 = 服务端逐段真实 LIST（内存列表缓存只有 3 秒，等于每次重走网络），
    // 深路径要串行等 N 次往返。现在同一条 erf-cache.db 里加一张服务侧的
    // bridge_listings(site, path, tick, text)：text 就是 ITEM 行文本（无二进制耦合），
    // 并顺带查 DLL 写的 dir_cache —— 两边任一命中该段就不再打网络。
    // 结果：走过的路径再直达 = 0 次网络往返，和本地目录一样秒开；
    // 没走过的路径行为不变（逐段 LIST，且这次会把每段记进 bridge_listings）。
    private string? _cacheDbPath;
    private static int _bridgeListingWrites;

    private static string? ResolveCacheDbPath()
    {
        try
        {
            var dir = AppSettings.Load().MetadataCachePath;
            if (string.IsNullOrWhiteSpace(dir)) dir = AppSettings.DefaultMetadataCachePath;
            return Path.Combine(dir, "erf-cache.db");
        }
        catch { return null; }
    }

    private SqliteConnection? OpenCacheDb()
    {
        try
        {
            _cacheDbPath ??= ResolveCacheDbPath();
            if (_cacheDbPath is null) return null;
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = _cacheDbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                DefaultTimeout = 4,
            }.ToString());
            connection.Open();
            using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=4000;";
            pragma.ExecuteNonQuery();
            using var create = connection.CreateCommand();
            create.CommandText =
                "CREATE TABLE IF NOT EXISTS bridge_listings(" +
                "  site TEXT NOT NULL, path TEXT NOT NULL, tick INTEGER NOT NULL," +
                "  text TEXT NOT NULL, PRIMARY KEY(site, path));";
            create.ExecuteNonQuery();
            return connection;
        }
        catch { return null; }
    }

    private static TimeSpan BridgeListingMaxAge()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\ExplorerRemoteFs");
            var hours = Convert.ToInt32(key?.GetValue("DirCacheDiskMaxAgeHours") ?? 24);
            if (hours < 1) hours = 1;
            if (hours > 720) hours = 720;
            return TimeSpan.FromHours(hours);
        }
        catch { return TimeSpan.FromHours(24); }
    }

    // DLL 写的 dir_cache 里有没有这个 (site, path) 的新鲜行 —— 行存在 = 之前真实列过该目录。
    private static bool HasFreshDirCacheRow(SqliteConnection db, string site, string path, TimeSpan maxAge)
    {
        try
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT tick FROM dir_cache WHERE site=$s AND path=$p";
            cmd.Parameters.AddWithValue("$s", site);
            cmd.Parameters.AddWithValue("$p", path);
            var value = cmd.ExecuteScalar();
            if (value is null || value is DBNull) return false;
            var ageMs = (DateTime.UtcNow.Ticks - Convert.ToInt64(value)) / TimeSpan.TicksPerMillisecond;
            return ageMs >= 0 && ageMs <= maxAge.TotalMilliseconds;
        }
        catch { return false; }
    }

    private static string? TryGetBridgeListing(SqliteConnection db, string site, string path, TimeSpan maxAge)
    {
        try
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT tick, text FROM bridge_listings WHERE site=$s AND path=$p";
            cmd.Parameters.AddWithValue("$s", site);
            cmd.Parameters.AddWithValue("$p", path);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            var ageMs = (DateTime.UtcNow.Ticks - reader.GetInt64(0)) / TimeSpan.TicksPerMillisecond;
            if (ageMs < 0 || ageMs > maxAge.TotalMilliseconds) return null;
            return reader.GetString(1);
        }
        catch { return null; }
    }

    private void StoreBridgeListing(SqliteConnection? db, string site, string path, string text)
    {
        if (db is null) return;
        try
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText =
                "INSERT INTO bridge_listings(site, path, tick, text) VALUES($s, $p, $t, $x) " +
                "ON CONFLICT(site, path) DO UPDATE SET tick=excluded.tick, text=excluded.text";
            cmd.Parameters.AddWithValue("$s", site);
            cmd.Parameters.AddWithValue("$p", path);
            cmd.Parameters.AddWithValue("$t", DateTime.UtcNow.Ticks);
            cmd.Parameters.AddWithValue("$x", text);
            cmd.ExecuteNonQuery();
            // 轻量清理：每 64 次写入删一次 7 天前的旧行，免得无限长。
            if (System.Threading.Interlocked.Increment(ref _bridgeListingWrites) % 64 == 0)
            {
                using var prune = db.CreateCommand();
                prune.CommandText = "DELETE FROM bridge_listings WHERE tick < $cutoff";
                prune.Parameters.AddWithValue("$cutoff", DateTime.UtcNow.AddDays(-7).Ticks);
                prune.ExecuteNonQuery();
            }
        }
        catch { /* 缓存写失败绝不影响导航 */ }
    }

    private async Task WarmErfNavigationAsync(string address)
    {
        if (!TryParseErfAddress(address, out var siteName, out var requestedPath))
            throw new InvalidOperationException("Invalid ERF address. Expected erf:<site>:/absolute/unix/path.");

        var connection = FindConnection(siteName);
        var canonicalSite = connection.Name;
        var startPath = NormalizeRemotePath(connection.StartPath);
        var fullPath = NormalizeRemotePath(requestedPath);
        // 导航**不再限制在起始路径之内**（对齐 WinSCP：起始路径只是默认落点，不是围栏）。
        // 删除 / chmod 那两处仍用 IsAtOrBelow 拦住越界写操作 —— 那里防的是改坏别的目录。

        var maxAge = BridgeListingMaxAge();
        using var db = OpenCacheDb();

        // 逐段预热从 startPath 与目标的**公共前缀**开始：前缀之上的目录本来就已列过，
        // 不必从起始路径绕一圈（目标在起始路径之外时，公共前缀就是 "/"）。
        var currentPath = CommonPrefix(startPath, fullPath);
        var remainder = fullPath.Length == currentPath.Length ? string.Empty : fullPath[currentPath.Length..].TrimStart('/');
        foreach (var segment in remainder.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var childPath = currentPath == "/" ? "/" + segment : currentPath + "/" + segment;
            // 该段已在本地缓存中（DLL 列过这个目录，或服务侧存过父目录的列表）→ 零网络。
            if (db is not null && HasFreshDirCacheRow(db, canonicalSite, childPath, maxAge))
            {
                currentPath = childPath;
                continue;
            }
            if (db is not null &&
                TryGetBridgeListing(db, canonicalSite, currentPath, maxAge) is { } cachedText &&
                ListingContainsDirectory(cachedText, segment))
            {
                currentPath = childPath;
                continue;
            }
            var listing = await GetListingAsync(canonicalSite, currentPath);
            if (!listing.StartsWith("FAIL:", StringComparison.Ordinal) &&
                ListingContainsDirectory(listing, segment))
            {
                currentPath = childPath;
                continue;
            }
            // 列不出这一段的父目录、或旧列表里没有它，都**不等于**目标不存在：父目录可以
            // 是"可穿越不可列"的（/mnt/sdb1 这类 711），而 /mnt/sdb1/zhou 本身完全可访问。
            // 与 WinSCP 对齐 —— 改成直接问这一段自己；仍不是目录才报错。
            if (!await StatIsDirectoryAsync(canonicalSite, childPath))
            {
                // 两件事分开说：上一轮这里只把 LIST 的原话抛出去，于是"名字根本不存在"
                // 也报成 Permission denied —— 一句混着两种原因的错误，足以把人带偏一整轮排查。
                if (listing.StartsWith("FAIL:", StringComparison.Ordinal))
                    throw new DirectoryNotFoundException(
                        $"'{childPath}' 不存在或无法确认（上级目录 '{currentPath}' 列不出来：{listing[5..].Trim()}）");
                throw new DirectoryNotFoundException($"Remote directory not found: {fullPath}");
            }
            Log($"预热：'{currentPath}' 不可列，按段 stat 命中 '{childPath}'");
            currentPath = childPath;
        }

        // Prewarm the target view as well; the first Explorer enumeration can
        // consume this completed cache entry without another remote round trip.
        // DLL 自己已有该目录快照时连这次也省掉（它根本不会再问服务）。
        if (db is null || !HasFreshDirCacheRow(db, canonicalSite, currentPath, maxAge))
        {
            var targetListing = await GetListingAsync(canonicalSite, currentPath);
            if (targetListing.StartsWith("FAIL:", StringComparison.Ordinal))
                throw new InvalidOperationException(targetListing[5..].Trim());
        }
    }

    private static bool TryParseErfAddress(string address, out string siteName, out string remotePath)
    {
        siteName = string.Empty;
        remotePath = string.Empty;
        if (!address.StartsWith("erf:", StringComparison.OrdinalIgnoreCase)) return false;
        var target = address[4..];
        var separator = target.IndexOf(':');
        if (separator <= 0 || separator == target.Length - 1) return false;
        siteName = Uri.UnescapeDataString(target[..separator]);
        remotePath = Uri.UnescapeDataString(target[(separator + 1)..]);
        return siteName.IndexOfAny(['/', '\\', ':']) < 0 && remotePath.StartsWith('/') && !remotePath.Contains('\\');
    }

    private static string NormalizeRemotePath(string? path)
    {
        var normalized = string.IsNullOrWhiteSpace(path) ? "/" : path.Trim();
        if (!normalized.StartsWith('/')) normalized = "/" + normalized;
        while (normalized.Length > 1 && normalized.EndsWith('/')) normalized = normalized[..^1];
        return normalized;
    }

    private static bool IsAtOrBelow(string path, string root) =>
        root == "/" || path.Equals(root, StringComparison.Ordinal) ||
        (path.StartsWith(root, StringComparison.Ordinal) && path.Length > root.Length && path[root.Length] == '/');

    /// <summary>两个绝对路径的公共目录前缀（按 '/' 分段比较，避免 /home/zh 误配 /home/zhou）。
    /// 没有任何公共段时返回 "/"。</summary>
    private static string CommonPrefix(string a, string b)
    {
        if (a.Equals(b, StringComparison.Ordinal)) return a;
        var left = a.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var right = b.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var common = 0;
        while (common < left.Length && common < right.Length &&
               left[common].Equals(right[common], StringComparison.Ordinal)) common++;
        return common == 0 ? "/" : "/" + string.Join('/', left.Take(common));
    }

    private static bool ListingContainsDirectory(string listing, string name)
    {
        foreach (var line in listing.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.TrimEnd('\r').Split('\t');
            if (fields.Length > 9 && fields[0] == "ITEM" && fields[6] == "1" && fields[9] == name)
                return true;
        }
        return false;
    }

    /// <summary>单路径 STAT 响应：命中回一行 ITEM + BRIDGE-END；不存在只回 BRIDGE-END
    /// （0 条，不是错误）；连不上才回 FAIL。响应形状与 LIST 一致，所以 DLL 用同一个解析方。</summary>
    private async Task<string> BuildStatAsync(string siteName, string remotePath)
    {
        try
        {
            await _providerGate.WaitAsync(_stop.Token);
            try
            {
                var connection = FindConnection(siteName);
                var path = NormalizeRemotePath(remotePath);
                var fs = ProviderFactory.Get(connection);
                var entry = fs.Stat(path);
                _status?.ReportSite(siteName, true);
                if (entry is null) return "BRIDGE-END\r\n";
                int slash = path.LastIndexOf('/');
                return BridgeFormat.ItemLine(entry, slash > 0 ? path[..slash] : "/") + "BRIDGE-END\r\n";
            }
            finally { _providerGate.Release(); }
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrWhiteSpace(siteName)) ProviderFactory.Invalidate(siteName);
            return $"FAIL: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}\n";
        }
    }

    /// <summary>问某一段自己"在不在、是不是目录"。连接故障照原话抛（那是站点问题，
    /// 不能报成"用户的路径写错了"）；不存在或不是目录才返回 false。</summary>
    private async Task<bool> StatIsDirectoryAsync(string siteName, string path)
    {
        var text = await BuildStatAsync(siteName, path);
        if (text.StartsWith("FAIL:", StringComparison.Ordinal))
            throw new InvalidOperationException(text[5..].Trim());
        var first = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (first is null || !first.StartsWith("ITEM\t", StringComparison.Ordinal)) return false;
        var fields = first.TrimEnd('\r').Split('\t');
        return fields.Length > 6 && fields[6] == "1";
    }

    private async Task<string> BuildListingAsync(string siteName, string remotePath)
    {
        try
        {
            await _providerGate.WaitAsync(_stop.Token);
            try
            {
                var connection = FindConnection(siteName);
                if (string.IsNullOrWhiteSpace(remotePath)) remotePath = connection.StartPath;
                if (string.IsNullOrWhiteSpace(remotePath)) remotePath = "/";
                var text = new StringBuilder();
                var fs = ProviderFactory.Get(connection);
                var entries = fs.List(remotePath);
                // ── wsl 站点"本地体验"（2026-10-03 拍板）────────────────────────
                // 小目录（≤2000 条）把 POSIX 元数据**内联**进 LIST 响应：一次请求全量
                // 返回（与 SFTP 同形态），视图无需第二段——这是 wsl 实时模式的体验
                // 核心。大目录内联的 wsl.exe 代价太高（逐条 stat 线性涨），维持内容
                // 先行 + 后台 meta-only。内联失败不拦列表（第二段本来就是美化）。
                if (fs is WslFileSystem wslFs && entries.Count <= 2000)
                {
                    try
                    {
                        var posix = wslFs.ListPosixMetadata(remotePath)
                                         .GroupBy(p => p.Name).ToDictionary(g => g.Key, g => g.First());
                        entries = entries.Select(e =>
                        {
                            if (!posix.TryGetValue(e.Name, out var p)) return e;
                            return new RemoteEntry
                            {
                                Name = e.Name, Path = e.Path, IsDirectory = e.IsDirectory,
                                IsSymlink = p.Mode.StartsWith("l", StringComparison.Ordinal),
                                Mode = p.Mode, Owner = p.Owner, Group = p.Group,
                                Uid = e.Uid, Gid = e.Gid, Size = e.Size,
                                LastWriteTime = e.LastWriteTime,
                                ServerUtcOffsetMinutes = e.ServerUtcOffsetMinutes,
                                SymlinkTarget = e.SymlinkTarget,
                            };
                        }).ToList();
                    }
                    catch (Exception ex)
                    {
                        Log($"wsl inline posix skipped site='{connection.Name}' path='{remotePath}': {ex.Message}");
                    }
                }
                foreach (var entry in entries)
                    text.Append(BridgeFormat.ItemLine(entry, remotePath));
                text.AppendLine("BRIDGE-END");
                var listingText = text.ToString();
                // 每次真实 LIST 成功后记进持久缓存：同一条 erf: 地址下次直达就不用再走网络。
                // wsl 站点（实时模式，2026-10-03 拍板）不落持久列表缓存——本地体验 =
                // 每次都是活的，缓存会让它失去"本地存储体验"。
                // 大目录防卡死：10 万文件 ≈ 15MB 文本，逐次写 sqlite 会拖慢 LIST 响应
                //（wsl 同步枚举路径就在等它）并让缓存库无谓膨胀。超 8MB 的快照不持久化
                //（erf: 直达冷启动对这种目录退化为重 LIST，可接受）。
                if (!(fs is WslFileSystem) && listingText.Length <= 8 * 1024 * 1024)
                    using (var db = OpenCacheDb())
                        StoreBridgeListing(db, connection.Name, remotePath, listingText);
                return listingText;
            }
            finally { _providerGate.Release(); }
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrWhiteSpace(siteName)) ProviderFactory.Invalidate(siteName);
            return $"FAIL: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}\n";
        }
    }

    private static ConnectionConfig FindConnection(string name)
    {
        // 大小写语义见 FindConnection(string, out string) 的注释：
        // 精确优先，唯一不敏感回退，歧义按找不到。
        var connection = FindConnection(name, out _);
        if (connection is null)
            throw new InvalidOperationException($"Connection '{name}' not found.");
        return connection;
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _listener?.Wait(TimeSpan.FromSeconds(1)); } catch { }
        _providerGate.Dispose();
        _stop.Dispose();
    }

    private sealed record ListingCacheEntry(Task<string> Response, DateTimeOffset ExpiresAt);
}

/// <summary>Navigation intent forwarded from the erf: protocol entry point to
/// the per-user resident service.  SourceWindowHandle is the root HWND of the
/// Explorer window in which the user entered the address.</summary>
public readonly record struct ErfNavigationRequest(string Address, long SourceWindowHandle);

/// <summary>文件级并发下的线程安全计数器。
/// 为什么不用 Interlocked + ref 局部变量：闭包（lambda）里拿不到外层局部变量的 ref，
/// 而文件级并发要求计数跨 worker 线程共享 —— 必须提成对象（见 BatchFileRunner 的说明）。</summary>
internal sealed class FileCounter
{
    private int _n;
    public int Value => Volatile.Read(ref _n);
    public void Increment() => Interlocked.Increment(ref _n);
}
