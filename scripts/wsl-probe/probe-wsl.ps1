# probe-wsl.ps1 - decide which channel ERF should use for a "local WSL" site.
#
# Three candidates are measured side by side:
#   A) \\wsl$  (9P over VMBus)     - zero deploy. Open question: does Windows expose real POSIX metadata?
#   B) AF_HYPERV / AF_VSOCK       - custom protocol on the VM bus. Capability probe only (no agent yet).
#   C) wsl.exe + stdio            - cost per call, and whether a resident agent is required.
#
# ASCII only on purpose: PowerShell 5.1 decodes BOM-less files as ANSI, and non-ASCII
# comments have eaten code lines in this repo before (see src-setup/build-inno.ps1).
#
# Run this ON THE WINDOWS HOST (the machine where WSL actually lives), not inside a VM
# that reaches WSL over a forwarded TCP port - there the whole question is moot.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File probe-wsl.ps1
#   powershell -NoProfile -ExecutionPolicy Bypass -File probe-wsl.ps1 -Distro Ubuntu -FileCount 2000
#
# It writes a Markdown report next to the script (wsl-probe-<stamp>.md) and cleans up
# everything it created inside WSL. It never touches existing files.

param(
    [string]$Distro = '',
    [int]$FileCount = 1000,
    [int]$BigFileMB = 64,
    [string]$OutFile = ''
)

$ErrorActionPreference = 'Continue'
$env:WSL_UTF8 = '1'   # make wsl.exe emit UTF-8 instead of UTF-16 (otherwise PS mangles it)

$results = New-Object System.Collections.ArrayList
$notes   = New-Object System.Collections.ArrayList
$stamp   = Get-Date -Format 'yyyyMMdd-HHmmss'
if (-not $OutFile) { $OutFile = Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) ("wsl-probe-$stamp.md") }

