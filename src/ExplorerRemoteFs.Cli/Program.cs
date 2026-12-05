using ExplorerRemoteFs.Config;
using ExplorerRemoteFs.Providers;
using ExplorerRemoteFs.Utils;

// ExplorerRemoteFs.Cli — 冒烟测试工具：不依赖 Explorer 验证 Provider 层完整链路。
// Usage:
//   dotnet run -- list <name> [path]      列出目录（连接复用池）
//   dotnet run -- add <name> <type> <host> <user> <pass> [port]
//   dotnet run -- test <name>             连接测试
//   dotnet run -- show                    显示已配置连接

var argv = Environment.GetCommandLineArgs().Skip(1).ToArray();

// 机器格式（pipe / stat）的输出**必须**是 UTF-8：C++ Shell 桥的 FtpParseBridgeItems
// 按 MultiByteToWideChar(CP_UTF8) 解，字节不对就整名字变成 U+FFFD（Explorer 里显示成 �）。
//
// 原来只写了 Console.OutputEncoding = UTF8，并注释"stdout 被重定向时 .NET 默认 UTF-8" ——
// 这条假设是错的，2026-12-05 实测：重定向（C++ 通过管道读）时该设置落到控制台代码页，
// 中文系统就是 CP936，于是"草稿"写成 B2DD B8E5（GBK），到 Explorer 全变替换符。
// 而且无控制台的 WinExe 场景下这个 setter 还会抛异常被 catch 吞掉，等于没设。
//
// 所以这里不再依赖 Console.OutputEncoding，直接换掉 stdout/stderr 的 StreamWriter 编码。
// 人看的命令（list/show/test）保持跟随控制台代码页，中文在 CMD/PowerShell 里照常显示。
bool machineFormat = argv.Length > 0
    && (string.Equals(argv[0], "pipe", StringComparison.OrdinalIgnoreCase)
        || string.Equals(argv[0], "stat", StringComparison.OrdinalIgnoreCase));
if (machineFormat)
{
    var utf8 = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    Console.SetOut(new System.IO.StreamWriter(Console.OpenStandardOutput(), utf8, 8192) { AutoFlush = true });
    Console.SetError(new System.IO.StreamWriter(Console.OpenStandardError(), utf8, 4096) { AutoFlush = true });
}
try { Console.InputEncoding = new System.Text.UTF8Encoding(false); } catch { }

if (argv.Length == 0) { PrintUsage(); return; }

// 2026-11-28（任务板 TASK-2026-11-17-01 方案 A）：CLI 接受 erfwrt: scheme 前缀，
// 与 GUI 地址栏写法统一。背景：Git Bash / MSYS2 下裸写 /mnt/... 作独立参数会被
// 改写成 Windows 本地路径（POSIX→Windows 路径转换），导致 list/get 读错位置；
// 而 erfwrt:/mnt/... 不以单个 '/' 开头，天然免疫该转换。这里在进入命令分派前
// 统一剥离前缀，一处覆盖 list/get/pipe/stat/dup 等所有远程路径参数。
// 安全性：Windows 文件名禁止冒号，本地路径/站点名都不可能以 erfwrt: 开头，
// 故全局扫描不会误伤本地路径参数（如 get 的 <local>）。
for (int i = 0; i < argv.Length; i++)
    if (argv[i].StartsWith("erfwrt:", StringComparison.OrdinalIgnoreCase))
        argv[i] = argv[i]["erfwrt:".Length..];

switch (argv[0].ToLowerInvariant())
{
    case "list":
        CmdList(argv);
        break;
    case "add":
        CmdAdd(argv);
        break;
    case "test":
        CmdTest(argv);
        break;
    case "show":
        CmdShow();
        break;
    case "pipe":
        CmdPipe(argv);
        break;
    case "stat":
        CmdStat(argv);
        break;
    case "resolve":
        CmdResolve(argv);
        break;
    case "delete":
        CmdDelete(argv);
        break;
    case "rename":
        CmdRename(argv);
        break;
    case "mkdir":
        CmdMkdir(argv);
        break;
    case "touch":
        CmdTouch(argv);
        break;
    case "chmod":
        CmdChmod(argv);
        break;
    case "chmodr":
        CmdChmodR(argv);
        break;
    case "chown":
        CmdChown(argv);
        break;
    case "get":
        CmdGet(argv);
        break;
    case "getr":
        CmdGetR(argv);
        break;
    case "listtree":
        CmdListTree(argv);
        break;
    case "gettree":
        CmdGetTree(argv);
        break;
    case "gettreei":
        CmdGetTreeIntegrated(argv);
        break;
    case "readprobe":
        CmdReadProbe(argv);
        break;
    case "open":
        CmdOpen(argv);
        break;
    case "open-ask":
        CmdOpenAsk(argv);
        break;
    case "ftpparallel":
        CmdFtpParallel(argv);
        break;
    case "batchcancel":
        CmdBatchCancel(argv);
        break;
    case "dup":
        CmdDup(argv);
        break;
    case "put":
        CmdPut(argv);
        break;
    case "paste":
        CmdPaste(argv);
        break;
    default:
        PrintUsage();
        break;
}

static void PrintUsage()
{
    Console.WriteLine("""
        ExplorerRemoteFs.Cli — Provider 冒烟测试
          list <name> [path]    List directory (path default = StartPath or "/")
          add <name> <type> <host> <user> <pass> [port]
          test <name>           Connection test
          show                  Show configured connections
          pipe <name> <path>    Pipe-format listing (tab-separated, for C++ bridge)
          stat <name> <path>    Pipe-format ITEM line for ONE path (no parent listing)
          resolve <name> <path> Follow a symlink: folder | file | dangling | unresolved
          delete <name> <path>  Delete remote file/dir
          rename <name> <old> <new>  Rename/move remote item
          mkdir <name> <path>   Create remote directory
          touch <name> <path>   Create zero-byte remote file (fails if it already exists)
          chmod <name> <path> <mode>  Change permissions (octal, e.g. 640)
          chown <name> <path> <user[:group]>  Change owner/group (SFTP; - = keep)
          get <name> <remote> <local> Download remote file to local path
          dup <name> <from> <to>  Duplicate remote file (server-side copy)
          open <spec>           Shell "open" verb: download+launch, or ask when the
                                item is a symlink whose target cannot be resolved
          open-ask <spec>       Second phase of open: prompt, then resolve (15s)
          ftpparallel <name> <dir> [count] [localdir]
                                FTP concurrency regression probe (shared provider, 4 workers)
          batchcancel            BatchFileRunner cancellation probe (no network)

          Remote paths may use the erfwrt: prefix (e.g. erfwrt:/mnt/data/staging),
          same as the GUI address bar. It is stripped internally and exists so
          MSYS2/Git Bash does not rewrite bare /mnt/... into a Windows path.
        """);
}

