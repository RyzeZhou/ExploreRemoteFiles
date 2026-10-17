using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;

namespace ExplorerRemoteFs.Providers;

/// <summary>agent LIST 的一过式条目：内容字段与 9P 第一段同构，但 mode/owner/group 是
/// 真值（不再是待补的空），symlink 可见。</summary>
public sealed record WslAgentEntry(
    string Name, string Path, bool IsDirectory, bool IsSymlink,
    string? Mode, string? Owner, string? Group,
    long Size, DateTime LastWriteTimeUtc, long Uid, long Gid);

/// <summary>DU 统计（erf-agent DU op v2）。口径见 src-agent/README.md：
/// BytesDu = du -sb（验收对账值）；SizeFiles/AllocFiles 是 Explorer「大小/占用空间」
/// 口径（普通文件、硬链接不去重）；AllocDedup 是去重硬链接后的占用（du 家族口径）。</summary>
public sealed record WslDuResult(
    long Files, long Dirs, long BytesDu,
    long SizeFiles, long AllocFiles, long AllocDedup);

/// <summary>
/// erf-agent（WSL 常驻元数据 agent，C2a）的 Windows 侧客户端。
///
/// 连接模型与 WSLSTAT/bridge 一致：<b>每次调用新开连接</b>——connect → VERSION
/// 握手 → AUTH 令牌 → 数据操作 → 读到终止行收尾。只服务一个数据操作的连接没有
/// 半包状态机；agent 侧 fork-per-connection，无共享状态。
///
/// 探活与惰性拉起：<see cref="Probe"/> 只做 VERSION 握手（毫秒级）；
/// <see cref="EnsureRunning"/> 探活失败时免费
/// <c>wsl -d X -u root /opt/erf/erf-agent --daemon</c> 拉起一次（负结果缓存
/// <see cref="ReviveCooldownSeconds"/> 秒，避免 agent 不在场时反复 spawn wsl.exe）。
/// agent 不在场（发行版没注入/被杀且拉起失败）→ 调用方降级 C1 两段式老路。
///
/// 安全：令牌存 <see cref="TokenPath"/>（当前用户配置目录），与 Linux 侧
/// /opt/erf/token（600 root）配对；AUTH 失败服务端即断开。
/// </summary>
public sealed class WslAgentClient
{
    public const int DefaultPort = 37373;
    public const int ProtocolVersion = 1;

    /// <summary>惰性拉起的负结果冷却（秒）：agent 不在场时别反复 spawn wsl.exe。</summary>
    public static int ReviveCooldownSeconds = 30;

    private static readonly object ReviveGate = new();
    private static DateTime _lastReviveAttemptUtc = DateTime.MinValue;

    private readonly string _distro;
    private readonly int _port;

    /// <summary>发行版 IP 缓存（IP 会随 wsl --terminate 变，连不上时清掉重查）。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> _distroIp = new();

    /// <summary>最近一次探活失败的原因（含两个目标各自的错误）。降级日志带上它，
    /// 才能区分"agent 没装/没起来"与"起来了但 Windows 够不到"（NAT 网络模式）。</summary>
    public string? LastProbeError { get; private set; }

    public WslAgentClient(string distro, int port = DefaultPort)
    {
        _distro = distro;
        _port = port;
    }

    /// <summary>Windows 侧令牌路径（与 install-agent.ps1 的落盘位置一致）。</summary>
    public static string TokenPath(string distro) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ExplorerRemoteFs", $"wsl-agent-{distro}.token");

    private string? LoadToken()
    {
        try { return File.ReadAllText(TokenPath(_distro)).Trim(); }
        catch { return null; }
    }

    /// <summary>安装时用的监听地址（install-agent.ps1 落在令牌旁边）。
    /// 惰性拉起必须沿用同一个 bind —— NAT 模式下缺省 loopback 会拉起一个连不进去的进程。</summary>
    private string LoadBind()
    {
        try
        {
            var s = File.ReadAllText(TokenPath(_distro) + ".bind").Trim();
            if (s.Length > 0) return s;
        }
        catch { }
        return "loopback";
    }