function Say([string]$text, [string]$color = 'Gray') { Write-Host $text -ForegroundColor $color }
function Section([string]$title) { Say ''; Say ("=== " + $title + " ===") 'Cyan' }
function Record([string]$name, $value) {
    $v = if ($null -eq $value) { '' } else { [string]$value }
    [void]$results.Add([pscustomobject]@{ Probe = $name; Result = $v })
    Say ("  [=] " + $name.PadRight(46) + " : " + $v) 'White'
}
function Note([string]$text) {
    [void]$notes.Add($text)
    Say ("  [!] " + $text) 'Yellow'
}
function Try-Run([scriptblock]$block) {
    try { return & $block } catch { return $null }
}
function Measure-Ms([scriptblock]$block) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    try { & $block | Out-Null } catch { }
    $sw.Stop()
    return [math]::Round($sw.Elapsed.TotalMilliseconds, 1)
}
function Median-Ms([scriptblock]$block, [int]$runs = 5) {
    $samples = @()
    for ($i = 0; $i -lt $runs; $i++) { $samples += (Measure-Ms $block) }
    $sorted = $samples | Sort-Object
    return [math]::Round($sorted[[int][math]::Floor($sorted.Count / 2)], 1)
}
# wsl.exe's output encoding is NOT stable across versions, and no single
# [Console]::OutputEncoding can satisfy all of them. Measured on two machines:
#   * inbox WSL on Win10 19045  - management output is UTF-16LE
#   * WSL 2.7.10 (Store) on Win11 26200 - the SAME commands write UTF-8
#     (host log: "WSL 版本: 2.7.10" decoded as UTF-16LE gave "南⁌觧겈본›⸲⸷〱〮")
#   * "wsl -d X -- <cmd>" passes the Linux child's bytes through verbatim - UTF-8
# WSL_UTF8=1 is not a fix either: measured ignored on the Win10 inbox build.
# So stop guessing the encoding. Capture the raw bytes and decide from the bytes.
#
# UTF-16LE keeps a 0x00 in most odd byte positions as soon as the text contains ASCII
# (colons, digits, paths), whereas UTF-8 text has almost none. That asymmetry is the tell.
function Decode-WslBytes([byte[]]$bytes) {
    if (-not $bytes -or $bytes.Length -eq 0) { return '' }
    if ($bytes.Length -lt 2) { return [string][char]$bytes[0] }
    $pairs = [int]($bytes.Length / 2)
    $oddNulls = 0
    for ($i = 1; $i -lt $bytes.Length; $i += 2) { if ($bytes[$i] -eq 0) { $oddNulls++ } }
    if ($pairs -gt 0 -and ($oddNulls / $pairs) -gt 0.3) {
        return [System.Text.Encoding]::Unicode.GetString($bytes)
    }
    return (New-Object System.Text.UTF8Encoding($false)).GetString($bytes)
}
function Invoke-WslRaw([string[]]$wslArgs) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = 'wsl.exe'
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.UseShellExecute = $false
    $quoted = @()
    foreach ($a in $wslArgs) {
        if ($a -match '[\s"]') { $quoted += ('"' + ($a -replace '"', '\"') + '"') } else { $quoted += $a }
    }
    $psi.Arguments = ($quoted -join ' ')
    $p = [System.Diagnostics.Process]::Start($psi)
    $outMs = New-Object System.IO.MemoryStream
    $errMs = New-Object System.IO.MemoryStream
    # Read both streams asynchronously: draining one to the end first can deadlock on a full pipe.
    $t1 = $p.StandardOutput.BaseStream.CopyToAsync($outMs)
    $t2 = $p.StandardError.BaseStream.CopyToAsync($errMs)
    $p.WaitForExit()
    $t1.Wait(); $t2.Wait()
    $text = (Decode-WslBytes $outMs.ToArray()) + (Decode-WslBytes $errMs.ToArray())
    return ($text -split "`r?`n")
}
# Management output and the pass-through bytes of "wsl -d X -- <cmd>" now share one
# byte-level decision, so a WSL version bump cannot silently reintroduce mojibake.
function WslRaw([string[]]$wslArgs) { return (Invoke-WslRaw $wslArgs) }
function Wsl([string]$distro, [string[]]$wslArgs) {
    # "--" already means "everything after this is the Linux command line". A leftover
    # "-e" (from the older "wsl -e bash -lc ..." spelling) then gets taken as the command
    # NAME, and bash dies with "- : invalid option" - measured on the host. Strip it here
    # so both spellings work and no call site has to remember.
    $a = @($wslArgs)
    if ($a.Count -gt 0 -and $a[0] -eq '-e') { $a = @($a[1..($a.Count - 1)]) }
    if ($distro) { return (Invoke-WslRaw (@('-d', $distro, '--') + $a)) }
    return (Invoke-WslRaw (@('--') + $a))
}
# Complex scripts must NOT travel on the command line. Measured on the host, with a script
# that contained "for i in $(seq 1 1000)":
#     bash: -c: line 2: syntax error near unexpected token `2'
#     bash: -c: line 2: `2'
# One command had turned into ~1000 lines: the "$(...)" substitution was executed EARLY,
# by a shell on the way in, and its output was spliced into the script. Quoting cannot fix
# that reliably (the quoting was verified correct - a plain argv handoff via
# ProcessStartInfo to bash.exe reproduced the intended behaviour exactly).
# So feed the script on stdin instead: "bash -s" is one metacharacter-free argument.
function Invoke-WslScript([string]$distro, [string]$script) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = 'wsl.exe'
    $line = '-- bash -s'
    if ($distro) { $line = '-d ' + $distro + ' -- bash -s' }
    $psi.Arguments = $line
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.UseShellExecute = $false
    $p = [System.Diagnostics.Process]::Start($psi)
    $outMs = New-Object System.IO.MemoryStream
    $errMs = New-Object System.IO.MemoryStream
    $t1 = $p.StandardOutput.BaseStream.CopyToAsync($outMs)
    $t2 = $p.StandardError.BaseStream.CopyToAsync($errMs)
    $p.StandardInput.Write($script)
    $p.StandardInput.Close()
    $p.WaitForExit()
    $t1.Wait(); $t2.Wait()
    $text = (Decode-WslBytes $outMs.ToArray()) + (Decode-WslBytes $errMs.ToArray())
    return ($text -split "`r?`n")
}
# An illegal path throws a parameter-binding error that -ErrorAction cannot suppress and
# try/catch does not reliably intercept - so validate the string before touching the FS.
function Test-PathSafe([string]$p) {
    if ([string]::IsNullOrWhiteSpace($p)) { return $false }
    if ($p -match '[<>:"|?*]') { return $false }
    try { return (Test-Path -LiteralPath $p -ErrorAction Stop) } catch { return $false }
}
# Defined up here on purpose: PowerShell resolves functions at call time in file order,
# and this one is called from the early-exit branch before the rest of the script runs.
function Write-Report {
    $lines = New-Object System.Collections.ArrayList
    [void]$lines.Add('# WSL channel probe - ERF')
    [void]$lines.Add('')
    [void]$lines.Add('Generated: ' + (Get-Date))
    [void]$lines.Add('')
    [void]$lines.Add('| Probe | Result |')
    [void]$lines.Add('|---|---|')
    foreach ($r in $results) {
        $v = ($r.Result -replace '\|', '\|')
        [void]$lines.Add('| ' + $r.Probe + ' | ' + $v + ' |')
    }
    if ($notes.Count -gt 0) {
        [void]$lines.Add('')
        [void]$lines.Add('## Notes')
        [void]$lines.Add('')
        foreach ($n in $notes) { [void]$lines.Add('- ' + $n) }
    }
    $utf8 = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllLines($OutFile, $lines, $utf8)
    Say ''
    Say ('Report written: ' + $OutFile) 'Green'
}