static ConnectionConfig Find(string name)
{
    var conn = ConnectionStore.Load().FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    if (conn is null)
    {
        Console.Error.WriteLine($"Connection '{name}' not found. Use: add ...");
        Environment.Exit(1);
    }
    // Password fallback: connections.json no longer holds plaintext passwords;
    // the GUI client stores them in Windows Credential Manager (DPAPI).
    if (string.IsNullOrEmpty(conn.Password) &&
        ExplorerRemoteFs.Config.CredentialManager.TryRead(conn.Name, out _, out string secret))
    {
        conn.Password = secret;
    }
    return conn;
}

static void CmdList(string[] args)
{
    if (args.Length < 2) { PrintUsage(); return; }
    var conn = Find(args[1]);
    var path = args.Length > 2 ? args[2] : conn.StartPath;

    try
    {
        var fs = ProviderFactory.Get(conn);
        Console.WriteLine($"== {conn.Name} ({conn.Type}) {path} ==");
        foreach (var e in fs.List(path))
        {
            var type = e.IsDirectory ? "D" : e.IsSymlink ? "L" : "F";
            Console.WriteLine($"{type} {e.ModeDisplay,-10} {e.OwnerDisplay,-8} {e.GroupDisplay,-8} {e.SizeDisplay,-10} {e.ModifiedDisplay,-16} {e.Name}");
        }
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FAIL: {ex.Message}");
        ProviderFactory.Invalidate(conn.Name);
        Environment.Exit(2);
    }
}

static void CmdTest(string[] args)
{
    if (args.Length < 2) { PrintUsage(); return; }
    var conn = Find(args[1]);
    try
    {
        var fs = ProviderFactory.Get(conn);
        Console.WriteLine($"OK: connected to {fs.DisplayName}");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FAIL: {ex.Message}");
        ProviderFactory.Invalidate(conn.Name);
        Environment.Exit(2);
    }
}

static void CmdAdd(string[] args)
{
    if (args.Length < 6) { PrintUsage(); return; }
    var conns = ConnectionStore.Load();
    conns.RemoveAll(c => c.Name.Equals(args[1], StringComparison.OrdinalIgnoreCase));
    var conn = new ConnectionConfig
    {
        Name = args[1],
        Type = args[2].ToLowerInvariant(),
        Host = args[3],
        Username = args[4],
        Password = args[5]
    };
    if (args.Length > 6 && int.TryParse(args[6], out var port)) conn.Port = port;
    conns.Add(conn);
    ConnectionStore.Save(conns);
    Console.WriteLine($"Saved '{conn.Name}' to connections.json");
}

static void CmdShow()
{
    foreach (var c in ConnectionStore.Load())
        Console.WriteLine($"{c.Name,-16} {c.Type,-6} {c.Username}@{c.Host}:{c.EffectivePort} start={c.StartPath}");
}

// Pipe 格式（供 C++ Shell 桥消费）：每行一个条目，tab 分隔，字段顺序固定：
//   ITEM\tmode\tmtimeUnix\tsize\towner\tgroup\tisFolder\tisSymlink\tremotePath\tname\tuid\tgid
// mode 为 Unix 风格字符串（-rw-r--r--），mtime 为 Unix epoch 秒；uid/gid 未知为 -1。
static void CmdPipe(string[] args)
{
    if (args.Length < 2) { PrintUsage(); return; }
    var conn = Find(args[1]);
    var path = args.Length > 2 ? args[2] : conn.StartPath;
    if (string.IsNullOrEmpty(path)) path = "/";

    try
    {
        var fs = ProviderFactory.Get(conn);
        foreach (var e in fs.List(path))
            Console.Write(BridgeFormat.ItemLine(e, path));
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FAIL: {ex.Message}");
        Console.Error.WriteLine($"DETAIL: {ex.GetType().FullName}");
        Console.Error.WriteLine($"INNER: {ex.InnerException?.GetType().FullName}: {ex.InnerException?.Message}");
        ProviderFactory.Invalidate(conn.Name);
        Environment.Exit(2);
    }
}

// stat：只问一个路径自己，不列它的父目录 —— 父目录可以"可穿越不可列"（/mnt/sdb1 这类 711），
// 逐段列祖先会在第一个这样的祖先上失败，而目标本身完全可访问（常驻桥接的 STAT 同源同格式）。
// 不存在 → 不输出任何行、退出 0（"没有"不是错误）；连不上 → FAIL + 退出 2，与 pipe 一致。
static void CmdStat(string[] args)
{
    if (args.Length < 3) { PrintUsage(); return; }
    var conn = Find(args[1]);
    var trimmed = args[2].TrimEnd('/');
    try
    {
        var fs = ProviderFactory.Get(conn);
        var e = fs.Stat(args[2]);
        if (e is not null)
        {
            int slash = trimmed.LastIndexOf('/');
            Console.Write(BridgeFormat.ItemLine(e, slash > 0 ? trimmed[..slash] : "/"));
        }
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FAIL: {ex.Message}");
        ProviderFactory.Invalidate(conn.Name);
        Environment.Exit(2);
    }
}

// resolve：跟随符号链接问"目标是目录、文件，还是问不出来"。
// 与 stat 的区别：stat 只回一行 ITEM（不区分"断链"和"没问出来"），resolve 回一个明确裁决，
// 给双击悬空链接的交互用，也方便排障时确认 600ms 预算到底够不够。
// 输出：folder / file / dangling / unresolved（退出码 0）；连不上或异常 → FAIL + 2。
static void CmdResolve(string[] args)
{
    if (args.Length < 3) { PrintUsage(); return; }
    var conn = Find(args[1]);
    var sw = System.Diagnostics.Stopwatch.StartNew();
    // 第四个参数可选：探测预算(ms)。不给就是正常超时（15s，"用户主动在等"的语义）；
    // 给了就走双击前那条快判路径，用来验证预算是否真的生效。
    TimeSpan? budget = args.Length >= 4 && int.TryParse(args[3], out int ms) && ms >= 50
        ? TimeSpan.FromMilliseconds(ms) : null;
    try
    {
        var fs = ProviderFactory.Get(conn);
        var e = budget is { } b ? fs.Stat(args[2], b) : fs.Stat(args[2]);
        string verdict = e is null ? "dangling"
            : e.SymlinkUnresolved ? "unresolved"
            : e.IsDirectory ? "folder" : "file";
        Console.WriteLine($"{verdict}\t{sw.ElapsedMilliseconds}ms\t{args[2]}");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FAIL: {ex.Message}");
        ProviderFactory.Invalidate(conn.Name);
        Environment.Exit(2);
    }
}

static void CmdDelete(string[] args)
{
    if (args.Length < 3) { PrintUsage(); return; }
    var conn = Find(args[1]);
    try
    {
        var fs = ProviderFactory.Get(conn);
        fs.Delete(args[2]);
        Console.WriteLine($"DELETED: {args[2]}");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FAIL: {ex.Message}");
        ProviderFactory.Invalidate(conn.Name);
        Environment.Exit(2);
    }
}