    // ── 探活 / 惰性拉起 ────────────────────────────────────────────────────

    /// <summary>VERSION 握手探活（毫秒级，无令牌需求）。协议不匹配也视为不在场。</summary>
    public bool Probe()
    {
        try
        {
            using var c = Connect(TimeSpan.FromMilliseconds(900), _port);
            using var s = c.GetStream();
            WriteLine(s, "VERSION");
            var reply = new LineReader(s).ReadLine(TimeSpan.FromMilliseconds(900));
            if (reply is not null && reply.StartsWith($"ERF-AGENT\t{ProtocolVersion}\t", StringComparison.Ordinal))
            {
                LastProbeError = null;
                return true;
            }
            // 连上了但握手不对：老版本 agent / 端口被别的程序占了 —— 必须与"连不上"区分开
            LastProbeError = reply is null ? "已连接，VERSION 握手无响应" : $"握手回的是 '{reply}'（协议不匹配？）";
            return false;
        }
        catch (Exception ex) { LastProbeError = ex.Message; return false; }
    }

    /// <summary>探活；不在场则免费拉起一次（wsl -u root --daemon）再探活。
    /// 负结果冷却 <see cref="ReviveCooldownSeconds"/> 秒。返回最终是否在场。</summary>
    public bool EnsureRunning()
    {
        if (Probe()) return true;
        if ((DateTime.UtcNow - _lastReviveAttemptUtc).TotalSeconds < ReviveCooldownSeconds)
            return false;
        lock (ReviveGate)
        {
            if (Probe()) return true;   // 双检：别的线程可能刚拉起
            if ((DateTime.UtcNow - _lastReviveAttemptUtc).TotalSeconds < ReviveCooldownSeconds)
                return false;
            _lastReviveAttemptUtc = DateTime.UtcNow;
            try
            {
                var psi = new ProcessStartInfo("wsl.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("-d");
                psi.ArgumentList.Add(_distro);
                psi.ArgumentList.Add("-u"); psi.ArgumentList.Add("root");
                psi.ArgumentList.Add("/opt/erf/erf-agent");
                psi.ArgumentList.Add("--daemon");
                psi.ArgumentList.Add("--port");
                psi.ArgumentList.Add(_port.ToString());
                psi.ArgumentList.Add("--bind");
                psi.ArgumentList.Add(LoadBind());
                using var p = Process.Start(psi);
                p?.WaitForExit(5000);   // --daemon：bind 后 fork，父进程即刻退出
            }
            catch { return false; }
        }
        return Probe();
    }

    // ── 数据操作（全部要求 agent 在场，调用方先 EnsureRunning 或自行降级） ──

    /// <summary>一过式 LIST：名/大小/mtime/mode/owner/group/symlink 一次给全。
    /// 对应 agent 的 LIST op（ITEM 13 列，与 bridge 同构）。</summary>
    public IReadOnlyList<WslAgentEntry> List(string path, CancellationToken ct = default)
    {
        var lines = Call("LIST", path, "ITEMS-END", ct);
        var result = new List<WslAgentEntry>(lines.Count);
        string parent = path == "/" ? "" : path.TrimEnd('/');
        foreach (var line in lines)
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            var f = line.Split('\t');
            if (f.Length < 12 || f[0] != "ITEM") continue;
            long size = long.TryParse(f[3], out var sz) ? sz : 0;
            long mtime = long.TryParse(f[2], out var mt) ? mt : 0;
            long uid = long.TryParse(f[10], out var u) ? u : -1;
            long gid = long.TryParse(f[11], out var g) ? g : -1;
            bool isDir = f[6] == "1";
            string name = f[9];
            result.Add(new WslAgentEntry(
                name,
                (parent.Length == 0 ? "" : parent) + "/" + name,
                isDir,
                f[7] == "1",
                string.IsNullOrEmpty(f[1]) ? null : f[1],
                string.IsNullOrEmpty(f[4]) ? null : f[4],
                string.IsNullOrEmpty(f[5]) ? null : f[5],
                size,
                DateTimeOffset.FromUnixTimeSeconds(mtime).UtcDateTime,
                uid, gid));
        }
        return result;
    }