Say ("ERF WSL channel probe - " + (Get-Date)) 'Green'

# ---------------------------------------------------------------- 0. environment
Section '0. Environment'

$os = Try-Run { Get-CimInstance Win32_OperatingSystem }
if ($os) {
    Record 'Windows' ($os.Caption + ' (build ' + $os.BuildNumber + ')')
} else {
    Record 'Windows' ($env:OS + ' ' + [Environment]::OSVersion.Version)
}

$wslCmd = Get-Command wsl.exe -ErrorAction SilentlyContinue
if (-not $wslCmd) {
    Record 'wsl.exe' 'NOT FOUND - this is not a machine with WSL'
    Note 'wsl.exe is missing. Run this on the Windows host that actually runs WSL.'
} else {
    Record 'wsl.exe' $wslCmd.Source
}

$psv = $PSVersionTable.PSVersion.ToString()
Record 'PowerShell' $psv
Record 'CLR' ($PSVersionTable.CLRVersion)
$dotnetMajor = 0
try { $dotnetMajor = [Environment]::Version.Major } catch { }
Record '.NET major' $dotnetMajor
if ($dotnetMajor -lt 7) {
    Note 'File.GetUnixFileMode needs .NET 7+. This shell cannot test it; use UnixModeProbe (see README) or PowerShell 7.'
}

if ($wslCmd) {
    $ver = (Try-Run { (WslRaw @('--version')) -join ' / ' })
    Record 'wsl --version' $ver

    $list = (Try-Run { (WslRaw @('-l', '-v')) -join ' / ' })
    Record 'wsl -l -v' $list

    $status = (Try-Run { (WslRaw @('--status')) -join ' / ' })
    Record 'wsl --status' $status

    # Collect the installed distros once. A distro name is a simple identifier; anything
    # else means wsl.exe printed help or "no distros installed", which must NOT be mistaken
    # for a name - an earlier run did exactly that and built an illegal UNC path.
    $available = @()
    foreach ($line in @(Try-Run { WslRaw @('-l', '-q') })) {
        $t = ([string]$line) -replace "`0", ''
        $t = $t.Trim()
        if ($t -match '^[A-Za-z0-9][A-Za-z0-9._-]*$') { $available += $t }
    }
    Record 'Distros installed' $(if ($available.Count) { $available -join ', ' } else { '<none>' })

    # Honour -Distro only if it actually exists. A wrong name used to make EVERY probe fail
    # with WSL_E_DISTRO_NOT_FOUND while the run still looked like it was working (it printed
    # "report written" at the end) - and the whole point of this script is to come back with
    # DATA. So resolve, fall back to the default, and say what happened.
    if ($Distro) {
        $resolved = $available | Where-Object { $_ -eq $Distro } | Select-Object -First 1
        if (-not $resolved) {
            $resolved = $available | Where-Object { $_ -like ($Distro + '*') } | Select-Object -First 1
        }
        if ($resolved) {
            if ($resolved -ne $Distro) { Note ("-Distro '" + $Distro + "' resolved to '" + $resolved + "'.") }
            $Distro = $resolved
        } else {
            Note ("-Distro '" + $Distro + "' is not installed here. Falling back to the default distro.")
            $Distro = ''
        }
    }
    if (-not $Distro -and $available.Count -gt 0) { $Distro = $available[0] }

    Record 'Distro under test' $(if ($Distro) { $Distro } else { '<none found>' })
    if (-not $Distro) {
        Note 'No usable WSL distro here. Either WSL is not installed, or it has no distro yet.'
    }
}

