Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'MotifToolEnvironment.psm1') -Force

function Assert-Equal {
    param($Expected, $Actual, [string] $Message)
    if ($Expected -ne $Actual) { throw "$Message Expected '$Expected', got '$Actual'." }
}

$saved = @{ TEMP = $env:TEMP; TMP = $env:TMP; MOTIF_TEST_TEMP = $env:MOTIF_TEST_TEMP;
    MSBUILDTELEMETRYOPTOUT = $env:MSBUILDTELEMETRYOPTOUT }
$root = Join-Path ([IO.Path]::GetTempPath()) ('motif-tool-environment-' + [guid]::NewGuid().ToString('N'))
try {
    $env:MSBUILDTELEMETRYOPTOUT = $null
    Initialize-MotifToolEnvironment -RepoRoot $root
    Assert-Equal '1' $env:MSBUILDTELEMETRYOPTOUT 'MSBuild telemetry is off by default.'
    $env:MSBUILDTELEMETRYOPTOUT = 'caller-choice'
    Initialize-MotifToolEnvironment -RepoRoot $root
    Assert-Equal 'caller-choice' $env:MSBUILDTELEMETRYOPTOUT 'The caller keeps its MSBuild telemetry choice.'
    $env:MOTIF_TEST_TEMP = $null
    $env:TEMP = 'unchanged-temp'
    $env:TMP = 'unchanged-tmp'
    # The macOS branch calls /bin/sh, so it runs only off Windows.
    if (-not $IsWindows) {
        $kept = Initialize-MotifTestTemporaryDirectory -RepoRoot $root -WindowsHost $false -MacHost $true
        Assert-Equal $null $kept 'On macOS the system temporary folder is kept.'
    }
    Assert-Equal 'unchanged-temp' $env:TEMP 'Off Windows TEMP is untouched.'
    Assert-Equal 'unchanged-tmp' $env:TMP 'Off Windows TMP is untouched.'

    # macOS keeps the system folder but names it by its real path, because /var/folders is behind a link.
    if (-not $IsWindows) {
        $real = Join-Path $root 'real-tmp'
        [IO.Directory]::CreateDirectory($real) | Out-Null
        $link = Join-Path $root 'link-tmp'
        [IO.Directory]::CreateSymbolicLink($link, $real) | Out-Null
        $savedTmpDir = $env:TMPDIR
        try {
            $env:TMPDIR = $link
            $kept = Initialize-MotifTestTemporaryDirectory -RepoRoot $root -WindowsHost $false -MacHost $true
            Assert-Equal $null $kept 'macOS keeps the system temporary folder.'
            Assert-Equal ((& /bin/sh -c 'cd "$1" && pwd -P' sh $real)) $env:TMPDIR 'macOS TMPDIR names the real folder.'
            $env:TMPDIR = $link
        }
        finally { $env:TMPDIR = $savedTmpDir }
    }

    # Linux only: the tmpfs placement uses GNU df, /proc/meminfo, file locks and Unix file modes.
    if ($IsLinux) {
        $link = Join-Path $root 'link-tmp'
        $savedTmpDir = $env:TMPDIR
        try {
            $env:TMPDIR = $link
            # Linux: tmpfs only when the shared-memory folder has room for slots x peak + margin.
            $shm = Join-Path $root 'shm'
            [IO.Directory]::CreateDirectory($shm) | Out-Null
            $freeMb = [long] ((& df -B1 --output=avail $shm | Select-Object -Last 1)) / 1MB
            $short = Initialize-MotifLinuxScratchRoot -Slots 1000000 -SharedMemoryRoot $shm -PeakBytesPerSlot 1GB -MarginBytes 0
            Assert-Equal $null $short 'Too little room keeps the system temporary folder.'
            Assert-Equal $link $env:TMPDIR 'Linux TMPDIR is untouched when tmpfs has no room.'
            $savedXdg = $env:XDG_CACHE_HOME
            $env:XDG_CACHE_HOME = '/tmp/motif-xdg-cache-abc123'
            $stale = Join-Path $shm 'motif-run-2147483000'
            [IO.Directory]::CreateDirectory($stale) | Out-Null
            [IO.File]::WriteAllText((Join-Path $stale '.run.lock'), '')
            # A live run in another PID namespace: its lock is held, so the sweep must keep its folder.
            $live = Join-Path $shm 'motif-run-2147483001'
            [IO.Directory]::CreateDirectory($live) | Out-Null
            $liveLock = [IO.File]::Open((Join-Path $live '.run.lock'), [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
            $lowRam = Initialize-MotifLinuxScratchRoot -Slots 1 -SharedMemoryRoot $shm -PeakBytesPerSlot 1MB -MarginBytes 0 -MemoryReserveBytes 6GB -MemAvailableBytes 5GB
            Assert-Equal $null $lowRam 'Too little available RAM keeps the system temporary folder.'
            $run = Initialize-MotifLinuxScratchRoot -Slots 1 -SharedMemoryRoot $shm -PeakBytesPerSlot 1MB -MarginBytes 0 -MemoryReserveBytes 0 -MemAvailableBytes 64GB
            $mode = [IO.File]::GetUnixFileMode($run)
            Assert-Equal ([IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite -bor [IO.UnixFileMode]::UserExecute) $mode 'The run folder is mode 0700.'
            Assert-Equal (Join-Path $shm "motif-run-$PID") $run 'Room gives the run folder.'
            Assert-Equal $run $env:TMPDIR 'TMPDIR names the run folder.'
            Assert-Equal (Join-Path $run 'xdg-cache') $env:XDG_CACHE_HOME 'The default pwsh cache moves into the run folder.'
            if (Test-Path -LiteralPath $stale) { throw 'The folder of a dead run is swept.' }
            if (-not (Test-Path -LiteralPath $live)) { throw 'The folder of a run that holds its lock is kept.' }
            $liveLock.Dispose()
            Remove-MotifLinuxScratchRoot -Directory $run
            if (Test-Path -LiteralPath $run) { throw 'The run folder is removed at the end.' }
            $env:XDG_CACHE_HOME = '/preset/cache'
            $run = Initialize-MotifLinuxScratchRoot -Slots 1 -SharedMemoryRoot $shm -PeakBytesPerSlot 1MB -MarginBytes 0 -MemoryReserveBytes 0 -MemAvailableBytes 64GB
            Assert-Equal '/preset/cache' $env:XDG_CACHE_HOME 'A preset XDG_CACHE_HOME is kept.'
            Remove-MotifLinuxScratchRoot -Directory $run
            $env:XDG_CACHE_HOME = $savedXdg
        }
        finally { $env:TMPDIR = $savedTmpDir }
    }

    $expected = [IO.Path]::GetFullPath((Join-Path $root 'bin/t'))
    $moved = Initialize-MotifTestTemporaryDirectory -RepoRoot $root -WindowsHost $true
    Assert-Equal $expected $moved 'On Windows the folder is bin/t in the checkout.'
    Assert-Equal $expected $env:TEMP 'On Windows TEMP names the checkout folder.'
    Assert-Equal $expected $env:TMP 'On Windows TMP names the checkout folder.'
    if (-not (Test-Path -LiteralPath $expected -PathType Container)) { throw 'The folder must exist before tests start.' }

    $chosen = [IO.Path]::GetFullPath((Join-Path $root 'chosen'))
    $env:MOTIF_TEST_TEMP = $chosen
    $explicit = Initialize-MotifTestTemporaryDirectory -RepoRoot $root -WindowsHost $true
    Assert-Equal $chosen $explicit 'MOTIF_TEST_TEMP names the folder when set.'
    Assert-Equal $chosen $env:TEMP 'TEMP follows MOTIF_TEST_TEMP.'
    if (-not $IsWindows) {
        $savedXdg = $env:XDG_CACHE_HOME
        try {
            $env:XDG_CACHE_HOME = $null
            Initialize-MotifToolEnvironment -RepoRoot $root
            if (-not $env:XDG_CACHE_HOME.StartsWith([IO.Path]::GetTempPath().TrimEnd('/'), [StringComparison]::Ordinal)) {
                throw "XDG_CACHE_HOME must be in the system temporary folder (pwsh profile writes are slow on drvfs); got '$env:XDG_CACHE_HOME'."
            }
            $first = $env:XDG_CACHE_HOME
            $otherRoot = Join-Path ([IO.Path]::GetTempPath()) ('motif-tool-environment-other-' + [guid]::NewGuid().ToString('N'))
            $env:XDG_CACHE_HOME = $null
            Initialize-MotifToolEnvironment -RepoRoot $otherRoot
            if ($env:XDG_CACHE_HOME -eq $first) { throw 'Two checkout roots must get different XDG_CACHE_HOME folders.' }
            $env:XDG_CACHE_HOME = '/preset/cache'
            Initialize-MotifToolEnvironment -RepoRoot $root
            Assert-Equal '/preset/cache' $env:XDG_CACHE_HOME 'A preset XDG_CACHE_HOME is kept.'
        }
        finally { $env:XDG_CACHE_HOME = $savedXdg }
    }
    if (-not $IsWindows) {
        $repoRoot = Split-Path -Parent $PSScriptRoot
        $savedStage = $env:MOTIF_SIL_ICU_STAGE
        function Assert-IcuRefusal {
            param([string] $Pattern, [string] $Message)
            $text = $null
            try { Assert-MotifStagedIcu -RepoRoot $repoRoot } catch { $text = $_.Exception.Message }
            if ($null -eq $text) { throw "$Message It did not throw." }
            if ($text -notmatch $Pattern -or $text -notmatch 'MOTIF_SIL_ICU_STAGE' -or $text -notmatch 'AGENTS\.md') { throw "$Message The text was: $text" }
        }
        try {
            $env:MOTIF_SIL_ICU_STAGE = $null
            Assert-IcuRefusal 'is not set' 'An unset stage throws with the fix.'
            $env:MOTIF_SIL_ICU_STAGE = Join-Path $root 'no-such-stage'
            Assert-IcuRefusal 'not a folder' 'A missing stage folder throws with the fix.'
            $empty = Join-Path $root 'empty-stage'
            [IO.Directory]::CreateDirectory($empty) | Out-Null
            $env:MOTIF_SIL_ICU_STAGE = $empty
            Assert-IcuRefusal 'lacks' 'A stage without the libraries throws with the fix.'
        }
        finally { $env:MOTIF_SIL_ICU_STAGE = $savedStage }
    }
    Write-Host 'Tool environment checks passed.'
}
finally {
    $env:TEMP = $saved.TEMP
    $env:TMP = $saved.TMP
    $env:MOTIF_TEST_TEMP = $saved.MOTIF_TEST_TEMP
    $env:MSBUILDTELEMETRYOPTOUT = $saved.MSBUILDTELEMETRYOPTOUT
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
