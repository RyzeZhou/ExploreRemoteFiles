using ExplorerRemoteFs.Providers;

namespace ExplorerRemoteFs.Utils;

/// <summary>
/// 常驻桥接与一次性 CLI 共用的 13 列 ITEM 行（native Shell 扩展用它建列表缓存和 PIDL）。
/// 格式只在这里定义一次：LIST 与 STAT 必须逐列一致，DLL 侧只有 FtpParseBridgeItems 一个解析方。
/// 第 13 列 = 服务器时区偏移（分钟），-1 = 未探测；老解析方只读前 12 列，多这一列不影响它们。
/// </summary>
public static class BridgeFormat
{
    public const string EndMarker = "BRIDGE-END";

    public static string ItemLine(RemoteEntry entry, string parentPath)
    {
        var mode = string.IsNullOrEmpty(entry.ModeDisplay)
            ? (entry.IsDirectory ? "drwxr-xr-x" : "-rw-r--r--") : entry.ModeDisplay;
        var mtime = entry.LastWriteTime.HasValue
            ? new DateTimeOffset(entry.LastWriteTime.Value.ToUniversalTime()).ToUnixTimeSeconds().ToString()
            : "0";
        return "ITEM\t" + mode + '\t' + mtime + '\t' + entry.Size + '\t'
            + entry.OwnerDisplay + '\t' + entry.GroupDisplay + '\t'
            + (entry.IsDirectory ? 1 : 0) + '\t' + (entry.IsSymlink ? 1 : 0) + '\t'
            + parentPath + '\t' + entry.Name + '\t' + entry.Uid + '\t' + entry.Gid + '\t'
            + (entry.ServerUtcOffsetMinutes?.ToString() ?? "-1") + "\r\n";
    }
}
