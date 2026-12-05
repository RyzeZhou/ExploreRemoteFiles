using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Threading;

namespace RemoteFsClient.Services;

/// <summary>One remote transfer (upload/download), shown in the task window.</summary>
public sealed class TransferTask : INotifyPropertyChanged
{
    public string Id { get; init; } = "";
    public string Direction { get; init; } = "upload";     // upload | download
    /// <summary>Saved-site (server) name this transfer belongs to.</summary>
    public string Server { get; init; } = "";
    public string Name { get; init; } = "";
    public string LocalPath { get; init; } = "";
    public string RemotePath { get; init; } = "";

    /// <summary>分组键：落在同一目录的传输收进一个可折叠组，队列不再是一长条平铺。
    /// 下载看本地目标目录、上传看远程目标目录 —— 也就是用户关心的"这批文件去了哪儿"。
    /// 取不到目录时退化成批号或文件名，保证仍能成组而不是散成一片。</summary>
    public string GroupKey
    {
        get
        {
            string path = Direction == "upload" ? RemotePath : LocalPath;
            if (string.IsNullOrEmpty(path)) path = RemotePath.Length > 0 ? RemotePath : LocalPath;
            int cut = path.LastIndexOfAny(new[] { '/', '\\' });
            if (cut > 0) return path[..cut];
            if (cut == 0) return path[..1];        // 根目录："/" 或 "\"
            return path.Length > 0 ? path : (BatchId.Length > 0 ? BatchId : Name);
        }
    }
    private BatchGroupKey? _group;

    /// <summary>列表分组键：**同一次操作**（一次粘贴 / 一个文件夹）收进一个可折叠组。
    /// 以前是按目标目录分组，可一次粘贴里文件分散到不同子目录，就退化成"一组一个文件"——
    /// 界面上看着像没聚拢（用户截图里那个 (1) 就是）。现在批次号优先，只有拿不到批次号
    /// （老 CLI 不上报）才退回按目录。
    /// 键必须是对象而非字符串：相等性要按批次判，表头要显示人话。</summary>
    public BatchGroupKey Group => _group ??= BuildGroup();

    private BatchGroupKey BuildGroup()
    {
        bool up = Direction == "upload";
        string verb = up ? (Ui.IsEnglish ? "Upload" : "上传") : (Ui.IsEnglish ? "Download" : "下载");
        if (!string.IsNullOrEmpty(BatchId))
        {
            return new BatchGroupKey
            {
                Identity = "b:" + BatchId,
                BatchId = BatchId,
                Label = (Server.Length > 0 ? Server + " · " : "") + verb,
                Detail = GroupKey,      // 组头的灰色小字：这批落到哪个目录
                CancelLabel = Ui.IsEnglish ? "Cancel batch" : "取消整批",
            };
        }
        return new BatchGroupKey
        {
            Identity = "d:" + GroupKey,
            BatchId = "",
            Label = GroupKey,
            Detail = "",
            CancelLabel = "",
        };
    }

    /// <summary>同一次用户操作（一次复制 / 一个文件夹）的批次号：
    /// 取消时按批次一起停 —— 复制引擎取消的语义就是"这次复制不做了"。</summary>
    public string BatchId { get; init; } = "";
    /// <summary>这个任务能不能"暂停"。由复制对话框驱动的直传流（FETCHSTREAM）**不能**：
    /// 暂停会让 Shell 的复制停滞（Explorer 会显示忙碌光标），只能等待或取消。
    /// 我们自己的传输路径（菜单下载 / 复制到… / 上传）可以真暂停。</summary>
    public bool CanPause { get; init; } = true;
    /// <summary>目录/批量任务的进度单位是**文件数**而非字节（服务侧 FETCHDIR/PUTDIR 按文件计数上报）。
    /// 置真后「已传输/速度」按文件口径显示（K=千文件、文件/s），不再误格式化成 KB/字节/s。</summary>
    public bool ProgressInFiles { get; set; }
    /// <summary>CLI process performing the transfer (0 when unknown). Cancel kills it.</summary>
    public int Pid { get; init; }

