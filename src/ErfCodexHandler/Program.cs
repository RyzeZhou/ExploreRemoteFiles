// Codex 自定义文件处理器：把 Codex SSH 会话里的目录链接接到易远传。
//
// Codex 桌面客户端在用户对远程目录链接选择"易远传"时，会把一份 JSON 从 stdin 喂给
// 本程序（input = "json_stdin"），然后退出。我们要做的只有一件事：
//   按请求里的 SSH 别名找到**唯一**一个易远传站点，拼出 erf:<站点>:/远程路径，
//   交给 RemoteFsClient.exe --open-erf —— 之后的资源管理器导航全部复用现成实现。
//
// 关键事实（来自实测请求，见 docs/CODEX_SSH_DIRECTORY_HANDOFF.md）：
//   hostConfig.kind == "ssh"；别名在 hostConfig.ssh_websocket_v0.sshAlias；
//   目录在 payload.remotePath（POSIX 绝对路径）。payload.path 是 Windows 反斜杠形式，
//   **不能**用它反推远程路径；remoteWorkspaceRoot 只是工作区根，目标可以不在其下。
//
// 边界：
//   * 只做远程目录；本地会话（kind = local）明确提示，不猜站点。
//   * 别名 0 匹配 / 多匹配一律报错并说明怎么改绑定，绝不挑一个。
//   * 不按 IP 猜站点，也不把显示名当站点名。
//   * 日志只记别名/站点/结果码，不记完整 hostConfig、路径、密钥位置。
//   * 日志写失败不阻断导航。
//
// 附带 --register-codex / --unregister-codex：只动自己那一段 TOML，保留用户其余配置。

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ErfCodexHandler;

internal static class Program
{
    internal const int ExitOk = 0;
    internal const int ExitBadInput = 2;
    internal const int ExitNoMatch = 3;
    internal const int ExitMultiMatch = 4;
    internal const int ExitNoClient = 5;
    internal const int ExitLaunchFailed = 6;
    internal const int ExitNoConfig = 7;

    [STAThread]
    private static int Main(string[] args)
    {
        // 自动化/脚本场景不能弹模态框（会把调用方挂住）；退出码已经说明结果。
        Ui.Suppressed = HasFlag(args, "--no-ui");
        try
        {
            if (HasFlag(args, "--register-codex")) return CodexConfig.Register(args);
            if (HasFlag(args, "--unregister-codex")) return CodexConfig.Unregister(args);
            return HandleStdin();
        }
        catch (Exception ex)
        {
            Log("result=crash error=" + ex.GetType().Name);
            Ui.Error("处理这个链接时出错：" + ex.Message);
            return ExitLaunchFailed;
        }
    }

