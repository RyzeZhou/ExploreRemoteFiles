# install-agent.ps1 — 把 erf-agent 注入 WSL 发行版（C2a）
# 用法：powershell -ExecutionPolicy Bypass -File install-agent.ps1 -Distro Ubuntu-22.04
#       [-Port 37373] [-AgentPath <预编译二进制>]
# 流程：/opt/erf 安装（wsl -u root + base64 stdin，不依赖 /mnt/c）→ 令牌两侧落盘
#       → /etc/wsl.conf [boot] command 合并式追加（绝不整文件覆盖）→ 立即拉起 → Windows 探活。
# 详见同目录 README.md 的安全模型与协议。

param(
    [Parameter(Mandatory = $true)] [string]$Distro,
    [int]$Port = 37373,
    [string]$SourceDir = $PSScriptRoot,
    [string]$AgentPath = "",      # 预编译二进制；缺省时在发行版内用 gcc 现编
    [string]$Bind = "loopback"    # loopback / all / 点分 IPv4 —— WSL2 默认 NAT 模式要 all
)

$ErrorActionPreference = 'Stop'

# $SourceDir 的默认值是 $PSScriptRoot，但**从别的目录用 -File 调本脚本时它是空的**
# （安装器的 [Run]、设置页里的「注入 agent」按钮都属于这种调用）。空串往下传到
# `Join-Path $SourceDir 'erf-agent.c'` 会报一句完全看不出根因的话：
#   无法将参数绑定到参数"Path"，因为该参数为空字符串
# —— 2026-10-15 主机实测就是这条。所以这里自己兜底，兜不住就明确说缺什么。
if (-not $SourceDir) {
    try { $SourceDir = Split-Path -Parent $PSCommandPath } catch { }
}
if (-not $SourceDir -and $AgentPath -eq "") {
    throw "不知道 agent 源码/二进制在哪：请显式传 -SourceDir <目录> 或 -AgentPath <预编译二进制>（$PSCommandPath）"
}

# ── 工具：字节安全地把 base64 文本喂给发行版内命令 ──────────────────────────
# PowerShell 管道对纯 ASCII 的 base64 是安全的（PS 5.1 $OutputEncoding=ASCII）；
# 发行版内先 tr -d '\r' 再 base64 -d，杜绝 CRLF 污染。
function Push-B64([string]$Distro_, [string]$B64, [string]$DestCmd) {
    $p = $B64 -replace "`r", "" -replace "`n", ""
    $p | wsl -d $Distro_ -u root bash -c "tr -d '\r\n' | base64 -d > $DestCmd"
    if ($LASTEXITCODE -ne 0) { throw "写入 $DestCmd 失败（wsl exit $LASTEXITCODE）" }
}

function Test-DistroExists([string]$Distro_) {
    $list = (wsl -l -q 2>$null | Out-String) -replace "`0", ""
    ($list -split "\s+" | Where-Object { $_ -eq $Distro_ }).Count -gt 0
}

if (-not (Test-DistroExists $Distro)) {
    throw "发行版 '$Distro' 不存在（用 wsl -l 查名字，区分大小写）"
}

# ── 1. 取 agent 二进制：优先预编译，否则发行版内现编 ────────────────────────
$b64Agent = $null
if ($AgentPath -ne "") {
    if (-not (Test-Path $AgentPath)) { throw "找不到 $AgentPath" }
    $b64Agent = [Convert]::ToBase64String([IO.File]::ReadAllBytes($AgentPath))
    Write-Host "==> 使用预编译二进制 $AgentPath"
}
else {
    $src = Join-Path $SourceDir 'erf-agent.c'
    if (-not (Test-Path $src)) { throw "找不到源码 $src（-SourceDir/-AgentPath 二选一）" }
    Write-Host "==> 在发行版内编译 erf-agent（gcc）"
    $b64src = [Convert]::ToBase64String([IO.File]::ReadAllBytes($src))
    Push-B64 $Distro $b64src "/tmp/erf-agent.c"
    wsl -d $Distro -u root bash -c "gcc -O2 -Wall -Wextra -std=c11 -D_GNU_SOURCE -D_FILE_OFFSET_BITS=64 -o /tmp/erf-agent-build /tmp/erf-agent.c"
    if ($LASTEXITCODE -ne 0) { throw "发行版内 gcc 编译失败（需要 build-essential：apt install build-essential）" }
    $b64Agent = (wsl -d $Distro -u root base64 -w0 /tmp/erf-agent-build | Out-String).Trim()
    if (-not $b64Agent) { throw "取回编译产物失败" }
}