    /// <summary>STAT：输出与 bridge WSLSTAT 完全同格式（POSIX 行），返回
    /// <see cref="WslPosixItem"/>——与 <see cref="WslFileSystem.ListPosixMetadata"/>
    /// 同形，集成时可直接替换。</summary>
    public IReadOnlyList<WslPosixItem> Stat(string path, CancellationToken ct = default)
    {
        var lines = Call("STAT", path, "WSLSTAT-END", ct);
        var result = new List<WslPosixItem>(lines.Count);
        foreach (var line in lines)
        {
            var f = line.Split('\t', 5);
            if (f.Length < 5 || f[0] != "POSIX") continue;
            string full = f[4];
            int slash = full.LastIndexOf('/');
            string name = slash >= 0 ? full[(slash + 1)..] : full;
            if (name.Length == 0 || name is "." or "..") continue;
            result.Add(new WslPosixItem(name, f[1], f[2], f[3]));
        }
        return result;
    }

    /// <summary>DU 统计（v2，7 列）。字段口径见 <see cref="WslDuResult"/>；
    /// 老 agent 的 4 列响应解析为后三列 = -1。</summary>
    public WslDuResult Du(string path, CancellationToken ct = default)
    {
        var lines = Call("DU", path, "DU-END", ct);
        foreach (var line in lines)
        {
            var f = line.Split('\t');
            if (f.Length >= 4 && f[0] == "DU" &&
                long.TryParse(f[1], out var files) && long.TryParse(f[2], out var dirs) &&
                long.TryParse(f[3], out var bytes))
            {
                static long P(string[] f, int i)
                    => f.Length > i && long.TryParse(f[i], out var v) ? v : -1;
                return new WslDuResult(files, dirs, bytes, P(f, 4), P(f, 5), P(f, 6));
            }
        }
        throw new IOException("erf-agent DU: 响应缺 DU 行");
    }

    // ── 连接与协议 ─────────────────────────────────────────────────────────

    /// <summary>agent 的三项独立事实 —— 装没装（发行版内文件在不在）、配没配（Windows 侧令牌）、
    /// 活没活（TCP 探活）。三者任缺其一都表现为"没加速"，但**处置方法完全不同**，
    /// 所以必须分开报，不能合成一句"agent 不可用"。</summary>
    public sealed record AgentStatus(string Distro, bool TokenConfigured, string Bind,
                                     bool InstalledInDistro, bool Alive, string Detail);

    /// <summary>查一个发行版的 agent 状态。全部走一次性子进程/短连接，不改变任何状态。</summary>
    public static AgentStatus Query(string distro, int port = DefaultPort)
    {
        bool token = false;
        string bind = "loopback";
        try
        {
            token = File.Exists(TokenPath(distro));
            string bp = TokenPath(distro) + ".bind";
            if (File.Exists(bp)) bind = File.ReadAllText(bp).Trim();
            if (string.IsNullOrEmpty(bind)) bind = "loopback（未记录，按缺省）";
        }
        catch { }

        bool inDistro = false;
        string detail = "";
        try
        {
            var psi = new ProcessStartInfo("wsl.exe")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add("-d"); psi.ArgumentList.Add(distro);
            psi.ArgumentList.Add("-u"); psi.ArgumentList.Add("root");
            psi.ArgumentList.Add("test"); psi.ArgumentList.Add("-e"); psi.ArgumentList.Add("/opt/erf/erf-agent");
            using var p = Process.Start(psi);
            if (p is not null)
            {
                if (!p.WaitForExit(8000)) detail = "探测 /opt/erf/erf-agent 超时";
                else
                {
                    inDistro = p.ExitCode == 0;
                    if (!inDistro) detail = "发行版内没有 /opt/erf/erf-agent（未注入或注入失败）";
                }
            }
        }
        catch (Exception ex) { detail = "wsl.exe 调用失败：" + ex.Message; }

        var cli = new WslAgentClient(distro, port);
        bool alive = cli.Probe();
        if (!alive)
            detail = string.IsNullOrEmpty(detail) ? ("未存活：" + (cli.LastProbeError ?? "原因未知"))
                                                  : (detail + "；未存活：" + (cli.LastProbeError ?? "原因未知"));
        return new AgentStatus(distro, token, bind, inDistro, alive, detail);
    }

