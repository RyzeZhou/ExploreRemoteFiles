using System.Globalization;
using System.IO;

/// <summary>
/// Tracks transfers that did NOT finish, so the next attempt at the same item
/// can resume from the breakpoint instead of starting over.
///
/// Why a record instead of "always resume": resume is only safe for a partial
/// file WE created. Blindly resuming onto an existing same-named file could
/// append onto somebody else's complete file. Files are written to the temp
/// dir and cleared on success, so the presence of a record means "this exact
/// transfer was interrupted".
/// </summary>
internal static class ResumeStore
{
    private static readonly object Gate = new();
    private static readonly string StorePath =
        Path.Combine(Path.GetTempPath(), "rfs-resume.tsv");
    private static readonly string[] Empty = Array.Empty<string>();

    private static string Key(string direction, string server, string path)
        => direction + "\t" + server + "\t" + path;

    /// <summary>TRUE when this exact transfer was interrupted before.
    ///
    /// 不再拿 sourceSize 做匹配：对 download 而言它取的是"本地已有文件的长度"，
    /// 而这个值每次重试都会变（第一次文件还不存在 = 0，第二次是半截文件的长度），
    /// 要求两者严格相等 ⇒ **download 的续传永远触发不了**。
    /// 记录的存在本身就说明"这个传输上次没做完"（成功时会 Clear），
    /// 所以按 (direction, server, path) 匹配即可。
    ///
    /// 那个已经记下的 size 仍留在文件里：它对 upload 是有意义的标识，
    /// 也便于人工排查"这条记录是哪次传输留下的"。</summary>
    public static bool HasPending(string direction, string server, string path)
    {
        lock (Gate)
        {
            string want = Key(direction, server, path) + "\t";
            foreach (string line in ReadLines())
                if (line.StartsWith(want, StringComparison.Ordinal)) return true;
            return false;
        }
    }

    /// <summary>Records/updates the progress of an interrupted transfer.</summary>
    public static void Mark(string direction, string server, string path, long sourceSize, long done)
    {
        lock (Gate)
        {
            string key = Key(direction, server, path);
            var lines = new List<string>();
            foreach (string line in ReadLines())
                if (!line.StartsWith(key + "\t", StringComparison.Ordinal)) lines.Add(line);
            lines.Add(key + "\t" + sourceSize + "\t" + done);
            Write(lines);
        }
    }

    /// <summary>Drops the record (transfer finished successfully).</summary>
    public static void Clear(string direction, string server, string path)
    {
        lock (Gate)
        {
            string key = Key(direction, server, path);
            var lines = new List<string>();
            foreach (string line in ReadLines())
                if (!line.StartsWith(key + "\t", StringComparison.Ordinal)) lines.Add(line);
            Write(lines);
        }
    }

    private static string[] ReadLines()
    {
        try
        {
            return File.Exists(StorePath) ? File.ReadAllLines(StorePath) : Empty;
        }
        catch { return Empty; }
    }

    private static void Write(List<string> lines)
    {
        try { File.WriteAllLines(StorePath, lines); } catch { }
    }
}
