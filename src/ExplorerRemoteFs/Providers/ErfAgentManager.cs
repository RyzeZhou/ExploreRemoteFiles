// ERF-Proto agent 生命周期管理（D2 方案 A）：经 SSH 部署 musl 静态 agent 到家目录、
// 后台启动（仅 loopback 随机端口）、用 SSH 本地端口转发把 agent 端口引到本机，
// 协议客户端走转发口 HELLO。外部零暴露。浏览仍由 SftpFileSystem 负责（混合 Provider）。
using System.Reflection;
using System.Security.Cryptography;
using ExplorerRemoteFs.Config;
using Renci.SshNet;
using ErfProto;

namespace ExplorerRemoteFs.Providers;

public sealed class ErfAgentManager : IDisposable
{
    private const string RemoteDir = ".erf-proto";
    private const string ResourceName = "ExplorerRemoteFs.agent.erf-xfer-agent";

    private readonly ConnectionConfig _config;
    private SshClient? _ssh;
    private ForwardedPortLocal? _forward;
    private ErfProtoClient? _client;
    private string _home = "";

    public ErfAgentManager(ConnectionConfig config) => _config = config;

    public ErfProtoClient EnsureClient()
    {
        if (_client is not null) return _client;

        // 冷启动互斥（按站点，跨进程）：串行化「复用判定 + 部署 + 起 agent + 连接」整段临界区。
        // 无锁时并发的 fresh manager（GUI 每任务 ProviderFactory.Create 各一个、CLI 各进程一个）
        // 会同时 pkill + 往同一远端 bin 路径 UploadFile + 起 agent 抢同一账本锁 → SFTP 上传碰撞 /
        // 互杀 / 账本锁竞争，首批任务直接失败（2026-11-18 复现：删 pidfile 后 4 并发 gettreei，
        // 3 个崩在 DeployBinary.UploadFile 的 SftpException）。命名 Mutex 与 SiteGate 同一套内核
        // 对象思路：首个部署，其余等锁后 TryReuseAgent 复用活着的 agent。传输本身不在锁内，仍并发。
        using var mutex = new Mutex(false, @"Local\ExplorerRemoteFs.ErfAgentDeploy." + Tag());
        bool owned = false;
        try
        {
            try { owned = mutex.WaitOne(TimeSpan.FromMinutes(2)); }
            catch (AbandonedMutexException) { owned = true; }   // 上一持有者崩溃：拿到所有权继续，reuse 会判死重部署
            if (!owned) throw new IOException("等待 agent 部署锁超时（2 分钟）");

            if (_client is not null) return _client;   // 双检：等锁期间本实例已被别的线程建好

            _ssh = new SshClient(Auth());
            _ssh.ConnectionInfo.Timeout = TimeSpan.FromSeconds(15);
            _ssh.Connect();
            _home = Run("echo $HOME").Trim();
            if (_home.Length == 0) throw new IOException("无法取得远端 HOME");

            // 同版本 agent 活着就直接复用：无条件 pkill 会把别的进程正在跑的传输拦腰杀掉
            // （2026-11-17 实测：并发两个整树下载，后连接者把先连接者的 agent 杀掉 → 帧截断）。
            string? reused = TryReuseAgent();
            if (reused is not null)
            {
                Utils.ShellLog.Write($"[ERFPROTO] agent reused site={_config.Name} session={_client!.SessionId} caps={_client.Ack!.Caps} max_inflight={_client.Limits.MaxInflightBytes}");
                return _client;
            }

            // 复用不成（没在跑 / 版本不同 / 端口失联）才停旧部署新。
            Run("pkill -x erf-xfer-agent 2>/dev/null");
            Thread.Sleep(500);
            DeployBinary();
            int agentPort = StartAgent();

            _forward = new ForwardedPortLocal("127.0.0.1", 0u, "127.0.0.1", (uint)agentPort);
            _ssh.AddForwardedPort(_forward);
            _forward.Start();

            _client = ErfProtoClient.ConnectAsync("127.0.0.1", (int)_forward.BoundPort, "erf-shell/0.1")
                .GetAwaiter().GetResult();
            Utils.ShellLog.Write($"[ERFPROTO] agent ready site={_config.Name} port={agentPort} forward={_forward.BoundPort} session={_client.SessionId} caps={_client.Ack!.Caps} max_inflight={_client.Limits.MaxInflightBytes}");
            return _client;
        }
        finally
        {
            if (owned) try { mutex.ReleaseMutex(); } catch { }
        }
    }