    private static int HandleStdin()
    {
        string json = ReadStdin();
        if (json.Length == 0)
        {
            Log("result=empty-stdin");
            Ui.Error("这个链接没有带来可解析的请求。\n\n请从 Codex 的 SSH 会话里重新右键选择「易远传」。");
            return ExitBadInput;
        }

        Request? request = TryParseRequest(json);
        if (request is null)
        {
            Log("result=bad-json");
            Ui.Error("请求不是有效的 JSON，无法解析。\n\n请在 Codex 里重新选择「易远传」；若仍失败，可能是客户端的处理器配置有误。");
            return ExitBadInput;
        }

        if (!request.HasHost)
        {
            Log("result=no-host");
            Ui.Error("请求里没有主机信息，无法判断该用哪个易远传站点。\n\n请在远程目录所属的 SSH 会话里打开这个链接。");
            return ExitBadInput;
        }

        if (!string.Equals(request.Kind, "ssh", StringComparison.OrdinalIgnoreCase))
        {
            Log("result=not-ssh kind=" + (request.Kind ?? "null"));
            Ui.Error("这是本地会话（kind = " + (request.Kind ?? "缺失") + "），没有 SSH 主机信息。\n\n"
                     + "易远传只处理远程目录链接，请在对应的 SSH 会话里打开。");
            return ExitBadInput;
        }

        string alias = (request.SshAlias ?? string.Empty).Trim();
        if (alias.Length == 0)
        {
            Log("result=no-alias");
            Ui.Error("请求里没有 SSH 别名，无法确定该用哪个易远传站点。\n\n请在 Codex 里确认这个会话来自 SSH 主机，而不是本地目录。");
            return ExitBadInput;
        }

        string remotePath = request.RemotePath ?? string.Empty;
        if (!IsUsableRemotePath(remotePath, out string why))
        {
            Log("result=bad-remote alias=" + alias);
            Ui.Error(why + "\n\n请从 Codex 的远程目录（而不是文件或本地路径）打开这个链接。");
            return ExitBadInput;
        }

        var sites = SiteCatalog.Load(out string configPath, out string configError);
        if (sites is null)
        {
            Log("result=no-config alias=" + alias);
            Ui.Error(configPath + "\n\n" + configError);
            return ExitNoConfig;
        }

        var matches = sites
            .Where(s => string.Equals(s.SshHostAlias?.Trim(), alias, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 0)
        {
            Log($"result=no-match alias={alias} sites={sites.Count}");
            Ui.Error(
                "SSH 别名「" + alias + "」还没有绑定到任何易远传站点。\n\n"
                + "打开易远传 → 站点 → 编辑该站点 → 「SSH 别名」里选择「" + alias + "」，保存后再点一次链接。\n"
                + "（站点编辑窗口里可以从 ~/.ssh/config 读取可选别名。）");
            return ExitNoMatch;
        }

        if (matches.Count > 1)
        {
            string names = string.Join("、", matches.Select(s => "「" + s.Name + "」"));
            Log($"result=multi-match alias={alias} matches={matches.Count}");
            Ui.Error(
                "SSH 别名「" + alias + "」被 " + matches.Count + " 个易远传站点绑定：" + names + "。\n\n"
                + "易远传无法判断该用哪个站点，所以没有打开。请只保留一个绑定（编辑其余站点，把 SSH 别名清空）。");
            return ExitMultiMatch;
        }

        Site site = matches[0];
        string address = BuildAddress(site.Name, remotePath);

        string? client = ClientLocator.Find();
        if (client is null)
        {
            Log("result=no-client site=" + site.Name);
            Ui.Error("找不到易远传客户端（RemoteFsClient.exe）。\n\n请重新安装或修复易远传后再试。");
            return ExitNoClient;
        }

        try
        {
            // UseShellExecute = false + ArgumentList：地址里的 % 已编码，不会被再解释一次。
            var psi = new ProcessStartInfo(client) { UseShellExecute = false };
            psi.ArgumentList.Add("--open-erf");
            psi.ArgumentList.Add(address);
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            Log($"result=launch-failed site={site.Name} error={ex.GetType().Name}");
            Ui.Error("无法启动易远传客户端：" + ex.Message + "\n\n客户端路径：" + client);
            return ExitLaunchFailed;
        }

        // 注意：这里只代表"请求已转交给客户端"，不代表远程目录真的打开了。
        // 客户端自己的错误（路径不存在、站点连不上）由它弹窗，这里不重复报。
        Log($"result=handed-off alias={alias} site={site.Name}");
        return ExitOk;
    }

    // ── 入参 ────────────────────────────────────────────────────────────────

    /// <summary>
    /// 手工按字段取值而不是 JsonSerializer 反序列化：后者依赖反射，单文件裁剪会把它剪掉
    /// （IL2026）。这里只用 JsonDocument，零反射，裁剪安全。
    /// </summary>
    private static readonly JsonDocumentOptions DocOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    private sealed record Request(bool HasHost, string? Kind, string? SshAlias, string? RemotePath);

    private static Request? TryParseRequest(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, DocOptions);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string? remote = ReadString(root, "remotePath");
            JsonElement? host = Child(root, "hostConfig");
            if (host is null) return new Request(false, null, null, remote);

            string? kind = ReadString(host.Value, "kind");
            JsonElement? ssh = Child(host.Value, "ssh_websocket_v0");
            string? alias = ssh is null ? null : ReadString(ssh.Value, "sshAlias");
            return new Request(true, kind, alias, remote);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonElement? Child(JsonElement obj, string property)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        if (obj.TryGetProperty(property, out var direct) && direct.ValueKind == JsonValueKind.Object)
            return direct;
        foreach (var p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, property, StringComparison.OrdinalIgnoreCase)
                && p.Value.ValueKind == JsonValueKind.Object)
                return p.Value;
        }
        return null;
    }

    internal static string? ReadString(JsonElement obj, string property)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        if (obj.TryGetProperty(property, out var direct) && direct.ValueKind == JsonValueKind.String)
            return direct.GetString();
        foreach (var p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, property, StringComparison.OrdinalIgnoreCase)
                && p.Value.ValueKind == JsonValueKind.String)
                return p.Value.GetString();
        }
        return null;
    }

    private static string ReadStdin()
    {
        try
        {
            using var stdin = Console.OpenStandardInput();
            using var buffer = new MemoryStream();
            stdin.CopyTo(buffer);
            var bytes = buffer.ToArray();
            if (bytes.Length == 0) return string.Empty;
            // 兼容 BOM：客户端可能带 UTF-8 BOM。
            int offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
            return Encoding.UTF8.GetString(bytes, offset, bytes.Length - offset).Trim();
        }
        catch (Exception ex)
        {
            Log("result=stdin-failed error=" + ex.GetType().Name);
            return string.Empty;
        }
    }

    /// <summary>remotePath 必须是 POSIX 绝对路径；不使用 payload.path（Windows 形式）。</summary>
    private static bool IsUsableRemotePath(string? path, out string why)
    {
        why = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            why = "请求里没有远程目录（remotePath 为空）。";
            return false;
        }
        if (!path.StartsWith('/'))
        {
            why = "远程目录不是绝对路径（remotePath 必须从 / 开始）。";
            return false;
        }
        if (path.Contains('\\'))
        {
            why = "远程目录里出现了反斜杠，这不是 POSIX 路径。";
            return false;
        }
        if (path.Any(char.IsControl))
        {
            why = "远程目录里含控制字符。";
            return false;
        }
        if (path.Length > 4000)
        {
            why = "远程目录过长。";
            return false;
        }
        return true;
    }

    /// <summary>erf:&lt;站点&gt;:/路径。逐段转义，保留 '/'，避免冒号与空格破坏地址解析。</summary>
    private static string BuildAddress(string site, string remotePath)
    {
        var sb = new StringBuilder("erf:");
        sb.Append(Uri.EscapeDataString(site));
        sb.Append(':');
        string[] segments = remotePath.Split('/');
        for (int i = 0; i < segments.Length; i++)
        {
            if (i > 0) sb.Append('/');
            if (segments[i].Length > 0) sb.Append(Uri.EscapeDataString(segments[i]));
        }
        return sb.ToString();
    }

    // ── 站点与客户端定位 ────────────────────────────────────────────────────

    internal sealed record Site(string Name, string? SshHostAlias);

    internal static class SiteCatalog
    {
        /// <summary>与客户端共用同一份站点存储；读不到就返回 null 并给出可执行的原因。</summary>
        public static List<Site>? Load(out string configPath, out string error)
        {
            error = string.Empty;
            // 诊断/自动化用的覆盖点：指向另一份 connections.json，正常运行时不存在。
            string? overridePath = Environment.GetEnvironmentVariable("ERF_CODEX_CONNECTIONS");
            if (!string.IsNullOrWhiteSpace(overridePath))
            {
                configPath = Path.GetFullPath(overridePath);
            }
            else
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                configPath = Path.Combine(appData, "ExplorerRemoteFs", "connections.json");
            }

            if (!File.Exists(configPath))
            {
                error = "找不到易远传站点配置。请先启动一次易远传客户端（它会建立站点列表），或重新安装易远传。";
                return null;
            }

            string text;
            try
            {
                text = File.ReadAllText(configPath);   // 自动识别 BOM
            }
            catch (Exception ex)
            {
                error = "读取站点配置失败：" + ex.Message;
                return null;
            }

            try
            {
                using var doc = JsonDocument.Parse(text, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip,
                });
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    error = "站点配置格式不是预期数组，无法解析。";
                    return null;
                }

                var sites = new List<Site>();
                foreach (var element in doc.RootElement.EnumerateArray())
                {
                    string? name = Program.ReadString(element, "Name");
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    sites.Add(new Site(name, Program.ReadString(element, "SshHostAlias")));
                }
                return sites;
            }
            catch (JsonException)
            {
                error = "站点配置不是有效 JSON，无法解析。";
                return null;
            }
        }

    }

    internal static class ClientLocator
    {
        /// <summary>注册表优先（安装器写的 ClientPath），再退回与处理器同级的 client 目录。</summary>
        public static string? Find()
        {
            string? fromRegistry = TryRegistry();
            if (fromRegistry is not null && File.Exists(fromRegistry)) return fromRegistry;

            string baseDir = AppContext.BaseDirectory;
            var candidates = new[]
            {
                Path.GetFullPath(Path.Combine(baseDir, "..", "client", "RemoteFsClient.exe")),
                Path.Combine(baseDir, "client", "RemoteFsClient.exe"),
                Path.GetFullPath(Path.Combine(baseDir, "..", "RemoteFsClient.exe")),
            };
            foreach (var c in candidates)
            {
                if (File.Exists(c)) return c;
            }

            string local = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ExplorerRemoteFs", "client", "RemoteFsClient.exe");
            return File.Exists(local) ? local : null;
        }

        private static string? TryRegistry()
        {
            try
            {
                return Microsoft.Win32.Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\ExplorerRemoteFs", "ClientPath", null) as string;
            }
            catch
            {
                return null;   // 注册表读不到不算错，还有同级目录兜底
            }
        }
    }

    // ── 日志与提示 ──────────────────────────────────────────────────────────

    private static readonly object LogGate = new();

    /// <summary>只记结果码与站点名：不写完整 hostConfig、不写目录、不写密钥路径。</summary>
    internal static void Log(string message)
    {
        try
        {
            lock (LogGate)
            {
                File.AppendAllText(
                    Path.Combine(Path.GetTempPath(), "erf-codex-handler.log"),
                    "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + "] "
                    + "pid=" + Environment.ProcessId + " " + message + Environment.NewLine);
            }
        }
        catch
        {
            // 日志写失败绝不阻断导航。
        }
    }

    private static bool HasFlag(string[] args, string flag) =>
        args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

    internal static class Ui
    {
        private const uint MB_OK = 0x0;
        private const uint MB_ICONERROR = 0x10;
        private const uint MB_ICONINFORMATION = 0x40;
        private const uint MB_SETFOREGROUND = 0x10000;

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
        private static extern int MessageBox(IntPtr hWnd, string text, string caption, uint type);

        /// <summary>--no-ui：不弹任何窗口，只留日志和退出码。</summary>
        public static bool Suppressed { get; set; }

        public static void Error(string message) => Show(message, MB_ICONERROR);

        public static void Info(string message) => Show(message, MB_ICONINFORMATION);

        private static void Show(string message, uint icon)
        {
            if (Suppressed)
            {
                try { Console.Error.WriteLine(message); } catch { }
                return;
            }
            try
            {
                MessageBox(IntPtr.Zero, message, "易远传", MB_OK | icon | MB_SETFOREGROUND);
            }
            catch
            {
                // 没有交互桌面（例如被服务调用）时不弹窗，退出码已经说明结果。
            }
        }
    }
}