static void CmdRename(string[] args)
{
    if (args.Length < 4) { PrintUsage(); return; }
    var conn = Find(args[1]);
    try
    {
        var fs = ProviderFactory.Get(conn);
        fs.Rename(args[2], args[3]);
        Console.WriteLine($"RENAMED: {args[2]} -> {args[3]}");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FAIL: {ex.Message}");
        ProviderFactory.Invalidate(conn.Name);
        Environment.Exit(2);
    }
}

static void CmdMkdir(string[] args)
{
    if (args.Length < 3) { PrintUsage(); return; }
    var conn = Find(args[1]);
    try
    {
        var fs = ProviderFactory.Get(conn);
        fs.CreateDirectory(args[2]);
        Console.WriteLine($"MKDIR: {args[2]}");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FAIL: {ex.Message}");
        ProviderFactory.Invalidate(conn.Name);
        Environment.Exit(2);
    }
}

static void CmdTouch(string[] args)
{
    if (args.Length < 3) { PrintUsage(); return; }
    var conn = Find(args[1]);
    try
    {
        var fs = ProviderFactory.Get(conn);
        fs.CreateEmptyFile(args[2]);
        Console.WriteLine($"TOUCH: {args[2]}");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FAIL: {ex.Message}");
        ProviderFactory.Invalidate(conn.Name);
        Environment.Exit(2);
    }
}

static void CmdChmod(string[] args)
{
    if (args.Length < 4) { PrintUsage(); return; }
    var conn = Find(args[1]);
    bool recursive = args.Length > 4 && args[4] == "-r";
    try
    {
        int mode = Convert.ToInt32(args[3], 8);
        var fs = ProviderFactory.Get(conn);
        if (recursive)
        {
            var r = fs.SetPermissionsRecursive(args[2], mode);
            Console.WriteLine($"CHMOD: {args[2]} = {args[3]} (recursive) {r}");
            ReportChmodFailures(r);
        }
        else
        {
            fs.SetPermissions(args[2], mode);
            Console.WriteLine($"CHMOD: {args[2]} = {args[3]}");
        }
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FAIL: {ex.Message}");
        ProviderFactory.Invalidate(conn.Name);
        Environment.Exit(2);
    }
}

// 递归 chmod 的失败清单必须可见，且"部分完成"要以非零退出码收场：
// 调用方（shell 插件 / 队列）靠退出码判断，不能靠解析文本。
static void ReportChmodFailures(ChmodRecursiveResult r)
{
    if (!r.Partial) return;
    foreach (var f in r.Failures.Take(20)) Console.Error.WriteLine($"  FAIL {f}");
    if (r.Failures.Count > 20) Console.Error.WriteLine($"  ... and {r.Failures.Count - 20} more");
    Console.Error.WriteLine($"PARTIAL: {r.Failures.Count} item(s) not changed");
    Environment.Exit(3);
}

static void CmdChmodR(string[] args)
{
    if (args.Length < 4) { PrintUsage(); return; }
    var conn = Find(args[1]);
    try
    {
        int mode = Convert.ToInt32(args[3], 8);
        var fs = ProviderFactory.Get(conn);
        var r = fs.SetPermissionsRecursive(args[2], mode);
        Console.WriteLine($"CHMOD-R: {args[2]} = {args[3]} {r}");
        ReportChmodFailures(r);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FAIL: {ex.Message}");
        ProviderFactory.Invalidate(conn.Name);
        Environment.Exit(2);
    }
}

// chown <site> <path> <user[:group]>   （"-" 或空表示不改该字段，如 "chown s /x -:staff"）
static void CmdChown(string[] args)
{
    if (args.Length < 4) { PrintUsage(); return; }
    var conn = Find(args[1]);
    try
    {
        string spec = args[3];
        string? user = null, group = null;
        int colon = spec.IndexOf(':');
        if (colon >= 0)
        {
            string u = spec.Substring(0, colon), g = spec.Substring(colon + 1);
            user  = (u is "" or "-") ? null : u;
            group = (g is "" or "-") ? null : g;
        }
        else user = spec == "-" ? null : spec;
        var fs = ProviderFactory.Get(conn);
        fs.SetOwner(args[2], user, group);
        Console.WriteLine($"CHOWN: {args[2]} user={user ?? "-"} group={group ?? "-"}");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FAIL: {ex.Message}");
        ProviderFactory.Invalidate(conn.Name);
        Environment.Exit(2);
    }
}

// ---------------------------------------------------------------------------
// Recursive whole-tree download: ONE job, ONE connection, ONE queue entry.
//
// Mirrors WinSCP's queue model, where "each entry in the queue list represents
// one background transfer (not file to transfer)": the tree is scanned first so
// the job has a real total size (WinSCP's "Calculate total size"), then every
// file is transferred over the same session while the job reports CUMULATIVE
// bytes plus the file currently in flight (WinSCP shows that on the batch's
// second line). Without this, pasting a folder produced one job per file.
// ---------------------------------------------------------------------------
static void CmdGetR(string[] args)
{
    if (args.Length < 4) { PrintUsage(); return; }
    var conn = Find(args[1]);
    string remoteDir = args[2];
    string localDir = args[3];
    try
    {
        // 传输档实例：与浏览分开超时预算（FTP 大目录 LIST 用 FtpTransferTimeoutSeconds）。
        using var fs = ProviderFactory.CreateForTransfer(conn);
        fs.EnsureConnected();
        var files = new List<(string Remote, string Rel, long Size)>();
        var dirs = new List<string>();
        // 严格扫描：列举失败的目录会被记下来（旧实现 catch{return;} 直接吞掉整棵子树）。
        var scanFailures = new List<string>();
        ScanTree(fs, remoteDir, "", files, dirs, scanFailures, 0);
        long total = 0;
        foreach (var f in files) total += f.Size;
        JobReporter.Note($"getr scan {remoteDir}: {files.Count} files, {dirs.Count} dirs, {total} bytes");

        // Recreate the top-level folder name inside localDir: the shell extension
        // builds descriptor relPaths that INCLUDE the top-level folder name
        // ("ssh_keysile.txt"), so the local tree must mirror that — files land
        // at <localDir>\<folderName>\<rel>, not <localDir>\<rel>.
        string folderName = Path.GetFileName(remoteDir.TrimEnd('/'));
        if (string.IsNullOrEmpty(folderName)) folderName = "root";
        string treeRoot = Path.Combine(localDir, folderName);
        Directory.CreateDirectory(treeRoot);
        foreach (string d in dirs)
        {
            try { Directory.CreateDirectory(Path.Combine(treeRoot, d.Replace('/', Path.DirectorySeparatorChar))); }
            catch { }
        }
        DownloadTreeTracked(fs, conn.Name, remoteDir, treeRoot, files, total);
        Console.WriteLine($"GETR: {remoteDir} -> {localDir} ({files.Count} files)");

        // 有目录列举失败 = 整棵子树没下载。必须明确报失败并非零退出，
        // 否则上层会把"部分下载"当成"完成"（2026-12-05 静默截断的入口之一）。
        if (scanFailures.Count > 0)
        {
            Console.Error.WriteLine($"FAIL: {scanFailures.Count} 个目录列举失败，其子树未下载：");
            foreach (string f in scanFailures.Take(10)) Console.Error.WriteLine($"  {f}");
            Environment.Exit(2);
        }
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FAIL: {ex.Message}");
        ProviderFactory.Invalidate(conn.Name);
        Environment.Exit(2);
    }
}

