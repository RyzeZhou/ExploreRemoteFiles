using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using RemoteFsClient.Services;

namespace RemoteFsClient;

/// <summary>应用设置：左侧导航 + 右侧具体页。功能会越加越多，所以按"一页一栏"组织。</summary>
public partial class AppSettingsWindow : Window
{
    public AppSettings Settings { get; }

    public AppSettingsWindow()
    {
        InitializeComponent();
        Settings = AppSettings.Load();
        foreach (var code in TranslationCatalog.GetExplorerLanguages())
        {
            if (!ExplorerLanguageBox.Items.Cast<ComboBoxItem>().Any(item => string.Equals(item.Tag as string, code, StringComparison.OrdinalIgnoreCase)))
                ExplorerLanguageBox.Items.Add(new ComboBoxItem { Tag = code, Content = code });
        }
        WinScpPathBox.Text = Settings.WinScpPath;
        MetadataCachePathBox.Text = Settings.MetadataCachePath;
        FileCachePathBox.Text = Settings.FileCachePath;
        EditorPathBox.Text = Settings.EditorPath;
        DownloadDirBox.Text = Settings.DownloadDir;
        TicketModeCheck.IsChecked = Settings.UseTransferTicket;
        DirCacheTtlBox.Text = Settings.DirCacheTtlMinutes.ToString();
        DirCacheDiskBox.Text = Settings.DirCacheDiskMaxAgeHours.ToString();
        DirCacheRevalidateBox.Text = Settings.DirCacheRevalidateSeconds.ToString();
        MruCheck.IsChecked = Settings.MruRevalidate;
        MruIntervalBox.Text = Settings.MruIntervalSeconds.ToString();
        MruMaxBox.Text = Settings.MruMaxDirs.ToString();
        TransfersPerSiteBox.Text = Settings.MaxTransfersPerSite.ToString();
        FilesPerBatchBox.Text = Settings.MaxFilesPerBatch.ToString();
        ExplorerLanguageBox.SelectedValue = Settings.ExplorerLanguage;
        ServiceLanguageBox.SelectedValue = Settings.ServiceLanguage;
        DefaultViewBox.SelectedValue = Settings.DefaultViewMode;
        SizeFormatBox.SelectedValue = Settings.SizeFormat;
        TerminalBox.SelectedValue = AppSettings.NormalizeTerminal(Settings.Terminal);
        TimeDisplayBox.SelectedValue = AppSettings.NormalizeTimeDisplayMode(Settings.TimeDisplayMode);
        ApplyLanguage();
        LoadWslFlags();
        LoadOtherPage();
        RefreshAssocStatus();
        NavList.SelectedIndex = 0;   // 触发 OnNavChanged
    }

    // ── WSL 优化 ────────────────────────────────────────────────────────────
    // 这两项**直接读写** HKCU\Software\ExplorerRemoteFs 的 DWORD：扩展侧（C++ 的
    // ErfWslSetting）读的就是这两个键名，中间不再过一层 AppSettings —— 过一层就多一处
    // 可能拼错且没人发现的翻译。缺省都是"开"，所以设置界面没做之前功能也已经生效，
    // 这一页的作用是"让你能关"。
    private const string WslRegKey = @"Software\ExplorerRemoteFs";

