using System.Diagnostics;
using System.IO;
using System.Text;
using ExplorerRemoteFs.Config;

namespace ExplorerRemoteFs.Providers;

/// <summary>一次 wsl.exe 批量 stat 取回的单条 POSIX 元数据（两段式的第二段）。</summary>
public sealed record WslPosixItem(string Name, string Mode, string Owner, string Group);

/// <summary>
/// 本机 WSL 混合 Provider（Beta · C1，方案与主机实测见 scripts/wsl-probe/README.md）。
///
/// **内容走 \wsl$（9P over VMBus）**：读写 402 MB/s、列目录 18ms；但 9P 的 stat 经
/// Windows 重定向器翻译后 **POSIX 元数据全废**（主机实测 GetUnixFileMode 抛异常、
/// Get-Acl 空、symlink 不可见）。所以 List 第一段只给"一般元数据"（名字/大小/时间/目录
/// 类型），mode/owner/group 留空 —— 由桥接的 <c>WSLSTAT</c> 第二段（wsl.exe 批量 stat，
/// **一次调用拿全目录**，热调用 ~90ms）补齐，扩展侧 patch 缓存后 UPDATEDIR：
/// 「内容先出来，元数据稍后接上」。
///
/// 站点配置：<c>Type = "wsl"</c>，**Host 字段填发行版名**（`wsl -l -q` 的名字，如
/// Ubuntu-22.04）。\wsl$ 只在本机有效 —— 该站点类型在装着 WSL 的机器上才有意义。
///
/// chmod/chown/递归删除经 wsl.exe（9P 无法表达 POSIX 权限，也不该用 9P 删 symlink——
/// rm 不会跟随链接）；其余文件操作走 9P 文件 API。
///
/// 已知限制：9P 可达性依赖 Win32 名字规则 —— Linux 文件名里含 <c>: " * ? &lt; &gt; |</c>
/// 等字符时 Win32 打不开（\wsl$ 的固有限制，非本实现问题）；这类名字只会缺失/报错，
/// 不会损坏其它条目。
/// </summary>
public sealed class WslFileSystem : IRemoteFileSystem
{
    private readonly ConnectionConfig _config;
    private bool _bootAttempted;

    public WslFileSystem(ConnectionConfig config) => _config = config;

    private string Distro => _config.Host.Trim();

    public string DisplayName => $"WSL {Distro}";

    /// <summary>远程 unix 路径 → \wsl$ 的 UNC 路径。</summary>
    private string MapPath(string remotePath)
    {
        string p = (remotePath ?? "/").Replace('\\', '/');
        while (p.Length > 1 && p.EndsWith('/')) p = p[..^1];
        if (p.Length <= 1) return $@"\\wsl$\{Distro}";
        return $@"\\wsl$\{Distro}" + p.Replace('/', '\\');
    }

    private static string RemoteJoin(string parent, string name)
        => (string.IsNullOrEmpty(parent) || parent == "/" ? "" : parent.TrimEnd('/')) + "/" + name;

    public void EnsureConnected()
    {
        string root = $@"\\wsl$\{Distro}";
        if (Directory.Exists(root)) return;
        if (!_bootAttempted)
        {
            // \wsl$ 的存在性**不会**自动启动发行版；免费拉一次（冷启动几秒、热 ~90ms，
            // Provider 池 10 分钟内只做一次）。启动后再查一次，仍不在就如实报错。
            _bootAttempted = true;
            try { RunWsl(new[] { "true" }); } catch { }
            if (Directory.Exists(root)) return;
        }
        throw new IOException(
            $"WSL 发行版 '{Distro}' 不可达（\\wsl$ 不存在）：WSL 未安装/未运行，或发行版名不对（用 wsl -l 查正确名字）");
    }