/// <summary>Depth-limited recursive listing (relative paths use '/').</summary>
static void ScanTree(IRemoteFileSystem fs, string remoteDir, string relDir,
                     List<(string Remote, string Rel, long Size)> files, List<string> dirs,
                     List<string> scanFailures, int depth)
{
    if (depth > 32) return;
    IReadOnlyList<RemoteEntry> entries;
    try
    {
        // 传输语义：用 ListStrict（失败会抛），不再用浏览版 List —— 后者会把 FTP 的
        // IOException 吞成空列表，导致这棵子树"看起来是空的"而静默漏掉（2026-12-05）。
        entries = fs.ListStrict(remoteDir);
    }
    catch (OperationCanceledException) { throw; }
    catch (Exception ex)
    {
        // 记下这个目录后继续其它分支；CmdGetR 结束时据此报失败（非零退出）。
        scanFailures.Add($"{remoteDir}: {ex.Message}");
        return;
    }
    foreach (var e in entries)
    {
        string rel = relDir.Length == 0 ? e.Name : relDir + "/" + e.Name;
        if (e.IsDirectory && !e.IsSymlink)
        {
            dirs.Add(rel);
            ScanTree(fs, e.Path, rel, files, dirs, scanFailures, depth + 1);
        }
        else if (e.IsSymlink && e.SymlinkDangling)
        {
            // 断链无内容可下，跳过（不算失败），与 FETCHDIR 扫描同口径
        }
        else if (e.IsFile)
        {
            files.Add((e.Path, rel, e.Size));
        }
    }
}

static void DownloadTreeTracked(IRemoteFileSystem fs, string server, string remoteDir, string localDir,
                                List<(string Remote, string Rel, long Size)> files, long total)
{
    using var gate = SiteGate.Acquire(server);   // 站点级并发上限：整棵树占一个槽位
    JobReporter.Begin("download", server, localDir, remoteDir, total);

    int filePar = Math.Max(1, TransferConcurrency.MaxFilesPerBatch);
    // 进度累加器：必须是**字段**才能被 lambda 捕获并 Interlocked（ref 参数不能
    // 指向闭包里的局部变量）。串行时同样走它，语义与旧版一致。
    var doneBox = new ProgressCounter();
    bool ok = true;
    var failures = new List<string>();
    var failureLock = new object();

    // 文件级并发：单流跑不满宽带（延迟/Nagle 限制），这是批量吞吐的主要杠杆。
    // 三个必须守住的语义（与串行版逐条对齐）：
    //   ① 进度按"各文件已传字节"区间推进，单调不倒退（并发下两个文件抢同一段
    //      会让进度条跳变）；
    //   ② 单文件失败不 break 整棵树（权限/瞬时网络/本地磁盘），半成品必须删掉，
    //      否则下次续传会把它当成已有数据；
    //   ③ .rfs-part 临时名 + 完成后改名——扩展一看到文件就开始读，绝不能读到半截。
    void OneFile((string Remote, string Rel, long Size) f)
    {
        string localPath = Path.Combine(localDir, f.Rel.Replace('/', Path.DirectorySeparatorChar));
        string tmp = localPath + ".rfs-part";
        try
        {
            string? parent = Path.GetDirectoryName(localPath);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            // Write to a temp name and rename when complete: the shell
            // extension starts reading a file as soon as it appears, so it must
            // never observe a half-written one.
            try { File.Delete(tmp); } catch { }
            long baseDone = doneBox.Value;
            fs.Download(f.Remote, tmp, (d, _) => JobReporter.Progress(baseDone + d, total, f.Rel));
            try { File.Delete(localPath); } catch { }
            File.Move(tmp, localPath);
            // 收尾把累计推过本文件完整大小（下载回调的最后一帧通常已等于它，
            // 但续传/空文件等边界不保证，这里幂等补齐）。
            doneBox.Advance(f.Size);
            JobReporter.Progress(doneBox.Value, total, f.Rel);
        }
        catch (Exception ex)
        {
            // 不 break：单个文件的失败（权限、瞬时网络、本地磁盘）不该让整棵树半途而废，
            // 更不该让调用方看到一个"看起来成功"的部分结果。半成品必须清掉，
            // 否则下次续传会把它当成已有数据。
            ok = false;
            try { File.Delete(tmp); } catch { }
            lock (failureLock) failures.Add($"{f.Rel}: {ex.Message}");
            JobReporter.Note($"getr FAIL {f.Remote}: {ex.Message}");
        }
    }

    if (filePar == 1 || files.Count <= 1)
    {
        foreach (var f in files) OneFile(f);   // 串行（历史行为，1 = 无额外并发开销）
    }
    else
    {
        // 并发度不再叠加站点预算：整棵树已经占满 1 个 SiteGate 槽位，这里只是
        // 把树内的文件摊到多流上（同一个 SFTP 连接池内的多条流）。
        Parallel.ForEach(files,
            new ParallelOptions { MaxDegreeOfParallelism = filePar },
            OneFile);
    }

    // 汇总失败摘要：End() 的第二参要的是「整体说明」，全成功时给空串。
    string failure = failures.Count > 0
        ? $"{failures.Count}/{files.Count} failed: " + string.Join("; ", failures.Take(5))
          + (failures.Count > 5 ? $" (+{failures.Count - 5} more)" : "")
        : "";
    if (failures.Count > 0) JobReporter.Note($"getr PARTIAL: {failure}");
    JobReporter.End(ok, failure);
}

// Tracked transfer helpers: report the job to the service task window while
// keeping the CLI's own error behaviour unchanged (rethrow after reporting).
static void UploadTracked(IRemoteFileSystem fs, string server, string local, string remote)
{
    // 站点级并发上限（SiteGate）：与服务侧传输共享同一份每站点预算；
    // 排队时槽位还没拿到，Begin 之后的队列行只显示等待 —— 语义正确。
    using var gate = SiteGate.Acquire(server);
    long total = 0;
    try { total = new FileInfo(local).Length; } catch { }
    // Resume only when THIS transfer was interrupted before (see ResumeStore):
    // resuming blindly could append onto an unrelated same-named file.
    bool resume = ResumeStore.HasPending("upload", server, remote);
    if (resume) JobReporter.Note("resume upload " + remote);
    JobReporter.Begin("upload", server, local, remote, total);
    DateTime lastMark = DateTime.MinValue;
    try
    {
        fs.Upload(local, remote, (done, size) =>
        {
            JobReporter.Progress(done, size);
            if ((DateTime.UtcNow - lastMark).TotalSeconds >= 2)
            {
                lastMark = DateTime.UtcNow;
                ResumeStore.Mark("upload", server, remote, total, done);   // survives a kill
            }
        }, resume);
        JobReporter.End(true);
        ResumeStore.Clear("upload", server, remote);
    }
    catch (Exception ex)
    {
        JobReporter.End(false, ex.Message);
        ResumeStore.Mark("upload", server, remote, total, 0);   // keep a resume marker
        throw;
    }
}