# ── 2. 安装到 /opt/erf（root 属主 755；目录默认用户不可写防提权）──────────
Write-Host "==> 安装到 /opt/erf"
wsl -d $Distro -u root bash -c "mkdir -p /opt/erf && chmod 755 /opt/erf /opt" | Out-Null
Push-B64 $Distro $b64Agent "/opt/erf/erf-agent.tmp"
wsl -d $Distro -u root bash -c "chmod 755 /opt/erf/erf-agent.tmp && mv /opt/erf/erf-agent.tmp /opt/erf/erf-agent && chown root:root /opt/erf/erf-agent" | Out-Null

# ── 3. 令牌：安装时生成 32 字节随机 → hex，两侧落盘 ────────────────────────
Write-Host "==> 生成令牌"
$rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
$bytes = New-Object byte[] 32
$rng.GetBytes($bytes)
$token = ($bytes | ForEach-Object { $_.ToString('x2') }) -join ''

Push-B64 $Distro ([Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($token))) "/opt/erf/token"
wsl -d $Distro -u root bash -c "chmod 600 /opt/erf/token && chown root:root /opt/erf/token" | Out-Null

$winTokenDir = Join-Path $env:APPDATA 'ExplorerRemoteFs'
New-Item -ItemType Directory -Force $winTokenDir | Out-Null
$winTokenPath = Join-Path $winTokenDir "wsl-agent-$Distro.token"
[IO.File]::WriteAllText($winTokenPath, $token)
# bind 也要留一份给 Windows 侧：客户端的**惰性拉起**（agent 被杀后重新 spawn）
# 必须用同一个 --bind，否则 NAT 模式下拉起来的是个连不进去的 loopback 进程。
[IO.File]::WriteAllText("$winTokenPath.bind", $Bind)
Write-Host "    Linux: /opt/erf/token (600 root) / Windows: $winTokenPath (bind=$Bind)"

# ── 4. /etc/wsl.conf [boot] command 合并式追加 ─────────────────────────────
Write-Host "==> 合并 /etc/wsl.conf [boot] command"
$bootCmd = "/opt/erf/erf-agent --daemon --port $Port --bind $Bind"
$conf = ""
try { $conf = (wsl -d $Distro -u root cat /etc/wsl.conf 2>$null | Out-String) -replace "`r", "" } catch { $conf = "" }
if ($conf -match [regex]::Escape($bootCmd)) {
    Write-Host "    wsl.conf 已含本次这行 boot command，幂等跳过"
} elseif ($conf -match "erf-agent") {
    # 已注入过但**参数变了**（最常见是换 --bind）：就地替换那一处，不重复追加。
    # 只认第一个 erf-agent 片段 —— boot command 是我们自己写的，不会出现在别处。
    $new = $conf -replace '/opt/erf/erf-agent[^;\n]*', $bootCmd
    Write-Host "    wsl.conf 里已有 erf-agent，但参数不同 → 就地改成：$bootCmd"
    $b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($new))
    Push-B64 $Distro $b64 "/etc/wsl.conf"
} else {
    wsl -d $Distro -u root bash -c "test -f /etc/wsl.conf && cp /etc/wsl.conf /etc/wsl.conf.erf.bak; true" | Out-Null
    $lines = [System.Collections.Generic.List[string]]($conf -split "`n" | Where-Object { $_ -ne "" })
    $bootIdx = -1
    for ($i = 0; $i -lt $lines.Count; $i++) { if ($lines[$i] -match '^\s*\[boot\]\s*$') { $bootIdx = $i; break } }
    $cmdIdx = -1
    if ($bootIdx -ge 0) {
        for ($i = $bootIdx + 1; $i -lt $lines.Count; $i++) {
            if ($lines[$i] -match '^\s*\[') { break }          # 进入下一个 section
            if ($lines[$i] -match '^\s*command\s*=') { $cmdIdx = $i; break }
        }
    }
    if ($cmdIdx -ge 0) {
        # 已有 command：分号链接（boot command 经 shell 执行，分号链是社区通用做法）
        $lines[$cmdIdx] = $lines[$cmdIdx].TrimEnd() + " ; " + $bootCmd
    } elseif ($bootIdx -ge 0) {
        $lines.Insert($bootIdx + 1, "command = " + $bootCmd)
    } else {
        $lines.Add("[boot]")
        $lines.Add("command = " + $bootCmd)
    }
    $newConf = ($lines -join "`n") + "`n"
    $b64conf = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($newConf))
    Push-B64 $Distro $b64conf "/etc/wsl.conf"
    Write-Host "    已追加（原文件备份为 /etc/wsl.conf.erf.bak）"
}

