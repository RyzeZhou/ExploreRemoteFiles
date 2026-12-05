# 「其他设置」页 + Codex 注册器的回归自测。
#
# 覆盖两件会写到窗口之外的东西：
#   1) 开机自启 — 客户端 --integration-selftest 断言 Run 键名/命令行格式/解析函数；
#   2) Codex 注册 — 用**临时 TOML** 跑注册器，验证 icon 是易远传自己的图标、
#      重复注册幂等、注销只删自己那一段、图标文件缺失时能回退。
#
# 全部操作在 tmp\ 下完成，不碰用户真实的 %USERPROFILE%\.codex\config.toml。
#
# 用法：powershell -ExecutionPolicy Bypass -File scripts/self-integration-test.ps1
param(
    [string]$ClientExe = '',
    [string]$CodexHandler = ''
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
# 结果逐条记到临时文件，末尾统一统计 —— 不依赖"函数里改外层计数器"这种作用域细节，
# 也便于失败时把账本留下来对账。
$global:ErfResultFile = Join-Path $env:TEMP ('erf-integration-' + [guid]::NewGuid().ToString('N') + '.txt')
New-Item -ItemType File -Force -Path $global:ErfResultFile | Out-Null

function Check([bool]$ok, [string]$name, [string]$detail = '') {
    Add-Content -LiteralPath $global:ErfResultFile -Value $(if ($ok) { '1' } else { '0' }) -Encoding ASCII
    $tag = if ($ok) { 'PASS' } else { 'FAIL' }
    Write-Host ("  {0}  {1}{2}" -f $tag, $name, $(if ($detail) { "   $detail" } else { '' }))
}

# 注册器是 WinExe（GUI 子系统），用 & 调用 PowerShell 不会等它结束、也拿不到退出码，
# 后面的断言会读到还没写完的文件。这里直接用 .NET Process 起进程并 WaitForExit。
# 不用 Start-Process：本机 PS 5.1 在带重定向时撞上 Path/PATH 重复键的已知问题。
function Invoke-Handler([string]$Exe, [string[]]$Arguments) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $Exe
    $psi.Arguments = (($Arguments | ForEach-Object {
        if ($_ -match '[\s"]') { '"' + $_.Replace('"', '\"') + '"' } else { $_ }
    }) -join ' ')
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true

    $p = [System.Diagnostics.Process]::Start($psi)
    $null = $p.StandardOutput.ReadToEnd()
    $null = $p.StandardError.ReadToEnd()
    $p.WaitForExit(30000) | Out-Null
    return $p.ExitCode
}

if (-not $ClientExe) {
    $ClientExe = Join-Path $root 'src-client\RemoteFsClient\bin\Debug\net8.0-windows\RemoteFsClient.exe'
}
if (-not $CodexHandler) {
    $CodexHandler = Join-Path $root 'dist\ExplorerRemoteFs-win-x64\codex\ErfCodexHandler.exe'
}

Write-Host '== 1) 客户端后端自测（启动项 + 注册器路径 + 状态一致性）'
if (-not (Test-Path -LiteralPath $ClientExe)) {
    Check $false '找到客户端' $ClientExe
} else {
    $p = Start-Process -FilePath $ClientExe -ArgumentList '--integration-selftest' -Wait -PassThru
    $log = Join-Path $env:TEMP 'erf-integration-selftest.log'
    $lines = if (Test-Path $log) { Get-Content $log -Encoding UTF8 } else { @() }
    foreach ($l in $lines) { if ($l -match '^\s+(PASS|FAIL|INFO)') { Write-Host "    $l" } }
    Check ($p.ExitCode -eq 0) '自测退出码为 0' "exit=$($p.ExitCode)"
}

