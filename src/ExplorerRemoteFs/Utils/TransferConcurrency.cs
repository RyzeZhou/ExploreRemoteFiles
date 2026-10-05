using System.Globalization;
using Microsoft.Win32;

namespace ExplorerRemoteFs.Utils;

/// <summary>
/// 传输并发相关的可调参数（读取侧）。设置项由 GUI 写入
/// <c>HKCU\Software\ExplorerRemoteFs</c>，与其它设置同源同键。
///
/// 为什么单独一个类：<see cref="SiteGate"/> 在<strong>两个进程</strong>里都要用
/// ——常驻服务（RemoteFsClient 的 RemoteBridgeService）与短命 CLI（get/put/paste）。
/// 两边都要能读到同一份并发预算，所以读配置不能放在任何一侧的私有路径里。
/// </summary>
public static class TransferConcurrency
{
    private const string RegKey = @"Software\ExplorerRemoteFs";

    /// <summary>每站点同时进行的<strong>任务</strong>数（一个任务 = 一个文件或一整棵目录树）。
    /// 默认 3：单连接跑不满带宽，而 SSH 服务器普遍限制会话数，3 是吞吐与服务端限制的折中。
    /// 范围 1–16，越界回默认。</summary>
    public const int DefaultMaxPerSite = 3;

    /// <summary>一个批量操作内同时传输的<strong>文件</strong>数。
    /// 默认 4：单流跑不满宽带（Nagle/延迟限制），多文件并发是提升批量吞吐的主要手段；
    /// 但太高会让服务端每个文件各占一个会话，反而触发 SSH 的 MaxSessions 上限。
    /// 范围 1–32，越界回默认。仅对批量操作（整棵目录树）生效，
    /// 单文件传输永远只占 1 个任务槽位。</summary>
    public const int DefaultMaxFilesPerBatch = 4;

    private static int _cache = -1;
    private static int _cacheTime = 0;
    private static readonly object Gate = new();

    private static int ReadDword(string name, int fallback, int min, int max)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegKey);
            if (key?.GetValue(name) is not null
                && int.TryParse(Convert.ToString(key.GetValue(name), CultureInfo.InvariantCulture),
                                NumberStyles.Integer, CultureInfo.InvariantCulture, out int v)
                && v >= min && v <= max)
                return v;
        }
        catch { }
        return fallback;
    }

    /// <summary>每站点任务并发上限。<b>进程内缓存 30 秒</b>——设置刚改完不必立刻
    /// 生效（正在跑的传输不会中途换预算），但也不至于让每次翻目录都读一次注册表。</summary>
    public static int MaxPerSite
    {
        get
        {
            lock (Gate)
            {
                int now = Environment.TickCount;
                if (_cache < 0 || now - _cacheTime > 30_000)
                {
                    _cache = ReadDword("MaxTransfersPerSite", DefaultMaxPerSite, 1, 16);
                    _cacheTime = now;
                }
                return _cache;
            }
        }
    }

    /// <summary>批量操作内的文件级并发（1 = 串行，历史行为）。范围 1–32。</summary>
    public static int MaxFilesPerBatch
        => ReadDword("MaxFilesPerBatch", DefaultMaxFilesPerBatch, 1, 32);

    /// <summary>强制下一读刷新缓存（GUI 保存设置后调用，让新值尽快生效）。</summary>
    public static void InvalidateCache()
    {
        lock (Gate) { _cache = -1; }
    }
}