if (-not $wslCmd -or -not $Distro) {
    Say ''
    Say 'No usable WSL distro found - stopping here.' 'Red'
    Write-Report
    return
}

# ---------------------------------------------------------------- 1. test data
Section '1. Prepare test data (inside WSL, then cleaned up at the end)'

$probeDir  = '/tmp/erf-wsl-probe-' + $stamp
# Single-quoted here-string: PowerShell expands nothing, so "$" stays literal and the
# shell receives exactly what is written. Placeholders are substituted afterwards.
$setupScript = @'
set -e
mkdir -p __PROBEDIR__/small
cd __PROBEDIR__/small
for i in $(seq 1 __FILECOUNT__); do : > f$i.txt; done
dd if=/dev/urandom of=__PROBEDIR__/big.bin bs=1M count=__BIGMB__ status=none
ln -sf f1.txt __PROBEDIR__/small/link.txt
stat -c '%a %U %G' __PROBEDIR__/small/f1.txt
'@
$setupScript = $setupScript.Replace('__PROBEDIR__', $probeDir).Replace('__FILECOUNT__', [string]$FileCount).Replace('__BIGMB__', [string]$BigFileMB)
$mk = Invoke-WslScript $Distro $setupScript
Record 'probe dir' $probeDir
Record 'created sample (small dir + big file + symlink)' (($mk | Out-String).Trim() -replace "`r?`n", ' | ')

# UNC forms. Both spellings exist; Win11 prefers wsl.localhost.
$uncDollar = '\\wsl$\' + $Distro + ($probeDir -replace '/', '\')
$uncLocal  = '\\wsl.localhost\' + $Distro + ($probeDir -replace '/', '\')
Record 'UNC (wsl$)' $uncDollar
Record 'UNC (wsl.localhost)' $uncLocal

