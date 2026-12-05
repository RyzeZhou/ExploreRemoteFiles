namespace ExplorerRemoteFs.Providers;

/// <summary>
/// 递归权限修改的结果。<b>Failed &gt; 0 即"部分完成"，调用方不得报成功</b>
/// ——同一类错误（部分完成却报成功）在复制摊平上限上已经犯过一次。
/// </summary>
public sealed record ChmodRecursiveResult(int Dirs, int Files, IReadOnlyList<string> Failures)
{
    public bool Partial => Failures.Count > 0;
    public override string ToString() => $"dirs={Dirs} files={Files} failed={Failures.Count}";
}

/// <summary>
/// 统一文件系统 Provider 接口（探索计划 §4 P2）。
/// 第一版只实现浏览所需的 List；Rename/Delete/SetMetadata 等随 Prototype 2+ 扩展。
/// </summary>
public interface IRemoteFileSystem : IDisposable
{
    /// <summary>确保已连接（连接池复用场景下可能已连接）。</summary>
    void EnsureConnected();

    /// <summary>列出目录内容（不含 . 和 ..）。**浏览语义**：允许为"不打扰用户"而宽容
    /// （读不到时返回空、由浏览入口负责提示），不要用它做传输的目录枚举。</summary>
    IReadOnlyList<RemoteEntry> List(string path);

    /// <summary>严格列举：**传输专用**（整目录下载/上传的递归枚举）。
    ///
    /// 与 <see cref="List"/> 的分工是刻意分开的（2026-12-05 用户拍板）：
    /// 浏览要求"快、不卡、可降级"，传输要求"要么真实完整、要么明确失败"。
    /// 两者共用同一个宽容实现，就会出现"目录建了、文件没下、任务还显示成功"
    /// 的静默截断（FTP 曾把 IOException 吞成空列表）。
    ///
    /// 约定：**真失败必须抛出**，只允许"路径确实不存在"返回空。默认实现回落
    /// <see cref="List"/>——SFTP/WSL/ERF 的 List 本就只吞"路径不存在"，已符合；
    /// FTP 覆写为"断连重连重试一次、仍失败抛出"。
    /// </summary>
    IReadOnlyList<RemoteEntry> ListStrict(string path) => List(path);

    /// <summary>取**单个**条目的属性，不列整个目录 —— 同步扫描需要的只是"这个名字现在的属性"，
    /// 为了一个名字去列一整目录在远程是纯浪费。目标不存在时返回 null（与 List 的"不存在"一致）。</summary>
    RemoteEntry? Stat(string path);

    /// <summary>带预算的属性查询：**只给"双击前快速判定"用**。
    ///
    /// 双击一个可能是悬空链接的条目时，用户要的是"立刻有反应"，不是一个等满 15 秒的沙漏。
    /// 600ms 内判不出目标类型就返回 <see cref="RemoteEntry.SymlinkUnresolved"/>，由调用方
    /// 决定要不要**再问用户**是否继续解析（那时才配得上 15 秒的等待）。
    ///
    /// 默认实现忽略预算（FTP/WSL 没有"跟随链接会卡住"这个问题）；SFTP 家族（含 erf）覆写。</summary>
    RemoteEntry? Stat(string path, TimeSpan probeBudget) => Stat(path);

    /// <summary>设置远程文件的修改时间（UTC）。
    ///
    /// **这是同步正确性的前提**：不改远程 mtime，两端就永远"看起来不一致"，
    /// 于是反复重传、把"没变"误判成"更新"。FTP 走 MFMT（RFC 3659）；
    /// 站点不支持时必须**明确抛出** —— 静默成功会让同步以为时间已经设好，比报错更坏。</summary>
    void SetTimes(string path, DateTime utcLastWrite);

    /// <summary>
    /// 探测服务器时区偏移（分钟）；探测不到返回 null。
    /// 两个协议都不传时区，所以「按服务器时区显示」只能靠它：FTP 用 MDTM(UTC) 与
    /// LIST(服务器本地) 之差反推，SFTP 读 /etc/timezone。站点里手工填的值优先。
    /// </summary>
    int? ProbeServerUtcOffset();

    /// <summary>删除文件或空目录（远程）。</summary>
    void Delete(string path);

