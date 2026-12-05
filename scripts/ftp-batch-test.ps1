# FTP 整目录下载的并发回归自测（2026-12-05）
#
# 诊断包 erf-diagnostics-20261205-172047.zip 里 wrt 站点整批 0/21、0/26460，
# 三类根因：
#   1) 4 个 worker 共用一个 FtpClient —— FluentFTP 不是线程安全的，出现
#      "No connection to the server exists" / EPSV 失败 / 连接被重置 / client 已 disposed；
#   2) BatchFileRunner 取消时槽位 Release 两次 —— SemaphoreFullException 把"用户取消"
#      伪装成整批失败；
#   3) EnsureConnected 无锁 —— 多线程同时 Dispose/Reconnect 同一 client。
#
# 这个脚本两项：
#   A. batchcancel：纯本地，不需要网络，断言取消路径不出现 SemaphoreFullException；
#   B. ftpparallel：对真实 FTP 站点的顶层小文件做 4 路并发下载（同一个 provider 实例），
#      断言全部成功。只下载到 %TEMP%，不改远端。
param(
    [string]$Cli = '',
    [string]$Site = 'WSL',
    [string]$Folder = 'erfwrt:/home/zhou/AI_work/data',
    [int]$Count = 6
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $Cli) {
    $Cli = Join-Path $root 'dist\ExplorerRemoteFs-win-x64\cli\ExplorerRemoteFs.Cli.exe'
    if (-not (Test-Path -LiteralPath $Cli)) {
        $Cli = Join-Path $root 'src\ExplorerRemoteFs.Cli\bin\Debug\net8.0-windows\ExplorerRemoteFs.Cli.exe'
    }
}
if (-not (Test-Path -LiteralPath $Cli)) { Write-Host "找不到 CLI: $Cli" -ForegroundColor Red; exit 2 }

# 结果落到临时文件：函数内改脚本作用域计数器在本机 PS 5.1 上不可靠。
$ledger = [IO.Path]::GetTempFileName()
function Check([bool]$ok, [string]$name, [string]$detail = '') {
    $tag = if ($ok) { 'PASS' } else { 'FAIL' }
    Add-Content -LiteralPath $ledger -Value $tag -Encoding UTF8
    $color = if ($ok) { 'Green' } else { 'Red' }
    Write-Host ("  {0}  {1}{2}" -f $tag, $name, $(if ($detail) { "   $detail" } else { '' })) -ForegroundColor $color
}

function Run-Cli([string[]]$Arguments) {
    $out = & $Cli @Arguments 2>&1 | Out-String
    return [pscustomobject]@{ Text = $out.Trim(); Code = $LASTEXITCODE }
}

Write-Host ''
Write-Host '== FTP 批量下载并发回归 =='

# ── A. 取消路径（无网络）─────────────────────────────────────────────────
$r = Run-Cli @('batchcancel')
Check ($r.Code -eq 0) '取消路径退出码为 0' $r.Text
Check ($r.Text -match 'exception=OperationCanceledException') '取消是 OperationCanceledException' $r.Text
Check ($r.Text -notmatch 'SemaphoreFull|SemaphoreFullException') '没有重复释放槽位' $r.Text

# ── B. 真实 FTP 并发下载（共享 provider，4 路）───────────────────────────
$local = Join-Path $env:TEMP ('erf-ftppar-test-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$sw = [Diagnostics.Stopwatch]::StartNew()
$r = Run-Cli @('ftpparallel', $Site, $Folder, "$Count", $local)
$sw.Stop()
Check ($r.Code -eq 0) 'FTP 并发下载退出码为 0' $r.Text
Check ($r.Text -match "ok=$Count/$Count errors=0") '全部文件成功、0 错误' $r.Text
Check ($sw.Elapsed.TotalSeconds -lt 60) '没有卡死（60s 内完成）' ("{0:N2}s" -f $sw.Elapsed.TotalSeconds)
$landed = @(Get-ChildItem -LiteralPath $local -File -ErrorAction SilentlyContinue).Count
Check ($landed -eq $Count) '本地落地文件数正确' "landed=$landed"

$lines = Get-Content -LiteralPath $ledger -Encoding UTF8
$fail = @($lines | Where-Object { $_ -eq 'FAIL' }).Count
$pass = $lines.Count - $fail
Remove-Item -LiteralPath $ledger -Force -ErrorAction SilentlyContinue
Write-Host ''
Write-Host ("== 结果：{0} 通过，{1} 失败（共 {2} 项）" -f $pass, $fail, $lines.Count)
exit $(if ($fail -eq 0) { 0 } else { 1 })
