# CLI「机器格式」输出编码的回归自测。
#
# 背景（2026-12-05 实测）：资源管理器里 ERF 目录的中文文件名显示成 �。
# 根因是 CLI 的 pipe/stat 输出走 Console.OutputEncoding，重定向时落到控制台代码页（CP936），
# 中文名被写成 GBK 字节；而 C++ 的 FtpParseBridgeItems 按 CP_UTF8 解，非法字节变成 U+FFFD。
# 修法：pipe/stat 直接换掉 stdout 的 StreamWriter，强制 UTF-8。
#
# 这个脚本只看**原始字节**（不经过 PowerShell 的字符串解码），否则测不出问题。
#
# 用法：powershell -ExecutionPolicy Bypass -File scripts\cli-pipe-encoding-test.ps1
param(
    [string]$CliExe = '',
    [string]$Site = 'WSL-ERF',
    [string]$RemotePath = '/home/zhou/AI_work/AIprotein'
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$pass = 0; $fail = 0
$global:ResultFile = Join-Path $env:TEMP ('erf-cli-enc-' + [guid]::NewGuid().ToString('N') + '.txt')
New-Item -ItemType File -Force -Path $global:ResultFile | Out-Null

function Check([bool]$ok, [string]$name, [string]$detail = '') {
    Add-Content -LiteralPath $global:ResultFile -Value $(if ($ok) { '1' } else { '0' }) -Encoding ASCII
    $tag = if ($ok) { 'PASS' } else { 'FAIL' }
    Write-Host ("  {0}  {1}{2}" -f $tag, $name, $(if ($detail) { "   $detail" } else { '' }))
}

if (-not $CliExe) {
    $CliExe = Join-Path $root 'dist\ExplorerRemoteFs-win-x64\cli\ExplorerRemoteFs.Cli.exe'
}

# 拿原始字节：读 StandardOutput.BaseStream，绕开 PowerShell 的文本解码。
function Invoke-CliRaw([string]$Exe, [string]$Arguments, [string]$OutFile) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $Exe
    $psi.Arguments = $Arguments
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true

    $p = [System.Diagnostics.Process]::Start($psi)
    $fs = [System.IO.File]::Create($OutFile)
    try { $p.StandardOutput.BaseStream.CopyTo($fs) } finally { $fs.Close() }
    $err = $p.StandardError.ReadToEnd()
    $p.WaitForExit(30000) | Out-Null
    return [pscustomobject]@{ Code = $p.ExitCode; Error = $err }
}

Write-Host "== CLI 机器格式编码自测（$Site $RemotePath）"
if (-not (Test-Path -LiteralPath $CliExe)) {
    Check $false '找到 CLI' $CliExe
} else {
    $raw = Join-Path $env:TEMP 'erf-cli-pipe-raw.txt'
    $r = Invoke-CliRaw $CliExe "pipe $Site $RemotePath" $raw
    Check ($r.Code -eq 0) 'pipe 退出码为 0' "exit=$($r.Code) $($r.Error)"

    $bytes = [System.IO.File]::ReadAllBytes($raw)
    Check ($bytes.Length -gt 0) '有输出' "$($bytes.Length) 字节"

    # throwOnInvalidBytes = true：非法字节直接抛异常，而不是悄悄替换成 U+FFFD。
    $strict = New-Object System.Text.UTF8Encoding($false, $true)
    $text = $null
    try {
        $text = $strict.GetString($bytes)
        Check $true '输出是合法 UTF-8（C++ 桥的契约）'
    } catch {
        Check $false '输出是合法 UTF-8（C++ 桥的契约）' $_.Exception.Message
    }

    if ($text) {
        Check ($text -notmatch [char]0xFFFD) '没有 U+FFFD 替换符（Explorer 里的 �）'
        Check ($text -match '[\u4e00-\u9fa5]') '输出里确实有中文（否则这条断言没意义）'
        $lines = @($text -split "`n" | Where-Object { $_ -match '^ITEM\t' })
        Check ($lines.Count -gt 0) '有 ITEM 行' "count=$($lines.Count)"
        # 第 10 列是名字：抽查前几条不含替换符且有实际内容
        $bad = @($lines | ForEach-Object { ($_ -split "`t")[9] } | Where-Object { $_ -and $_ -match [char]0xFFFD })
        Check ($bad.Count -eq 0) '所有文件名列都没有替换符'
    }
    Remove-Item $raw -Force -ErrorAction SilentlyContinue
}

$lines = @(Get-Content -LiteralPath $global:ResultFile -Encoding ASCII)
$fail = @($lines | Where-Object { $_ -eq '0' }).Count
$pass = @($lines | Where-Object { $_ -eq '1' }).Count
Remove-Item $global:ResultFile -Force -ErrorAction SilentlyContinue
Write-Host ''
Write-Host ("== 结果：{0} 通过，{1} 失败（共 {2} 项）" -f $pass, $fail, ($pass + $fail))
exit $(if ($fail -eq 0) { 0 } else { 1 })