static void DownloadTracked(IRemoteFileSystem fs, string server, string remote, string local)
{
    using var gate = SiteGate.Acquire(server);   // 站点级并发上限（与 UploadTracked 同一说明）
    // sourceSize 只用于写记录（表示"这次开始时本地有多大"），不参与匹配 ——
    // 它每次重试都不同，拿它当键会让续传永远不触发（见 ResumeStore.HasPending 的说明）。
    long sourceSize = 0;
    try { sourceSize = new FileInfo(local).Length; } catch { }
    bool resume = ResumeStore.HasPending("download", server, local);
    if (resume) JobReporter.Note("resume download " + remote);
    JobReporter.Begin("download", server, local, remote, 0);
    DateTime lastMark = DateTime.MinValue;
    try
    {
        fs.Download(remote, local, (done, size) =>
        {
            JobReporter.Progress(done, size);
            if ((DateTime.UtcNow - lastMark).TotalSeconds >= 2)
            {
                lastMark = DateTime.UtcNow;
                ResumeStore.Mark("download", server, local, sourceSize, done);
            }
        }, resume);
        JobReporter.End(true);
        ResumeStore.Clear("download", server, local);
    }
    catch (Exception ex)
    {
        JobReporter.End(false, ex.Message);
        ResumeStore.Mark("download", server, local, sourceSize, 0);
        throw;
    }
}

static void CmdListTree(string[] args)
{
    if (args.Length < 3) { Console.Error.WriteLine("listtree <name> <remote> [maxdepth]"); return; }
    var conn = Find(args[1]);
    if (!conn.Type.Equals("erf", StringComparison.OrdinalIgnoreCase))
    { Console.Error.WriteLine("listtree 仅适用于 erf 站点"); Environment.Exit(2); }
    string remote = args[2].TrimStart('/');
    uint depth = args.Length > 3 && uint.TryParse(args[3], out var d) ? d : 0;
    using var mgr = new ErfAgentManager(conn);
    var client = mgr.EnsureClient();
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var (res, entries) = client.ListTreeAsync(remote, depth, 1).GetAwaiter().GetResult();
    sw.Stop();
    foreach (var e in entries)
        Console.WriteLine($"{e.Path}\t{(e.IsDir ? 1 : 0)}\t{e.Size}\t{e.MtimeNs}\t{e.Mode}\t{(e.IsSymlink ? 1 : 0)}\t{(e.SymlinkDangling ? 1 : 0)}");
    Console.Error.WriteLine($"LIST_TREE code=0x{res.Code:X4} complete={res.Complete} count={entries.Count} result.size={res.Size} issues={res.Issues?.Length ?? 0} wall={sw.Elapsed.TotalSeconds:F2}s");
    foreach (var iss in res.Issues ?? Array.Empty<string>()) Console.Error.WriteLine("  issue: " + iss);
    if (!res.IsOk) Environment.Exit(2);
}

static void CmdGetTree(string[] args)
{
    if (args.Length < 4) { Console.Error.WriteLine("gettree <name> <remote> <localdir>"); return; }
    var conn = Find(args[1]);
    if (!conn.Type.Equals("erf", StringComparison.OrdinalIgnoreCase))
    { Console.Error.WriteLine("gettree 仅适用于 erf 站点"); Environment.Exit(2); }
    string remote = args[2].TrimStart('/');
    string localDir = args[3];
    Directory.CreateDirectory(localDir);
    using var mgr = new ErfAgentManager(conn);
    var client = mgr.EnsureClient();
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var (lst, entries) = client.ListTreeAsync(remote, 0, 1).GetAwaiter().GetResult();
    if (!lst.IsOk) { Console.Error.WriteLine($"LIST_TREE fail 0x{lst.Code:X4} {lst.Message}"); Environment.Exit(2); }
    foreach (var e in entries.Where(e => e.IsDir))
        Directory.CreateDirectory(Path.Combine(localDir, e.Path.Replace('/', Path.DirectorySeparatorChar)));
    var files = entries.Where(e => !e.IsDir && !e.IsSymlink).Select(e => e.Path).ToArray();
    var (res, failures, written, bytes) = client.BatchReadAsync(remote, files, localDir, 2).GetAwaiter().GetResult();
    sw.Stop();
    double dt = sw.Elapsed.TotalSeconds;
    Console.Error.WriteLine($"GETTREE list={entries.Count} files={files.Length} written={written} bytes={bytes} failures={failures.Count} code=0x{res.Code:X4} complete={res.Complete} wall={dt:F2}s throughput={(bytes / 1e6) / dt:F1}MB/s");
    foreach (var f in failures.Take(10)) Console.Error.WriteLine($"  fail {f.Path}: 0x{f.Code:X4} {f.Message}");
    foreach (var iss in (res.Issues ?? Array.Empty<string>()).Take(10)) Console.Error.WriteLine("  issue: " + iss);
    if (!res.IsOk || failures.Count > 0) Environment.Exit(2);
}

static void CmdGetTreeIntegrated(string[] args)
{
    if (args.Length < 4) { Console.Error.WriteLine("gettreei <name> <remote> <localdir>"); return; }
    var conn = Find(args[1]);
    using var fs = ProviderFactory.CreateForTransfer(conn);
    fs.EnsureConnected();
    if (fs is not ITreeTransfer tt) { Console.Error.WriteLine("gettreei 仅适用于 erf 站点"); Environment.Exit(2); return; }
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var (ok, fail) = tt.DownloadTree(args[2], args[3],
        (d, t) => Console.Error.WriteLine($"  progress {d}/{t}"), default);
    sw.Stop();
    Console.Error.WriteLine($"GETTREEI ok={ok} fail={fail} wall={sw.Elapsed.TotalSeconds:F2}s");
    if (fail > 0) Environment.Exit(2);
}

static void CmdReadProbe(string[] args)
{
    if (args.Length < 3) { Console.Error.WriteLine("readprobe <name> <remote>"); return; }
    var conn = Find(args[1]);
    using var mgr = new ErfAgentManager(conn);
    var client = mgr.EnsureClient();
    string tmp = Path.Combine(Path.GetTempPath(), "erf-readprobe-" + Guid.NewGuid().ToString("N"));
    var sw = System.Diagnostics.Stopwatch.StartNew();
    long got = 0;
    using (var fs = File.Create(tmp))
    {
        var r = client.ReadAsync(args[2].TrimStart('/'), 0, fs, 1, d => got = d).GetAwaiter().GetResult();
        if (!r.IsOk) { Console.Error.WriteLine($"READ fail 0x{r.Code:X4} {r.Message}"); Environment.Exit(2); }
    }
    sw.Stop();
    string stats = client.StatsAsync().GetAwaiter().GetResult();
    Console.Error.WriteLine($"READPROBE bytes={got} wall={sw.Elapsed.TotalSeconds:F2}s thr={(got / 1e6) / sw.Elapsed.TotalSeconds:F1}MB/s");
    Console.Error.WriteLine("STATS " + stats);
    try { File.Delete(tmp); } catch { }
}

