namespace ExplorerRemoteFs.Config;

/// <summary>
/// 一个远程连接配置（对应探索计划 §4 P5：Location 模型）。
/// </summary>
public sealed class ConnectionConfig
{
    /// <summary>显示名（出现在 Explorer 导航中）。</summary>
    public string Name { get; set; } = "New Server";

    /// <summary>协议类型：sftp / ftp / ftps / erf（ERF-Proto，基于 SSH）。</summary>
    public string Type { get; set; } = "sftp";

    /// <summary>主机名或 IP。</summary>
    public string Host { get; set; } = "localhost";

    /// <summary>端口（null 时按协议默认：SFTP=22，FTP=21）。</summary>
    public int? Port { get; set; }

    /// <summary>用户名。</summary>
    public string Username { get; set; } = "";

    /// <summary>密码（仅本机 JSON 存储）。</summary>
    public string? Password { get; set; }

    /// <summary>可选私钥路径（SFTP）。</summary>
    public string? PrivateKeyPath { get; set; }

    /// <summary>浏览起点（默认 "/"）。</summary>
    public string StartPath { get; set; } = "/";

    /// <summary>FTP/FTPS 文件名编码：默认强制 UTF-8；关闭后由服务器自动协商。</summary>
    public bool FtpUseUtf8 { get; set; } = true;

    /// <summary>
    /// 该站点的默认终端程序（「在此打开终端」用）：null/空 = 跟随全局设置；
    /// 取值 wt / powershell / vscode。仅对 SFTP（SSH）站点有意义。
    /// </summary>
    public string? Terminal { get; set; }

    /// <summary>
    /// 绑定的现有 SSH 配置 Host 别名（%USERPROFILE%\.ssh\config 里的 Host）。
    /// 绑定时已校验主机/端口/用户名与站点一致，避免登错机器或用户。
    /// null/空 = 未绑定（调用方按主机+端口+用户名自动匹配，或用受管配置）。
    /// </summary>
    public string? SshHostAlias { get; set; }

    /// <summary>
    /// 列顺序：9 个数字（0..8 的排列），第 i 位 = 显示列号 i 对应的语义属性号
    /// （0=名称 1=类型 2=大小 3=修改时间 4=权限 5=所有者 6=所有者ID 7=组 8=组ID）。
    /// null/空 = 默认 "012345678"。
    /// 注意：本类还被 CLI 的 add/编辑流程整体 Load→Save 回写（见 CmdAdd），
    /// 新增站点字段必须同时加到这里，否则会被静默丢掉。
    /// </summary>
    public string? ColumnOrder { get; set; }

    /// <summary>
    /// 服务器时区偏移（分钟，东八区 = 480）；null = 未探测/未指定。
    /// FTP 的 LIST 只给"服务器本地时间"的字面值，协议不带时区，必须靠它换算成绝对时刻；
    /// SFTP 的 Unix 秒本身是绝对时刻，此值只影响「按服务器时区显示」这一口径。
    /// 探测结果由站点编辑窗口 / CLI 写回这里。
    /// </summary>
    public int? ServerUtcOffsetMinutes { get; set; }

    /// <summary>
    /// SFTP 传输连接（上传/下载专用）的逐操作超时秒数；null = 用默认 300 秒。
    /// 2026-11-28 修复：原先写死 15s，NAS 侧中途停顿超过 15s 即报
    /// "Operation has timed out"（502MB 大文件在 ~44s 处必失败，而 219MB/5.3s 正常）。
    /// 元数据连接仍用 15s 快速失败，不影响浏览；此值只放宽长传输的逐读等待。
    /// 语义是"等待单个 SFTP 响应的上限"，不是整个传输的总时限——正常传输速度不受影响。
    /// </summary>
    public int? SftpTransferTimeoutSeconds { get; set; }

    /// <summary>
    /// FTP 传输连接（整目录递归枚举 + 批量下载专用）的读取超时秒数；null = 默认 120 秒。
    /// 2026-12-05 与 SftpTransferTimeoutSeconds 同一动机，但针对 FTP 的另一个坑：
    /// 浏览连接用 15s 快速失败是对的，可它同时被递归下载复用 —— 大目录一次 LIST
    /// 超过 15s 就抛 IOException，而旧实现把它吞成空列表，整棵子树静默丢失
    /// （用户现象：目录建了、文件没下、诊断无异常）。传输档给足预算，浏览仍 15s。
    /// </summary>
    public int? FtpTransferTimeoutSeconds { get; set; }

    public int EffectivePort => Port ?? (IsSshType ? 22 : 21);

    /// <summary>基于 SSH 的协议（sftp* / erf）：默认端口 22，具备 SSH shell 通道。</summary>
    public bool IsSshType => Type.StartsWith("sftp", StringComparison.OrdinalIgnoreCase)
                             || Type.Equals("erf", StringComparison.OrdinalIgnoreCase);
}
