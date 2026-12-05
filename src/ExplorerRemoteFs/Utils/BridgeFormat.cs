using ExplorerRemoteFs.Providers;

namespace ExplorerRemoteFs.Utils;

/// <summary>
/// 常驻桥接与一次性 CLI 共用的 ITEM 行（native Shell 扩展用它建列表缓存和 PIDL）。
/// 格式只在这里定义一次：LIST 与 STAT 必须逐列一致，DLL 侧只有 FtpParseBridgeItems 一个解析方。
/// 第 13 列 = 服务器时区偏移（分钟），-1 = 未探测；老解析方只读前 12 列，多这一列不影响它们。
/// 第 14 列 = 符号链接"目标类型未判定"（1 = 跟随 stat 超预算，先按文件出屏，后台/双击再解析）。
/// 只追加、不改既有列序：旧 DLL 读前 12 列照常工作，新 DLL 按列数判断有没有这一列。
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
            + (entry.ServerUtcOffsetMinutes?.ToString() ?? "-1") + '\t'
            + (entry.SymlinkUnresolved ? 1 : 0) + "\r\n";
    }
}