static void CmdGet(string[] args)
{
    if (args.Length < 4) { PrintUsage(); return; }
    var conn = Find(args[1]);
    try
    {
        using var fs = ProviderFactory.CreateForTransfer(conn);
        fs.EnsureConnected();
        DownloadTracked(fs, conn.Name, args[2], args[3]);
        Console.WriteLine($"GET: {args[2]} -> {args[3]}");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FAIL: {ex.Message}");
        ProviderFactory.Invalidate(conn.Name);
        Environment.Exit(2);
    }
}

/// <summary>
/// BatchFileRunner 的取消路径回归探针（不需要网络）。
///
/// 旧实现在 body 抛 OperationCanceledException 时内层 finally + 外层 catch 各 Release 一次，
/// 抛 SemaphoreFullException，把"用户取消"伪装成"批量失败"。这个探针在第 6 个文件处取消，
/// 断言结果只能是 OperationCanceledException，绝不能是 SemaphoreFullException/AggregateException。
/// </summary>
static void CmdBatchCancel(string[] args)
{
    using var cts = new CancellationTokenSource();
    int processed = 0;
    Exception? caught = null;
    try
    {
        BatchFileRunner.Run(Enumerable.Range(0, 40).ToList(), 4, _ =>
        {
            Interlocked.Increment(ref processed);
            Thread.Sleep(15);
            if (Volatile.Read(ref processed) >= 6) cts.Cancel();
            return true;
        }, null, cts.Token);
    }
    catch (Exception ex) { caught = ex; }

    string verdict = caught is null ? "none" : caught.GetType().Name;
    Console.WriteLine($"BATCHCANCEL processed={processed} exception={verdict}");
    // 取消本身是预期结果；SemaphoreFullException / AggregateException 说明槽位记账坏了。
    bool ok = caught is null || caught is OperationCanceledException;
    if (!ok) Environment.Exit(1);
}