    private long _done;
    private long _total;
    private long _lastBytes;
    private DateTime _lastAt = DateTime.UtcNow;
    private double _speed;          // bytes/second
    private bool _paused;
    private string _status = "running";
    private string _currentFile = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public string DirectionLabel => Direction switch
    {
        "download" => "↓ 下载",
        "upload" => "↑ 上传",
        "delete" => Ui.IsEnglish ? "⌫ Delete" : "⌫ 删除",
        _ => Direction,
    };
    public string TargetText => Direction == "download" ? LocalPath : RemotePath;
    public bool IsFinished => _status is "done" or "fail" or "cancel";
    public bool IsFailed => _status == "fail";
    public bool IsPaused => _paused;
    public bool IsCancelRequested => _cancelRequested;
    private bool _cancelRequested;

    /// <summary>For a multi-file (batch) job, the file currently being transferred. Empty for single-file jobs and after completion.</summary>
    public string CurrentFile
    {
        get => _currentFile;
        set { _currentFile = value ?? ""; Raise(nameof(CurrentFileText)); }
    }
    public string CurrentFileText => _currentFile;
    public string PauseLabel => _paused ? (Ui.IsEnglish ? "Resume" : "继续") : (Ui.IsEnglish ? "Pause" : "暂停");
    public string CancelLabel => Ui.IsEnglish ? "Cancel" : "取消";

    /// <summary>Reflects the pause gate state (the transfer thread blocks while paused).</summary>
    public void SetPaused(bool paused)
    {
        _paused = paused;
        Raise(nameof(IsPaused));
        Raise(nameof(PauseLabel));
        Raise(nameof(StatusText));
    }

    /// <summary>Cancel = the CLI process was killed; the E frame will never arrive.</summary>
    public void MarkCancelled()
    {
        _status = "cancel";
        _speed = 0;
        Raise(nameof(Percent));
        Raise(nameof(SpeedText));
        Raise(nameof(StatusText));
    }

    public void MarkCancelRequested()
    {
        _cancelRequested = true;
        Raise(nameof(IsCancelRequested));
        Raise(nameof(StatusText));
    }

    public double Percent => _total > 0
        ? (_done >= _total ? 100.0 : Math.Max(0, _done * 100.0 / _total))
        : (IsFinished ? 100.0 : 0.0);

    public string ProgressText => Direction == "delete"
        ? (_total > 0 ? $"{_done} / {_total}" : $"{_done}") + (Ui.IsEnglish ? " items" : " 项")
        : ProgressInFiles
            ? (_total > 0 ? $"{FormatCount(_done)} / {FormatCount(_total)}" : FormatCount(_done))
              + (Ui.IsEnglish ? " files" : " 个文件")
            : (_total > 0 ? $"{Format(_done)} / {Format(_total)}" : Format(_done));

    public string SpeedText => _status == "running" && _speed > 1
        ? (Direction == "delete" ? $"{_speed:0}/s"
            : ProgressInFiles ? (Ui.IsEnglish ? $"{_speed:0} files/s" : $"{_speed:0} 文件/s")
            : Format((long)_speed) + "/s") : "";

    public string StatusText => _status switch
    {
        "done" => "完成",
        "fail" => "失败",
        "cancel" => "已取消",
        _ => _cancelRequested ? (Ui.IsEnglish ? "Cancelling…" : "正在取消…")
             : _paused ? "已暂停" : (Percent > 0 ? $"{Percent:0}%" : "…"),
    };

    public string Failure { get; private set; } = "";