# Reachability must be probed on a path that ALWAYS exists. Testing the probe directory
# (created a moment earlier) reports "unreachable" for the wrong reason when the sample
# setup failed - the host run did exactly that, hiding whether \\wsl$ works at all.
$uncRoot = ''
$unc = ''
foreach ($cand in @(
        @{ Root = ('\\wsl$\' + $Distro);          Probe = $uncDollar },
        @{ Root = ('\\wsl.localhost\' + $Distro); Probe = $uncLocal })) {
    if (Test-PathSafe $cand.Root) { $uncRoot = $cand.Root; $unc = $cand.Probe; break }
}
Record 'UNC distro root' $(if ($uncRoot) { $uncRoot } else { 'NEITHER \\wsl$ nor \\wsl.localhost resolves' })
if (-not $uncRoot) {
    Note 'Neither \\wsl$ nor \\wsl.localhost resolves for this distro. Path A is out until this works.'
}
if ($unc -and -not (Test-PathSafe $unc)) {
    Record 'UNC probe dir' ($unc + '  <- missing: the sample setup above failed')
    Note 'The probe directory is not visible over \\wsl$ - fix the sample setup first, then path A can run.'
    $unc = ''
}

# ---------------------------------------------------------------- 2. path A: 9P
Section '2. Path A - \\wsl$ (9P)'

if ($unc) {
    $uncSmall = Join-Path $unc 'small'

    $aList = Median-Ms { Get-ChildItem -LiteralPath $uncSmall -Force } 5
    Record 'A: list small dir (ms, median of 5)' $aList

    $aStat = Median-Ms { Get-Item -LiteralPath (Join-Path $uncSmall 'f1.txt') -Force } 5
    Record 'A: stat one file (ms, median of 5)' $aStat

    # metadata: what does Windows think the permissions are?
    $acl = Try-Run { (Get-Acl -LiteralPath (Join-Path $uncSmall 'f1.txt')).AccessToString }
    Record 'A: Get-Acl on a 0644 file' (($acl | Out-String).Trim() -replace "`r?`n", ' ; ')
    Note 'If that ACL is just "owner full control" for everything, the Unix mode was NOT mapped through.'

    # owner as Windows sees it
    $owner = Try-Run { (Get-Acl -LiteralPath (Join-Path $uncSmall 'f1.txt')).Owner }
    Record 'A: Owner' $owner

    # symlink
    $link = Try-Run { Get-Item -LiteralPath (Join-Path $uncSmall 'link.txt') -Force }
    if ($link) {
        Record 'A: symlink LinkType' $link.LinkType
        Record 'A: symlink Target' ($link.Target -join ',')
    } else {
        Record 'A: symlink' 'could not read it'
    }

    # real Unix mode for comparison
    $truth = Wsl $Distro @('-e', 'bash', '-lc', "stat -c '%a %U %G' $probeDir/small/f1.txt")
    Record 'TRUTH: wsl stat f1.txt (mode owner group)' (($truth | Out-String).Trim())
    Record 'TRUTH: wsl stat link.txt' (((Wsl $Distro @('-e', 'bash', '-lc', "stat -c '%a %U %G' $probeDir/small/link.txt")) | Out-String).Trim())

    # ---- the decisive test -------------------------------------------------
    # File.GetUnixFileMode exists from .NET 7 (PowerShell 7.3+). Its documented Windows
    # semantics are "Unix file modes over SMB" - whether the 9P layer behind \\wsl$
    # honours it decides which design path C takes. On a .NET Framework shell this
    # simply cannot be tested, which is why the CLR version is reported up top.
    $modeApi = $null
    try { $modeApi = [System.IO.File].GetMethod('GetUnixFileMode', [type[]]@([string])) } catch { }
    if ($modeApi) {
        $mode = Try-Run { [System.IO.File]::GetUnixFileMode((Join-Path $uncSmall 'f1.txt')).ToString() }
        Record 'A: File.GetUnixFileMode(f1.txt)' $(if ($mode) { $mode } else { 'threw' })
        Note 'Compare with TRUTH. If this disagrees or threw, the 9P layer does not surface Unix modes and path A alone is not enough.'
    } else {
        Record 'A: File.GetUnixFileMode' 'unavailable (this shell is .NET < 7) - rerun with PowerShell 7.3+'
        Note 'Run this same script under pwsh 7.3+ to settle the metadata question.'
    }

    # big file read throughput
    $bigUnc = Join-Path $unc 'big.bin'
    $swA = [System.Diagnostics.Stopwatch]::StartNew()
    $bytesA = 0
    try {
        $fs = [System.IO.File]::OpenRead($bigUnc)
        $buf = New-Object byte[] (1MB)
        while (($n = $fs.Read($buf, 0, $buf.Length)) -gt 0) { $bytesA += $n }
        $fs.Close()
    } catch { }
    $swA.Stop()
    if ($bytesA -gt 0) {
        $mbpsA = [math]::Round(($bytesA / 1MB) / $swA.Elapsed.TotalSeconds, 1)
        Record 'A: read big file' ("$([math]::Round($bytesA/1MB,1)) MB in $([math]::Round($swA.Elapsed.TotalSeconds,2)) s = $mbpsA MB/s")
    } else {
        Record 'A: read big file' 'FAILED'
    }
} else {
    Record 'A: all tests' 'skipped (no UNC path)'
}

# ---------------------------------------------------------------- 3. path C: wsl.exe
Section '3. Path C - wsl.exe subprocess cost'

$cold = Measure-Ms { & wsl.exe -d $Distro -- true }
Record 'C: wsl.exe -- true (cold, ms)' $cold

$warm = Median-Ms { & wsl.exe -d $Distro -- true } 5
Record 'C: wsl.exe -- true (ms, median of 5)' $warm
Note 'This is the per-call floor. If it is tens of ms, ERF must keep a resident agent instead of spawning one per operation.'

$statMs = Median-Ms { & wsl.exe -d $Distro -- stat -c '%a %U %G %s' "$probeDir/small/f1.txt" } 5
Record 'C: wsl.exe -- stat (ms, median of 5)' $statMs

$lsMs = Median-Ms { & wsl.exe -d $Distro -- ls -la "$probeDir/small" } 5
Record 'C: wsl.exe -- ls -la small dir (ms, median of 5)' $lsMs

# throughput through the stdio pipe
$swC = [System.Diagnostics.Stopwatch]::StartNew()
$bytesC = 0
try {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = 'wsl.exe'
    $psi.Arguments = "-d $Distro -- cat $probeDir/big.bin"
    $psi.RedirectStandardOutput = $true
    $psi.UseShellExecute = $false
    $p = [System.Diagnostics.Process]::Start($psi)
    $stream = $p.StandardOutput.BaseStream
    $buf = New-Object byte[] (1MB)
    while (($n = $stream.Read($buf, 0, $buf.Length)) -gt 0) { $bytesC += $n }
    $p.WaitForExit()
} catch { }
$swC.Stop()
if ($bytesC -gt 0) {
    $mbpsC = [math]::Round(($bytesC / 1MB) / $swC.Elapsed.TotalSeconds, 1)
    Record 'C: pipe big file' ("$([math]::Round($bytesC/1MB,1)) MB in $([math]::Round($swC.Elapsed.TotalSeconds,2)) s = $mbpsC MB/s")
} else {
    Record 'C: pipe big file' 'FAILED'
}

# ---------------------------------------------------------------- 4. path B: vsock
Section '4. Path B - AF_HYPERV / AF_VSOCK capability'

$vsockMod = Wsl $Distro @('-e', 'bash', '-lc', "lsmod 2>/dev/null | grep -i vsock || echo 'no vsock module listed'")
Record 'B: Linux vsock module' (($vsockMod | Out-String).Trim() -replace "`r?`n", ' | ')

$vsockDev = Wsl $Distro @('-e', 'bash', '-lc', "ls -l /dev/vsock 2>/dev/null || echo 'no /dev/vsock'")
Record 'B: /dev/vsock' (($vsockDev | Out-String).Trim())

$socat = Wsl $Distro @('-e', 'bash', '-lc', "command -v socat || command -v nc || echo 'neither socat nor nc'")
Record 'B: socat/nc present' (($socat | Out-String).Trim() -replace "`r?`n", ' | ')

$pid1 = Wsl $Distro @('-e', 'bash', '-lc', "cat /proc/1/comm 2>/dev/null; echo '---'; ps -p 1 -o comm= 2>/dev/null")
Record 'B: PID 1 (init)' (($pid1 | Out-String).Trim() -replace "`r?`n", ' | ')

Note 'Path B needs a listening AF_VSOCK port inside WSL and an AF_HYPERV client on Windows.'
Note 'This probe only checks capability. A real test requires writing the agent + client.'

# ---------------------------------------------------------------- 5. sanity checks
Section '5. Cross-checks worth knowing before choosing'

# Does a plain Windows file API see anything Unix-ish on \\wsl$?
if ($unc) {
    $attr = Try-Run { (Get-Item -LiteralPath (Join-Path $unc 'small\f1.txt') -Force).Attributes }
    Record 'A: FileAttributes' $attr
    $created = Try-Run { (Get-Item -LiteralPath (Join-Path $unc 'small\f1.txt') -Force).CreationTime }
    Record 'A: CreationTime' $created
}

# Can we ask WSL for metadata cheaply in batch (one call for the whole directory)?
$batchScript = @'
cd __PROBEDIR__/small
stat -c '%a|%U|%G|%s|%n' * | head -3
'@
$batchScript = $batchScript.Replace('__PROBEDIR__', $probeDir)
$batch = Invoke-WslScript $Distro $batchScript
Record 'C: single-call batch stat (first 3 lines)' (($batch | Out-String).Trim() -replace "`r?`n", ' /// ')
Note 'If one call can return the whole directory with metadata, path C becomes one round trip per directory - that is the design to aim for.'

# ---------------------------------------------------------------- cleanup
Section '6. Cleanup'
$rm = Wsl $Distro @('-e', 'bash', '-lc', "rm -rf $probeDir && echo removed")
Record 'cleanup' (($rm | Out-String).Trim())

# ---------------------------------------------------------------- report
Write-Report
Say ''
Say 'Hand this report back and the channel decision can be made from data.' 'Green'