// ── Codex 配置写入口（只改自己那一段）──────────────────────────────────────

internal static class CodexConfig
{
    private const string Header = "[desktop.custom_file_handlers.erf]";

    public static int Register(string[] args)
    {
        string path = ResolveConfigPath(args);
        string exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "ErfCodexHandler.exe");
        string block =
            Header + Environment.NewLine +
            "label = \"易远传\"" + Environment.NewLine +
            "icon = " + IconToml() + Environment.NewLine +
            "command = " + QuoteToml(exe) + Environment.NewLine +
            "input = \"json_stdin\"" + Environment.NewLine +
            "supports_ssh = true" + Environment.NewLine;

        string original = File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        bool existed = File.Exists(path);

        string updated = ReplaceBlock(original, block);
        if (!TryWrite(path, updated, existed, out string error))
        {
            Program.Log("result=register-failed error=" + error);
            Program.Ui.Error("写入 Codex 配置失败：\n" + error + "\n\n" + path);
            return Program.ExitLaunchFailed;
        }

        Program.Log("result=register-ok");
        Program.Ui.Info(
            "已注册「易远传」为 Codex 的打开方式：\n" + path + "\n\n"
            + "重启 Codex 桌面客户端后生效。未修改任何其他配置项。");
        return Program.ExitOk;
    }

    public static int Unregister(string[] args)
    {
        string path = ResolveConfigPath(args);
        if (!File.Exists(path))
        {
            Program.Ui.Info("Codex 配置文件不存在，无需取消注册：\n" + path);
            return Program.ExitOk;
        }

        string original = File.ReadAllText(path);
        string updated = RemoveBlock(original);
        if (updated == original)
        {
            Program.Ui.Info("配置文件里没有「易远传」的注册项，未做修改：\n" + path);
            return Program.ExitOk;
        }

        if (!TryWrite(path, updated, existed: true, out string error))
        {
            Program.Log("result=unregister-failed error=" + error);
            Program.Ui.Error("写入 Codex 配置失败：\n" + error + "\n\n" + path);
            return Program.ExitLaunchFailed;
        }

        Program.Log("result=unregister-ok");
        Program.Ui.Info("已取消注册（只删除了「易远传」这一段）：\n" + path + "\n\n重启 Codex 桌面客户端后生效。");
        return Program.ExitOk;
    }

    /// <summary>
    /// config.toml 的 icon 是**必填项**（Codex 文档：应用内置图标 / data: URL / file: URI /
    /// 本地图片绝对路径）。以前这里抄了示例的 apps/vscode.png —— 图标不对，而且它只是
    /// 恰好存在；换成易远传自己的 erf-icon.png，与本程序同目录、随安装包部署。
    /// 万一只拷走了 exe 而漏了图标，退回内置图标：宁可图标丑，也不能让整段处理器配置
    /// 因为缺字段被客户端忽略（那正是"菜单里看不到易远传"的直接原因）。
    /// </summary>
    private static string IconToml()
    {
        string local = Path.Combine(AppContext.BaseDirectory, "erf-icon.png");
        return QuoteToml(File.Exists(local) ? local : "apps/vscode.png");
    }

    private static string ResolveConfigPath(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--config", StringComparison.OrdinalIgnoreCase))
                return Path.GetFullPath(args[i + 1]);
        }
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "config.toml");
    }

    /// <summary>TOML 基本字符串里反斜杠是转义符，Windows 路径必须用字面量字符串（单引号）。</summary>
    private static string QuoteToml(string value) =>
        value.Contains('\'')
            ? "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""
            : "'" + value + "'";

    /// <summary>匹配本处理器那一段：从表头到下一个表头（或文件结尾）。</summary>
    private static Regex BlockRegex() => new(
        @"(?ms)^[ \t]*\[desktop\.custom_file_handlers\.erf\][^\r\n]*\r?\n(?:.*?)(?=^[ \t]*\[|\z)");

    private static string ReplaceBlock(string text, string block)
    {
        var rx = BlockRegex();
        if (rx.IsMatch(text)) return rx.Replace(text, block, 1);

        if (text.Length == 0) return block;
        string separator = text.EndsWith("\n", StringComparison.Ordinal) ? string.Empty : Environment.NewLine;
        string gap = text.TrimEnd().Length == 0 ? string.Empty : Environment.NewLine;
        return text + separator + gap + block;
    }

    private static string RemoveBlock(string text)
    {
        string result = BlockRegex().Replace(text, string.Empty, 1);
        // 去掉因删除而留下的连续空行，但保留文件末尾换行。
        result = Regex.Replace(result, @"(\r?\n){3,}", Environment.NewLine + Environment.NewLine);
        return result;
    }

    private static bool TryWrite(string path, string content, bool existed, out string error)
    {
        error = string.Empty;
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            if (existed)
            {
                try { File.Copy(path, path + ".bak", overwrite: true); } catch { /* 备份失败不阻断 */ }
            }

            // 先写临时文件再替换：半截写入会把用户的 Codex 配置整体弄坏。
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
