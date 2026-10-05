using System.Threading;

namespace ExplorerRemoteFs.Utils;

/// <summary>
/// 批量传输的<b>文件级</b>并发执行器（与 <see cref="SiteGate"/> 的站点级并发正交）。
///
/// 为什么需要两个维度：
///   · 站点级（SiteGate）限制"同时几棵目录树 / 几个单文件"—— 保护服务端会话数；
///   · 文件级（本类）限制"一棵树里同时传几份文件"—— 提升吞吐。
/// 只做前者时，批量传输是纯串行 foreach，单连接跑不满带宽（延迟/Nagle 限制）。
///
/// 三条必须守住的语义（调用方原本的串行语义，逐条对齐）：
///   ① **单文件失败不中断整批** —— 权限、瞬时网络、本地磁盘都可能只影响一个文件；
///      半成品必须由调用方清理（否则下次续传会把它当成已有数据）。
///   ② **取消要能真正打断** —— 排队等槽位的任务也响应取消（用短轮询换可取消性，
///      与 SiteGate 同一手法；Wait(-1) 不可取消）。
///   ③ **计数要线程安全** —— 完成/失败计数用 Interlocked，进度更新收敛到调用方。
///
/// 并发度由 <see cref="TransferConcurrency.MaxFilesPerBatch"/> 决定；1 = 串行
/// （走普通 foreach，无线程池开销，历史行为）。
/// </summary>
public static class BatchFileRunner
{
    /// <summary>逐个跑 <paramref name="items"/>，最多 <paramref name="maxParallel"/> 个并发。
    /// <paramref name="body"/> 返回 true = 成功，false = 该文件失败（不中断整批）。
    /// <paramref name="onProgress"/> 在每个文件**开始**时回调（用于刷新"已完成/总数"，
    /// 刻意不做逐字节累计 —— 这里的进度是文件计数，字节级进度由各传输自己上报）。</summary>
    public static int Run<T>(IReadOnlyList<T> items, int maxParallel, Func<T, bool> body,
                             Action<int>? onProgress = null,
                             CancellationToken token = default)
    {
        if (items.Count == 0) return 0;
        token.ThrowIfCancellationRequested();

        int par = Math.Max(1, Math.Min(maxParallel, items.Count));
        int succeeded = 0;

        if (par == 1)
        {
            // 串行：不进线程池，也不建 SemaphoreSlim（1 = 保持历史行为与零开销）。
            foreach (var it in items)
            {
                token.ThrowIfCancellationRequested();
                onProgress?.Invoke(succeeded);
                if (body(it)) succeeded++;
            }
            onProgress?.Invoke(succeeded);
            return succeeded;
        }

        // 每个 worker 一个槽位：maxParallel 个 worker 抢 SemaphoreSlim，
        // 抢到的处理自己那一份（静态分区，不做动态窃取 —— 文件传输耗时差异极大，
        // 动态窃取的收益远小于它带来的"同一个文件被两个线程碰"的复杂度）。
        int next = -1;
        var slots = new SemaphoreSlim(par, par);
        void Worker()
        {
            try
            {
                while (true)
                {
                    // Wait(0) 不可取消 → 用短轮询（与 SiteGate.Acquire 同一手法）。
                    // 取消优先于取下一个任务：已排队的文件不该在取消后还启动。
                    token.ThrowIfCancellationRequested();
                    while (!slots.Wait(100)) token.ThrowIfCancellationRequested();

                    int i = Interlocked.Increment(ref next);
                    if (i >= items.Count) { slots.Release(); return; }
                    try
                    {
                        if (body(items[i])) Interlocked.Increment(ref succeeded);
                    }
                    finally
                    {
                        onProgress?.Invoke(Volatile.Read(ref succeeded));
                        slots.Release();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 取消：释放槽位（外层 finally 还要用），把异常原样抛给调用方。
                slots.Release();
                throw;
            }
        }

        var workers = new Thread[par];
        var errors = new List<Exception>();
        for (int i = 0; i < par; i++)
        {
            workers[i] = new Thread(() =>
            {
                try { Worker(); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { lock (errors) errors.Add(ex); }
            })
            { IsBackground = true, Name = "ERF batch file" + i };
            workers[i].Start();
        }
        foreach (var t in workers) t.Join();

        // 取消以抛异常表达（与串行版 Token.ThrowIfCancellationRequested 一致），
        // 调用方靠它区分"用户取消"与"部分失败"。
        token.ThrowIfCancellationRequested();
        if (errors.Count > 0) throw new AggregateException(errors);
        return succeeded;
    }
}
