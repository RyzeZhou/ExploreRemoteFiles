# 双击打开链路（shell "open" 动词）的回归自测。
#
# 背景（2026-12-05）：用户报"悬空链接双击只转圈、没反馈"。根因是双击走的是 ProgID
# 的 shell\open\command -> cli open "%1"，CLI 直接 Download，慢链接要等 17 秒；
# 而 CLI 是 WinExe，Console.Error 写出去没人看得见 —— 于是"转圈 + 什么都没有"。
#
# 这个脚本用 ERF_OPEN_DRYRUN=1 干跑：只打印"本来要做什么"（ASK / OPEN / NAV / NOTICE），
# 不下载、不弹窗、不启动程序，因此可以无人值守跑。重点断言两件事：
#   1) 分流正确（链接要问、文件要开、目录要导航、不存在要说话）
#   2) 悬空链接的"快判"必须是亚秒级 —— 这是本次修的回归点（原来 20 秒）
#
# 用法：
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\cli-open-flow-test.ps1
#   -Cli <cli.exe>  -Site WSL-ERF  -Folder /home/zhou/AI_work/AIprotein  -Link 冷盘归档
param(
    [string]$Cli = '',
    [string]$Site = 'WSL-ERF',
    [string]$Folder = '/home/zhou/AI_work/AIprotein',
    [string]$Link = '冷盘归档',
    [string]$File = 'SOUL.md',
    [string]$Dir = 'BioWorks',
    [int]$AskTimeoutSec = 40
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

# 计数器落到临时文件：函数里改脚本作用域标量在本机 PS 5.1 上实测不可靠（曾出现 21 项只累加 12）。
$ledger = [IO.Path]::GetTempFileName()

function Check([bool]$ok, [string]$name, [string]$detail = '') {
    $tag = if ($ok) { 'PASS' } else { 'FAIL' }
    Add-Content -LiteralPath $ledger -Value $tag -Encoding UTF8
    $color = if ($ok) { 'Green' } else { 'Red' }
    Write-Host ("  {0}  {1}{2}" -f $tag, $name, $(if ($detail) { "   $detail" } else { '' })) -ForegroundColor $color
}

# 干跑一次 open，返回 { Out, Seconds }
function Invoke-Open([string[]]$Arguments) {
    $prev = $env:ERF_OPEN_DRYRUN
    $env:ERF_OPEN_DRYRUN = '1'
    try {
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $out = & $Cli @Arguments 2>&1 | Out-String
        $sw.Stop()
        return [pscustomobject]@{ Out = $out.Trim(); Seconds = $sw.Elapsed.TotalSeconds }
    } finally {
        if ($null -eq $prev) { Remove-Item Env:\ERF_OPEN_DRYRUN -ErrorAction SilentlyContinue }
        else { $env:ERF_OPEN_DRYRUN = $prev }
    }
}

Write-Host ''
Write-Host "== 双击打开链路（站点 $Site） =="

$spec = "{0}:{1}" -f $Site, $Folder.TrimEnd('/')

# 链接是否真的"非解析不可"，取决于当前挂载状态；先问一次，解析得出来就跳过相关断言，
# 免得把"今天盘正好醒着"当成失败。
$linkState = 'unknown'
$hasLink = $false
try {
    $r = Invoke-Open @('resolve', $Site, ($Folder.TrimEnd('/') + '/' + $Link), '600')
    if ($r.Out -match '^(unresolved|dangling|folder|file)') { $linkState = $Matches[1]; $hasLink = $true }
} catch { }

"  站点/目录: $spec   链接状态: $linkState"

# ── 1. 普通文件：直接下载并打开 ──────────────────────────────────────────
$r = Invoke-Open @('open', ($spec + '/' + $File))
Check ($r.Out -match '^OPEN') "普通文件 -> 下载打开" $r.Out
Check ($r.Seconds -lt 10) "普通文件不额外等待" ("{0:N2}s" -f $r.Seconds)

# ── 2. 目录：按命名空间解析名导航 ────────────────────────────────────────
$r = Invoke-Open @('open', ($spec + '/' + $Dir))
Check ($r.Out -match '^NAV') "目录 -> 导航" $r.Out
Check ($r.Out -match '\{C816CE0E-728C-4FC9-98E5-D0B35B384597\}') "导航用的是合格解析名" $r.Out

# ── 3. 不存在的路径 / 站点：必须给出可读结论（不能静默）─────────────────
$r = Invoke-Open @('open', ($spec + '/不存在的文件-9f3a.txt'))
Check ($r.Out -match '^NOTICE') "不存在的路径 -> 提示" $r.Out

$r = Invoke-Open @('open', 'NOPE-9f3a:/x')
Check ($r.Out -match '^NOTICE.*找不到站点') "不存在的站点 -> 提示" $r.Out

# ── 4. 解析名两种形态都要认 ──────────────────────────────────────────────
$r = Invoke-Open @('open', ("::{C816CE0E-728C-4FC9-98E5-D0B35B384597}\" + $spec + '/' + $File))
Check ($r.Out -match '^OPEN') "::{CLSID}\ 前缀形态" $r.Out

$r = Invoke-Open @('open', ("erf:" + $spec + '/' + $File))
Check ($r.Out -match '^OPEN') "erf: 前缀形态" $r.Out

# ── 5. 悬空/慢链接：快判必须亚秒，且把决定权交给用户 ────────────────────
if ($hasLink -and $linkState -in @('unresolved', 'dangling')) {
    $r = Invoke-Open @('open', ($spec + '/' + $Link))
    Check ($r.Out -match '^ASK') "慢/悬空链接 -> 交给用户决定" $r.Out
    # 回归点：0.2.13 及以前这里是 17-20 秒（直接下载等满超时）
    Check ($r.Seconds -lt 5) "快判是亚秒级（回归点）" ("{0:N2}s" -f $r.Seconds)

    # 用户点"是"之后才允许走正常超时；干跑下不弹窗，直接按"同意"继续
    $r = Invoke-Open @('open-ask', ($spec + '/' + $Link))
    Check ($r.Out -match '^ASK-CONFIRM') "同意后才进入解析" $r.Out
    $verdict = if ($r.Out -match '(?m)^(OPEN|NAV|NOTICE)') { $Matches[1] } else { '?' }
    Check ($verdict -ne '?') "解析结果有明确去向（$verdict）" ("{0:N2}s" -f $r.Seconds)
    Check ($r.Seconds -lt $AskTimeoutSec) "解析在约定预算内返回" ("{0:N2}s" -f $r.Seconds)
} else {
    Write-Host "  SKIP  当前站点没有慢/悬空链接，跳过链接相关断言（状态=$linkState）" -ForegroundColor DarkYellow
}

# ── 小结 ─────────────────────────────────────────────────────────────────
$lines = Get-Content -LiteralPath $ledger -Encoding UTF8
$fail = @($lines | Where-Object { $_ -eq 'FAIL' }).Count
$pass = $lines.Count - $fail
Remove-Item -LiteralPath $ledger -Force -ErrorAction SilentlyContinue

Write-Host ''
Write-Host ("== 结果：{0} 通过，{1} 失败（共 {2} 项）" -f $pass, $fail, $lines.Count)
exit $(if ($fail -eq 0) { 0 } else { 1 })