    /// <summary>执行一次 wsl.exe 命令（argv 直传，**不经 shell** —— 路径不需要引号/转义），
    /// 返回 (退出码, stdout)。执行类输出的编码由 Linux 程序决定 = UTF-8；管理类子命令
    /// 才是 UTF-16LE（见工作区 AGENTS.md 工具坑与 wsl-probe 结论：别猜编码，看字节）。
    /// <paramref name="timeoutSeconds"/> 默认 30s（常规操作足够）；大目录的批量 stat
    /// 由调用方放宽——10 万条 find+stat 本身就要几十秒，30s 会把"慢"误杀成"失败"。</summary>
    private (int Code, string Stdout, string Stderr) RunWsl(string[] argv, CancellationToken token = default,
                                                            int timeoutSeconds = 30)
    {
        var psi = new ProcessStartInfo("wsl.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-d");
        psi.ArgumentList.Add(Distro);
        foreach (var a in argv) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi) ?? throw new IOException("无法启动 wsl.exe");
        var stdoutTask = p.StandardOutput.ReadToEndAsync(token);
        var stderrTask = p.StandardError.ReadToEndAsync(token);
        if (!p.WaitForExitAsync(token).Wait(TimeSpan.FromSeconds(timeoutSeconds)))
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            throw new IOException($"wsl.exe 调用超时（{timeoutSeconds}s）：{Distro}");
        }
        string stdout, stderr;
        try { stdout = stdoutTask.Result; stderr = stderrTask.Result; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { throw new IOException($"读取 wsl.exe 输出失败: {ex.Message}", ex); }
        return (p.ExitCode, stdout, stderr);
    }

    // ── 两段式第二段：wsl.exe 批量 stat ─────────────────────────────────────

    /// <summary>用一个 wsl.exe 调用拿 <paramref name="remotePath"/> 下**所有**一级条目的
    /// POSIX 元数据（mode 10 位字符串 / owner / group）。这是「每目录一次往返」而不是
    /// 「每文件一次」—— 主机实测一次调用 ~90ms，与条目数基本无关。</summary>
    public IReadOnlyList<WslPosixItem> ListPosixMetadata(string remotePath, CancellationToken token = default)
    {
        EnsureConnected();
        string path = string.IsNullOrEmpty(remotePath) ? "/" : remotePath;
        var (code, stdout, stderr) = RunWsl(new[]
        {
            "find", path, "-mindepth", "1", "-maxdepth", "1",
            "-exec", "stat", "-c", "%A\t%U\t%G\t%n", "{}", "+"
        }, token, timeoutSeconds: 180);   // 10 万条 find+stat 要几十秒，30s 会把"慢"误杀成"失败"
        if (code != 0)
            throw new IOException($"wsl stat 失败（exit {code}）: {stderr.Trim()}");
        var result = new List<WslPosixItem>();
        foreach (var raw in stdout.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            string[] parts = line.Split('\t', 4);
            if (parts.Length < 4 || parts[0].Length < 10) continue;
            string full = parts[3];
            int slash = full.LastIndexOf('/');
            string name = slash >= 0 ? full[(slash + 1)..] : full;
            if (name.Length == 0 || name is "." or "..") continue;
            result.Add(new WslPosixItem(name, parts[0], parts[1], parts[2]));
        }
        return result;
    }

    // ── 浏览（第一段：只有"一般元数据"）────────────────────────────────────

    public IReadOnlyList<RemoteEntry> List(string path)
    {
        EnsureConnected();
        var result = new List<RemoteEntry>();
        var dir = new DirectoryInfo(MapPath(path));
        if (!dir.Exists) return result;   // 与 SFTP 一致：不存在 → 空列表
        foreach (var fse in dir.EnumerateFileSystemInfos())
        {
            bool isDir = fse is DirectoryInfo;
            result.Add(new RemoteEntry
            {
                Name = fse.Name,
                Path = RemoteJoin(path, fse.Name),
                IsDirectory = isDir,
                // 9P 看不见 symlink（LinkType/Target 实测全空）；第二段会修正图标与 mode
                IsSymlink = false,
                // 第一段不带 POSIX 元数据 —— 桥接侧对空 Mode 会退回 drwxr-xr-x/-rw-r--r--
                // 的猜测值展示，WSLSTAT 补齐后由扩展 patch 修正
                Mode = null,
                Owner = null,
                Group = null,
                Uid = -1,
                Gid = -1,
                Size = isDir ? 0 : ((FileInfo)fse).Length,
                // 9P 给的是真正的绝对时刻（Win32 时间戳），无需任何时区偏移
                LastWriteTime = DateTime.SpecifyKind(fse.LastWriteTimeUtc, DateTimeKind.Utc),
                ServerUtcOffsetMinutes = null,
                SymlinkTarget = null,
            });
        }
        return result;
    }

    public RemoteEntry? Stat(string path)
    {
        EnsureConnected();
        string unc = MapPath(path);
        FileAttributes attr;
        try { attr = File.GetAttributes(unc); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        bool isDir = (attr & FileAttributes.Directory) != 0;
        string trimmed = path.TrimEnd('/');
        long size = 0;
        DateTime mtimeUtc = DateTime.UtcNow;
        try
        {
            if (isDir) mtimeUtc = new DirectoryInfo(unc).LastWriteTimeUtc;
            else { var fi = new FileInfo(unc); size = fi.Length; mtimeUtc = fi.LastWriteTimeUtc; }
        }
        catch { }
        return new RemoteEntry
        {
            Name = trimmed.Length > 0 ? trimmed[(trimmed.LastIndexOf('/') + 1)..] : "/",
            Path = path,
            IsDirectory = isDir,
            IsSymlink = false,        // 9P 局限；同步方要用 POSIX 语义时走 WSLSTAT/find
            Mode = null,
            Owner = null,
            Group = null,
            Size = size,
            LastWriteTime = DateTime.SpecifyKind(mtimeUtc, DateTimeKind.Utc),
            ServerUtcOffsetMinutes = null,
        };
    }

    // ── 内容传输（9P 文件 API，同一套续传纪律）──────────────────────────────

    public void Download(string remotePath, string localPath, Action<long, long>? progress = null, bool resume = false,
                         CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        EnsureConnected();
        long total = new FileInfo(MapPath(remotePath)).Length;   // 远端不存在 → 异常即失败
        long offset = 0;
        if (resume)
        {
            long localLen = 0;
            try { localLen = new FileInfo(localPath).Length; } catch { }
            // 与 SFTP 同一纪律：只在"本地已有半截且比远端短"时接上
            if (localLen > 0 && localLen < total) offset = localLen;
        }
        bool resumed = offset > 0;
        try
        {
            using var src = new FileStream(MapPath(remotePath), FileMode.Open, FileAccess.Read,
                                           FileShare.Read, 1 << 16);
            if (resumed) src.Seek(offset, SeekOrigin.Begin);
            using var dst = new FileStream(localPath, resumed ? FileMode.Open : FileMode.Create,
                                           FileAccess.Write, FileShare.Read, 1 << 16);
            if (resumed) dst.Seek(offset, SeekOrigin.Begin);
            var buf = new byte[1 << 16];
            long done = offset;
            int n;
            while ((n = src.Read(buf, 0, buf.Length)) > 0)
            {
                token.ThrowIfCancellationRequested();
                dst.Write(buf, 0, n);
                done += n;
                progress?.Invoke(done, total);
            }
            dst.Flush();
        }
        catch
        {
            // 全量失败删半截（别被当成下载完成）；续传失败**保留** —— 它是下次续传的依据
            if (!resumed) { try { File.Delete(localPath); } catch { } }
            throw;
        }
        progress?.Invoke(total, total);
        Utils.ShellLog.Write($"WSL get: {remotePath} -> {localPath}" + (resumed ? $" (resumed at {offset})" : ""));
    }

    public void DownloadToStream(string remotePath, Stream output, Action<long, long>? progress = null,
                                 CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        EnsureConnected();
        string unc = MapPath(remotePath);
        long total = 0;
        try { total = new FileInfo(unc).Length; } catch { }
        using var src = new FileStream(unc, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        var buf = new byte[1 << 16];
        long done = 0;
        int n;
        while ((n = src.Read(buf, 0, buf.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            output.Write(buf, 0, n);
            done += n;
            progress?.Invoke(done, total > 0 ? total : done);
        }
        output.Flush();
        Utils.ShellLog.Write($"WSL stream: {remotePath} bytes={done}");
    }

    public void Upload(string localPath, string remotePath, Action<long, long>? progress = null, bool resume = false,
                       CancellationToken token = default, Action? waitWhilePaused = null)
    {
        token.ThrowIfCancellationRequested();
        EnsureConnected();
        long total = new FileInfo(localPath).Length;

        // 原子上传（与 SFTP/FTP 同一纪律）：半截文件永远叫 .erf-part，成功后一次改名落地。
        // 9P rename（File.Move overwrite）映射到 Linux rename(2)，对已存在目标是**原子替换**。
        string partRemote = remotePath + ".erf-part";
        string partUnc = MapPath(partRemote);
        long partLen = 0;
        if (resume)
        {
            // 上传续传（SFTP 目前没有，这里反而做全了）：远端 .erf-part 已有前 N 字节
            // 且比本地短 → 从 N 接上。失败保留 .erf-part，它是下次续传的依据。
            try { partLen = new FileInfo(partUnc).Length; } catch { }
            if (partLen <= 0 || partLen >= total) partLen = 0;
        }
        bool resumed = partLen > 0;
        try
        {
            using var src = new PausableReadStream(File.OpenRead(localPath), waitWhilePaused);
            using var dst = new FileStream(partUnc, resumed ? FileMode.Open : FileMode.Create,
                                           FileAccess.Write, FileShare.Read, 1 << 16);
            if (resumed)
            {
                src.Seek(partLen, SeekOrigin.Begin);
                dst.Seek(partLen, SeekOrigin.Begin);
            }
            var buf = new byte[1 << 16];
            long done = partLen;
            int n;
            while ((n = src.Read(buf, 0, buf.Length)) > 0)
            {
                token.ThrowIfCancellationRequested();
                dst.Write(buf, 0, n);
                done += n;
                progress?.Invoke(done, total);
            }
            dst.Flush();
            // 刚写完就改名：Windows 侧持有者（实测主嫌疑：AV 实时扫描刚落盘的大文件）
            // 会报共享冲突 —— 有界退避把扫描期让过去（TASK-2026-10-04-01 取证）。
            Utils.FileOps.MoveWithRetry(partUnc, MapPath(remotePath), token);
        }
        catch
        {
            if (!resumed) { try { File.Delete(partUnc); } catch { } }
            throw;
        }
        progress?.Invoke(total, total);
        Utils.ShellLog.Write($"WSL put: {localPath} -> {remotePath}" + (resumed ? $" (resumed at {partLen})" : ""));
    }

    // ── 结构操作 ────────────────────────────────────────────────────────────

    public void Delete(string path)
    {
        EnsureConnected();
        string p = path ?? "/";
        // 防御深度：服务侧已拒绝删站点根，这里再挡一道（rm -rf 对 "/" 是灾难）。
        if (p.Length <= 1) throw new InvalidOperationException("拒绝删除 WSL 站点根目录");
        // rm 而不是 9P：一条调用覆盖 文件/目录/symlink/已不存在 四种情况（rm -f 对缺失
        // 目标静默成功 = 幂等），且 **rm -r 不跟随符号链接** —— 9P 的 Directory.Delete
        // 对 symlink-to-dir 的行为不可信，不能赌。
        var (code, _, stderr) = RunWsl(new[] { "rm", "-rf", "--", p });
        if (code != 0) throw new IOException($"删除失败（exit {code}）: {stderr.Trim()}");
        Utils.ShellLog.Write($"WSL deleted: {p}");
    }

    public void Rename(string from, string to)
    {
        EnsureConnected();
        // File.Move 不带 overwrite：目标已存在时抛异常（Explorer 语义要求如此）
        File.Move(MapPath(from), MapPath(to));
        Utils.ShellLog.Write($"WSL renamed: {from} -> {to}");
    }

    public void CreateDirectory(string path)
    {
        EnsureConnected();
        Directory.CreateDirectory(MapPath(path));   // mkdir -p 语义，已存在时静默成功
        Utils.ShellLog.Write($"WSL mkdir: {path}");
    }

    public void CreateEmptyFile(string path)
    {
        EnsureConnected();
        // CreateNew：已存在必须失败，绝不截断既有文件（与 SFTP/FTP 的 touch 同一契约）
        using (File.Open(MapPath(path), FileMode.CreateNew, FileAccess.Write)) { }
        Utils.ShellLog.Write($"WSL touch: {path}");
    }

    public void Copy(string from, string to)
    {
        EnsureConnected();
        File.Copy(MapPath(from), MapPath(to), overwrite: true);
        Utils.ShellLog.Write($"WSL dup: {from} -> {to}");
    }

    // ── POSIX 元数据写操作（只能经 wsl.exe）────────────────────────────────

    public void SetTimes(string path, DateTime utcLastWrite)
    {
        EnsureConnected();
        // 9P 的 setattr 支持 mtime —— 成败由 API 如实返回；不支持/失败会抛异常，
        // 绝不静默成功（静默成功会让同步以为时间已设好，比报错更坏）。
        File.SetLastWriteTimeUtc(MapPath(path), utcLastWrite);
        Utils.ShellLog.Write($"WSL settime: {path} = {utcLastWrite:O}");
    }

    public void SetPermissions(string path, int mode)
    {
        EnsureConnected();
        // mode 与其它 Provider 同口径：8 进制数值（0640 → int 416），还原成 8 进制字符串
        string modeStr = Convert.ToString(mode, 8);
        var (code, _, stderr) = RunWsl(new[] { "chmod", modeStr, path });
        if (code != 0) throw new IOException($"chmod {modeStr} 失败（exit {code}）: {stderr.Trim()}");
        Utils.ShellLog.Write($"WSL chmod: {path} = {modeStr}");
    }

    public ChmodRecursiveResult SetPermissionsRecursive(string path, int mode,
        Action<string>? onItem = null, CancellationToken cancellation = default)
    {
        // 有意偏离接口的"逐项失败清单"：chmod -R 一条 wsl.exe 调用就完成整棵树
        //（逐项调用每项 ~90ms，1000 项 = 90 秒，不可接受）。GNU chmod -R 不跟随符号
        // 链接，符合接口约定；代价是失败只有"整棵"粒度，没有逐项清单。
        EnsureConnected();
        cancellation.ThrowIfCancellationRequested();
        onItem?.Invoke(path);
        string modeStr = Convert.ToString(mode, 8);
        var (code, _, stderr) = RunWsl(new[] { "chmod", "-R", modeStr, path }, cancellation);
        var failures = new List<string>();
        if (code != 0) failures.Add($"{path}: chmod -R 失败（exit {code}）: {stderr.Trim()}");
        int dirs = 0, files = 0;
        try { CountTree(path, ref dirs, ref files, cancellation); } catch { }
        Utils.ShellLog.Write($"WSL chmod -R: {path} mode={modeStr} exit={code} dirs={dirs} files={files}");
        return new ChmodRecursiveResult(dirs, files, failures);
    }

    private void CountTree(string path, ref int dirs, ref int files, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        foreach (var e in List(path))
        {
            if (e.IsSymlink) continue;
            if (e.IsDirectory) { dirs++; CountTree(e.Path, ref dirs, ref files, token); }
            else files++;
        }
    }

    public void SetOwner(string path, string? user, string? group)
    {
        EnsureConnected();
        if (string.IsNullOrEmpty(user) && string.IsNullOrEmpty(group)) return;   // 都不改 = 无操作
        // chown 语义："user:group" / ":group"（只改组）/ "user"（组不动）
        string spec = group is not null ? $"{user ?? ""}:{group}" : user!;
        var (code, _, stderr) = RunWsl(new[] { "chown", spec, path });
        if (code != 0) throw new IOException($"chown {spec} 失败（exit {code}）: {stderr.Trim()}");
        Utils.ShellLog.Write($"WSL chown: {path} -> {spec}");
    }

    // ── 杂项 ────────────────────────────────────────────────────────────────

    public int? ProbeServerUtcOffset() => null;   // 9P 时间是绝对时刻，无需服务器时区偏移

    public void Dispose() { /* 无持久连接：\wsl$ 是内核对象，wsl.exe 每次独立调用 */ }
}