    /// <summary>列出本机 WSL 发行版名（设置页用）。拿不到就返回空表，不抛。</summary>
    public static IReadOnlyList<string> ListDistros()
    {
        var list = new List<string>();
        try
        {
            var psi = new ProcessStartInfo("wsl.exe", "-l -q")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using var p = Process.Start(psi);
            if (p is null || !p.WaitForExit(8000)) return list;
            var ms = new MemoryStream();
            p.StandardOutput.BaseStream.CopyTo(ms);
            var bytes = ms.ToArray();
            // wsl.exe 管理类命令是 UTF-16LE、执行类是 UTF-8：按字节判，别一刀切。
            bool utf16 = bytes.Length > 3 && bytes[1] == 0 && bytes[3] == 0;
            string text = (utf16 ? Encoding.Unicode : Encoding.UTF8).GetString(bytes).Replace("\0", "");
            foreach (var line in text.Split('\n'))
            {
                var name = line.Trim('\r', ' ', '\t');
                if (name.Length > 0) list.Add(name);
            }
        }
        catch { }
        return list;
    }

    private TcpClient Connect(TimeSpan timeout, int port)
    {
        // 两个目标都试，顺序有讲究：
        //   1) 127.0.0.1 —— mirrored 网络模式下这条就够（也是 agent 设计时的假设）；
        //   2) 发行版的 eth0 地址 —— **默认 NAT 模式下 Windows 的 localhost 转发到的就是这个
        //      地址**，而 agent 只绑 127.0.0.1，所以 Windows 侧连不上（"装了 agent 却不生效"）。
        // 第 2 条要能成，还得 agent 也 listen 在这个口上（见 src-agent --bind）。
        Exception? first = null;
        foreach (var host in Targets())
        {
            var c = new TcpClient();
            try
            {
                c.NoDelay = true;   // 请求/响应都是小行：别让 Nagle 攒包
                var ar = c.BeginConnect(host, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeout))
                {
                    c.Dispose();
                    first ??= new IOException($"连 {host}:{port} 超时");
                    continue;
                }
                c.EndConnect(ar);
                if (host != "127.0.0.1")
                    Utils.ShellLog.Write($"[WSLAGENT] 经发行版 IP {host}:{port} 连上（localhost 转发不通 = NAT 网络模式）");
                return c;
            }
            catch (Exception ex)
            {
                c.Dispose();
                first ??= new IOException($"连 {host}:{port} 失败：{ex.Message}");
                if (host != "127.0.0.1") _distroIp.TryRemove(_distro, out _);   // IP 会随重启变，别留着
            }
        }
        throw first ?? new IOException("erf-agent 连接失败");
    }

    private IEnumerable<string> Targets()
    {
        yield return "127.0.0.1";
        var ip = DistroIp();
        if (!string.IsNullOrEmpty(ip)) yield return ip!;
    }

    /// <summary>发行版在 WSL 网卡上的地址（NAT 模式下 Windows 唯一够得到的入口）。
    /// 只在 loopback 已经失败时才查（一次 wsl.exe ≈ 90ms 进程税，别白交）。</summary>
    private string? DistroIp() => _distroIp.GetOrAdd(_distro, static d =>
    {
        try
        {
            var psi = new ProcessStartInfo("wsl.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            psi.ArgumentList.Add("-d"); psi.ArgumentList.Add(d);
            psi.ArgumentList.Add("-e"); psi.ArgumentList.Add("hostname"); psi.ArgumentList.Add("-I");
            using var p = Process.Start(psi);
            if (p is null || !p.WaitForExit(4000)) return null;
            // wsl.exe 的编码两代不一致（管理类 UTF-16LE、执行类 UTF-8）—— 不猜，直接去掉 NUL
            // 两种都能还原（见 AGENTS.md §6 与 4546667/445e9f1）。
            var raw = p.StandardOutput.ReadToEnd().Replace("\0", "");
            foreach (var s in raw.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                if (!s.StartsWith("127.") && s.Length > 0) return s.Trim();
        }
        catch { }
        return null;
    });

    private static void WriteLine(NetworkStream s, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text + "\n");
        s.Write(bytes, 0, bytes.Length);
    }

    /// <summary>行读取器：64KB 缓冲批量收网络数据再按行切。10 万条 LIST ≈ 15MB，
    /// 逐字节 ReadByte 是上千万次 syscall，会把一过式 LIST 拖慢两个数量级 —— 必须走缓冲。</summary>
    private sealed class LineReader
    {
        private readonly NetworkStream _s;
        private readonly byte[] _buf = new byte[1 << 16];
        private int _len, _pos;

        public LineReader(NetworkStream s) { _s = s; }

        /// <summary>读一行（\n 终止、去 \r）。超时/对端关闭/行超长抛 IOException。</summary>
        public string ReadLine(TimeSpan timeout)
        {
            _s.ReadTimeout = (int)timeout.TotalMilliseconds;
            var acc = new MemoryStream(256);
            for (;;)
            {
                if (_pos >= _len)
                {
                    _len = _s.Read(_buf, 0, _buf.Length);
                    _pos = 0;
                    if (_len == 0) throw new IOException("erf-agent: 连接被关闭");
                }
                int nl = Array.IndexOf(_buf, (byte)'\n', _pos, _len - _pos);
                int take = (nl < 0 ? _len : nl) - _pos;
                if (take > 0) acc.Write(_buf, _pos, take);
                if (nl >= 0)
                {
                    _pos = nl + 1;
                    var bytes = acc.ToArray();
                    int end = bytes.Length;
                    if (end > 0 && bytes[end - 1] == (byte)'\r') end--;
                    return Encoding.UTF8.GetString(bytes, 0, end);
                }
                if (acc.Length > (1 << 20)) throw new IOException("erf-agent: 行超长");
            }
        }
    }

    /// <summary>一次完整调用：connect → VERSION → AUTH → op+path → 收集到终止行。
    /// FAIL: 前缀转 IOException（调用方据此降级 C1）。</summary>
    private List<string> Call(string op, string path, string terminator, CancellationToken ct)
    {
        string? token = LoadToken();
        if (string.IsNullOrEmpty(token))
            throw new IOException($"erf-agent: 令牌缺失（{TokenPath(_distro)}），请先运行 install-agent.ps1");
        ct.ThrowIfCancellationRequested();

        using var c = Connect(TimeSpan.FromSeconds(2), _port);
        var s = c.GetStream();
        var lr = new LineReader(s);
        WriteLine(s, "VERSION");
        var ver = lr.ReadLine(TimeSpan.FromSeconds(2));
        if (ver is null || !ver.StartsWith($"ERF-AGENT\t{ProtocolVersion}\t", StringComparison.Ordinal))
            throw new IOException($"erf-agent: 协议不匹配（{ver ?? "无响应"}）");

        WriteLine(s, "AUTH\t" + token);
        var auth = lr.ReadLine(TimeSpan.FromSeconds(2));
        if (auth != "OK")
            throw new IOException("erf-agent: 令牌校验失败，重装 install-agent.ps1");

        WriteLine(s, op);
        WriteLine(s, path);

        var lines = new List<string>(64);
        var lineTimeout = op == "DU" ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(60);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var line = lr.ReadLine(lineTimeout);
            if (line is null) throw new IOException("erf-agent: 连接被关闭");
            if (line.StartsWith("FAIL:", StringComparison.Ordinal))
                throw new IOException("erf-agent: " + line);
            if (line == terminator) return lines;
            lines.Add(line);
        }
    }
}
