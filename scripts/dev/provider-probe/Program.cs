// 一次性探针：验证 2026-09-29 新加的三项能力（Stat / SetTimes / 原子上传）。
// 只在自己的探测文件上操作，跑完删除；不碰用户的任何文件。
using ExplorerRemoteFs.Config;
using ExplorerRemoteFs.Providers;

const string site = "WSL-SFTP";
const string remote = "/home/zhou/AI_work/__erf_probe.txt";
string local = Path.Combine(Path.GetTempPath(), "erf-probe-src.txt");
File.WriteAllText(local, "atomic upload probe\n");

var conn = ConnectionStore.Load().FirstOrDefault(c => c.Name == site);
if (conn is null) { Console.WriteLine($"FAIL: no site named {site}"); return 1; }
// 与 CLI 相同的一步：connections.json 不再存明文密码，GUI 把它放在 Windows 凭据管理器里，
// 由**调用方**读出来填进 config（Provider 只认 config.Password）。
if (string.IsNullOrEmpty(conn.Password) &&
    ExplorerRemoteFs.Config.CredentialManager.TryRead(conn.Name, out _, out string secret))
{
    conn.Password = secret;
}

using var fs = ProviderFactory.Get(conn);
int failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine((ok ? "  PASS  " : "  FAIL  ") + what);
    if (!ok) failures++;
}

try
{
    Console.WriteLine("== 1) 原子上传 + Stat ==");
    fs.Upload(local, remote);
    var st = fs.Stat(remote);
    Console.WriteLine($"     Stat: name={st?.Name} size={st?.Size} mode={st?.Mode} owner={st?.Owner} mtime={st?.LastWriteTime:O}");
    Check(st is not null && st.Size == new FileInfo(local).Length, "上传后 Stat 拿到正确大小");
    Check(st?.Mode is { Length: 10 }, "Mode 是 10 位 unix 字符串");

    Console.WriteLine("== 2) 没有留下 .erf-part ==");
    var leftovers = fs.List("/home/zhou/AI_work").Where(e => e.Name.Contains(".erf-part")).ToList();
    Check(leftovers.Count == 0, $"残留 .erf-part = {leftovers.Count}" +
                                (leftovers.Count > 0 ? " -> " + string.Join(",", leftovers.Select(x => x.Name)) : ""));

    Console.WriteLine("== 3) SetTimes 真的改到了远端 ==");
    var stamp = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    fs.SetTimes(remote, stamp);
    var st2 = fs.Stat(remote);
    Console.WriteLine($"     写 {stamp:O}");
    Console.WriteLine($"     读 {st2?.LastWriteTime:O}");
    Check(st2?.LastWriteTime?.ToUniversalTime().ToString("O") == stamp.ToString("O"),
          "远端 mtime 与写入值一致（同步正确性的前提）");

    Console.WriteLine("== 4) Stat 对不存在的路径返回 null ==");
    Check(fs.Stat("/home/zhou/AI_work/__no_such_file_erf__") is null, "不存在 -> null");
}
finally
{
    try { fs.Delete(remote); Console.WriteLine("  cleaned up"); }
    catch (Exception ex) { Console.WriteLine("  cleanup failed: " + ex.Message); }
    try { File.Delete(local); } catch { }
}

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;