Write-Host '== 2) Codex 注册器（临时 TOML）'
if (-not (Test-Path -LiteralPath $CodexHandler)) {
    Check $false '找到 Codex 注册器' $CodexHandler
} else {
    $work = Join-Path $root 'tmp\self-integration-test'
    if (Test-Path $work) { Remove-Item $work -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $work | Out-Null

    # 模拟安装布局：handler 与 erf-icon.png 同目录（构建脚本就是这么放的）。
    Copy-Item -LiteralPath $CodexHandler $work
    Copy-Item -LiteralPath (Join-Path $root 'assets\erf-256.png') -Destination (Join-Path $work 'erf-icon.png')
    $exe = Join-Path $work 'ErfCodexHandler.exe'
    $cfg = Join-Path $work 'config.toml'

    # 预置别人的配置段：注册器必须原样保留。
    @(
        '[model]'
        'name = "gpt-5"'
        ''
        '[desktop.custom_file_handlers.vscode]'
        'label = "VS Code"'
        'icon = "apps/vscode.png"'
        'command = "code"'
    ) -join "`r`n" | Set-Content -LiteralPath $cfg -Encoding UTF8

    $code = Invoke-Handler $exe @('--register-codex', '--config', $cfg, '--no-ui')
    Check ($code -eq 0) '注册退出码为 0' "exit=$code"

    $text = Get-Content -LiteralPath $cfg -Raw -Encoding UTF8
    Check ($text -match '\[desktop\.custom_file_handlers\.erf\]') '写入了 erf 段'
    Check ($text -match '\[desktop\.custom_file_handlers\.vscode\]') '保留了别人的段'
    Check ($text -match '\[model\]') '保留了文件开头的内容'

    $iconLine = ($text -split "`r?`n" | Where-Object { $_ -match '^icon\s*=' } | Select-Object -Last 1)
    $iconPath = if ($iconLine -match "^icon\s*=\s*'(.+)'\s*$") { $Matches[1] } else { '' }
    Check ($iconPath -like '*erf-icon.png') 'icon 指向易远传图标' $iconLine.Trim()
    Check ([IO.Path]::IsPathRooted($iconPath)) 'icon 是绝对路径（Codex 支持的写法）' $iconPath
    Check (Test-Path -LiteralPath $iconPath) 'icon 文件真实存在'

    Invoke-Handler $exe @('--register-codex', '--config', $cfg, '--no-ui') | Out-Null
    $blocks = ([regex]::Matches((Get-Content -LiteralPath $cfg -Raw -Encoding UTF8), '\[desktop\.custom_file_handlers\.erf\]')).Count
    Check ($blocks -eq 1) '重复注册是幂等的（只有 1 段）' "count=$blocks"

    Invoke-Handler $exe @('--unregister-codex', '--config', $cfg, '--no-ui') | Out-Null
    $after = Get-Content -LiteralPath $cfg -Raw -Encoding UTF8
    Check ($after -notmatch '\[desktop\.custom_file_handlers\.erf\]') '注销后 erf 段被删除'
    Check ($after -match '\[desktop\.custom_file_handlers\.vscode\]') '注销没有误删别人的段'

    # 图标缺失：必须回退到内置图标，而不是写一个不存在的路径（那会让 Codex 用默认图标）。
    $noIcon = Join-Path $work 'no-icon'
    New-Item -ItemType Directory -Force -Path $noIcon | Out-Null
    Copy-Item -LiteralPath $exe $noIcon
    $cfg2 = Join-Path $noIcon 'config.toml'
    Copy-Item -LiteralPath $cfg $cfg2
    Invoke-Handler (Join-Path $noIcon 'ErfCodexHandler.exe') @('--register-codex', '--config', $cfg2, '--no-ui') | Out-Null
    $icon2 = (Get-Content -LiteralPath $cfg2 -Encoding UTF8 | Where-Object { $_ -match '^icon\s*=' } | Select-Object -Last 1)
    Check ($icon2 -match 'apps/vscode\.png') '图标缺失时回退到内置图标' $icon2.Trim()
}

$lines = @(Get-Content -LiteralPath $global:ErfResultFile -Encoding ASCII)
$fail = @($lines | Where-Object { $_ -eq '0' }).Count
$pass = @($lines | Where-Object { $_ -eq '1' }).Count
Remove-Item $global:ErfResultFile -Force -ErrorAction SilentlyContinue
Write-Host ''
Write-Host ("== 结果：{0} 通过，{1} 失败（共 {2} 项）" -f $pass, $fail, ($pass + $fail))
exit $(if ($fail -eq 0) { 0 } else { 1 })