    /// <summary>重命名/移动（远程）。</summary>
    void Rename(string from, string to);

    /// <summary>创建目录（远程）。</summary>
    void CreateDirectory(string path);

    /// <summary>创建一个零字节文件；目标已存在时必须失败，不得覆盖。</summary>
    void CreateEmptyFile(string path);

    /// <summary>下载远程文件到本地路径。progress(已传字节, 总字节) 可选；resume 时从断点续传。
    /// token 取消时实现必须**尽快中断**下载并删掉半截文件（服务侧的传输队列靠它取消）。</summary>
    void Download(string remotePath, string localPath, Action<long, long>? progress = null, bool resume = false,
                  CancellationToken token = default);

    /// <summary>把远程文件**直接**写进给定的输出流（不落本地临时文件）。
    /// progress(已传字节, 总字节) 可选；token 取消时尽快中断。
    /// 服务侧的"直传流"（Service → 命名管道 → DLL 的 IStream）靠它 ——
    /// 目标文件由 Explorer 直接写，省掉一次完整拷贝和一份磁盘占用。</summary>
    void DownloadToStream(string remotePath, Stream output, Action<long, long>? progress = null,
                          CancellationToken token = default);

    /// <summary>上传本地文件到远程路径。progress(已传字节, 总字节) 可选；resume 时从断点续传。
    /// token 取消时实现必须**尽快中断**上传（服务侧的传输队列靠它取消）。
    /// waitWhilePaused：每次从本地流读一块之前调用一次，用于**安全地暂停上传** ——
    /// 实现必须保证它跑在传输线程上（SFTP 用 PausableReadStream 包输入流、FTP 用进度回调），
    /// 绝不能放在会话消息线程上阻塞（那会卡死整条连接）。</summary>
    void Upload(string localPath, string remotePath, Action<long, long>? progress = null, bool resume = false,
                CancellationToken token = default, Action? waitWhilePaused = null);

    /// <summary>修改远程权限（chmod；mode 为 8 进制数字，如 640）。</summary>
    void SetPermissions(string path, int mode);

    /// <summary>
    /// 递归修改目录树权限（chmod -R；mode 为 8 进制数字）。
    /// <b>目录与文件都会改</b>；符号链接<b>不跟随</b>（不通过链接改其目标权限）。
    /// 单个条目失败不中断整棵树，结果里带失败清单。
    /// <paramref name="onItem"/> 每处理一个条目回调一次（当前路径），供进度窗口显示；
    /// <paramref name="cancellation"/> 用于「取消」——取消后抛出 OperationCanceledException，
    /// 已改过的条目保持已改状态（不做回滚，与 chmod -R 的语义一致）。
    /// </summary>
    ChmodRecursiveResult SetPermissionsRecursive(string path, int mode,
        Action<string>? onItem = null, CancellationToken cancellation = default);

    /// <summary>
    /// 修改所有者/组（chown/chgrp）。user/group 传 null 表示不修改；数字或名字均可（
    /// 实现层按协议能力处理：SFTP 支持，FTP 一般不支持）。
    /// </summary>
    void SetOwner(string path, string? user, string? group);

    /// <summary>服务器端复制（duplicate：远端到远端，源到目标）。</summary>
    void Copy(string from, string to);

    /// <summary>显示名（日志用）。</summary>
    string DisplayName { get; }
}

/// <summary>协议级整树下载能力（ERF-Proto：LIST_TREE 一次拉整树清单 + BATCH_READ 聚合推流，
/// 省逐目录 List 往返与逐文件下载往返）。仅 erf 站点实现；其它 Provider 走通用的
/// 逐目录 List + 逐文件 Download 路径。这是传输优化，不改变同步语义（哪些文件由清单决定）。</summary>
public interface ITreeTransfer
{
    /// <summary>把远程目录树下载到 localDir。小文件聚合推流、大文件走块路径;
    /// symlink 叶子化跳过、空目录保留。onProgress(已完成文件数, 总文件数)。返回 (成功, 失败)。</summary>
    (int Ok, int Failed) DownloadTree(string remoteDir, string localDir, Action<int, int>? onProgress, CancellationToken token);
}
