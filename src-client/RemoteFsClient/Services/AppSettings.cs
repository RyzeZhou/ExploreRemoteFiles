using Microsoft.Win32;
using System.IO;

namespace RemoteFsClient.Services;

/// <summary>Per-user application settings shared by the tray manager and the Explorer extension.</summary>
public sealed class AppSettings
{
    private const string RegistryPath = @"Software\ExplorerRemoteFs";
    public string WinScpPath { get; set; } = "";
    public string ExplorerLanguage { get; set; } = "zh-CN";
    public string ServiceLanguage { get; set; } = "zh-CN";
    public string MetadataCachePath { get; set; } = DefaultMetadataCachePath;
    public string FileCachePath { get; set; } = DefaultFileCachePath;
    /// <summary>Executable used for remote Edit/New file. Empty means Notepad.</summary>
    public string EditorPath { get; set; } = "notepad.exe";
    /// <summary>Explorer folder default view: icons | list | details | tiles | content.</summary>
    public string DefaultViewMode { get; set; } = "details";
    /// <summary>File-size column format: "auto" (Linux -h style) or "kb" (Windows style).</summary>
    public string SizeFormat { get; set; } = "auto";

    /// <summary>修改时间的显示口径：local（默认）/ server / utc。
    /// 与扩展 DLL 读的是**同一个注册表值**：HKCU\Software\ExplorerRemoteFs\TimeDisplayMode。</summary>
    public string TimeDisplayMode { get; set; } = "local";

    /// <summary>
    /// Default terminal program for the Explorer "Open terminal here" command:
    /// wt | powershell | vscode. Sites may override this individually (connections.json: Terminal).
    /// Stored in HKCU\Software\ExplorerRemoteFs\Terminal — the same value the shell extension reads.
    /// </summary>
    public string Terminal { get; set; } = "wt";

    /// <summary>菜单「下载」的默认目录（"即点即下"，不再弹保存对话框）。
    /// 与扩展 DLL 读的是**同一个注册表值**：HKCU\Software\ExplorerRemoteFs\DownloadDir。</summary>
    public string DownloadDir { get; set; } = DefaultDownloadDir;

    /// <summary>Ctrl+C 产出「传输票据」(.erfdl) 而不是文件载荷 —— 双击票据才真正下载到
    /// 票据所在目录。与扩展 DLL 读的是同一个注册表值：UseTransferTicket（DWORD）。</summary>
    public bool UseTransferTicket { get; set; }

    /// <summary>目录快照内存新鲜期（分钟）。与扩展 DLL 读的是同一个注册表值：DirCacheTtlMinutes（DWORD）。</summary>
    public int DirCacheTtlMinutes { get; set; } = 5;
    /// <summary>磁盘快照可用于首屏的上限（小时）。注册表值：DirCacheDiskMaxAgeHours（DWORD）。</summary>
    public int DirCacheDiskMaxAgeHours { get; set; } = 24;
    /// <summary>首屏快照超龄多少秒就后台强制重验；0 = 关闭自动重验。注册表值：DirCacheRevalidateSeconds（DWORD）。</summary>
    public int DirCacheRevalidateSeconds { get; set; } = 60;
    /// <summary>MRU 静默重验总开关。注册表值：MruRevalidate（DWORD）。</summary>
    public bool MruRevalidate { get; set; } = true;
    /// <summary>MRU 重验间隔（秒）。注册表值：MruIntervalSeconds（DWORD）。</summary>
    public int MruIntervalSeconds { get; set; } = 120;
    /// <summary>MRU 最多跟踪几个目录。注册表值：MruMaxDirs（DWORD）。</summary>
    public int MruMaxDirs { get; set; } = 8;

    /// <summary>每个站点同时进行的传输<strong>任务</strong>数（1–16，默认 3）。一个任务 = 一个
    /// 文件或一整棵目录树。与 CLI / 服务共用的 SiteGate 读同一个注册表值
    /// <c>MaxTransfersPerSite</c>（DWORD）；环境变量 ERF_SITE_CONCURRENCY 优先级更高（运维后门）。</summary>
    public int MaxTransfersPerSite { get; set; } = 3;

