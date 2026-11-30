using System.Globalization;
using System.IO;
using System.Text;

namespace RemoteFsClient.Services;

/// <summary>
/// 人类可读的诊断记录（%TEMP%/rfs-diagnostics.log），与 rfs-tasks.log 的机器向单行帧互补。
///
/// 为什么单独一份：rfs-tasks.log 为了 grep 把异常压成单行、只有原始 ex.ToString()，
/// 排障时要在一大堆帧里翻上下文。这一份用「事件 + 结构化字段 + 异常分层」写，
/// 失败当场记下站点/方向/路径/进度/阶段，诊断页再连同其它日志一起导出。
///
/// 只记失败与异常（不记进度洪流），体量可控；UTF-8 无 BOM，便于记事本与工具读取。
/// 所有写入都吞异常——诊断日志失败绝不能反过来影响传输。
/// </summary>
public static class DiagnosticLog
{
    internal static readonly string LogPath =
        Path.Combine(Path.GetTempPath(), "rfs-diagnostics.log");

    private static readonly object Gate = new();

    /// <summary>记录一条失败/异常。字段用 key=value 形式逐行列，异常分层展开（类型 + 消息 + 栈首帧）。</summary>
    public static void Failure(
        string category,          // 事件类别：put / fetch / putdir / fetchdir / stream ...
        string site,
        string direction,         // upload / download / ...
        string path,              // 关注的对象路径（远端或本地，见 context）
        Exception ex,
        params (string Key, string Value)[] context)
    {
        try
        {
            var sb = new StringBuilder();
            sb.Append('[').Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append("] ")
              .Append("FAIL ").Append(S(category)).AppendLine();
            sb.Append("  站点=").Append(S(site)).Append("  方向=").Append(S(direction)).AppendLine();
            sb.Append("  路径=").Append(S(path)).AppendLine();
            foreach (var (k, v) in context)
                if (!string.IsNullOrWhiteSpace(v))
                    sb.Append("  ").Append(S(k)).Append('=').Append(S(v)).AppendLine();
            AppendException(sb, ex);
            sb.AppendLine();

            lock (Gate)
                File.AppendAllText(LogPath, sb.ToString(), new UTF8Encoding(false));
        }
        catch { }
    }

    /// <summary>只有文本原文时的记录入口（CLI 子进程经管道上报的失败没有 Exception 对象）。
    /// detail 通常是 JobReporter.End(false, ex.Message) 的文本，保留原文不再拆解。</summary>
    public static void FailureText(
        string category, string site, string direction, string path, string detail,
        params (string Key, string Value)[] context)
    {
        try
        {
            var sb = new StringBuilder();
            sb.Append('[').Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append("] ")
              .Append("FAIL ").Append(S(category)).Append(" (CLI 上报)").AppendLine();
            sb.Append("  站点=").Append(S(site)).Append("  方向=").Append(S(direction)).AppendLine();
            sb.Append("  路径=").Append(S(path)).AppendLine();
            foreach (var (k, v) in context)
                if (!string.IsNullOrWhiteSpace(v))
                    sb.Append("  ").Append(S(k)).Append('=').Append(S(v)).AppendLine();
            sb.Append("  原文=").Append(S(OneLine(detail))).AppendLine();
            sb.AppendLine();

            lock (Gate)
                File.AppendAllText(LogPath, sb.ToString(), new UTF8Encoding(false));
        }
        catch { }
    }

    /// <summary>异常分三层写：类型（含 HResult）→ 消息 → 栈（只取前若干帧，去掉噪音）。</summary>
    private static void AppendException(StringBuilder sb, Exception ex)
    {
        sb.Append("  异常类型=").Append(S(ex.GetType().FullName)).Append(" (HResult=0x")
          .Append(ex.HResult.ToString("X8", CultureInfo.InvariantCulture)).AppendLine(")");
        sb.Append("  异常消息=").Append(S(OneLine(ex.Message))).AppendLine();
        var frames = (ex.StackTrace ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        int take = Math.Min(8, frames.Length);
        sb.Append("  调用栈:");
        if (take == 0) sb.AppendLine(" (无)");
        else
        {
            sb.AppendLine();
            for (int i = 0; i < take; i++)
                sb.Append("    ").Append(S(frames[i].Trim())).AppendLine();
        }
        // 内层异常单独列一行，避免被外层栈淹没（如 AggregateException、TargetInvocationException）。
        if (ex.InnerException is { } inner)
            sb.Append("  内层异常=").Append(S(inner.GetType().Name)).Append(": ")
              .Append(S(OneLine(inner.Message))).AppendLine();
    }

    /// <summary>换行压成空格、Tab 压成空格，保证每条记录可读且不破坏逐行工具。</summary>
    private static string OneLine(string? s) =>
        (s ?? "").Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');

    private static string S(string? s) => OneLine(s);

    /// <summary>供诊断页读取当前内容（不存在时返回提示文本而非抛错）。</summary>
    public static string ReadAll()
    {
        try { return File.Exists(LogPath) ? File.ReadAllText(LogPath, Encoding.UTF8) : ""; }
        catch { return ""; }
    }
}