    public void Update(long done, long total)
    {
        DateTime now = DateTime.UtcNow;
        double dt = (now - _lastAt).TotalSeconds;
        if (dt >= 0.4 && done > _lastBytes)
        {
            _speed = (done - _lastBytes) / dt;
            _lastBytes = done;
            _lastAt = now;
        }
        _done = done;
        // One-shot diagnostic for the "green bar never moves" report. A single-file
        // download starts with total=0 (see Program.cs DownloadTracked) and depends
        // entirely on the first progress frame to learn the size; the bar can only
        // move once a total exists. If this line never shows up in
        // %TEMP%\rfs-tasks.log, no usable total ever arrived. Logged once per task.
        if (total > 0 && _total == 0)
            TransferTaskService.Log($"first total id={Id} total={total} done={done}");
        if (total > 0) _total = total;
        Raise(nameof(Percent));
        Raise(nameof(ProgressText));
        Raise(nameof(SpeedText));
        Raise(nameof(StatusText));
    }

    public void Finish(bool ok, string message)
    {
        _status = ok ? "done" : "fail";
        if (ok && _total > 0) _done = _total;
        _speed = 0;
        _currentFile = "";
        if (!ok && !string.IsNullOrWhiteSpace(message)) Failure = message;
        Raise(nameof(Percent));
        Raise(nameof(ProgressText));
        Raise(nameof(SpeedText));
        Raise(nameof(StatusText));
        Raise(nameof(CurrentFileText));
    }

    /// <summary>传输大小/速度的显示同样走统一口径（与列、属性页、CLI 一致）。</summary>
    internal static string Format(long bytes)
        => ExplorerRemoteFs.Utils.SizeFormat.Format(bytes, AppSettings.CurrentSizeMode);

    /// <summary>文件数口径：K=千文件（1000 进制，与字节 KB 的 1024 区分）。小于 1000 直接给整数。</summary>
    internal static string FormatCount(long n)
        => n < 1000 ? n.ToString() : $"{n / 1000.0:0.#} K";
}

/// <summary>
/// Receives transfer jobs from the CLI (which performs the actual transfer)
/// over a dedicated named pipe and exposes them as an observable task list.
/// The CLI drops events silently when the service is not running, so this is
/// a pure UI-side observer: it never participates in the transfer itself.
/// </summary>
public sealed class TransferTaskService
{
    private const string PipeName = "ExplorerRemoteFs.Tasks.v1";
    private readonly Dispatcher _dispatcher;
    private CancellationTokenSource? _cts;
    private readonly Dictionary<string, Action> _managedCancels = new(StringComparer.Ordinal);

    // ---- pause gates --------------------------------------------------------
    // CLI jobs publish a named event (JobReporter) that the service flips by name.
    // Service-managed downloads (FETCH/FETCHDIR) have no such process, so the
    // service owns the gate itself: the download worker waits on it inside the
    // progress callback (which runs on the SSH.NET transfer thread), which stops
    // reading/writing without tearing the connection down.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ManualResetEventSlim> _managedGates
        = new(StringComparer.Ordinal);

    // ---- progress coalescing (2026-09-20: "service GUI frozen during copy") --
    // The transfer reports progress per chunk; each report was BeginInvoke'd to
    // the UI thread at Normal priority, which outranks Input — a fast transfer
    // saturated the dispatcher and pause/cancel clicks starved. Coalesce to at
    // most one UI push per task per 150ms; completion always goes through.
    private readonly object _progressGate = new();
    private readonly Dictionary<string, DateTime> _lastProgressPush = new(StringComparer.Ordinal);
    private static readonly TimeSpan ProgressPushInterval = TimeSpan.FromMilliseconds(150);

    /// <summary>True when this progress report may be pushed to the UI thread.</summary>
    private bool ShouldPushProgress(string id)
    {
        lock (_progressGate)
        {
            var now = DateTime.UtcNow;
            if (_lastProgressPush.TryGetValue(id, out var last) && (now - last) < ProgressPushInterval)
                return false;
            _lastProgressPush[id] = now;
            return true;
        }
    }

    private void ForgetProgress(string id)
    {
        lock (_progressGate) { _lastProgressPush.Remove(id); }
    }