    /// <summary>批量操作（整棵目录树）内同时传输的<strong>文件</strong>数（1–32，默认 4）。
    /// 注册表值：<c>MaxFilesPerBatch</c>（DWORD）。1 = 串行（历史行为）。
    /// 与上面是<strong>两个维度</strong>：前者限"同时几棵树 / 几个单文件"，后者限"一棵树里
    /// 几份文件同时传"。只有前者没有后者，批量吞吐提不上去（单流跑不满带宽）。</summary>
    public int MaxFilesPerBatch { get; set; } = 4;

    public static string DefaultMetadataCachePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ExplorerRemoteFs", "MetadataCache");
    public static string DefaultFileCachePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ExplorerRemoteFs", "FileCache");
    public static string DefaultDownloadDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    public static AppSettings Load()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryPath);
            return new AppSettings
            {
                WinScpPath = key?.GetValue("WinScpPath") as string ?? "",
                ExplorerLanguage = NormalizeLanguage(key?.GetValue("ExplorerLanguage") as string),
                ServiceLanguage = NormalizeLanguage(key?.GetValue("ServiceLanguage") as string),
                MetadataCachePath = NormalizeDirectory(key?.GetValue("MetadataCachePath") as string, DefaultMetadataCachePath),
                FileCachePath = NormalizeDirectory(key?.GetValue("FileCachePath") as string, DefaultFileCachePath),
                EditorPath = NormalizeEditorPath(key?.GetValue("EditorPath") as string),
                DefaultViewMode = NormalizeViewMode(key?.GetValue("DefaultViewMode") as string),
                SizeFormat = NormalizeSizeFormat(key?.GetValue("SizeFormat") as string),
                TimeDisplayMode = NormalizeTimeDisplayMode(key?.GetValue("TimeDisplayMode") as string),
                Terminal = NormalizeTerminal(key?.GetValue("Terminal") as string),
                DownloadDir = NormalizeDirectory(key?.GetValue("DownloadDir") as string, DefaultDownloadDir),
                UseTransferTicket = Convert.ToInt32(key?.GetValue("UseTransferTicket") ?? 0) != 0,
                DirCacheTtlMinutes = ClampInt(key?.GetValue("DirCacheTtlMinutes"), 5, 1, 1440),
                DirCacheDiskMaxAgeHours = ClampInt(key?.GetValue("DirCacheDiskMaxAgeHours"), 24, 1, 720),
                DirCacheRevalidateSeconds = ClampInt(key?.GetValue("DirCacheRevalidateSeconds"), 60, 0, 3600),
                MruRevalidate = Convert.ToInt32(key?.GetValue("MruRevalidate") ?? 1) != 0,
                MruIntervalSeconds = ClampInt(key?.GetValue("MruIntervalSeconds"), 120, 30, 3600),
                MruMaxDirs = ClampInt(key?.GetValue("MruMaxDirs"), 8, 1, 32),
                MaxTransfersPerSite = ClampInt(key?.GetValue("MaxTransfersPerSite"), 3, 1, 16),
                MaxFilesPerBatch = ClampInt(key?.GetValue("MaxFilesPerBatch"), 4, 1, 32),
            };
        }
        catch { return new AppSettings(); }
    }

    public void Save()
    {
        using var key = Registry.CurrentUser.CreateSubKey(RegistryPath)
            ?? throw new InvalidOperationException("Unable to open the ExplorerRemoteFs settings registry key.");
        key.SetValue("WinScpPath", WinScpPath ?? "", RegistryValueKind.String);
        key.SetValue("ExplorerLanguage", NormalizeLanguage(ExplorerLanguage), RegistryValueKind.String);
        key.SetValue("ServiceLanguage", NormalizeLanguage(ServiceLanguage), RegistryValueKind.String);
        MetadataCachePath = NormalizeDirectory(MetadataCachePath, DefaultMetadataCachePath); Directory.CreateDirectory(MetadataCachePath);
        FileCachePath = NormalizeDirectory(FileCachePath, DefaultFileCachePath); Directory.CreateDirectory(FileCachePath);
        key.SetValue("MetadataCachePath", MetadataCachePath, RegistryValueKind.String);
        key.SetValue("FileCachePath", FileCachePath, RegistryValueKind.String);
        EditorPath = NormalizeEditorPath(EditorPath);
        key.SetValue("EditorPath", EditorPath, RegistryValueKind.String);
        key.SetValue("DefaultViewMode", NormalizeViewMode(DefaultViewMode), RegistryValueKind.String);
        key.SetValue("SizeFormat", NormalizeSizeFormat(SizeFormat), RegistryValueKind.String);
        key.SetValue("TimeDisplayMode", NormalizeTimeDisplayMode(TimeDisplayMode), RegistryValueKind.String);
        key.SetValue("Terminal", NormalizeTerminal(Terminal), RegistryValueKind.String);
        DownloadDir = NormalizeDirectory(DownloadDir, DefaultDownloadDir); Directory.CreateDirectory(DownloadDir);
        key.SetValue("DownloadDir", DownloadDir, RegistryValueKind.String);
        key.SetValue("UseTransferTicket", UseTransferTicket ? 1 : 0, RegistryValueKind.DWord);
        key.SetValue("DirCacheTtlMinutes", ClampInt(DirCacheTtlMinutes, 5, 1, 1440), RegistryValueKind.DWord);
        key.SetValue("DirCacheDiskMaxAgeHours", ClampInt(DirCacheDiskMaxAgeHours, 24, 1, 720), RegistryValueKind.DWord);
        key.SetValue("DirCacheRevalidateSeconds", ClampInt(DirCacheRevalidateSeconds, 60, 0, 3600), RegistryValueKind.DWord);
        key.SetValue("MruRevalidate", MruRevalidate ? 1 : 0, RegistryValueKind.DWord);
        key.SetValue("MruIntervalSeconds", ClampInt(MruIntervalSeconds, 120, 30, 3600), RegistryValueKind.DWord);
        key.SetValue("MruMaxDirs", ClampInt(MruMaxDirs, 8, 1, 32), RegistryValueKind.DWord);
        key.SetValue("MaxTransfersPerSite", ClampInt(MaxTransfersPerSite, 3, 1, 16), RegistryValueKind.DWord);
        key.SetValue("MaxFilesPerBatch", ClampInt(MaxFilesPerBatch, 4, 1, 32), RegistryValueKind.DWord);
    }

    private static int ClampInt(object? value, int fallback, int min, int max)
    {
        int v;
        try { v = Convert.ToInt32(value ?? fallback); } catch { v = fallback; }
        if (v < min) v = min;
        if (v > max) v = max;
        return v;
    }

    public static string NormalizeDirectory(string? path, string fallback)
    {
        try { return string.IsNullOrWhiteSpace(path) ? fallback : Path.GetFullPath(path.Trim()); } catch { return fallback; }
    }

    public static string NormalizeEditorPath(string? path) =>
        string.IsNullOrWhiteSpace(path) ? "notepad.exe" : path.Trim();

    /// <summary>时间显示口径：local = 本地时区（默认）；server = 服务器时区
    /// （站点未探测到偏移时退回本地）；utc = UTC+0。
    /// 规则与扩展 DLL 的 <c>TimeDisplay.h</c> 一致 —— 两边共用同一个注册表值。</summary>
    public static string NormalizeTimeDisplayMode(string? mode) => (mode ?? "").Trim().ToLowerInvariant() switch
    {
        "utc" => "utc",
        "server" => "server",
        _ => "local",
    };

    /// <summary>icons | list | details | tiles | content; anything else falls back to details.</summary>
    public static string NormalizeViewMode(string? mode) => (mode ?? "").Trim().ToLowerInvariant() switch    {
        "icons" => "icons",
        "list" => "list",
        "tiles" => "tiles",
        "content" => "content",
        _ => "details",
    };

    /// <summary>大小口径：auto = 1024 进制 + KB/MB（Windows 口径，默认）；kb = 整 KB；
    /// si = 1000 进制 + kB/MB（Nautilus、<c>ls --si</c>）；iec = 1024 + KiB/MiB（严格 IEC）。
    /// 规则与扩展 DLL 的 <c>SizeFormat.h</c> 一致 —— 两边共用同一个注册表值。</summary>
    public static string NormalizeSizeFormat(string? format) => (format ?? "").Trim().ToLowerInvariant() switch
    {
        "kb" => "kb",
        "si" => "si",
        "iec" => "iec",
        _ => "auto",
    };

    /// <summary>当前口径（给传输队列等显示用）。</summary>
    public static ExplorerRemoteFs.Utils.SizeFormatMode CurrentSizeMode =>
        ExplorerRemoteFs.Utils.SizeFormat.Parse(Load().SizeFormat);

    /// <summary>wt (Windows Terminal) | powershell (console) | vscode (Remote-SSH).</summary>
    public static string NormalizeTerminal(string? value) => (value ?? "").Trim().ToLowerInvariant() switch
    {
        "powershell" or "pwsh" => "powershell",
        "vscode" or "code" => "vscode",
        _ => "wt",
    };

    public static string NormalizeLanguage(string? language) =>
        string.Equals(language, "en-US", StringComparison.OrdinalIgnoreCase) ? "en-US" : "zh-CN";
}

