// 「其他设置」页背后的两件系统级开关：开机自启、Codex 注册。
//
// 为什么单独一个文件：这两件事都要碰窗口之外的东西（HKCU 的 Run 键、另一个进程），
// 放进窗口的 code-behind 就只能靠人点界面来验证。这里都是纯函数式的入口，
// 自测脚本（scripts/self-integration-test.ps1）可以直接调用同一套逻辑。
//
// 一致性约定：开机自启的注册表值必须与安装包 erf.iss 写的那一条**同键名同格式**
// （HKCU\...\Run\ExplorerRemoteFs = "<client>\RemoteFsClient.exe" --background），
// 否则会出现"安装时勾了、设置页显示没开"这种自相矛盾的状态。

using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace RemoteFsClient.Services;

public static class SelfIntegration
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string RunValueName = "ExplorerRemoteFs";
    private const string CodexHeader = "[desktop.custom_file_handlers.erf]";

    /// <summary>
    /// 常驻服务自己的可执行文件。优先取当前进程路径（正常安装/自启都是它），
    /// 只有在被别的宿主加载时（自测、调试器）才退回按目录拼 —— 这样写进 Run 键的
    /// 永远是"真正在跑的这个程序"，而不是某条写死的安装路径。
    /// </summary>
    public static string ClientExePath
    {
        get
        {
            string? running = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(running)
                && string.Equals(Path.GetFileName(running), "RemoteFsClient.exe", StringComparison.OrdinalIgnoreCase))
                return running;

            string candidate = Path.Combine(AppContext.BaseDirectory, "RemoteFsClient.exe");
            return File.Exists(candidate) ? candidate : (running ?? candidate);
        }
    }

    /// <summary>Run 键里应该写的命令行（安装包用的是同样的形式）。</summary>
    public static string StartupCommand => "\"" + ClientExePath + "\" --background";

    public static bool IsStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            string? value = key?.GetValue(RunValueName) as string;
            if (string.IsNullOrWhiteSpace(value)) return false;

            // 只判断"有没有指向一个真实存在的客户端"，不要求路径与当前进程逐字相同：
            // 从旧目录升级到新目录时旧值仍然有效，强比对会误报"未开启"。
            string exe = ExtractExecutable(value);
            return exe.Length > 0 && File.Exists(exe);
        }
        catch
        {
            return false;
        }
    }

    public static void SetStartupEnabled(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
            ?? throw new InvalidOperationException("无法打开注册表启动项（HKCU\\" + RunKeyPath + "）");
        if (on) key.SetValue(RunValueName, StartupCommand, RegistryValueKind.String);
        else key.DeleteValue(RunValueName, throwOnMissingValue: false);
    }

    internal static string ExtractExecutable(string commandLine)
    {
        string text = commandLine.Trim();
        if (text.StartsWith('"'))
        {
            int end = text.IndexOf('"', 1);
            return end > 1 ? text.Substring(1, end - 1) : string.Empty;
        }
        int space = text.IndexOf(' ');
        return space > 0 ? text.Substring(0, space) : text;
    }

    // ── Codex 集成 ──────────────────────────────────────────────────────────

    /// <summary>Codex 桌面版的用户级配置。路径写死在这里，与 ErfCodexHandler 的默认值一致。</summary>
    public static string CodexConfigPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "config.toml");

    /// <summary>
    /// 注册器 exe。安装布局是 {app}\client\RemoteFsClient.exe + {app}\codex\ErfCodexHandler.exe，
    /// 所以从当前目录往上一级找；同目录也试一次，方便直接把两个文件夹放在一起的绿色版。
    /// </summary>
    public static string CodexHandlerPath
    {
        get
        {
            string[] candidates =
            {
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "codex", "ErfCodexHandler.exe")),
                Path.Combine(AppContext.BaseDirectory, "codex", "ErfCodexHandler.exe"),
            };
            foreach (string c in candidates)
                if (File.Exists(c)) return c;
            return candidates[0];
        }
    }

    public static bool CodexHandlerAvailable => File.Exists(CodexHandlerPath);

    /// <summary>
    /// 检测 Codex 集成状态。三种情况必须分开说，因为下一步动作完全不同：
    /// 没有 Codex 配置（这台机器没装客户端）/ 装了但没注册 / 已注册。
    /// </summary>
    public static (bool configExists, bool registered) ProbeCodex()
    {
        try
        {
            if (!File.Exists(CodexConfigPath)) return (false, false);
            string text = File.ReadAllText(CodexConfigPath);
            return (true, text.Contains(CodexHeader, StringComparison.Ordinal));
        }
        catch
        {
            return (false, false);
        }
    }

    /// <summary>
    /// 调注册器写入 / 删除自己那一段。返回退出码与它的 stderr，窗口只负责如实显示。
    /// 注册器是单文件自包含程序，不需要目标机装 .NET。
    /// </summary>
    public static (bool ok, string message) SetCodexRegistered(bool on)
    {
        string handler = CodexHandlerPath;
        if (!File.Exists(handler))
            return (false, "找不到 Codex 注册器：" + handler + "\n请重新安装易远传，或确认安装目录下的 codex 文件夹完整。");

        try
        {
            var psi = new ProcessStartInfo(handler)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            psi.ArgumentList.Add(on ? "--register-codex" : "--unregister-codex");
            psi.ArgumentList.Add("--no-ui");   // 结果由设置页显示，不让它再弹一个框

            using var p = Process.Start(psi);
            if (p is null) return (false, "注册器启动失败。");

            string err = p.StandardError.ReadToEnd();
            string output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(15000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return (false, "注册器 15 秒内没有结束，已终止。");
            }

            if (p.ExitCode == 0) return (true, string.Empty);

            string detail = (err + "\n" + output).Trim();
            return (false, "注册器退出码 " + p.ExitCode + (detail.Length > 0 ? "：" + detail : "。"));
        }
        catch (Exception ex)
        {
            return (false, "调用注册器失败：" + ex.Message);
        }
    }
}