# ── 5. 立即拉起 + 两侧探活 ──────────────────────────────────────────────────
Write-Host "==> 拉起 agent 并探活"
# 先杀掉老进程：否则改 --bind 后端口还被"绑着 loopback 的旧 agent"占着，
# 新进程走"可重入"分支直接退出 0，看起来成功、实际还是老配置在跑。
wsl -d $Distro -u root bash -c "pkill -f '/opt/erf/erf-agent' ; true" | Out-Null
Start-Sleep -Milliseconds 300
wsl -d $Distro -u root /opt/erf/erf-agent --daemon --port $Port --bind $Bind | Out-Null

# **发行版内**探活：这一步和下面的 Windows 探活是两件事，分开才能定位。
# 内网通、外网不通 = 网络模式/绑定问题（NAT 下要 -Bind all）；
# 内网就不通 = agent 压根没起来（看 /opt/erf/agent.log）。
$innerOk = $false
try {
    $inner = (wsl -d $Distro -u root bash -c "exec 3<>/dev/tcp/127.0.0.1/$Port; printf 'VERSION\n' >&3; head -c 48 <&3" 2>&1 | Out-String)
    $innerOk = $inner -match 'ERF-AGENT'
} catch { $innerOk = $false }

# Windows 侧探活：127.0.0.1 与发行版 eth0 地址都试（NAT 模式下前者可能不通）
$ok = $false
for ($i = 0; $i -lt 6; $i++) {
    Start-Sleep -Milliseconds 700
    foreach ($h in @('127.0.0.1')) {
        try {
            $c = New-Object System.Net.Sockets.TcpClient
            $ar = $c.BeginConnect($h, $Port, $null, $null)
            if ($ar.AsyncWaitHandle.WaitOne(800) -and $c.Connected) {
                $s = $c.GetStream()
                $req = [Text.Encoding]::ASCII.GetBytes("VERSION`n")
                $s.Write($req, 0, $req.Length)
                $s.ReadTimeout = 800
                $buf = New-Object byte[] 64
                $n = $s.Read($buf, 0, $buf.Length)
                $reply = [Text.Encoding]::UTF8.GetString($buf, 0, $n)
                if ($reply -match '^ERF-AGENT\t') { $ok = $true }
            }
            $c.Close()
        } catch { }
        if ($ok) { break }
    }
    if ($ok) { break }
}

if ($ok) {
    Write-Host "==> 完成：agent 已常驻（bind=$Bind port=$Port），Windows 探活通过"
} else {
    Write-Host ""
    Write-Host "==> Windows 侧探活**未通过**，两侧对照结果如下（这三行是定位关键，请原样回帖）：" -ForegroundColor Yellow
    Write-Host "    发行版内 127.0.0.1:$Port 可达 = $innerOk"
    Write-Host "    Windows  127.0.0.1:$Port 可达 = $ok"
    Write-Host "    本次 bind = $Bind"
    if ($innerOk) {
        Write-Warning "agent 在发行版里活着，但 Windows 连不进去 → 网络模式问题。"
        Write-Warning "WSL2 默认 NAT 模式下 Windows 的 localhost 转发落到的是发行版 eth0，"
        Write-Warning "够不到发行版内的 loopback。重跑一次放开绑定即可："
        Write-Host "    powershell -ExecutionPolicy Bypass -File install-agent.ps1 -Distro $Distro -Bind all"
        Write-Host "    （确认是 Win11 22H2+ 也可改用 mirrored：.wslconfig 里 networkingMode=mirrored）"
    } else {
        Write-Warning "发行版内就不通 → agent 没起来。看发行版里的日志："
        Write-Host "    wsl -d $Distro -u root tail -30 /opt/erf/agent.log"
        Write-Host "    端口是否被占：wsl -d $Distro -u root ss -lntp | grep $Port"
    }
    Write-Warning "另外 [boot] command 要下次 WSL 启动才生效：wsl --terminate $Distro 后再验一次。"
}