    /// <summary>传输中断（agent 被 kill -9 / 网络断）后重建连接，并把新会话挂回旧账本继续续传。
    /// 返回挂回后的 client 与账本实况；调用方据 actions 里的 temp_len/received 决定从哪个块续发。
    /// 旧会话的临时文件锚点含旧 session8，必须 RECONNECT 沿用旧 session_id 才能命中原临时文件。</summary>
    public (ErfProtoClient Client, ResultPayload Ledger) ReconnectAfterInterrupt(string oldSessionId)
    {
        // 旧连接已断：先清掉缓存的 client 与转发口，让 EnsureClient 走完整复用/重部署链重建。
        // 不杀 agent 进程——账本与临时文件在远端磁盘上，重部署反而会丢锚点。
        try { _client?.Dispose(); } catch { }
        _client = null;
        try { if (_forward is not null) { _forward.Stop(); _ssh?.RemoveForwardedPort(_forward); } } catch { }
        _forward = null;

        var client = EnsureClient();
        // agent 刚重启会分配新 session_id；发 RECONNECT 把账本会话挂回旧的。
        // entries 传空：agent 的 do_reconnect 回整个会话账本，不按 entries 过滤（草案 §6.3）。
        var ledger = client.ReconnectAsync(oldSessionId, Array.Empty<ReconnectEntry>())
            .GetAwaiter().GetResult();
        if (!ledger.IsOk)
            throw new IOException($"ERF 重连挂回旧账本失败: [0x{ledger.Code:X4}] {ledger.Message}");
        Utils.ShellLog.Write($"[ERFPROTO] reconnect session {oldSessionId} -> {client.SessionId} actions={ledger.Actions?.Length ?? 0} orphans={ledger.OrphanTemps?.Length ?? 0}");
        return (client, ledger);
    }

    /// <summary>远端已有同版本 agent 在跑则经 pidfile/portfile 复用，返回 null 表示需要重新部署。</summary>
    private string? TryReuseAgent()
    {
        string tag = Tag();
        string dir = $"{_home}/{RemoteDir}";
        string pid = Run($"cat {dir}/agent-{tag}.pid 2>/dev/null").Trim();
        if (pid.Length == 0) { Utils.ShellLog.Write("[ERFPROTO] reuse skip: no pidfile"); return null; }
        if (Run($"kill -0 {pid} 2>/dev/null && echo ALIVE").Trim() != "ALIVE") { Utils.ShellLog.Write($"[ERFPROTO] reuse skip: pid {pid} not alive"); return null; }
        // 版本闸门：部署的二进制与内嵌资源不一致（升级/降级）时不复用，走重新部署
        string remoteHash = Run($"sha256sum {dir}/bin/erf-xfer-agent 2>/dev/null").Trim();
        if (!remoteHash.StartsWith(EmbeddedAgentHash(), StringComparison.OrdinalIgnoreCase)) { Utils.ShellLog.Write($"[ERFPROTO] reuse skip: hash mismatch remote={remoteHash[..Math.Min(16, remoteHash.Length)]} embedded={EmbeddedAgentHash()[..16]}"); return null; }
        string portText = Run($"cat {dir}/agent-{tag}.port 2>/dev/null").Trim();
        if (!int.TryParse(portText, out int port) || port <= 0 || port > 65535) { Utils.ShellLog.Write($"[ERFPROTO] reuse skip: bad port '{portText}'"); return null; }
        try
        {
            var fwd = new ForwardedPortLocal("127.0.0.1", 0u, "127.0.0.1", (uint)port);
            _ssh!.AddForwardedPort(fwd);
            fwd.Start();
            var client = ErfProtoClient.ConnectAsync("127.0.0.1", (int)fwd.BoundPort, "erf-shell/0.1")
                .GetAwaiter().GetResult();
            _forward = fwd;
            _client = client;
            return portText;
        }
        catch (Exception ex)
        {
            Utils.ShellLog.Write($"[ERFPROTO] reuse skip: connect port {port} failed: {ex.Message}");
            try { _forward?.Stop(); if (_forward is not null) _ssh?.RemoveForwardedPort(_forward); } catch { }
            _forward = null;
            _client = null;
            return null;
        }
    }

    private string? _embeddedHash;
    private string EmbeddedAgentHash()
    {
        if (_embeddedHash is not null) return _embeddedHash;
        using var res = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new IOException("嵌入的 agent 二进制缺失（" + ResourceName + "）");
        using var sha = SHA256.Create();
        _embeddedHash = Convert.ToHexString(sha.ComputeHash(res)).ToLowerInvariant();
        return _embeddedHash;
    }

