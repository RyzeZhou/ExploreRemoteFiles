namespace ExplorerRemoteFs.Utils;

/// <summary>
/// 文件改名/落盘的小工具。File.Move(overwrite) 在"刚写完就改名"的时序上有一个
/// Windows 侧特有坑：目标或临时文件被**别的 Windows 程序**以不带 FILE_SHARE_DELETE
/// 的方式打开着，MoveFileEx 立刻报 IOException（ERROR_SHARING_VIOLATION）。
/// 实测主嫌疑是杀软实时扫描刚落盘的大文件（2026-10-04 取证：218MB 上传 100% 处
/// 死于最后一步改名；Linux 侧持有 fd 不阻塞，POSIX 语义照常成功）。
/// 对策：只对共享/锁冲突类错误做有界退避重试，把扫描期让过去；其它错误
/// （磁盘满、路径不存在……）原样立刻抛，不掩误。
/// </summary>
public static class FileOps
{
    private const int ERROR_SHARING_VIOLATION = unchecked((int)0x80070020);
    private const int ERROR_LOCK_VIOLATION = unchecked((int)0x80070021);

    /// <summary>File.Move(source, target, overwrite) + 共享冲突退避重试。
    /// 默认 4 次尝试、间隔 1s/2s/4s（≈7s：足够常规 AV 扫完一个中等文件）。
    /// 重试期间 <paramref name="token"/> 取消即抛 OperationCanceledException。
    /// 重试用尽仍冲突 → IOException，消息点名两个嫌疑路径。</summary>
    public static void MoveWithRetry(string source, string target,
                                     CancellationToken token = default, int attempts = 4)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(source, target, overwrite: true);
                return;
            }
            catch (IOException ex) when ((ex.HResult == ERROR_SHARING_VIOLATION ||
                                          ex.HResult == ERROR_LOCK_VIOLATION) && attempt < attempts)
            {
                int delayMs = 1000 << (attempt - 1);          // 1s / 2s / 4s
                if (token.WaitHandle != null)
                {
                    if (token.WaitHandle.WaitOne(delayMs)) token.ThrowIfCancellationRequested();
                }
                else Thread.Sleep(delayMs);
            }
            catch (IOException ex) when (ex.HResult == ERROR_SHARING_VIOLATION ||
                                         ex.HResult == ERROR_LOCK_VIOLATION)
            {
                throw new IOException(
                    $"改名失败：{target} 仍被另一进程占用（重试 {attempts} 次未果）。" +
                    $"常见嫌疑：杀软实时扫描刚写完的文件；或目标/临时文件被其它程序打开。临时文件：{source}", ex);
            }
        }
    }
}
