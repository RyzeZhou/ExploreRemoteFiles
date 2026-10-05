using System.Threading;

namespace ExplorerRemoteFs.Utils;

/// <summary>
/// 站点级并发上限：同一站点的传输任务（单文件下载/上传、整棵目录树、复制直传流）
/// 最多同时进行 <see cref="MaxPerSite"/> 个，其余在本进程内排队等待。
///
/// 为什么是**命名**信号量：传输有两条互不相干的入口 —— 常驻服务（RemoteFsClient 里的
/// RemoteBridgeService）与短命 CLI 进程（get/put/paste）。要共享同一份预算，
/// 内核命名对象是最便宜的做法；进程崩了句柄自动回收，槽位随之归还。
/// 命名空间用 <c>Local\</c>（按登录会话隔离）：所有相关进程都在用户会话里，
/// 不同登录用户互不占额度，也避开 Global\ 的跨会话干扰。
/// </summary>
public static class SiteGate
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Semaphore> Slots = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>每站点上限。默认 3（口径见 <see cref="TransferConcurrency.MaxPerSite"/>）。
    /// 读取顺序：<b>环境变量 ERF_SITE_CONCURRENCY &gt; 注册表设置 &gt; 默认 3</b>。
    /// 环境变量优先是留给运维/排障的后门（改注册表要开设置窗口；env 改完重开进程即生效），
    /// 正常用户走 GUI 设置页。越界（不在 1–16）一律回默认。
    ///
    /// 注意这是 <b>static readonly</b>：进程内只读一次（信号量按它 new 命名对象，
    /// 热改会与已创建的槽位不一致）。要换值得重开常驻服务/CLI —— 这是刻意的，
    /// 改并发数不该让正在跑的传输半途换预算。</summary>
    public static int MaxPerSite { get; } = ReadMax();

    private static int ReadMax()
    {
        try
        {
            if (int.TryParse(Environment.GetEnvironmentVariable("ERF_SITE_CONCURRENCY"), out int n)
                && n is >= 1 and <= 16)
                return n;
        }
        catch { }
        return TransferConcurrency.MaxPerSite;
    }

    /// <summary>拿一个站点槽位；没有空闲就阻塞等待（后台传输排队是正常语义）。
    /// 返回的 <see cref="IDisposable"/> 在 Dispose 时归还槽位。
    /// <paramref name="token"/> 取消时抛 OperationCanceledException —— 等待中的任务
    /// 因此可以被"取消"真正打断（否则排队任务会无视取消一直挂着）。</summary>
    public static IDisposable Acquire(string site, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Semaphore s;
        lock (Gate)
        {
            if (!Slots.TryGetValue(site, out s!))
            {
                s = new Semaphore(MaxPerSite, MaxPerSite, Key(site), out bool createdNew);
                Slots[site] = s;
            }
        }
        // WaitOne(-1) 不可取消，用短轮询换可取消性：空闲时 200ms 一次的系统调用可忽略。
        while (!s.WaitOne(200))
        {
            token.ThrowIfCancellationRequested();
        }
        return new Releaser(s);
    }

    private static string Key(string site)
    {
        var sb = new System.Text.StringBuilder("Local\\ExplorerRemoteFs.SiteGate.", site.Length + 32);
        foreach (char c in site)
            sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        return sb.ToString();
    }

    private sealed class Releaser(Semaphore s) : IDisposable
    {
        private Semaphore? _s = s;

        public void Dispose()
        {
            // Release 在计数已满时抛 SemaphoreFullException —— 只可能来自重复 Dispose，
            // 吞掉即可；槽位本身归内核管，进程退出时一并回收。
            Interlocked.Exchange(ref _s, null)?.Release();
        }
    }
}