    private ConnectionInfo Auth()
    {
        if (!string.IsNullOrEmpty(_config.PrivateKeyPath))
            return new ConnectionInfo(_config.Host, _config.EffectivePort, _config.Username,
                new PrivateKeyAuthenticationMethod(_config.Username, new PrivateKeyFile(_config.PrivateKeyPath)));
        string pw = _config.Password ?? "";
        if (pw.Length == 0 && CredentialManager.TryRead(_config.Name, out _, out var secret)) pw = secret;
        return new ConnectionInfo(_config.Host, _config.EffectivePort, _config.Username,
            new PasswordAuthenticationMethod(_config.Username, pw));
    }

    private string Run(string cmd)
    {
        using var c = _ssh!.RunCommand(cmd);
        c.Execute();
        if (c.ExitStatus != 0 && c.Error.Length > 0)
            Utils.ShellLog.Write($"[ERFPROTO] cmd exit={c.ExitStatus}: {c.Error.Trim()}");
        return c.Result;
    }

    private string Tag()
    {
        var sb = new System.Text.StringBuilder();
        foreach (char ch in _config.Name) sb.Append(char.IsLetterOrDigit(ch) ? ch : '_');
        return sb.ToString();
    }

    private void DeployBinary()
    {
        Run($"mkdir -p {_home}/{RemoteDir}/bin");
        string remoteBin = $"{_home}/{RemoteDir}/bin/erf-xfer-agent";
        var asm = Assembly.GetExecutingAssembly();
        using var res = asm.GetManifestResourceStream(ResourceName)
            ?? throw new IOException("嵌入的 agent 二进制缺失（" + ResourceName + "）");
        string tmp = Path.Combine(Path.GetTempPath(), "erf-xfer-agent-" + Guid.NewGuid().ToString("N"));
        using (var fs = File.Create(tmp)) res.CopyTo(fs);
        try
        {
            using var sftp = new SftpClient(Auth());
            sftp.ConnectionInfo.Timeout = TimeSpan.FromSeconds(15);
            sftp.Connect();
            using var up = File.OpenRead(tmp);
            sftp.UploadFile(up, remoteBin, true);
        }
        finally { try { File.Delete(tmp); } catch { } }
        Run($"chmod +x {remoteBin}");
    }

    private int StartAgent()
    {
        string bin = $"{_home}/{RemoteDir}/bin/erf-xfer-agent";
        string tag = Tag();
        string ledger = $"{_home}/{RemoteDir}/ledger-{tag}.redb";   // 按站点独立账本
        string log = $"{_home}/{RemoteDir}/agent-{tag}.log";
        string pidfile = $"{_home}/{RemoteDir}/agent-{tag}.pid";
        // 旧 agent 已在 EnsureClient 部署前清掉。rm 日志独立一步；nohup 用追加（>>）：
        // SSH.NET RunCommand 对后台命令可能执行两次，追加可保住成功者的 LISTENING（不被失败者覆盖）。
        // pidfile/portfile 由 agent 拿到账本锁后自己写（双跑时短命进程不会污染），shell 不写 pid。
        Run($"rm -f {log}");
        Run($"nohup sh -c 'exec {bin} --root / --ledger {ledger} --listen 127.0.0.1:0 --pidfile {pidfile} --portfile {_home}/{RemoteDir}/agent-{tag}.port' >>{log} 2>&1 </dev/null &");
        Thread.Sleep(1200);
        string logOut = Run($"cat {log}");
        foreach (var line in logOut.Split('\n'))
        {
            var t = line.Trim();
            if (t.StartsWith("LISTENING"))
            {
                var parts = t.Split(' ');
                if (parts.Length >= 3 && int.TryParse(parts[2], out int port)) return port;
            }
        }
        throw new IOException($"agent 未报 LISTENING 端口：{logOut.Trim()}");
    }

    public void Dispose()
    {
        try { _client?.GoodbyeAsync().GetAwaiter().GetResult(); } catch { }
        _client?.Dispose();
        _client = null;
        try { if (_forward is not null) { _forward.Stop(); _ssh?.RemoveForwardedPort(_forward); } } catch { }
        _forward = null;
        // agent 持久复用（loopback 零暴露，账本留作续传）：不杀进程，下次连接经 pidfile 复用。
        _ssh?.Dispose();
        _ssh = null;
    }
}