public static class Ui
{
    private static string _language = "zh-CN";

    private static readonly IReadOnlyDictionary<string, (string Zh, string En)> Text =
        new Dictionary<string, (string, string)>
        {
            ["AppTitle"] = ("易远传 - 远程站点管理", "Explorer Remote Files - Site Manager"),
            ["ApplicationSettingsTitle"] = ("易远传 - 应用设置", "Explorer Remote Files - Application settings"),
            ["EditSiteTitle"] = ("易远传 - 编辑站点", "Explorer Remote Files - Edit site"),
            ["New"] = ("新建站点", "New site"), ["Edit"] = ("编辑", "Edit"), ["Delete"] = ("删除", "Delete"),
            ["Settings"] = ("设置", "Settings"), ["Test"] = ("测试连接", "Test connection"),
            ["SiteDetails"] = ("站点详情", "Site details"), ["SiteSettings"] = ("站点设置", "Site settings"),
            ["Name"] = ("名称", "Name"), ["Protocol"] = ("协议", "Protocol"), ["HostPort"] = ("主机:端口", "Host: port"),
            ["Username"] = ("用户名", "Username"), ["StartPath"] = ("起始路径", "Start path"), ["Password"] = ("密码", "Password"),
            ["WinScpSite"] = ("WinSCP 站点", "WinSCP site"), ["TestResult"] = ("连接测试结果", "Connection test result"),
            ["SiteSettingsHelp"] = ("站点的连接与传输选项在编辑窗口中管理。", "Manage this site's connection and transfer options in the editor."),
            ["FtpEncoding"] = ("FTP 文件名编码", "FTP file-name encoding"), ["ForceUtf8"] = ("强制 UTF-8（推荐）", "Force UTF-8 (recommended)"),
            ["EditSiteSettings"] = ("编辑站点设置", "Edit site settings"),
            ["ApplicationSettings"] = ("应用设置", "Application settings"), ["WinScpBackend"] = ("WinSCP 后端", "WinSCP backend"),
            ["TimeDisplay"] = ("修改时间显示", "Modified time display"),
            ["ServerTimeZone"] = ("服务器时区", "Server time zone"),
            ["ProbeTimeZone"] = ("自动探测", "Auto detect"),
            ["WinScpPath"] = ("WinSCP.com 路径", "WinSCP.com path"), ["Browse"] = ("浏览...", "Browse..."),
            ["MetadataCachePath"] = ("元数据缓存目录", "Metadata cache directory"), ["FileCachePath"] = ("文件缓存目录", "File cache directory"),
            ["DefaultEditor"] = ("默认编辑器", "Default editor"),
            ["CacheDirectoryHint"] = ("元数据缓存保存目录列表和属性快照；文件缓存用于打开、编辑及跨站点复制的临时文件。保存后请重新打开 Explorer 窗口。", "Metadata cache stores directory listings and property snapshots; file cache stages Open, Edit, and cross-site copies. Reopen Explorer windows after saving."),
            ["ExplorerLanguage"] = ("Explorer 扩展显示语言", "Explorer extension language"),
            ["ServiceLanguage"] = ("服务程序界面语言", "Service program language"),
            ["RestartExplorerHint"] = ("Explorer 的菜单文字会在下次打开菜单时更新；如仍显示旧文字，请重启 Explorer。", "Explorer menu text updates when the menu is reopened; restart Explorer if old text remains."),
            ["Save"] = ("保存", "Save"), ["Cancel"] = ("取消", "Cancel"), ["Close"] = ("关闭", "Close"),
            ["Ready"] = ("就绪", "Ready"), ["SelectSite"] = ("请先选择站点", "Select a site first"),
            ["Testing"] = ("正在测试连接…", "Testing connection…"), ["TestSuccess"] = ("连接成功", "Connection succeeded"), ["TestFailed"] = ("连接失败", "Connection failed"),
            ["Saved"] = ("已保存", "Saved"), ["Deleted"] = ("已删除", "Deleted"),
            ["PasswordSaved"] = ("已保存（Windows 凭据管理器）", "Saved (Windows Credential Manager)"), ["PasswordMissing"] = ("未保存", "Not saved"),
            ["SharedYes"] = ("是（与 WinSCP 同名站点）", "Yes (same name as a WinSCP site)"), ["SharedNo"] = ("否", "No"),
            ["Confirm"] = ("确认", "Confirm"), ["DeletePrompt"] = ("删除站点「{0}」？（凭据管理器中的密码一并删除）", "Delete site '{0}'? Its stored password will also be removed."),
            ["AppName"] = ("易远传", "Explorer Remote Files"),
            ["TrayIdle"] = ("就绪", "Ready"),
            ["TrayTransferring"] = ("正在传输 {0} 个文件", "Transferring {0} file(s)"),
            ["TrayTransferError"] = ("传输出错", "Transfer error"),
            ["TrayRemoteProblem"] = ("有站点连接异常", "A site connection is failing"),
            ["SettingsSaved"] = ("应用设置已保存", "Application settings saved"),
            ["TrayManage"] = ("FTP 站点管理...", "FTP site manager..."), ["Exit"] = ("退出", "Exit"),

            // ── 「终端配置」标签页（站点编辑） ──────────────────────────────
            ["SiteTab"] = ("站点", "Site"),
            ["TerminalTab"] = ("终端配置", "Terminal"),
            ["TerminalProgram"] = ("默认终端程序", "Default terminal program"),
            ["TerminalFollowGlobal"] = ("跟随全局设置（{0}）", "Follow global setting ({0})"),
            ["TerminalWt"] = ("Windows Terminal", "Windows Terminal"),
            ["TerminalPwsh"] = ("PowerShell 控制台", "PowerShell console"),
            ["TerminalVsCode"] = ("VS Code（Remote-SSH）", "VS Code (Remote-SSH)"),
            ["TerminalGlobalLabel"] = ("全局默认终端", "Global default terminal"),
            ["TerminalGlobalHint"] = ("站点未单独指定时使用；站点的「终端配置」标签页可逐个覆盖。", "Used when a site does not override it; override per site on the Terminal tab."),
            ["TerminalTabHint"] = ("右键站点或目录 →「在此打开终端」时使用的终端程序。FTP 站点没有 shell 通道，不提供此配置。", "Terminal program used by the context-menu command 'Open terminal here'. FTP sites have no shell channel and are not configurable here."),
            ["SshBinding"] = ("绑定现有 SSH 连接", "Bind an existing SSH connection"),
            ["SshBindingAuto"] = ("自动匹配（按主机 + 端口 + 用户名）", "Automatic (match host + port + user)"),
            ["SshBindingHint"] = ("只列出与本站点主机、端口、用户名完全一致的 SSH 配置，避免登进错误的机器或账号；没有匹配项时会自动新建受管配置。", "Only SSH configs whose host, port, and user match this site are listed, so you never sign in to the wrong machine or account. When nothing matches, a managed entry is created automatically."),
            ["SshBindingExcluded"] = ("已排除 {0} 项主机相同但端口/用户名不同的配置：{1}", "Excluded {0} config(s) with the same host but a different port or user: {1}"),
            ["SshBindingNoConfig"] = ("未找到 %USERPROFILE%\\.ssh\\config，或其中没有可用的主机配置。", "No %USERPROFILE%\\.ssh\\config found, or it contains no usable host entries."),
            ["SshBindingSelected"] = ("已绑定：{0}", "Bound: {0}"),
            ["Refresh"] = ("刷新", "Refresh"),
            ["TerminalNotSshCapable"] = ("仅 SFTP（SSH）站点可配置终端。", "Terminal options apply to SFTP (SSH) sites only."),

            // ── 「列显示」标签页（列顺序自定义） ────────────────────────────
            ["ColumnTab"] = ("列显示", "Columns"),
            ["ColumnHint"] = ("调整该站点在资源管理器里的默认列顺序。注意：资源管理器会按文件夹记住你自己拖过的顺序与列宽，这里的设置只影响「新建或重置后的视图」；最前面的「站点选择」页列固定，不受影响。", "Sets the default column order for this site in Explorer. Explorer remembers the order and widths you drag per folder, so this only affects new or reset views; the site-picker columns are fixed."),
            ["ColumnMoveUp"] = ("上移", "Move up"),
            ["ColumnMoveDown"] = ("下移", "Move down"),
            ["ColumnReset"] = ("恢复默认顺序", "Reset to default"),
            ["ColName"] = ("名称", "Name"),
            ["ColType"] = ("类型", "Type"),
            ["ColSize"] = ("大小", "Size"),
            ["ColModified"] = ("修改时间", "Date modified"),
            ["ColPermissions"] = ("权限", "Permissions"),
            ["ColOwner"] = ("所有者", "Owner"),
            ["ColOwnerId"] = ("所有者 ID（UID）", "Owner ID (UID)"),
            ["ColGroup"] = ("组", "Group"),
            ["ColGroupId"] = ("组 ID（GID）", "Group ID (GID)"),

            // ── 远程操作队列窗口（删除 / 递归改权限） ──────────────────────
            ["OpQueueTitle"] = ("操作队列：{0}", "Operation queue: {0}"),
            ["OpQueueEmpty"] = ("暂无进行中的远程操作。", "No remote operation in progress."),
            ["OpQueueRunning"] = ("{0} 项进行中，已完成 {1} 项。关闭窗口不会取消操作，请对具体条目点「取消」。",
                                  "{0} in progress, {1} finished. Closing this window does not cancel an operation — use Cancel on the entry."),
            ["OpQueueFinished"] = ("全部结束：成功 {0} 项，失败 {1} 项，取消 {2} 项。",
                                   "All finished: {0} succeeded, {1} failed, {2} cancelled."),
            ["OpQueueFailures"] = ("失败明细：{0}", "Failures: {0}"),
            ["OpQueueCannotClose"] = ("还有操作在进行，先取消或等它结束再关闭。",
                                      "Operations are still running. Cancel them or wait before closing."),
            ["OpKindDelete"] = ("删除", "Delete"),
            ["OpKindChmod"] = ("递归改权限", "Recursive permissions"),
            ["OpKindDownload"] = ("下载", "Download"),
            ["OpBatchHeader"] = ("{0} · {1} 个文件", "{0} · {1} files"),
            ["OpCancel"] = ("取消", "Cancel"),
            ["OpCancelAll"] = ("全部取消", "Cancel all"),
            ["OpClose"] = ("关闭", "Close"),
            ["OpCloseBlocked"] = ("关闭（进行中）", "Close (busy)"),
            ["OpQueued"] = ("排队中…", "Queued…"),
            ["OpWaiting"] = ("等待远程连接…", "Waiting for remote connection…"),
            ["OpCancelling"] = ("正在取消…", "Cancelling…"),
            ["OpDone"] = ("已完成", "Completed"),
            ["OpCancelled"] = ("已取消（已改动的部分保留，不回滚）", "Cancelled (already applied changes are kept)"),
            ["OpFailed"] = ("失败：{0}", "Failed: {0}"),
            ["OpStatusDeleted"] = ("已删除 {0} / {1}：{2}", "Deleted {0} of {1}: {2}"),
            ["OpStatusUpdated"] = ("已修改 {0} / {1}：{2}", "Updated {0} of {1}: {2}"),
        };

    public static bool IsEnglish => string.Equals(_language, "en-US", StringComparison.OrdinalIgnoreCase);
    public static void SetLanguage(string? language) => _language = AppSettings.NormalizeLanguage(language);
    public static string T(string key) => Text.TryGetValue(key, out var value) ? (IsEnglish ? value.En : value.Zh) : key;
}
