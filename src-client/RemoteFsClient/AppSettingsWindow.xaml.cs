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
        NavDownload.Content = Ui.IsEnglish ? "Downloads" : "下载";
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
        TransfersPerSiteLabel.Text = Ui.IsEnglish ? "Transfers per site (1-16)" : "每站点并发任务数（1-16）";
        FilesPerBatchLabel.Text = Ui.IsEnglish ? "Files per batch (1-32)" : "批量内并发文件数（1-32）";
        ConcurrencyHintText.Text = Ui.IsEnglish
            ? "Two independent limits. 'Transfers per site' caps how many separate jobs run at once "
              + "(one job = one file or one whole folder tree). 'Files per batch' caps how many files "
              + "inside one tree transfer in parallel — raise it when a single connection can't saturate "
              + "the link, but too high can hit the server's per-user session limit.\n\n"
              + "1 disables that level of concurrency (serial). Changes take effect for newly started "
              + "transfers; running ones keep their current budget."
            : "这是两个独立的限制：「每站点并发任务数」限制同时进行的任务数（一个任务 = 一个文件或一整棵目录树）；"
              + "「批量内并发文件数」限制一棵树里同时传几份文件 —— 单连接跑不满带宽时调大它，但调太高可能撞上"
              + "服务器的单用户会话数上限。\n\n"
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

    private void OnNavChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SectionGeneral is null) return;   // XAML 还没加载完
        SectionGeneral.Visibility = NavList.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        SectionCaches.Visibility = NavList.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        SectionDownload.Visibility = NavList.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        SectionAssoc.Visibility = NavList.SelectedIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
        SectionWsl.Visibility = NavList.SelectedIndex == 4 ? Visibility.Visible : Visibility.Collapsed;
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
