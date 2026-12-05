using System.IO;
using RemoteFsClient.Services;

namespace RemoteFsClient;

/// <summary>「其他设置」页的后端自检（`RemoteFsClient.exe --integration-selftest`）。
///
/// 这一页的两个开关都会影响窗口之外的东西：一个写 HKCU 的 Run 键，一个起外部进程改
/// Codex 的 TOML。光靠肉眼看勾选框，看不出"写进去的和安装包写的是不是同一条"、
/// "注册器路径算得对不对"。所以把可判定的部分抽成断言，在打包前跑一遍。
///
/// 边界：**不改**用户的启动项，也不去注册/注销真实的 Codex 配置 —— 那是端到端脚本
/// （scripts/self-integration-test.ps1）用临时 TOML 干的事。这里只读真实状态并报告。
/// </summary>
internal static class IntegrationSelfTest
{
    private static int _fail, _pass;
    private static readonly List<string> Lines = new();

    internal static string LogPath => Path.Combine(Path.GetTempPath(), "erf-integration-selftest.log");

    private static void Say(string line)
    {
        Lines.Add(line);
        try { Console.WriteLine(line); } catch { }
    }

    private static void Check(bool ok, string name, string detail = "")
    {
        if (ok) _pass++; else _fail++;
        Say($"  {(ok ? "PASS" : "FAIL")}  {name}{(detail.Length > 0 ? "   " + detail : "")}");
    }

    private static void Info(string line) => Say("  INFO  " + line);

    public static int Run()
    {
        Say($"== 其他设置自检（开机自启 / Codex 集成） {DateTime.Now:yyyy-MM-dd HH:mm:ss}");

        // ── 开机自启 ──────────────────────────────────────────────────────
        string exe = SelfIntegration.ClientExePath;
        string cmd = SelfIntegration.StartupCommand;
        Check(cmd.StartsWith('"') && cmd.Contains("\" --background"), "启动命令是带引号的 \"<exe>\" --background", cmd);
        Check(File.Exists(exe), "启动命令指向的客户端存在", exe);

        // 安装包 erf.iss 写的是同一个键名；键名或格式变了就会出现"安装时勾了、
        // 设置页却显示没开"，所以这里把键名当成契约来断言。
        Check(SelfIntegration.RunValueName == "ExplorerRemoteFs", "Run 键值与安装包一致", SelfIntegration.RunValueName);
        Info("当前启动项状态：" + (SelfIntegration.IsStartupEnabled() ? "已开启" : "未开启"));

        // 解析函数：引号路径、裸路径、带参数三种写法都要认。
        Check(SelfIntegration.ExtractExecutable("\"C:\\a b\\x.exe\" --background") == "C:\\a b\\x.exe",
            "解析带引号且含空格的路径");
        Check(SelfIntegration.ExtractExecutable("C:\\x.exe --background") == "C:\\x.exe",
            "解析裸路径");
        Check(SelfIntegration.ExtractExecutable("  \"C:\\x.exe\"  ") == "C:\\x.exe",
            "解析首尾空白");

        // ── Codex 集成 ────────────────────────────────────────────────────
        string expectConfig = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "config.toml");
        Check(SelfIntegration.CodexConfigPath == expectConfig, "Codex 配置路径与注册器默认值一致", expectConfig);

        string handler = SelfIntegration.CodexHandlerPath;
        Info("注册器路径：" + handler + (File.Exists(handler) ? "（存在）" : "（不存在）"));
        Check(handler.EndsWith(Path.Combine("codex", "ErfCodexHandler.exe"), StringComparison.OrdinalIgnoreCase),
            "注册器路径落在 codex 子目录");

        var (configExists, registered) = SelfIntegration.ProbeCodex();
        Info("Codex 配置：" + (configExists ? "存在" : "不存在")
             + " · 已注册：" + (registered ? "是" : "否"));

        // 一致性：说"已注册"就必须真能在文件里找到那一段，反之亦然。
        bool headerInFile = configExists
            && File.ReadAllText(SelfIntegration.CodexConfigPath)
                .Contains("[desktop.custom_file_handlers.erf]", StringComparison.Ordinal);
        Check(registered == headerInFile, "注册状态与配置文件内容一致");

        Say($"== 结果：{_pass} 通过，{_fail} 失败");
        try { File.WriteAllText(LogPath, string.Join(Environment.NewLine, Lines)); } catch { }
        return _fail == 0 ? 0 : 1;
    }
}