    // ---- batch bookkeeping -------------------------------------------------
    // A "batch" is one USER-level operation. Copying a folder runs one CLI job
    // per file and the shell launches them with small gaps, so "every listed
    // task finished" happens after EACH file; notifying there would fire once
    // per file (the reported spam). The batch therefore stays open across a
    // grace window and the notification is emitted once, when it really drains.
    private bool _batchActive;
    private int _batchDone, _batchFailed, _batchCancelled;
    private DispatcherTimer? _batchTimer;
    private static readonly TimeSpan BatchGrace = TimeSpan.FromSeconds(1.5);

    /// <summary>Completed / failed / cancelled jobs of the batch that just
    /// drained (valid inside the AllFinished handler).</summary>
    public int BatchDone => _batchDone;
    public int BatchFailed => _batchFailed;
    public int BatchCancelled => _batchCancelled;

    public ObservableCollection<TransferTask> Tasks { get; } = new();

    /// <summary>Raised (on the UI thread) when a new job begins.</summary>
    public event Action? JobStarted;

    /// <summary>Raised (on the UI thread) when every listed job has finished.</summary>
    public event Action? AllFinished;

    public TransferTaskService(Dispatcher dispatcher) => _dispatcher = dispatcher;

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => ListenAsync(_cts.Token));
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    PipeName, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(ct);
                using var reader = new StreamReader(server, Encoding.UTF8);
                string? line;
                while (!ct.IsCancellationRequested && (line = await reader.ReadLineAsync(ct)) is not null)
                    Handle(line);
            }
            catch (OperationCanceledException) { break; }
            catch
            {
                try { await Task.Delay(500, ct); } catch { break; }
            }
        }
    }

    /// <summary>Diagnostic log (%TEMP%/rfs-tasks.log): job begin/end only, so a
    /// missing/working progress pipe can be verified without a debugger.</summary>
    internal static void Log(string message)
    {
        try
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "rfs-tasks.log"),
                DateTime.Now.ToString("HH:mm:ss.fff") + " " + message + Environment.NewLine);
        }
        catch { }
    }

    private void Handle(string line)
    {
        string[] f = line.Split('\t');
        if (f.Length < 3) return;
        if (f[0] == "P" && f.Length >= 4 && !ShouldPushProgress(f[1])) return;  // coalesce per-chunk flood
        if (f[0] == "B" && f.Length >= 8)
            Log("BEGIN id=" + f[1] + " server=" + f[3] + " dir=" + f[2] + " name=" + f[4] + " total=" + f[7] + " pid=" + (f.Length > 8 ? f[8] : "-"));
        else if (f[0] == "E" && f.Length >= 3)
        {
            // 失败原因落盘：E 帧第 4 列是 JobReporter.End(false, message) 传来的异常原文。
            // 之前只记 status=fail，异常在服务进程里"看得到但没留下"，大文件收尾失败无法定性。
            // f.Length >= 4 兼容旧版 CLI 只发 3 列；换行压成空格，保证诊断日志单行可 grep。
            string detail = f.Length >= 4 ? f[3].Replace('\r', ' ').Replace('\n', ' ') : "";
            Log("END status=" + f[2] + (detail.Length > 0 ? " message=" + detail : ""));
        }
        _dispatcher.BeginInvoke(() =>
        {
            switch (f[0])
            {
                case "B" when f.Length >= 8:
                {
                    _batchTimer?.Stop();     // still the same user operation
                    if (!_batchActive)
                    {
                        _batchActive = true; _batchDone = _batchFailed = _batchCancelled = 0;
                        Log("BATCH BEGIN");
                    }
                    var task = new TransferTask
                    {
                        Id = f[1], Direction = f[2], Server = f[3], Name = f[4],
                        LocalPath = f[5], RemotePath = f[6],
                        Pid = (f.Length > 8 && int.TryParse(f[8], out int pid)) ? pid : 0,
                    };
                    if (long.TryParse(f[7], out long total) && total > 0) task.Update(0, total);
                    Tasks.Insert(0, task);      // newest first
                    JobStarted?.Invoke();
                    break;
                }
                case "P" when f.Length >= 4:
                {
                    TransferTask? task = Find(f[1]);
                    if (task is null) break;
                    if (long.TryParse(f[2], out long done) && long.TryParse(f[3], out long total))
                        task.Update(done, total);
                    if (f.Length >= 5) task.CurrentFile = f[4];
                    break;
                }
                case "E" when f.Length >= 3:
                {
                    ForgetProgress(f[1]);
                    TransferTask? task = Find(f[1]);
                    if (task is null) break;
                    bool ok = string.Equals(f[2], "done", StringComparison.Ordinal);
                    if (!_batchActive) { _batchActive = true; _batchDone = _batchFailed = _batchCancelled = 0; }
                    if (ok) _batchDone++; else _batchFailed++;
                    task.Finish(ok, f.Length > 3 ? f[3] : "");
                    // 失败原文已在上面 rfs-tasks.log 落盘；这里再记一条带 UI 上下文的高可读性记录，
                    // 供诊断页导出。排除 cancelled（用户主动取消不是故障）。
                    if (!ok && !string.Equals(f[2], "cancel", StringComparison.Ordinal) && f.Length > 3)
                        DiagnosticLog.FailureText("cli-" + f[2], task.Server, task.Direction,
                            task.RemotePath.Length > 0 ? task.RemotePath : task.LocalPath, f[3],
                            ("任务ID", task.Id), ("文件名", task.Name),
                            ("本地路径", task.LocalPath), ("远端路径", task.RemotePath));
                    MaybeEndBatch();
                    break;
                }
            }
        });
    }

    /// <summary>Named pause gate created by the CLI for a job.
    /// Signaled = running, reset = paused.</summary>
    private const string GatePrefix = @"Local\ExplorerRemoteFs.Job.";

    /// <summary>Pause/resume by flipping the job's named gate; the CLI blocks in
    /// its progress callback while the gate is reset, so the transfer thread
    /// stops reading/writing without tearing the connection down.</summary>
    /// <summary>"暂停"只对**我们自己的**传输路径生效（菜单下载 / 复制到… / 上传）：
    /// 那条链路的消费者是我们自己的工作线程，真暂停不会让 Explorer 出现忙碌光标。
    /// 复制对话框驱动的直传流（`CanPause=false`）在 UI 上按钮就是禁用的，这里再兜一道。</summary>
    public void TogglePause(TransferTask task)
    {
        if (task is null || task.IsFinished || !task.CanPause) return;
        // Service-managed transfer: the gate lives in this process.
        if (_managedGates.TryGetValue(task.Id, out var managedGate))
        {
            bool paused;
            if (task.IsPaused) { managedGate.Set(); paused = false; }
            else { managedGate.Reset(); paused = true; }
            task.SetPaused(paused);
            Log($"PAUSE managed id={task.Id} paused={paused}");
            return;
        }
        try
        {
            using EventWaitHandle gate = EventWaitHandle.OpenExisting(GatePrefix + task.Id + ".Gate");
            if (task.IsPaused) { gate.Set(); task.SetPaused(false); }
            else { gate.Reset(); task.SetPaused(true); }
        }
        catch
        {
            // No gate (old CLI, or the job already ended): nothing to toggle.
        }
    }

    /// <summary>真暂停：阻塞传输线程直到恢复（或取消）。**只由我们自己的传输路径调用**
    /// （菜单下载 / 复制到… / 上传）—— 消费者是我们的工作线程，不会让 Explorer 出现忙碌光标。
    /// 复制对话框驱动的直传流不走这里（它的暂停按钮被禁用）。
    /// 非抛出：取消/对象已释放都直接返回。</summary>
    public void WaitWhilePaused(TransferTask? task, CancellationToken token)
    {
        if (task is null) return;
        if (!_managedGates.TryGetValue(task.Id, out var gate)) return;
        while (!gate.IsSet)
        {
            if (token.IsCancellationRequested) return;
            try { if (gate.Wait(100)) return; }
            catch (ObjectDisposedException) { return; }
        }
    }

    /// <summary>Cancel = terminate the CLI process performing the transfer, or
    /// cancel the service-managed job's token.</summary>
    public void Cancel(TransferTask task)
    {
        if (task is null || task.IsFinished) return;
        // Show the pending state before running the cancel callback: for managed
        // jobs that callback may block briefly while SSH.NET tears the request down.
        task.MarkCancelRequested();
        if (_managedCancels.TryGetValue(task.Id, out var cancelManaged))
        {
            // Cancel() invokes registrations inline on the calling (UI) thread and
            // may throw an AggregateException if any of them throws. Never let it
            // escape into the WPF dispatcher.
            try { cancelManaged(); } catch { }
            return;
        }
        try { if (task.Pid > 0) Process.GetProcessById(task.Pid).Kill(); } catch { }
        if (!_batchActive) { _batchActive = true; _batchDone = _batchFailed = _batchCancelled = 0; }
        _batchCancelled++;
        task.MarkCancelled();
        MaybeEndBatch();
    }

    /// <summary>按批次取消：一次复制（或一个文件夹）在队列里就是一组。
    /// Explorer 的复制对话框被取消、或用户在队列里点了取消，都会走到这里 ——
    /// 光"不再读流"是不够的，服务侧会把剩下的文件继续下完。</summary>
    public int CancelBatch(string batchId)
    {
        if (string.IsNullOrWhiteSpace(batchId)) return 0;
        if (!_dispatcher.CheckAccess()) return _dispatcher.Invoke(() => CancelBatch(batchId));
        int cancelled = 0;
        foreach (var task in Tasks.ToArray())
        {
            if (task.IsFinished) continue;
            if (!string.Equals(task.BatchId, batchId, StringComparison.Ordinal)) continue;
            Cancel(task);
            cancelled++;
        }
        Log($"CANCEL batch='{batchId}' cancelled={cancelled}");
        return cancelled;
    }

    /// <summary>
    /// Registers an operation executed by the resident service itself (rather
    /// than by a short-lived CLI process).  The returned task is immediately
    /// visible in the same queue used by upload/download jobs.
    /// </summary>
    public TransferTask BeginManagedTask(string direction, string server, string name, string remotePath,
                                         Action cancel, string batchId = "", bool canPause = true)
    {
        if (!_dispatcher.CheckAccess())
            return _dispatcher.Invoke(() => BeginManagedTask(direction, server, name, remotePath, cancel, batchId, canPause));

        _batchTimer?.Stop();
        if (!_batchActive)
        {
            _batchActive = true;
            _batchDone = _batchFailed = _batchCancelled = 0;
            Log("BATCH BEGIN (managed)");
        }
        var task = new TransferTask
        {
            Id = Guid.NewGuid().ToString("N"), Direction = direction, Server = server,
            Name = name, RemotePath = remotePath, BatchId = batchId, CanPause = canPause,
        };
        _managedCancels[task.Id] = cancel;
        _managedGates[task.Id] = new ManualResetEventSlim(true);   // signaled = running
        Tasks.Insert(0, task);
        JobStarted?.Invoke();
        Log($"BEGIN managed id={task.Id} server={server} dir={direction} name={name}");
        return task;
    }

    public void UpdateManagedTask(TransferTask task, long done, long total, string? current)
    {
        if (!_dispatcher.CheckAccess())
        {
            if (!ShouldPushProgress(task.Id)) return;  // coalesce per-chunk flood; completion bypasses via Finish
            _dispatcher.BeginInvoke(() => UpdateManagedTask(task, done, total, current));
            return;
        }
        if (task.IsFinished) return;
        task.Update(done, total);
        task.CurrentFile = current ?? string.Empty;
    }

    public void CompleteManagedTask(TransferTask task, bool ok, string? message, bool cancelled = false)
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(() => CompleteManagedTask(task, ok, message, cancelled));
            return;
        }
        _managedCancels.Remove(task.Id);
        if (_managedGates.TryRemove(task.Id, out var gate))
        {
            try { gate.Set(); } catch { }
            try { gate.Dispose(); } catch { }
        }
        ForgetProgress(task.Id);
        if (task.IsFinished) return;
        if (cancelled)
        {
            _batchCancelled++;
            task.MarkCancelled();
        }
        else
        {
            if (ok) _batchDone++; else _batchFailed++;
            task.Finish(ok, message ?? string.Empty);
        }
        Log($"END managed id={task.Id} status={(cancelled ? "cancel" : ok ? "done" : "fail")}");
        MaybeEndBatch();
    }

    /// <summary>Everything listed is finished - but hold the batch open for a
    /// grace window: the shell starts the next file of a multi-file copy shortly
    /// after the previous one ends, so declaring the batch done immediately
    /// would notify once per file.</summary>
    private void MaybeEndBatch()
    {
        if (Tasks.Count == 0 || !Tasks.All(t => t.IsFinished)) return;
        _batchTimer ??= new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
        {
            Interval = BatchGrace,
        };
        _batchTimer.Tick -= OnBatchGraceElapsed;
        _batchTimer.Tick += OnBatchGraceElapsed;
        _batchTimer.Stop();
        _batchTimer.Start();
    }

    private void OnBatchGraceElapsed(object? sender, EventArgs e)
    {
        _batchTimer?.Stop();
        if (RunningCount > 0) return;   // a straggler arrived inside the window
        Log("BATCH END done=" + _batchDone + " failed=" + _batchFailed + " cancelled=" + _batchCancelled);
        AllFinished?.Invoke();
        _batchActive = false;           // the next job opens a fresh batch
    }

    /// <summary>后台传输线程弹决策框（WinSCP 式的"传输期询问"，复用票据决策窗：
    /// 按钮文字就是选项本身）。没有 UI 可弹（服务未启动 / 调度器已停）时返回 Cancel，
    /// 让调用方走保守路径 —— 绝不在无界面的进程里静默替用户做主。</summary>
    public RemoteFsClient.TicketChoice AskChoice(string title, string message, string primary, string? secondary = null)
    {
        try
        {
            return _dispatcher.Invoke(() =>
            {
                var window = new RemoteFsClient.TicketChoiceWindow(title, message, primary, secondary);
                window.ShowDialog();
                return window.Choice;
            });
        }
        catch { return RemoteFsClient.TicketChoice.Cancel; }
    }

    /// <summary>Number of jobs that have not finished yet.</summary>
    public int RunningCount
    {
        get
        {
            int n = 0;
            foreach (TransferTask t in Tasks) if (!t.IsFinished) n++;
            return n;
        }
    }

    private TransferTask? Find(string id)
    {
        foreach (TransferTask t in Tasks)
            if (t.Id == id) return t;
        return null;
    }
}

/// <summary>
/// 传输列表的分组键。相等性按 <see cref="Identity"/>（批次号，或退回时的目录）判定，
/// 表头文案走 <see cref="Label"/> —— 这样既能按批次聚拢，又能显示人话而不是一串批号。
/// 注：WPF 分组用的是键的相等性，绑定显示时走 ToString()/属性，两者分开是必要的。
/// </summary>
public sealed class BatchGroupKey : IEquatable<BatchGroupKey>
{
    public string Identity { get; init; } = "";
    public string BatchId { get; init; } = "";
    public string Label { get; init; } = "";
    /// <summary>这批落到哪个目录（组头灰色小字）；目录分组的场景留空。</summary>
    public string Detail { get; init; } = "";
    public string CancelLabel { get; init; } = "";

    /// <summary>有批次号才允许"取消整批"；按目录分组的旧情况不显示这个按钮。</summary>
    public bool HasBatch => BatchId.Length > 0;

    public bool Equals(BatchGroupKey? other) =>
        other is not null && string.Equals(Identity, other.Identity, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as BatchGroupKey);

    public override int GetHashCode() => Identity.GetHashCode(StringComparison.Ordinal);

    public override string ToString() => Label;
}
