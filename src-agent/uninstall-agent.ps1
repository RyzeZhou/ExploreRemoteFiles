# uninstall-agent.ps1 — 从 WSL 发行版移除 erf-agent（C2a）
# 用法：powershell -ExecutionPolicy Bypass -File uninstall-agent.ps1 -Distro Ubuntu-22.04
# 做的事：wsl.conf 反向合并（只摘我们的片段）→ 删 /opt/erf → 删 Windows 侧令牌 → 终止发行版。
# 幂等：没装过也能安全跑完。

param(
    [Parameter(Mandatory = $true)] [string]$Distro,
    [int]$Port = 37373
)

$ErrorActionPreference = 'Stop'
$marker = "/opt/erf/erf-agent"

# ── 1. wsl.conf 反向合并：只摘我们的片段，其余原样保留 ─────────────────────
$conf = ""
try { $conf = (wsl -d $Distro -u root cat /etc/wsl.conf 2>$null | Out-String) -replace "`r", "" } catch { $conf = "" }
if ($conf -match [regex]::Escape($marker)) {
    Write-Host "==> 从 /etc/wsl.conf 摘除 erf-agent 片段"
    wsl -d $Distro -u root bash -c "cp /etc/wsl.conf /etc/wsl.conf.erf.bak" | Out-Null
    # 在 PowerShell 里处理字符串行（避免编码依赖）：直接按行重建
    $all = $conf -split "`n"
    $out = New-Object System.Collections.Generic.List[string]
    $inBoot = $false; $removed = $false
    for ($i = 0; $i -lt $all.Count; $i++) {
        $line = $all[$i]
        if ($line -match '^\s*\[boot\]\s*$') { $inBoot = $true; $out.Add($line); continue }
        if ($line -match '^\s*\[') { $inBoot = $false; $out.Add($line); continue }
        if ($inBoot -and $line -match '^\s*command\s*=' -and $line -match [regex]::Escape($marker)) {
            # 去掉「 ; /opt/erf/erf-agent --daemon --port N」片段；若剩余为空则整行删除
            $new = ($line -replace '\s*;\s*/opt/erf/erf-agent[^;]*', '') -replace '\s*/opt/erf/erf-agent[^;]*;\s*', ''
            if ($new -match '^\s*command\s*=\s*$' -or $new -match '^\s*command\s*=\s*$') { $removed = $true; continue }   # command 变空 → 删行
            $out.Add($new); continue
        }
        $out.Add($line)
    }
    # [boot] 里若只剩空壳（无任何键）→ 删掉整个 section
    $final = New-Object System.Collections.Generic.List[string]
    for ($i = 0; $i -lt $out.Count; $i++) {
        if ($out[$i] -match '^\s*\[boot\]\s*$') {
            $hasKey = $false
            for ($j = $i + 1; $j -lt $out.Count; $j++) {
                if ($out[$j] -match '^\s*\[') { break }
                if ($out[$j].Trim() -ne '') { $hasKey = $true; break }
            }
            if (-not $hasKey) { continue }   # 跳过空 [boot]
        }
        $final.Add($out[$i])
    }
    $newConf = ($final -join "`n").TrimEnd() + "`n"
    $b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($newConf))
    $p = $b64 -replace "`r", "" -replace "`n", ""
    $p | wsl -d $Distro -u root bash -c "tr -d '\r\n' | base64 -d > /etc/wsl.conf"
    Write-Host "    完成（原文件备份为 /etc/wsl.conf.erf.bak）"
} else {
    Write-Host "==> wsl.conf 无 erf-agent 片段，跳过"
}

# ── 2. 删 /opt/erf（连 agent、令牌、日志一起）───────────────────────────────
Write-Host "==> 删除 /opt/erf"
wsl -d $Distro -u root bash -c "rm -rf /opt/erf" | Out-Null

# ── 3. 删 Windows 侧令牌 ───────────────────────────────────────────────────
$winTokenPath = Join-Path (Join-Path $env:APPDATA 'ExplorerRemoteFs') "wsl-agent-$Distro.token"
if (Test-Path $winTokenPath) { Remove-Item -Force $winTokenPath; Write-Host "==> 已删 $winTokenPath" }

# ── 4. 终止发行版：停掉在跑的 agent + 让 conf 改动下次启动生效 ──────────────
Write-Host "==> wsl --terminate $Distro（正在运行的 agent 随之停止）"
wsl --terminate $Distro 2>$null | Out-Null
Write-Host "==> 卸载完成"