/// <summary>
/// FTP 批量下载的并发回归探针：从**一个**目录里取前 N 个小文件，用**同一个**
/// ProviderFactory.CreateForTransfer 实例并发下载（这就是 FetchDirAsync / getr 的形状）。
///
/// 2026-12-05 的故障：FluentFTP 的 FtpClient 不是线程安全的，4 个 worker 共用一个 client
/// 会互相踩数据连接协商，报 "No connection to the server exists" / EPSV / 连接被重置，
/// 整批 0/21。修法是 FTP 按线程 Clone() 独立连接（见 FtpFileSystem._transferClients）。
/// 这个命令不递归、只下顶层小文件，几秒就能验证修复，且不会碰远端数据。
/// </summary>
static void CmdFtpParallel(string[] args)
{
    if (args.Length < 3) { PrintUsage(); return; }
    var conn = Find(args[1]);
    string remoteDir = args[2];
    if (remoteDir.StartsWith("erfwrt:", StringComparison.OrdinalIgnoreCase)) remoteDir = remoteDir[7..];
    int count = args.Length >= 4 && int.TryParse(args[3], out int n) && n > 0 ? n : 8;
    string localDir = args.Length >= 5 ? args[4] : Path.Combine(Path.GetTempPath(), "erf-ftppar-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(localDir);

    try
    {
        using var fs = ProviderFactory.CreateForTransfer(conn);
        fs.EnsureConnected();
        var files = fs.ListStrict(remoteDir)
            .Where(e => !e.IsDirectory && !e.IsSymlink && e.Size > 0 && e.Size < 2_000_000)
            .Take(count)
            .Select(e => (Remote: e.Path, Local: Path.Combine(localDir, e.Name)))
            .ToList();
        if (files.Count == 0) { Console.Error.WriteLine("FAIL: 目录里没有符合条件的小文件"); Environment.Exit(2); return; }

        int ok = 0;
        var errors = new List<string>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        BatchFileRunner.Run(files, Math.Min(4, files.Count), f =>
        {
            try
            {
                fs.Download(f.Remote, f.Local);
                Interlocked.Increment(ref ok);
                return true;
            }
            catch (Exception ex)
            {
                lock (errors) errors.Add(Path.GetFileName(f.Remote) + ": " + ex.Message);
                return false;
            }
        });
        Console.WriteLine($"FTPPAR ok={ok}/{files.Count} errors={errors.Count} elapsed={sw.ElapsedMilliseconds}ms local={localDir}");
        foreach (var e in errors.Take(5)) Console.Error.WriteLine("  FAIL " + e);
        if (ok != files.Count) Environment.Exit(1);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FAIL: {ex.Message}");
        ProviderFactory.Invalidate(conn.Name);
        Environment.Exit(2);
    }
}

// ── 双击 / 回车 / 工具栏「打开」的落地实现 ────────────────────────────────
//
// shell 走的是 ProgID 的 shell\open\command（安装包注册
// RemoteFsFileType\shell\open\command = cli open "%1"），%1 是 FORPARSING 名：
//   ::{C816CE0E-…}\WSL-ERF:/home/zhou/x.md   （桌面级解析名）
//   erf:WSL-ERF:/home/zhou/x.md             （地址栏形态）
//
// **这条路不经过 DLL 的 IContextMenu** —— 这就是扩展侧 [DBLCLK] 日志一直是 0 条、
// 而在 C++ 里拦截双击永远拦不到的原因（2026-12-05 顺着"双击只转圈没反馈"查出来的）。
// 反过来说：真正的拦截点在这里，能拿到 %1 的完整路径，也能自己弹窗。
//
// 两条纪律（用户 2026-12-05 拍板）：
//  1) 悬空 / 未解析的符号链接**不替用户判死**：列表里先退化为普通文件，双击时问
//     "要不要继续尝试解析"，选「否」就什么都不做；
//  2) 这个询问不能挂在 Explorer 的等待里 —— 进程是 shell 起的，它在等我们退出。
//     所以需要交互时立刻另起一个分离进程（open-ask），当前进程马上 return。
//     原来的实现是直接 Download，一个指向未挂载盘的链接要等 17 秒，然后因为 CLI 是
//     WinExe（没有控制台）把 Console.Error 全丢了 —— 用户看到的就是"转圈圈，没反馈"。

// 干跑开关：只打印"本来要做什么"，不下载、不弹窗、不启动程序。给无 GUI 的自测用。
static bool OpenDryRun() => Environment.GetEnvironmentVariable("ERF_OPEN_DRYRUN") == "1";

/// <summary>
/// 双击路径的落盘日志。这条链路没有控制台（WinExe + shell 拉起），出问题时用户能给的
/// 只有"双击没反应"。把每一步的判断与耗时记在 %TEMP%\rfs-open.log 里，事后可复盘。
/// 只记路径与耗时，不记密码/凭据。
/// </summary>
static void OpenLog(string message)
{
    try
    {
        File.AppendAllText(Path.Combine(Path.GetTempPath(), "rfs-open.log"),
            $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
    }
    catch { /* 日志写不进去不影响主流程 */ }
}

/// <summary>去掉 shell 前缀，只留 "site:/path"（两种解析名形态都要认）。</summary>
static string NormalizeOpenSpec(string spec)
{
    if (spec.StartsWith("::{", StringComparison.Ordinal))
    {
        int namespaceEnd = spec.IndexOf("}\\", StringComparison.Ordinal);
        if (namespaceEnd >= 0) spec = spec[(namespaceEnd + 2)..];
    }
    if (spec.StartsWith("erf:", StringComparison.OrdinalIgnoreCase)) spec = spec[4..];
    return spec;
}

static void CmdOpen(string[] args) => OpenCore(args, ask: false);

// 用户已经同意"继续解析"之后的那一段：允许等正常超时（15s），结果按 folder/file/
// dangling/unresolved 分流。独立进程运行，Explorer 早已不再等我们。
static void CmdOpenAsk(string[] args) => OpenCore(args, ask: true);

static void OpenCore(string[] args, bool ask)
{
    if (args.Length < 2) { PrintUsage(); return; }
    string spec = NormalizeOpenSpec(args[1]);
    int colon = spec.IndexOf(':');
    if (colon <= 0)
    {
        OpenNotice("无法打开", $"看不懂这个远程路径：\n{args[1]}");
        return;
    }
    string site = spec[..colon];
    string remotePath = spec[(colon + 1)..];
    if (remotePath.Length == 0) remotePath = "/";
    string name = remotePath.TrimEnd('/');
    int slash = name.LastIndexOf('/');
    if (slash >= 0) name = name[(slash + 1)..];
    if (name.Length == 0) name = "/";

    // 不用 Find()：它在站点不存在时 Environment.Exit(1)，在双击场景里等于"点了没反应"。
    var conn = ConnectionStore.Load().FirstOrDefault(c => c.Name.Equals(site, StringComparison.OrdinalIgnoreCase));
    if (conn is null)
    {
        OpenNotice("无法打开", $"找不到站点「{site}」。\n它可能被改名或删除了。");
        return;
    }
    if (string.IsNullOrEmpty(conn.Password) &&
        ExplorerRemoteFs.Config.CredentialManager.TryRead(conn.Name, out _, out string secret))
    {
        conn.Password = secret;
    }

    try
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        OpenLog($"{(ask ? "open-ask" : "open")} spec='{spec}'");
        var fs = ProviderFactory.Get(conn);

        // ── 第二步（用户已同意等）：正常超时问一次，按结果分流 ──────────────
        if (ask)
        {
            if (!OpenConfirmResolve(name)) { OpenLog($"取消解析 '{remotePath}'"); return; }   // 选「否」：什么都不做
            var e = fs.Stat(remotePath);             // 15s —— 这一次是用户自愿付的
            OpenLog($"解析 '{remotePath}' -> {(e is null ? "dangling" : e.SymlinkUnresolved ? "unresolved" : e.IsDirectory ? "folder" : "file")} {sw.ElapsedMilliseconds}ms");
            if (e is null)
            {
                OpenNotice("链接目标不存在", $"「{name}」指向的目标已经不在了（悬空链接）。\n\n可以在右键菜单里把它删掉。");
                return;
            }
            if (e.SymlinkUnresolved)
            {
                OpenNotice("还是解析不出来", $"「{name}」的目标这次仍然没有回应。\n\n通常是它所在的磁盘/挂载点没挂上。挂好之后按 F5 再试。");
                return;
            }
            if (e.IsDirectory) { OpenFolder(conn.Name, remotePath); return; }
            OpenFile(fs, remotePath, name);
            return;
        }

        // ── 第一步（双击当下）：600ms 快判，判不出来就把决定权交给用户 ──────
        var probe = fs.Stat(remotePath, TimeSpan.FromMilliseconds(600));
        OpenLog($"快判 '{remotePath}' -> {(probe is null ? "null" : $"link={probe.IsSymlink} unresolved={probe.SymlinkUnresolved} dangling={probe.SymlinkDangling} dir={probe.IsDirectory}")} {sw.ElapsedMilliseconds}ms");
        if (probe is null)
        {
            OpenNotice("打不开", $"「{name}」不存在，或者已经被删掉了。");
            return;
        }
        if (probe.IsSymlink && (probe.SymlinkUnresolved || probe.SymlinkDangling))
        {
            if (OpenDryRun()) { Console.WriteLine($"ASK\t{remotePath}"); return; }
            RelaunchAsAsk(spec);   // 立刻把交互交出去，本进程马上退出
            return;
        }
        if (probe.IsDirectory) { OpenFolder(conn.Name, remotePath); return; }
        OpenFile(fs, remotePath, name);
    }
    catch (Exception ex)
    {
        ProviderFactory.Invalidate(conn.Name);
        OpenNotice("打不开", $"{remotePath}\n\n{ex.Message}");
    }
}

/// <summary>下载到临时目录并按系统默认关联打开（与右键「打开」同一语义）。</summary>
static void OpenFile(IRemoteFileSystem fs, string remotePath, string name)
{
    string local = Path.Combine(Path.GetTempPath(),
        "rfs-open-" + Guid.NewGuid().ToString("N").Substring(0, 6) + "-" + name);
    if (OpenDryRun()) { Console.WriteLine($"OPEN\t{remotePath}\t{local}"); return; }
    try { if (File.Exists(local)) File.Delete(local); } catch { }
    // Opening is staging for a local application, not a user-visible
    // transfer job.  Right-click Open has the same semantics; keep the
    // transfer queue reserved for explicit copy/upload/download requests.
    fs.Download(remotePath, local);
    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(local) { UseShellExecute = true });
}

/// <summary>目标是目录时用命名空间自己吐出来的合格解析名导航（能被 ParseDisplayName 接回）。</summary>
static void OpenFolder(string site, string remotePath)
{
    string nsPath = "::{C816CE0E-728C-4FC9-98E5-D0B35B384597}\\" + site + ":" + remotePath;
    if (OpenDryRun()) { Console.WriteLine($"NAV\t{nsPath}"); return; }
    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{nsPath}\"")
    {
        UseShellExecute = true
    });
}

