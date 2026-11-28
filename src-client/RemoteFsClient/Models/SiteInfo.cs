namespace RemoteFsClient.Models;

/// <summary>
/// 站点配置——与 ExplorerRemoteFs.Config.ConnectionConfig 字段兼容，
/// 共享同一份 %APPDATA%\ExplorerRemoteFs\connections.json。
/// 密码不存 JSON，统一放 Windows 凭据管理器（DPAPI）。
/// </summary>
public sealed class SiteInfo
{
    public string Name { get; set; } = "New Server";
    public string Type { get; set; } = "sftp";          // sftp / ftp / ftps / erf
    public string Host { get; set; } = "localhost";
    public int? Port { get; set; }
    public string Username { get; set; } = "";
    public string? Password { get; set; }               // 兼容旧字段；恒为 null
    public string? PrivateKeyPath { get; set; }
    public string StartPath { get; set; } = "/";
    public bool FtpUseUtf8 { get; set; } = true;

    /// <summary>服务器时区偏移（分钟，东八区 = 480）；null = 未探测/未指定。
    /// 与 ExplorerRemoteFs.Config.ConnectionConfig.ServerUtcOffsetMinutes 是同一个 JSON 字段，
    /// 两边必须同时声明 —— CLI 的 Load→Save 会整体回写，缺一处就会被静默丢掉。</summary>
    public int? ServerUtcOffsetMinutes { get; set; }

    /// <summary>站点级默认终端程序：null/空 = 跟随全局；wt / powershell / vscode。</summary>
    public string? Terminal { get; set; }

    /// <summary>绑定的现有 SSH Host 别名（%USERPROFILE%\.ssh\config）；null = 未绑定。</summary>
    public string? SshHostAlias { get; set; }

    /// <summary>
    /// 列顺序：9 个数字（0..8 的排列），第 i 位 = 显示列号 i 对应的语义属性号
    /// （0=名称 1=类型 2=大小 3=修改时间 4=权限 5=所有者 6=所有者ID 7=组 8=组ID）。
    /// null/空 = 默认 "012345678"。非法值由资源管理器侧整体回退默认。
    /// 只影响**新建或重置后的视图**——Explorer 按文件夹记住用户自己拖过的顺序。
    /// </summary>
    public string? ColumnOrder { get; set; }

    /// <summary>本站点是否具备 SSH 通道（SFTP/SCP/ERF 才有 shell 可用）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsSshCapable => Type.StartsWith("sftp", StringComparison.OrdinalIgnoreCase)
                             || Type.StartsWith("scp", StringComparison.OrdinalIgnoreCase)
                             || Type.Equals("erf", StringComparison.OrdinalIgnoreCase);

    [System.Text.Json.Serialization.JsonIgnore]
    public int EffectivePort => Port ?? (IsSshCapable ? 22 : 21);

    public override string ToString() => Name;
}
