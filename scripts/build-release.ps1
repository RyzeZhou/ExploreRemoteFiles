# Build a development install directory: C++ DLL + self-contained CLI/GUI + scripts
# 用法：powershell -ExecutionPolicy Bypass -File scripts/build-release.ps1
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$distDir = Join-Path $root 'dist'
$nativeDir = Join-Path $distDir '.native-build'
$nativeDll = Join-Path $nativeDir 'ExplorerDataProviderFtp.dll'
New-Item -ItemType Directory -Force -Path $nativeDir | Out-Null
Set-Location "$root\src-cpp\ExplorerDataProviderFtp"

# 图标既是 DLL 的资源（IDI_ERF）也是客户端 exe 的图标；缺了就先生成一次。
# 生成器在客户端里（IconTool），所以这一步是"先构建客户端拿到生成器，再导出图标"。
$iconPath = Join-Path $root 'assets\erf.ico'
if (-not (Test-Path $iconPath)) {
    Write-Host '==> 0/5 生成 ERF 图标（assets/erf.ico）'
    & dotnet build (Join-Path $root 'src-client\RemoteFsClient\RemoteFsClient.csproj') -c Debug | Out-Null
    $gen = Join-Path $root 'src-client\RemoteFsClient\bin\Debug\net8.0-windows\RemoteFsClient.exe'
    if (-not (Test-Path $gen)) { throw '编译客户端失败，拿不到图标生成器' }
    & $gen --make-icon (Join-Path $root 'assets') | Out-Null
    if (-not (Test-Path $iconPath)) { throw '图标生成失败' }
}

Write-Host '==> 1/5 Build C++ DLL'
& powershell -NoProfile -ExecutionPolicy Bypass -File .\compile.ps1 -OutputPath $nativeDll
if ($LASTEXITCODE -ne 0) { throw 'C++ compile failed' }

Write-Host '==> 2/5 Prepare install directory'
$pkg = Join-Path $distDir 'ExplorerRemoteFs-win-x64'
$cliOut = Join-Path $pkg 'cli'
$clientOut = Join-Path $pkg 'client'
New-Item -ItemType Directory -Force -Path $pkg | Out-Null
# 清空而不是删除目录本身：如果某个进程把这个目录当成当前工作目录，
# Remove-Item 整个目录会失败（"being used by another process"，实测），
# 而删除里面的内容是成功的。清不干净就报错，绝不留下昨天的 DLL 混进包里。
Get-ChildItem $pkg -Force | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
if (Get-ChildItem $pkg -Force) {
    throw "无法清空 $pkg —— 有进程仍占用其中的文件（先关掉资源管理器/客户端再重试）。"
}
Copy-Item $nativeDll $pkg
Copy-Item "$root\scripts\release\install.ps1", "$root\scripts\release\uninstall.ps1", "$root\scripts\release\README.txt", "$root\scripts\release\explorer-translations.yaml", "$root\scripts\release\explorer-translations.example.yaml" $pkg

# erf-agent（C2a）：把源码 + 安装/卸载脚本带进包里，供安装器的 wslagent 任务调用。
# 放源码而不是预编译二进制：目标机是否有 musl 工具链不确定，而发行版内几乎必有
# gcc（install-agent.ps1 缺省就在发行版内现编）。两个 ps1 必须保持 UTF-8 BOM
# —— PS 5.1 无 BOM 会按 ANSI 读中文注释（已踩过，见 2c0a421）。
$agentOut = Join-Path $pkg 'wsl-agent'
New-Item -ItemType Directory -Force -Path $agentOut | Out-Null
Copy-Item "$root\src-agent\erf-agent.c", "$root\src-agent\install-agent.ps1", "$root\src-agent\uninstall-agent.ps1", "$root\src-agent\README.md" $agentOut
foreach ($f in 'install-agent.ps1', 'uninstall-agent.ps1') {
    $p = Join-Path $agentOut $f
    $bytes = [IO.File]::ReadAllBytes($p)
    if ($bytes.Length -lt 3 -or $bytes[0] -ne 0xEF -or $bytes[1] -ne 0xBB -or $bytes[2] -ne 0xBF) {
        [IO.File]::WriteAllBytes($p, [byte[]](0xEF, 0xBB, 0xBF) + $bytes)
        Write-Host "    fixed UTF-8 BOM: $f"
    }
}

Write-Host '==> 3/5 Publish CLI (self-contained win-x64)'
& dotnet publish (Join-Path $root 'src\ExplorerRemoteFs.Cli\ExplorerRemoteFs.Cli.csproj') -c Release -r win-x64 --self-contained true -o $cliOut
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath (Join-Path $cliOut 'ExplorerRemoteFs.Cli.exe'))) {
    throw 'CLI publish failed or ExplorerRemoteFs.Cli.exe is missing'
}

Write-Host '==> 4/5 Publish GUI client (self-contained win-x64)'
& dotnet publish (Join-Path $root 'src-client\RemoteFsClient\RemoteFsClient.csproj') -c Release -r win-x64 --self-contained true -o $clientOut
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath (Join-Path $clientOut 'RemoteFsClient.exe'))) {
    throw 'GUI publish failed or RemoteFsClient.exe is missing'
}

Write-Host '==> 5/5 Publish Codex handler (single-file, self-contained)'
# Codex 桌面客户端的自定义文件处理器：读 stdin JSON → 按 SSH 别名找到唯一站点 → erf: 导航。
# 单文件自包含，目标机不需要装 .NET；不能是控制台程序（每次点链接都会闪黑框）。
$codexOut = Join-Path $pkg 'codex'
& dotnet publish (Join-Path $root 'src\ErfCodexHandler\ErfCodexHandler.csproj') -c Release -r win-x64 --self-contained true -o $codexOut
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath (Join-Path $codexOut 'ErfCodexHandler.exe'))) {
    throw 'Codex handler publish failed or ErfCodexHandler.exe is missing'
}

# 处理器写进 config.toml 的 icon 是这个文件（本地图片绝对路径，Codex 文档支持的写法）。
# 它必须和 exe 同目录 —— 注册器按 AppContext.BaseDirectory 找，找不到就退回内置图标。
$codexIcon = Join-Path $codexOut 'erf-icon.png'
Copy-Item -LiteralPath (Join-Path $root 'assets\erf-256.png') -Destination $codexIcon -Force

Write-Host "DONE: $pkg"