/// <summary>把"要不要继续解析"的交互挪到独立进程：shell 在等当前进程退出，别让它陪着转圈。</summary>
static void RelaunchAsAsk(string spec)
{
    string? self = Environment.ProcessPath;
    if (string.IsNullOrEmpty(self)) return;
    var psi = new System.Diagnostics.ProcessStartInfo(self)
    {
        UseShellExecute = false,   // 复用同一个可执行文件；不走 shell，避免再进一次 ProgID
        CreateNoWindow = true
    };
    psi.ArgumentList.Add("open-ask");
    psi.ArgumentList.Add(spec);
    System.Diagnostics.Process.Start(psi);
}

static bool OpenConfirmResolve(string name)
{
    if (OpenDryRun()) { Console.WriteLine($"ASK-CONFIRM\t{name}"); return true; }
    string text =
        $"「{name}」是符号链接，但目标暂时解析不出来。\n\n" +
        "常见原因：它指向的磁盘/挂载点没有挂上，或者那块存储暂时没有响应。\n\n" +
        "要继续尝试解析吗？最多等 20 秒；选「否」不会做任何操作。";
    return ErfDialog.YesNo("易远传", text);
}

/// <summary>CLI 是 WinExe（没有控制台），所以凡是需要人看见的结论都必须走 MessageBox。</summary>
static void OpenNotice(string caption, string text)
{
    if (OpenDryRun()) { Console.WriteLine($"NOTICE\t{caption}\t{text.Replace('\n', ' ')}"); return; }
    ErfDialog.Info("易远传 — " + caption, text);
}

static void CmdDup(string[] args)
{
    if (args.Length < 4) { PrintUsage(); return; }
    var conn = Find(args[1]);
    try
    {
        var fs = ProviderFactory.Get(conn);
        fs.Copy(args[2], args[3]);
        Console.WriteLine($"DUP: {args[2]} -> {args[3]}");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FAIL: {ex.Message}");
        ProviderFactory.Invalidate(conn.Name);
        Environment.Exit(2);
    }
}

// Shell "paste" verb entry (registered under the folder type as
// shell\paste\command = "<cli>" paste "%V"). Explorer's native paste command
// (Ctrl+V / toolbar / the native Paste context item) never calls the folder's
// IDropTarget for namespace extensions, so the verb is the only hook: read the
// clipboard file list here and upload to the target folder.
static void CmdPaste(string[] args)
{
    try
    {
        string spec = args.Length > 1 ? args[1] : "";
        PasteLog($"invoked target='{spec}'");
        int colon = spec.IndexOf(':');
        if (colon <= 0 || spec.StartsWith("::{", StringComparison.Ordinal))
        {
            PasteLog("FAIL: unsupported target (expected <site>:/<path>)");
            return;
        }
        var conn = Find(spec[..colon]);
        string dir = spec[(colon + 1)..];
        if (dir.Length == 0) dir = "/";
        var files = ClipboardFiles.Read();
        PasteLog($"clipboard files={files.Count} dir='{dir}'");
        if (files.Count == 0) return;
        var fs = ProviderFactory.Get(conn);
        foreach (var local in files)
        {
            string remote = dir.TrimEnd('/') + "/" + Path.GetFileName(local);
            try
            {
                UploadTracked(fs, conn.Name, local, remote);
                PasteLog($"OK {local} -> {remote}");
            }
            catch (Exception ex)
            {
                PasteLog($"FAIL {local}: {ex.Message}");
                ProviderFactory.Invalidate(conn.Name);
            }
        }
    }
    catch (Exception ex)
    {
        PasteLog($"FAIL: {ex.Message}");
    }
}

static void PasteLog(string message)
{
    try
    {
        File.AppendAllText(Path.Combine(Path.GetTempPath(), "rfs-cli-paste.log"),
            $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
    }
    catch { }
}

static void CmdPut(string[] args)
{
    if (args.Length < 4) { PrintUsage(); return; }
    var conn = Find(args[1]);
    try
    {
        using var fs = ProviderFactory.CreateForTransfer(conn);
        fs.EnsureConnected();
        UploadTracked(fs, conn.Name, args[2], args[3]);
        Console.WriteLine($"PUT: {args[2]} -> {args[3]}");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FAIL: {ex.Message}");
        ProviderFactory.Invalidate(conn.Name);
        Environment.Exit(2);
    }
}

/// <summary>并发安全的累计字节计数器。批量传输里多个文件流同时推进总进度，
/// 用字段 + Interlocked 而不是局部变量（局部变量无法被 lambda 以 ref 捕获）。
/// 只增不减——进度条必须单调，不能因并发回调交错而倒退。</summary>
internal sealed class ProgressCounter
{
    private long _value;

    public long Value => Interlocked.Read(ref _value);

    /// <summary>把累计值推进 <paramref name="delta"/> 字节（非正数忽略）。</summary>
    public void Advance(long delta)
    {
        if (delta <= 0) return;
        Interlocked.Add(ref _value, delta);
    }
}

internal static class ClipboardFiles
{
    private const uint CF_HDROP = 15;
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint uFormat);
    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint DragQueryFile(IntPtr hDrop, uint iFile, System.Text.StringBuilder? lpszFile, uint cch);

    internal static List<string> Read()
    {
        var list = new List<string>();
        if (!OpenClipboard(IntPtr.Zero)) return list;
        try
        {
            IntPtr h = GetClipboardData(CF_HDROP);
            if (h == IntPtr.Zero) return list;
            uint count = DragQueryFile(h, 0xFFFFFFFF, null, 0);
            for (uint i = 0; i < count; i++)
            {
                uint len = DragQueryFile(h, i, null, 0);
                if (len == 0) continue;
                var sb = new System.Text.StringBuilder((int)len + 1);
                if (DragQueryFile(h, i, sb, (uint)sb.Capacity) > 0) list.Add(sb.ToString());
            }
        }
        finally { CloseClipboard(); }
        return list;
    }
}

/// <summary>
/// CLI 以 WinExe 运行（被 shell 的 open 动词拉起时没有控制台），Console.Error 写出去
/// 没人能看见 —— "下载失败"曾经就是这样变成"转圈后什么都没有"的。
/// 所以需要人看见的结论一律走 MessageBox：它不依赖控制台、也不需要 WPF/WinForms 引用。
/// </summary>
internal static class ErfDialog
{
    private const uint MB_OK = 0x00000000;
    private const uint MB_YESNO = 0x00000004;
    private const uint MB_ICONERROR = 0x00000010;
    private const uint MB_ICONWARNING = 0x00000030;
    private const uint MB_SETFOREGROUND = 0x00010000;
    private const uint MB_TOPMOST = 0x00040000;
    private const int IDYES = 6;

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    /// <summary>是/否：返回 true = 用户选了「是」。</summary>
    public static bool YesNo(string caption, string text)
        => MessageBoxW(IntPtr.Zero, text, caption,
                       MB_YESNO | MB_ICONWARNING | MB_SETFOREGROUND | MB_TOPMOST) == IDYES;

    /// <summary>单按钮提示。</summary>
    public static void Info(string caption, string text)
        => MessageBoxW(IntPtr.Zero, text, caption,
                       MB_OK | MB_ICONERROR | MB_SETFOREGROUND | MB_TOPMOST);
}
