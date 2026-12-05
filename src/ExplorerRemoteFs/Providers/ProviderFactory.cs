using System.Collections.Concurrent;
using ExplorerRemoteFs.Config;

namespace ExplorerRemoteFs.Providers;

/// <summary>
/// Provider 工厂 + 连接池：同一连接名复用 session（探索计划 §10：persistent session / connection reuse）。
/// 空闲超过 10 分钟的连接自动重建；连接失败时从池中清除。
/// </summary>
public static class ProviderFactory
{
    private sealed class PoolEntry
    {
        public required IRemoteFileSystem Fs { get; init; }
        public DateTime LastUsed { get; set; } = DateTime.UtcNow;
    }

    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(10);

    private static readonly ConcurrentDictionary<string, PoolEntry> Pool = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>获取（或创建并连接）一个 Provider。</summary>
    public static IRemoteFileSystem Get(ConnectionConfig config)
    {
        var key = config.Name;

        if (Pool.TryGetValue(key, out var entry))
        {
            if (DateTime.UtcNow - entry.LastUsed <= IdleTimeout)
            {
                entry.LastUsed = DateTime.UtcNow;
                try
                {
                    entry.Fs.EnsureConnected();
                    return entry.Fs;
                }
                catch (Exception ex)
                {
                    Utils.ShellLog.Write($"Pool reconnect failed for '{key}': {ex.Message}");
                    Invalidate(key);
                }
            }
            else
            {
                Invalidate(key);
            }
        }

        // 创建并连接；失败立即抛出（调用方转为错误项展示，不让 Explorer 卡死）。
        var fs = Create(config);
        fs.EnsureConnected();
        Pool[key] = new PoolEntry { Fs = fs };
        return fs;
    }

    public static IRemoteFileSystem Create(ConnectionConfig config)
    {
        // wsl：本机 WSL 混合站点（C1）—— Host 字段填发行版名，见 WslFileSystem 的说明
        if (config.Type.Equals("wsl", StringComparison.OrdinalIgnoreCase))
            return new WslFileSystem(config);
        // erf：ERF-Proto 混合站点——浏览走 SFTP，上传走协议（agent 经 SSH 部署）
        if (config.Type.Equals("erf", StringComparison.OrdinalIgnoreCase))
            return new ErfFileSystem(config);
        return config.Type.StartsWith("sftp", StringComparison.OrdinalIgnoreCase)
            ? new SftpFileSystem(config)
            : new FtpFileSystem(config);
    }

    /// <summary>为**传输**创建独立的 provider 实例（2026-12-05 用户拍板：传输不要被浏览影响）。
    ///
    /// 与 <see cref="Create"/> 的区别只在**超时预算**：FTP 走传输档（大目录 LIST 用
    /// FtpTransferTimeoutSeconds，默认 120s；浏览仍 15s）。错误语义的严格/宽容不靠这个入口，
    /// 由调用路径决定（传输用 ListStrict，浏览用 List）——这里只是把"连接跑多快算超时"分开。
    /// </summary>
    public static IRemoteFileSystem CreateForTransfer(ConnectionConfig config)
    {
        if (config.Type.Equals("wsl", StringComparison.OrdinalIgnoreCase))
            return new WslFileSystem(config);
        if (config.Type.Equals("erf", StringComparison.OrdinalIgnoreCase))
            return new ErfFileSystem(config);
        return config.Type.StartsWith("sftp", StringComparison.OrdinalIgnoreCase)
            ? new SftpFileSystem(config)
            : new FtpFileSystem(config, transferProfile: true);
    }

    /// <summary>移除并释放池中连接（连接失败 / 用户修改配置后调用）。</summary>
    public static void Invalidate(string name)
    {
        if (Pool.TryRemove(name, out var entry))
        {
            try { entry.Fs.Dispose(); } catch { /* ignore */ }
        }
    }
}
