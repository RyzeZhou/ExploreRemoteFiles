using System.IO;
using System.IO.Compression;
using System.Text;

namespace RemoteFsClient.Services;

/// <summary>
/// 诊断包：把分散在 %TEMP% / %APPDATA% 的日志聚合导出成一个 zip，用户报问题时一键提供。
///
/// 收集范围（均为本机可读的客户端/扩展日志）：
///   %TEMP%\\rfs-tasks.log          传输帧日志（机器向）
///   %TEMP%\\rfs-diagnostics.log    高可读性失败记录（DiagnosticLog）
///   %TEMP%\\rfs-shell-watch.log    Explorer 监控
///   %TEMP%\\erf-make-icon.log      图标生成
///   %TEMP%\\erf-namesync.log       名称同步
///   %APPDATA%\\ExplorerRemoteFs\\debug.log   Shell 扩展日志
/// 不收集：agent 日志（在远端 WSL 内，需单独从站点侧取）、凭据、站点密码。
/// </summary>
public static class DiagnosticExport
{
    /// <summary>一条日志源：显示名 + 绝对路径 + 是否存在。</summary>
    public sealed record Source(string Name, string Path, bool Exists, long Bytes, DateTime Modified)
    {
        public string SizeText => Bytes < 1024 ? $"{Bytes} B"
            : Bytes < 1024 * 1024 ? $"{Bytes / 1024.0:F1} KB"
            : $"{Bytes / (1024.0 * 1024):F1} MB";
    }

    /// <summary>当前的日志源清单（诊断页列表 + 导出共用）。</summary>
    public static IReadOnlyList<Source> CollectSources()
    {
        string temp = Path.GetTempPath();
        string appdata = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var paths = new (string Name, string Path)[]
        {
            ("传输日志 rfs-tasks.log", Path.Combine(temp, "rfs-tasks.log")),
            ("失败诊断 rfs-diagnostics.log", Path.Combine(temp, "rfs-diagnostics.log")),
            ("Explorer 监控 rfs-shell-watch.log", Path.Combine(temp, "rfs-shell-watch.log")),
            ("图标 erf-make-icon.log", Path.Combine(temp, "erf-make-icon.log")),
            ("名称同步 erf-namesync.log", Path.Combine(temp, "erf-namesync.log")),
            ("Shell 扩展 debug.log", Path.Combine(appdata, "ExplorerRemoteFs", "debug.log")),
        };
        var list = new List<Source>(paths.Length);
        foreach (var (name, path) in paths)
        {
            try
            {
                var fi = new FileInfo(path);
                list.Add(new Source(name, path, fi.Exists, fi.Exists ? fi.Length : 0,
                    fi.Exists ? fi.LastWriteTime : DateTime.MinValue));
            }
            catch { list.Add(new Source(name, path, false, 0, DateTime.MinValue)); }
        }
        return list;
    }

    /// <summary>导出 zip 到指定路径。返回实际写入的文件数（用于 UI 反馈）。</summary>
    public static int Export(string zipPath, out string? error)
    {
        error = null;
        try
        {
            string? dir = Path.GetDirectoryName(zipPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            int count = 0;
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                foreach (var src in CollectSources())
                {
                    if (!src.Exists) continue;
                    try
                    {
                        // 同名文件（不同目录）用显示名做条目名，保证 zip 内唯一。
                        // 显示名本身已带扩展名（如 "rfs-tasks.log"），不再重复拼扩展名。
                        string entry = Sanitize(src.Name);
                        zip.CreateEntryFromFile(src.Path, entry, CompressionLevel.Optimal);
                        count++;
                    }
                    catch { }   // 单个日志被占用/删除不阻断整包
                }
                // 清单：版本、时间、每个源的绝对路径/大小/修改时间、未收集说明。
                var manifest = BuildManifest();
                var e = zip.CreateEntry("README.txt", CompressionLevel.Optimal);
                using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
                w.Write(manifest);
            }
            return count;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return 0;
        }
    }

    private static string BuildManifest()
    {
        var sb = new StringBuilder();
        sb.AppendLine("易远传 诊断包");
        sb.AppendLine($"导出时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        var v = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        sb.AppendLine($"客户端版本: {(v is null ? "?" : $"{v.Major}.{v.Minor}.{v.Build}")}");
        sb.AppendLine();
        sb.AppendLine("包含文件:");
        foreach (var s in CollectSources())
            sb.AppendLine($"  {(s.Exists ? "√" : "×")} {s.Name} — {s.SizeText} — {s.Path}"
                          + (s.Exists ? $" — 修改于 {s.Modified:yyyy-MM-dd HH:mm:ss}" : " (不存在)"));
        sb.AppendLine();
        sb.AppendLine("说明:");
        sb.AppendLine("  - rfs-diagnostics.log 是人类可读的失败记录（站点/路径/进度/异常分层）。");
        sb.AppendLine("  - rfs-tasks.log 是机器向单行帧，含 BEGIN/END/failed 原文。");
        sb.AppendLine("  - debug.log 由 Explorer 扩展写入，定位菜单/浏览/视图问题。");
        sb.AppendLine("  - 远端 agent 日志（WSL 内 ~/.erf-proto/）不在此包，需从站点侧单独取。");
        sb.AppendLine("  - 本包不含凭据、站点密码。");
        return sb.ToString();
    }

    private static string Sanitize(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name.Replace(' ', '_');
    }
}