    private static bool ReadWslFlag(string name, bool dflt)
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(WslRegKey);
        var v = k?.GetValue(name);
        return v is null ? dflt : Convert.ToInt32(v) != 0;
    }

    private static void WriteWslFlag(string name, bool on)
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(WslRegKey);
        k?.SetValue(name, on ? 1 : 0, Microsoft.Win32.RegistryValueKind.DWord);
    }

    private void LoadWslFlags()
    {
        WslOpenInPlaceCheck.IsChecked = ReadWslFlag("WslOpenInPlace", true);
        WslCopyUncCheck.IsChecked = ReadWslFlag("WslCopyUncMenu", true);
    }

    private void SaveWslFlags()
    {
        WriteWslFlag("WslOpenInPlace", WslOpenInPlaceCheck.IsChecked == true);
        WriteWslFlag("WslCopyUncMenu", WslCopyUncCheck.IsChecked == true);
    }

    private async void OnWslProbe(object sender, RoutedEventArgs e)
    {
        WslProbeButton.IsEnabled = false;
        WslStatusText.Text = Ui.IsEnglish ? "Probing…" : "正在探测…";
        try { WslStatusText.Text = await System.Threading.Tasks.Task.Run(CollectWslStatus); }
        catch (Exception ex) { WslStatusText.Text = ex.Message; }
        finally { WslProbeButton.IsEnabled = true; }
    }

    private static string CollectWslStatus()
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("wsl.exe", "-l -v")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return "wsl.exe: 启动失败";
            var ms = new System.IO.MemoryStream();
            p.StandardOutput.BaseStream.CopyTo(ms);
            p.WaitForExit(8000);
            var bytes = ms.ToArray();
            // wsl.exe 两代编码不一致：**管理类命令是 UTF-16LE、执行类是 UTF-8**。
            // 按字节判断有没有高位空字节来选编码，别设 Console 编码一刀切（会弄坏另一种）。
            bool utf16 = bytes.Length > 2 && bytes[1] == 0 && bytes[3] == 0;
            string text = (utf16 ? System.Text.Encoding.Unicode : System.Text.Encoding.UTF8)
                .GetString(bytes).Replace("\0", "").Trim();
            if (text.Length == 0)
                return Ui.IsEnglish
                    ? "wsl.exe listed nothing — this machine has no WSL distro. The switches above only take effect where a WSL distro exists."
                    : "wsl.exe 没列出任何发行版 —— 这台机器没有 WSL 发行版，上面的开关只在装有 WSL 的机器上起作用。";
            if (text.Contains("用法") || text.Contains("Usage", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Copyright", StringComparison.OrdinalIgnoreCase))
                return Ui.IsEnglish
                    ? "WSL platform is not installed (wsl.exe answered with its usage text). The switches above only take effect on a machine that has WSL."
                    : "WSL 平台未安装（wsl.exe 回的是用法说明）。上面的开关只在装有 WSL 的机器上起作用。";
            return text;
        }
        catch (Exception ex)
        {
            return (Ui.IsEnglish ? "wsl.exe unavailable: " : "wsl.exe 不可用：") + ex.Message;
        }
    }

    private void ApplyLanguage()
    {
        Title = Ui.T("ApplicationSettingsTitle");
        NavGeneral.Content = Ui.IsEnglish ? "General" : "通用";
        NavCaches.Content = Ui.IsEnglish ? "Caches & editor" : "缓存与编辑器";
        // 2026-10-24 用户反馈：这页原来叫「下载」，让人以为上传没有并发控制 —— 实际
        // 两个并发旋钮（站点任务数/批量文件数）同时管上传与下载（SiteGate 五条传输
        // 路径都过、BatchFileRunner 在上传/下载两棵树都用），改名为「传输」如实表达。
        NavDownload.Content = Ui.IsEnglish ? "Transfers" : "传输";
        NavAssoc.Content = Ui.IsEnglish ? "File association" : "文件关联";
        NavWsl.Content = Ui.IsEnglish ? "WSL tuning" : "WSL 优化";
        WslHintText.Text = Ui.IsEnglish
            ? "These two apply only to sites of type wsl — the files there are already reachable locally through the 9P channel, so a few things can be done the way the system's own WSL folder does them."
            : "下面两项只对 wsl 类型的站点生效 —— 那儿的文件本来就能通过 9P 通道在本机直接访问，所以有几件事可以做得像系统自带的那个 WSL 目录一样。";
        WslOpenInPlaceCheck.Content = Ui.IsEnglish ? "Open / edit files in place (9P)" : "直接打开/编辑文件（走 9P 通道）";
        WslOpenInPlaceHint.Text = Ui.IsEnglish
            ? "Double-click hands the app the real file at \\\\wsl.localhost\\<distro>\\… instead of a downloaded copy, so edits are visible on the Linux side immediately. Falls back to the download-and-open path when the distro isn't running."
            : "双击时把 \\\\wsl.localhost\\<发行版>\\… 上的本体交给应用，而不是下载一份副本 —— 改动 Linux 侧立刻可见，不会出现\"我改的是哪一份\"。发行版没在跑时自动回落到原来的\"下载再打开\"。";
        WslCopyUncCheck.Content = Ui.IsEnglish ? "Add \"Copy UNC path\" to the right-click menu" : "右键增加「复制 UNC 路径」";
        WslCopyUncHint.Text = Ui.IsEnglish
            ? "Next to \"Copy remote path\" (the /home/… form) and \"Copy erf: address\"."
            : "与已有的「复制远程路径」（/home/… 形式）、「复制 erf: 地址」并列。";
        WslStatusLabel.Text = Ui.IsEnglish ? "This machine" : "本机情况";
        WslProbeButton.Content = Ui.IsEnglish ? "Detect WSL distros" : "探测本机发行版";
        WslStatusText.Text = Ui.IsEnglish ? "Press the button to detect." : "点下面的按钮探测。";
        WslAgentHeader.Text = Ui.IsEnglish ? "erf-agent (metadata acceleration service)" : "erf-agent（WSL 加速服务）";
        WslDistroLabel.Text = Ui.IsEnglish ? "Distro" : "发行版";
        WslBindLabel.Text = Ui.IsEnglish ? "Listen address" : "监听地址";
        WslCheckButton.Content = Ui.IsEnglish ? "Check state" : "检测状态";
        WslInstallButton.Content = Ui.IsEnglish ? "Inject / reinstall agent" : "注入 / 重装 agent";
        WslAgentStateText.Text = Ui.IsEnglish
            ? "Three separate facts: binary present in the distro · Windows-side token configured · actually reachable. Any one missing means no acceleration, but the fix differs."
            : "分开看三件事：发行版内有没有那个二进制 · Windows 侧有没有配好令牌 · 现在连不连得通。缺任何一个都是「没有加速」，但处置方法完全不同。";

        // ── 其他（开机自启 / Codex 集成）────────────────────────────────
        NavOther.Content = Ui.IsEnglish ? "Other" : "其他";
        OtherHintText.Text = Ui.IsEnglish
            ? "Switches that decide how the program talks to the system and to other apps. They are not tied to any single site."
            : "这些开关决定程序怎么和系统、和别的软件打交道，与具体站点无关。";
        StartupCheck.Content = Ui.IsEnglish ? "Start the background service at sign-in" : "登录时自动启动常驻服务";
        StartupHint.Text = Ui.IsEnglish
            ? "Writes the same per-user Run entry the installer uses, pointing at this very executable. Turn it off if you only open the app by hand."
            : "写的就是安装包用的那条当前用户启动项，指向正在运行的这一个程序。只在手动打开时才想用它，可以关掉。";
        CodexHeader.Text = Ui.IsEnglish ? "Codex desktop integration" : "Codex 桌面版集成";
        CodexCheck.Content = Ui.IsEnglish
            ? "Add “易远传” to the Open in menu of Codex"
            : "在 Codex 的「打开方式」里加入「易远传」";
        CodexHint.Text = Ui.IsEnglish
            ? "Adds only its own block ([desktop.custom_file_handlers.erf]) to %USERPROFILE%\\.codex\\config.toml and leaves everything else untouched. Takes effect after Codex is restarted. The switch acts immediately — it is not deferred to Save."
            : "只往 %USERPROFILE%\\.codex\\config.toml 里加自己那一段（[desktop.custom_file_handlers.erf]），其余配置一字不动。重启 Codex 后生效。这个开关点一下就执行，不等「保存」。";
        CodexRefreshButton.Content = Ui.IsEnglish ? "Re-check" : "重新检测";

        ExplorerLanguageLabel.Text = Ui.T("ExplorerLanguage"); ServiceLanguageLabel.Text = Ui.T("ServiceLanguage");
        DefaultViewLabel.Text = Ui.IsEnglish ? "Default view" : "默认视图";
        var viewNames = Ui.IsEnglish
            ? new[] { "Icons", "List", "Details", "Tiles", "Content" }
            : new[] { "图标", "列表", "详细信息", "平铺", "内容" };
        for (int i = 0; i < DefaultViewBox.Items.Count && i < viewNames.Length; i++)
            ((ComboBoxItem)DefaultViewBox.Items[i]).Content = viewNames[i];
        TimeDisplayLabel.Text = Ui.IsEnglish ? "Modified time display" : "修改时间显示";
        var timeNames = Ui.IsEnglish
            ? new[] { "Local time zone (matches local files in the same window)",
                      "Server time zone (falls back to local while the site's offset is unknown)",
                      "UTC+0" }
            : new[] { "本地时区（与同一窗口的本地文件一致）",
                      "服务器时区（站点未探测到偏移时退回本地）",
                      "UTC+0（世界时）" };
        for (int i = 0; i < TimeDisplayBox.Items.Count && i < timeNames.Length; i++)
            ((ComboBoxItem)TimeDisplayBox.Items[i]).Content = timeNames[i];
        SizeFormatLabel.Text = Ui.IsEnglish ? "File size format" : "文件大小格式";
        var sizeNames = Ui.IsEnglish
            ? new[] { "Auto — same as Explorer (Windows formats it: 1.00 KB / 976 KB / 1.39 GB)",
                      "KB (1234 KB — whole KB, 1024-based)",
                      "SI (1.0 MB — 1000-based, like ls --si)",
                      "IEC (1.0 MiB — 1024-based, strict KiB/MiB)" }
            : new[] { "自动 —— 与资源管理器一致（交给 Windows 格式化：1.00 KB / 976 KB / 1.39 GB）",
                      "固定 KB（1234 KB，1024 进制，整 KB）",
                      "十进制（1.0 MB，1000 进制，同 ls --si / Nautilus）",
                      "IEC（1.0 MiB，1024 进制，严格 KiB/MiB）" };
        for (int i = 0; i < SizeFormatBox.Items.Count && i < sizeNames.Length; i++)
            ((ComboBoxItem)SizeFormatBox.Items[i]).Content = sizeNames[i];
        TerminalLabel.Text = Ui.T("TerminalGlobalLabel");
        var termNames = new[] { Ui.T("TerminalWt"), Ui.T("TerminalPwsh"), Ui.T("TerminalVsCode") };
        for (int i = 0; i < TerminalBox.Items.Count && i < termNames.Length; i++)
            ((ComboBoxItem)TerminalBox.Items[i]).Content = termNames[i];
        GeneralHintText.Text = Ui.T("TerminalGlobalHint") + Environment.NewLine + Environment.NewLine + Ui.T("RestartExplorerHint");

        WinScpPathLabel.Text = Ui.T("WinScpPath"); BrowseButton.Content = Ui.T("Browse");
        MetadataCachePathLabel.Text = Ui.T("MetadataCachePath"); FileCachePathLabel.Text = Ui.T("FileCachePath");
        BrowseMetadataCacheButton.Content = Ui.T("Browse"); BrowseFileCacheButton.Content = Ui.T("Browse");
        DefaultEditorLabel.Text = Ui.T("DefaultEditor"); BrowseEditorButton.Content = Ui.T("Browse");
        DirCacheTtlLabel.Text = Ui.IsEnglish ? "Listing cache TTL (minutes)" : "目录快照新鲜期（分钟）";
        DirCacheDiskLabel.Text = Ui.IsEnglish ? "Disk snapshot max age (hours)" : "磁盘快照上限（小时）";
        DirCacheRevalidateLabel.Text = Ui.IsEnglish ? "Background revalidate after (seconds, 0=off)" : "超龄后台重验（秒，0=关闭）";
        MruCheck.Content = Ui.IsEnglish
            ? "Silently revalidate recently opened folders (extend expiry if unchanged)"
            : "后台静默重验最近打开的目录（无变化只续期）";
        MruIntervalLabel.Text = Ui.IsEnglish ? "Revalidate interval (seconds)" : "重验间隔（秒）";
        MruMaxLabel.Text = Ui.IsEnglish ? "Max tracked folders" : "最多跟踪目录数";
        ClearDirCacheButton.Content = Ui.IsEnglish ? "Delete all caches" : "删除全部缓存";
        DeleteLogsButton.Content = Ui.IsEnglish ? "Delete logs" : "删除日志";
        ResetViewButton.Content = Ui.IsEnglish ? "Reset folder view states" : "重置文件夹视图状态";
        CachesHintText.Text = Ui.T("CacheDirectoryHint")
            + (Ui.IsEnglish
                ? "\n\nCache durations take effect within ~30 seconds; reopening Explorer is not required."
                : "\n\n缓存时长改完约 30 秒内生效，不用重启资源管理器。");

        DownloadDirLabel.Text = Ui.IsEnglish ? "Default download directory" : "默认下载目录";
        BrowseDownloadDirButton.Content = Ui.T("Browse");
        DownloadHintText.Text = Ui.IsEnglish
            ? "The context-menu 'Download' command saves straight here — no save dialog. If a file with the same name already exists, a \" (2)\" suffix is appended instead of overwriting."
            : "右键「下载」会直接保存到这里，不再弹保存对话框；同名文件自动加 “ (2)”，不会覆盖已有文件。";
        TicketModeCheck.Content = Ui.IsEnglish
            ? "Ctrl+C creates a transfer ticket (.erfdl) instead of copying the files"
            : "Ctrl+C 只产出一张「传输票据」(.erfdl)，不复制文件本体";
        TransfersPerSiteLabel.Text = Ui.IsEnglish ? "Transfers per site (upload & download, 1-16)" : "每站点并发任务数（上传与下载共用，1-16）";
        FilesPerBatchLabel.Text = Ui.IsEnglish ? "Files per batch (folder-tree upload & download, 1-32)" : "批量内并发文件数（整目录上传/下载，1-32）";
        ConcurrencyHintText.Text = Ui.IsEnglish
            ? "Two independent limits, governing uploads AND downloads alike. 'Transfers per site' caps how many separate "
              + "jobs run at once (one job = one file or one whole folder tree). 'Files per batch' caps how many files "
              + "inside one tree transfer in parallel — raise it when a single connection can't saturate "
              + "the link, but too high can hit the server's per-user session limit.\n\n"
              + "1 disables that level of concurrency (serial). Changes take effect for newly started "
              + "transfers; running ones keep their current budget."
            : "这是两个独立的限制，**同时管上传与下载**：「每站点并发任务数」限制同时进行的任务数"
              + "（一个任务 = 一个文件或一整棵目录树）；「批量内并发文件数」限制一棵树里同时传几份文件 —— "
              + "单连接跑不满带宽时调大它，但调太高可能撞上服务器的单用户会话数上限。\n\n"
              + "填 1 即关闭该层并发（串行）。改动对**新发起**的传输生效，正在跑的传输保持原预算不变。";
        TicketModeHint.Text = Ui.IsEnglish
            ? "Remote\u2192local: Ctrl+C in a remote folder puts a small .erfdl file on the clipboard. Paste it anywhere, move it where you want the data to land, then double-click it \u2014 the download starts into the ticket's own folder. The ticket carries only an id; the file list and paths stay in the local database."
            : "远程\u2192本地：在远程文件夹里 Ctrl+C，剪贴板上是一张小票据。粘贴到任意位置，把它移到你想让数据落地的地方，再双击 —— 就会下载到「票据当前所在目录」。票据里只有一个编号，文件清单与路径只存在本地数据库。";

        AssocHintText.Text = Ui.IsEnglish
            ? ".erfdl files are ERF transfer tickets. Double-clicking one starts the transfer into the folder where the ticket currently is. Re-register the association if it was lost (e.g. after reinstalling Explorer, another tool stole the extension, or you moved the program)."
            : ".erfdl 是易远传的「传输票据」：双击它就会把任务下载到「票据当前所在目录」。若关联丢失（重装资源管理器、被其它软件抢占、程序搬家等），点下面的按钮重新关联。";
        AssocReassocButton.Content = Ui.IsEnglish ? "Re-register .erfdl" : "重新关联 .erfdl";

        SaveButton.Content = Ui.T("Save"); CancelButton.Content = Ui.T("Cancel");
    }

    // ── erf-agent：检测与注入（三件事分开看：装没装 / 配没配 / 活没活）────────
    private static string YesNo(bool b) => b ? (Ui.IsEnglish ? "yes" : "是") : (Ui.IsEnglish ? "no" : "否");

    private static string AgentScriptDir()
    {
        // 装完后：{app}\client\RemoteFsClient.exe 与 {app}\wsl-agent 同级；
        // 开发时：仓库根的 src-agent（从 bin/Debug/net8.0-windows 往上数）。
        try
        {
            var side = System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "..", "wsl-agent"));
            if (System.IO.File.Exists(System.IO.Path.Combine(side, "install-agent.ps1"))) return side;
        }
        catch { }
        try
        {
            var dev = System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src-agent"));
            if (System.IO.File.Exists(System.IO.Path.Combine(dev, "install-agent.ps1"))) return dev;
        }
        catch { }
        return "";
    }

    private void LoadWslDistros()
    {
        if (WslDistroBox.Items.Count > 0) return;
        foreach (var d in ExplorerRemoteFs.Providers.WslAgentClient.ListDistros())
            WslDistroBox.Items.Add(new ComboBoxItem { Content = d, Tag = d });
        if (WslDistroBox.Items.Count == 0)
            WslDistroBox.Items.Add(new ComboBoxItem
            {
                Content = Ui.IsEnglish ? "(no WSL distro found)" : "（未发现 WSL 发行版）",
                Tag = null
            });
        WslDistroBox.SelectedIndex = 0;
        if (WslBindBox.SelectedIndex < 0) WslBindBox.SelectedIndex = 0;
    }

    private string? SelectedDistro() => (WslDistroBox.SelectedItem as ComboBoxItem)?.Tag as string;

    private async void OnWslAgentCheck(object sender, RoutedEventArgs e)
    {
        LoadWslDistros();
        var distro = SelectedDistro();
        if (string.IsNullOrEmpty(distro))
        {
            WslAgentStateText.Text = Ui.IsEnglish ? "No distro selected." : "没有可选的发行版。";
            return;
        }
        WslCheckButton.IsEnabled = false;
        WslAgentStateText.Text = Ui.IsEnglish ? "Checking…" : "检测中…";
        try
        {
            var st = await System.Threading.Tasks.Task.Run(
                () => ExplorerRemoteFs.Providers.WslAgentClient.Query(distro));
            WslAgentStateText.Text = string.Format(Ui.IsEnglish
                    ? "{0}: in-distro binary={1} · Windows token={2} (bind={3}) · alive={4} · {5}"
                    : "{0}：发行版内已装={1} · Windows 侧已配置={2}（bind={3}）· 存活={4} · {5}",
                st.Distro, YesNo(st.InstalledInDistro), YesNo(st.TokenConfigured), st.Bind, YesNo(st.Alive),
                string.IsNullOrEmpty(st.Detail) ? (Ui.IsEnglish ? "ok" : "一切正常") : st.Detail);
        }
        catch (Exception ex) { WslAgentStateText.Text = ex.Message; }
        finally { WslCheckButton.IsEnabled = true; }
    }

    private static (int code, string output) RunAgentScript(string script, string distro, string bind)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy"); psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File"); psi.ArgumentList.Add(script);
        psi.ArgumentList.Add("-Distro"); psi.ArgumentList.Add(distro);
        psi.ArgumentList.Add("-Bind"); psi.ArgumentList.Add(bind);
        // 显式把脚本自己所在的目录传过去：$PSScriptRoot 在"从别的目录用 -File 调用"时是空的，
        // 那样脚本里 Join-Path $SourceDir 会拿到空串，报一句看不出根因的
        // 「无法将参数绑定到参数"Path"」（2026-10-15 主机实测）。
        psi.ArgumentList.Add("-SourceDir");
        psi.ArgumentList.Add(System.IO.Path.GetDirectoryName(script) ?? "");
        using var p = System.Diagnostics.Process.Start(psi);
        if (p is null) return (-1, "无法启动 powershell.exe");
        // 两个流都要异步读干：先读干一个再等退出，输出一大就会互相堵死。
        string so = p.StandardOutput.ReadToEnd();
        string se = p.StandardError.ReadToEnd();
        if (!p.WaitForExit(600000)) { try { p.Kill(); } catch { } return (-2, "脚本超过 10 分钟未完成，已终止。"); }
        return (p.ExitCode, (so + (se.Length > 0 ? "\n[stderr]\n" + se : "")).Trim());
    }

    private async void OnWslAgentInstall(object sender, RoutedEventArgs e)
    {
        LoadWslDistros();
        var distro = SelectedDistro();
        var bind = (WslBindBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "loopback";
        WslAgentOutputBox.Text = "";
        if (string.IsNullOrEmpty(distro))
        {
            WslAgentStateText.Text = Ui.IsEnglish ? "No distro selected." : "没有可选的发行版。";
            return;
        }
        string dir = AgentScriptDir();
        string script = System.IO.Path.Combine(dir, "install-agent.ps1");
        if (dir.Length == 0 || !System.IO.File.Exists(script))
        {
            WslAgentOutputBox.Text = Ui.IsEnglish
                ? "install-agent.ps1 was not found next to the app (under <install dir>\\wsl-agent)."
                : "找不到随包的 wsl-agent\\install-agent.ps1 —— 说明这个安装包没带上 agent 产物。";
            return;
        }
        var ask = MessageBox.Show(this,
            Ui.IsEnglish
                ? $"Inject erf-agent into '{distro}' as root (bind={bind}).\n\nThis writes /opt/erf and adds a boot command to the distro's /etc/wsl.conf (a persistent change; it needs gcc inside the distro).\n\nContinue?"
                : $"将以 root 向「{distro}」注入 erf-agent（bind={bind}）。\n\n这会写入 /opt/erf，并在该发行版的 /etc/wsl.conf 里加一条开机启动命令（**持久改动**；还需要发行版内有 gcc）。\n\n继续吗？",
            Ui.T("ApplicationSettingsTitle"),
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ask != MessageBoxResult.Yes) return;

        WslInstallButton.IsEnabled = false;
        WslAgentStateText.Text = Ui.IsEnglish ? "Installing…" : "注入中…";
        try
        {
            var (code, output) = await System.Threading.Tasks.Task.Run(
                () => RunAgentScript(script, distro, bind));
            WslAgentOutputBox.Text = $"exit={code}\n{output}";
            WslAgentStateText.Text = code == 0
                ? (Ui.IsEnglish ? "Script finished (exit 0). Re-check the state below." : "脚本执行完成（exit 0）。下面重新检测一次状态。")
                : string.Format(Ui.IsEnglish ? "Script failed (exit {0}) — see the output above." : "脚本失败（exit {0}），见上方输出。", code);
        }
        catch (Exception ex) { WslAgentOutputBox.Text = ex.ToString(); }
        finally { WslInstallButton.IsEnabled = true; }
    }

    // ── 其他：开机自启 / Codex 集成 ────────────────────────────────────────
    // Codex 那个开关是"点一下就执行"，不是"保存才执行"：它要起一个外部进程，用户需要
    // 当场看见结果。失败就把勾选回滚 —— 界面上不能留一个和磁盘不符的假状态。
    private bool _codexSuppress;

    private void LoadOtherPage()
    {
        try { StartupCheck.IsChecked = SelfIntegration.IsStartupEnabled(); }
        catch { StartupCheck.IsChecked = false; }
        RefreshCodexState();
    }

    private void RefreshCodexState()
    {
        bool available = SelfIntegration.CodexHandlerAvailable;
        var (configExists, registered) = SelfIntegration.ProbeCodex();

        _codexSuppress = true;
        CodexCheck.IsChecked = registered;
        // 注册器不在、或这台机器根本没有 Codex 配置时，勾了也只会得到一条错误 —— 直接禁用。
        CodexCheck.IsEnabled = available && configExists;
        _codexSuppress = false;

        if (!available)
        {
            CodexStateText.Text = (Ui.IsEnglish ? "Register helper not found: " : "找不到注册器：")
                + SelfIntegration.CodexHandlerPath
                + (Ui.IsEnglish
                    ? "\nReinstall Explorer Remote Files, or make sure the codex folder next to client is intact."
                    : "\n请重新安装易远传，或确认 client 旁边的 codex 文件夹完整。");
        }
        else if (!configExists)
        {
            CodexStateText.Text = (Ui.IsEnglish ? "No Codex config on this machine: " : "这台机器上没有 Codex 配置：")
                + SelfIntegration.CodexConfigPath
                + (Ui.IsEnglish
                    ? "\nInstall the Codex desktop app and start it once, then come back to this page."
                    : "\n装上 Codex 桌面版并启动过一次之后，再回到这一页。");
        }
        else if (registered)
        {
            CodexStateText.Text = (Ui.IsEnglish ? "Registered in " : "已注册到 ") + SelfIntegration.CodexConfigPath
                + (Ui.IsEnglish ? ". Restart Codex to pick it up." : "。重启 Codex 后生效。");
        }
        else
        {
            CodexStateText.Text = (Ui.IsEnglish ? "Not registered yet. " : "尚未注册。")
                + (Ui.IsEnglish ? "Tick the box above to write the block." : "勾上上面的开关就会写入。");
        }
    }

    private void OnRefreshCodexClick(object sender, RoutedEventArgs e) => RefreshCodexState();

    private async void OnCodexToggled(object sender, RoutedEventArgs e)
    {
        if (_codexSuppress) return;

        bool want = CodexCheck.IsChecked == true;
        CodexCheck.IsEnabled = false;
        CodexRefreshButton.IsEnabled = false;
        CodexStateText.Text = want
            ? (Ui.IsEnglish ? "Registering…" : "正在注册…")
            : (Ui.IsEnglish ? "Removing…" : "正在取消注册…");

        var (ok, message) = await System.Threading.Tasks.Task.Run(() => SelfIntegration.SetCodexRegistered(want));

        CodexRefreshButton.IsEnabled = true;
        if (!ok)
        {
            _codexSuppress = true;
            CodexCheck.IsChecked = !want;   // 回滚，如实反映"没做成"
            _codexSuppress = false;
            CodexCheck.IsEnabled = true;
            CodexStateText.Text = message;
            return;
        }
        RefreshCodexState();   // 回读磁盘，别只信自己的意图
    }

    private void OnNavChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SectionGeneral is null) return;   // XAML 还没加载完
        SectionGeneral.Visibility = NavList.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        SectionCaches.Visibility = NavList.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        SectionDownload.Visibility = NavList.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        SectionAssoc.Visibility = NavList.SelectedIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
        SectionWsl.Visibility = NavList.SelectedIndex == 4 ? Visibility.Visible : Visibility.Collapsed;
        SectionOther.Visibility = NavList.SelectedIndex == 5 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = Ui.IsEnglish ? "Select WinSCP.com (portable installs are supported)" : "选择 WinSCP.com（支持绿色版）",
            Filter = "WinSCP.com|WinSCP.com|All files|*.*",
            FileName = string.IsNullOrWhiteSpace(WinScpPathBox.Text) ? "WinSCP.com" : WinScpPathBox.Text,
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) == true) WinScpPathBox.Text = dlg.FileName;
    }

    private void OnBrowseMetadataCache(object sender, RoutedEventArgs e) => BrowseFolder(MetadataCachePathBox, Ui.IsEnglish ? "Select metadata cache directory" : "选择元数据缓存目录");
    private void OnBrowseFileCache(object sender, RoutedEventArgs e) => BrowseFolder(FileCachePathBox, Ui.IsEnglish ? "Select file cache directory" : "选择文件缓存目录");
    private void OnBrowseDownloadDir(object sender, RoutedEventArgs e) => BrowseFolder(DownloadDirBox, Ui.IsEnglish ? "Select the default download directory" : "选择默认下载目录");

    private void OnBrowseEditor(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = Ui.IsEnglish ? "Select an editor executable" : "选择编辑器程序",
            Filter = Ui.IsEnglish ? "Programs|*.exe|All files|*.*" : "程序|*.exe|所有文件|*.*",
            FileName = EditorPathBox.Text.Trim(), CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) == true) EditorPathBox.Text = dlg.FileName;
    }

    /// <summary>删除全部缓存：目录列表（常驻服务内存 + 磁盘快照）+ 元数据缓存 + 文件缓存。
    /// 这是"某个目录从此固定成只有名称列 / 视图被钉住"唯一的自救入口，之前只能改注册表。
    /// 被别的进程占用的文件不硬来：如实报数量并说明，让用户知道要重启什么。</summary>
    private void OnClearDirCache(object sender, RoutedEventArgs e)
    {
        var lines = new List<string>();
        string? reply;
        try
        {
            using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", RemoteBridgeService.PipeName,
                System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.None);
            pipe.Connect(1500);
            using var writer = new System.IO.StreamWriter(pipe, new System.Text.UTF8Encoding(false), 4096, leaveOpen: true)
            { AutoFlush = true };
            using var reader = new System.IO.StreamReader(pipe, new System.Text.UTF8Encoding(false), false, 4096, leaveOpen: true);
            writer.WriteLine("CACHE-CLEAR");
            writer.WriteLine("*");
            reply = reader.ReadLine();
        }
        catch (Exception ex) { reply = "FAIL: " + ex.Message; }
        bool listingOk = reply is not null && reply.StartsWith("OK", StringComparison.Ordinal);
        lines.Add((Ui.IsEnglish ? "Directory listing cache: " : "目录列表缓存：") +
                  (listingOk ? reply : (Ui.IsEnglish ? "failed - " : "失败 -") + reply));

        lines.Add(ClearFolder(FileCachePathBox.Text, Ui.IsEnglish ? "File cache" : "文件缓存"));
        // 元数据缓存不再"删文件"：清空它的表内容就是清缓存（上面 CACHE-CLEAR 已经
        // DELETE 掉 dir_cache / bridge_listings）。删 .db 既要和别的进程的句柄抢，又会把
        // 正在用的库换成空壳，反而制造"缓存像一直是空的"—— 清内容才是这件事的本意。
        lines.Add(Ui.IsEnglish
            ? "Metadata cache: tables emptied (the .db file itself is kept on purpose)"
            : "元数据缓存：已清空表内容（.db 文件按设计保留，不去删它）");

        // epoch 通知：explorer 里的 DLL 在下一个枚举活动点（≤2 秒限流）清掉内存缓存并
        // 关闭 sqlite 长连接 —— "清了还显示旧数据 / 文件被占用删不掉"两个体验问题都
        // 靠这一步收尾。此前这枚 bump 从来没人调（机制三环节断线，见 ERF-2026-10-24-02）。
        if (listingOk)
        {
            BumpCacheEpoch();
            lines.Add(Ui.IsEnglish
                ? "Open Explorer windows will drop their in-memory caches within ~2 seconds; no restart needed."
                : "已通知所有资源管理器窗口（约 2 秒内生效，无需重启/关窗口）。");
        }

        ShowResult(Ui.IsEnglish ? "Caches deleted" : "删除缓存", string.Join("\n", lines));
    }

    private void OnDeleteLogs(object sender, RoutedEventArgs e)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ExplorerRemoteFs", "logs");
        ShowResult(Ui.IsEnglish ? "Logs deleted" : "删除日志", ClearFolder(dir, Ui.IsEnglish ? "Logs" : "日志"));
    }

    /// <summary>通知每一个加载了扩展的 explorer 进程"把缓存句柄放掉"：把注册表 CacheEpoch 加一，
    /// DLL 在下一次活动（写日志 / 目录枚举，内部 2 秒限流）看到变化就自己关闭 sqlite 连接和
    /// 日志句柄。**只删文件是不够的** —— 攥着文件的是 explorer 自己，退出常驻服务也没用。</summary>
    private static void BumpCacheEpoch()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\ExplorerRemoteFs");
            if (key is null) return;
            var current = key.GetValue("CacheEpoch") is int v ? v : 0;
            key.SetValue("CacheEpoch", current + 1, Microsoft.Win32.RegistryValueKind.DWord);
        }
        catch { }
    }

    /// <summary>删掉目录里的文件（不删目录本身）。
    /// 扩展侧不再有常驻句柄（日志带 FILE_SHARE_DELETE、缓存库随用随关），所以这里不需要
    /// "重试 / 改名让位 / 让用户去重启资源管理器"那一套 —— 删不动就是真有人在做实事
    /// （例如一次还在跑的传输），把文件名如实报出来即可。</summary>
    private string ClearFolder(string? path, string label)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return label + ": " + (Ui.IsEnglish ? "no such directory" : "目录不存在");
        // .NET 的 SqliteConnection 是按连接串**池化**的：`using` 只把连接还给池，句柄并不还给 OS。
        // 池不清就去删 .db，之后会写进一个"删除待定"的孤儿文件 —— 缓存看起来永远是空的。
        try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); } catch { }
        int deleted = 0;
        var stuck = new List<string>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { File.Delete(file); deleted++; }
                catch (Exception ex) { stuck.Add(Path.GetFileName(file) + "(" + ex.GetType().Name + ")"); }
            }
        }
        catch (Exception ex) { return label + ": " + (Ui.IsEnglish ? "failed - " : "失败 -") + ex.Message; }
        var text = label + ": " + (Ui.IsEnglish ? "deleted " : "已删 ") + deleted
            + (Ui.IsEnglish ? " files" : " 个文件");
        if (stuck.Count > 0)
            text += (Ui.IsEnglish ? ", STILL LOCKED: " : "，仍被占用：") + string.Join(", ", stuck.Take(4))
                  + (stuck.Count > 4 ? " +" + (stuck.Count - 4) : string.Empty);
        return text;
    }

    /// <summary>重置易远传各文件夹的视图状态（视图模式 / 列 / 分组）。</summary>
    private void OnResetViewBags(object sender, RoutedEventArgs e)
    {
        int nodes = ResetErfViewBags();
        string body = nodes < 0
            ? (Ui.IsEnglish ? "Cannot open the shell bag registry key." : "打不开注册表里的 shell bag 位置。")
            : Ui.IsEnglish
                ? $"Removed {nodes} Explorer view-state entries for ERF folders.\nClose the remote folder windows and open them again."
                : $"已清掉 {nodes} 处易远传文件夹的视图状态（Explorer 的 BagMRU/Bags）。\n关掉那些远程文件夹窗口再重新打开即可回到默认视图。";
        ShowResult(Ui.IsEnglish ? "Reset folder views" : "重置文件夹视图", body);
    }

    /// <summary>删掉 Explorer 为**我们这一棵命名空间**存的视图状态。
    /// 为什么必须做这件事：IFolderViewSettings::GetViewMode 只在"该文件夹没有 bag"时才被问，
    /// 一旦某次建视图赶上了数据未到位（冷目录/空列表那一刻），那份降级状态就被钉住，
    /// 之后每次打开都按它恢复 —— 用户报的"初次打开、没改过视图却被固定成非详细信息视图"
    /// 与 "(未指定)" 分组都是这个来源。范围严格限定在我们的 CLSID 子树，不碰本地文件夹。</summary>
    private static int ResetErfViewBags()
    {
        const string ErfClsid = "{c816ce0e-728c-4fc9-98e5-d0b35b384597}";
        try
        {
            using var shell = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell", writable: true);
            using var bagMru = shell?.OpenSubKey("BagMRU", writable: true);
            using var bags = shell?.OpenSubKey("Bags", writable: true);
            if (bagMru is null) return -1;

            var bagIds = new List<string>();
            foreach (var top in bagMru.GetSubKeyNames())
            {
                using var node = bagMru.OpenSubKey(top);
                if (node is null) continue;
                var path = node.GetValue("Path") as string ?? string.Empty;
                if (!path.Contains(ErfClsid, StringComparison.OrdinalIgnoreCase)) continue;
                CollectBagIds(node, bagIds);
                bagMru.DeleteSubKeyTree(top, throwOnMissingSubKey: false);
            }
            if (bags is not null)
                foreach (var id in bagIds.Distinct())
                    bags.DeleteSubKeyTree(id, throwOnMissingSubKey: false);
            return bagIds.Count;
        }
        catch { return -1; }
    }

    private static void CollectBagIds(Microsoft.Win32.RegistryKey key, List<string> into)
    {
        if (key.GetValue("BagID") is int id) into.Add(id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var child in key.GetSubKeyNames())
        {
            using var sub = key.OpenSubKey(child);
            if (sub is not null) CollectBagIds(sub, into);
        }
    }

    private void ShowResult(string title, string body) =>
        System.Windows.MessageBox.Show(this, body, title,
            System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);

    private void BrowseFolder(System.Windows.Controls.TextBox target, string description)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = description,
            SelectedPath = target.Text.Trim(),
            UseDescriptionForTitle = true,
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK) target.Text = dlg.SelectedPath;
    }

    // ── 文件关联 ────────────────────────────────────────────────────────────
    private const string TicketExt = ".erfdl";
    private const string TicketProgId = "ERF.TransferTicket";

    private void RefreshAssocStatus()
    {
        string? cmd = null;
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"Software\Classes\{TicketProgId}\shell\open\command");
            cmd = k?.GetValue("") as string;
        }
        catch { }
        AssocStatusText.Text = string.IsNullOrWhiteSpace(cmd)
            ? (Ui.IsEnglish ? "Status: not associated yet." : "当前状态：尚未关联。")
            : (Ui.IsEnglish ? $"Status: {cmd}" : $"当前状态：{cmd}");
    }

    private void OnReassociate(object sender, RoutedEventArgs e)
    {
        try
        {
            string exe = Environment.ProcessPath ?? "";
            if (string.IsNullOrWhiteSpace(exe))
                throw new InvalidOperationException(Ui.IsEnglish ? "Cannot determine the program path." : "无法确定程序路径。");
            using (var ext = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"Software\Classes\{TicketExt}"))
                ext.SetValue("", TicketProgId, Microsoft.Win32.RegistryValueKind.String);
            using (var prog = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"Software\Classes\{TicketProgId}"))
                prog.SetValue("", Ui.IsEnglish ? "ERF transfer ticket" : "易远传 传输票据", Microsoft.Win32.RegistryValueKind.String);
            using (var cmd = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"Software\Classes\{TicketProgId}\shell\open\command"))
                cmd.SetValue("", $"\"{exe}\" --open-ticket \"%1\"", Microsoft.Win32.RegistryValueKind.String);
            // 让资源管理器立刻重新读取关联（否则要等它自己刷新）
            SHChangeNotify(ShcneAssocChanged, ShcnfIdList, IntPtr.Zero, IntPtr.Zero);
            RefreshAssocStatus();
            System.Windows.MessageBox.Show(
                Ui.IsEnglish ? "The .erfdl association has been re-registered." : ".erfdl 关联已重新注册。",
                Ui.T("Settings"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                (Ui.IsEnglish ? "Failed to register .erfdl: " : "注册 .erfdl 关联失败：") + ex.Message,
                Ui.T("Settings"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private const int ShcneAssocChanged = 0x08000000;
    private const uint ShcnfIdList = 0x0000;

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    private static int ParseInt(string text, int fallback) =>
        int.TryParse(text.Trim(), out int v) ? v : fallback;

    /// <summary>把用户输入夹到合法区间。并发数是共享预算，越界值会让 SiteGate 的命名
    /// 信号量与实际请求数不一致（Named 构造直接抛），所以必须在写盘前夹住，
    /// 不能等到传输时才失败。</summary>
    private static int Clamp(int v, int min, int max) => v < min ? min : (v > max ? max : v);

    private void OnSave(object sender, RoutedEventArgs e)
    {        Settings.WinScpPath = WinScpPathBox.Text.Trim();
        Settings.MetadataCachePath = MetadataCachePathBox.Text.Trim();
        Settings.FileCachePath = FileCachePathBox.Text.Trim();
        Settings.EditorPath = EditorPathBox.Text.Trim();
        Settings.DownloadDir = DownloadDirBox.Text.Trim();
        Settings.UseTransferTicket = TicketModeCheck.IsChecked == true;
        SaveWslFlags();   // WSL 那两项走注册表原键名，见文件上方注释
        Settings.DirCacheTtlMinutes = ParseInt(DirCacheTtlBox.Text, Settings.DirCacheTtlMinutes);
        Settings.DirCacheDiskMaxAgeHours = ParseInt(DirCacheDiskBox.Text, Settings.DirCacheDiskMaxAgeHours);
        Settings.DirCacheRevalidateSeconds = ParseInt(DirCacheRevalidateBox.Text, Settings.DirCacheRevalidateSeconds);
        Settings.MruRevalidate = MruCheck.IsChecked == true;
        Settings.MruIntervalSeconds = ParseInt(MruIntervalBox.Text, Settings.MruIntervalSeconds);
        Settings.MruMaxDirs = ParseInt(MruMaxBox.Text, Settings.MruMaxDirs);
        Settings.MaxTransfersPerSite = Clamp(ParseInt(TransfersPerSiteBox.Text, Settings.MaxTransfersPerSite), 1, 16);
        Settings.MaxFilesPerBatch = Clamp(ParseInt(FilesPerBatchBox.Text, Settings.MaxFilesPerBatch), 1, 32);
        Settings.ExplorerLanguage = (ExplorerLanguageBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "zh-CN";
        Settings.ServiceLanguage = (ServiceLanguageBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "zh-CN";
        Settings.DefaultViewMode = (DefaultViewBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "details";
        Settings.SizeFormat = (SizeFormatBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";
        Settings.TimeDisplayMode = (TimeDisplayBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "local";
        Settings.Terminal = AppSettings.NormalizeTerminal((TerminalBox.SelectedItem as ComboBoxItem)?.Tag as string);
        // 「其他」页里只有开机自启需要随保存落盘（Codex 开关自己即时执行）。
        // 单独 try：注册表被策略锁住时不该连累其它设置一起保存失败。
        try
        {
            SelfIntegration.SetStartupEnabled(StartupCheck.IsChecked == true);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                (Ui.IsEnglish ? "Could not update the sign-in startup entry: " : "开机自启设置失败：") + ex.Message,
                Ui.IsEnglish ? "Settings" : "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        try
        {
            Settings.Save();
            // 并发预算在读取侧有 30s 进程内缓存；用户刚点保存就让下一次读刷新，
            // 免得"改了没反应"要等半分钟（本进程内 SiteGate.MaxPerSite 是
            // static readonly，新预算对**新发起**的传输自然生效）。
            ExplorerRemoteFs.Utils.TransferConcurrency.InvalidateCache();
            DialogResult = true;
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show((Ui.IsEnglish ? "Unable to save settings: " : "保存设置失败：") + ex.Message,
                Ui.IsEnglish ? "Settings" : "设置", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
