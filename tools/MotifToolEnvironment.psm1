Set-StrictMode -Version Latest

<#
  .SYNOPSIS
  Point every per-user cache the build and test tools write at a folder inside this checkout.

  .DESCRIPTION
  A sandboxed agent may write only inside its worktree, and two worktrees building at once must not
  race on one per-user folder. Each tool below otherwise writes beside the user's home: the .NET CLI
  its first-run, telemetry and workload files; `dotnet run --file` its compiled program; NuGet its
  HTTP and plugin caches; Avalonia its build statistics; a child PowerShell its module cache. Any
  value the caller already set is kept, so a developer's own choice wins. The one exception to the
  checkout: on Linux and macOS XDG_CACHE_HOME defaults to <temp>/motif-xdg-cache-<checkout hash>,
  because pwsh's exit-time startup-profile write takes tens of seconds on drvfs.

  NuGet's global packages folder stays shared and per-user (NUGET_PACKAGES): restore fills it once,
  and builds only read it. Build temporary files stay in the system temporary folder, which every
  sandbox allows; a Windows test run moves its own with Initialize-MotifTestTemporaryDirectory.
  `tools/Test-HermeticBuild.ps1` fails when anything else writes outside the checkout.
#>
function Initialize-MotifToolEnvironment {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot)

    $cache = Join-Path $RepoRoot 'bin/.cache'

    # The shared packages folder is fixed first: DOTNET_CLI_HOME below would otherwise move NuGet's default.
    if ([string]::IsNullOrWhiteSpace($env:NUGET_PACKAGES)) {
        $profileRoot = if ($env:USERPROFILE) { $env:USERPROFILE } elseif ($env:HOME) { $env:HOME } else {
            [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile) }
        $env:NUGET_PACKAGES = Join-Path $profileRoot '.nuget/packages'
    }

    function Set-Default([string] $Name, [string] $Value) {
        if ([string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($Name))) {
            [Environment]::SetEnvironmentVariable($Name, $Value)
        }
    }

    Set-Default 'DOTNET_CLI_HOME' (Join-Path $cache 'dotnet-cli-home')
    Set-Default 'DOTNET_CLI_TELEMETRY_OPTOUT' '1'
    Set-Default 'MSBUILDTELEMETRYOPTOUT' '1'
    Set-Default 'TESTINGPLATFORM_TELEMETRY_OPTOUT' '1'
    Set-Default 'DOTNET_NOLOGO' '1'
    Set-Default 'DOTNET_SKIP_FIRST_TIME_EXPERIENCE' '1'
    Set-Default 'DOTNET_GENERATE_ASPNET_CERTIFICATE' 'false'
    Set-Default 'DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE' '1'
    Set-Default 'DOTNET_ADD_GLOBAL_TOOLS_TO_PATH' 'false'
    Set-Default 'NUGET_HTTP_CACHE_PATH' (Join-Path $cache 'nuget/http-cache')
    Set-Default 'NUGET_PLUGINS_CACHE_PATH' (Join-Path $cache 'nuget/plugins-cache')
    Set-Default 'POWERSHELL_TELEMETRY_OPTOUT' '1'
    Set-Default 'POWERSHELL_UPDATECHECK' 'Off'
    Set-Default 'PSModuleAnalysisCachePath' (Join-Path $cache 'powershell/ModuleAnalysisCache')

    # On Linux the application-data folders follow XDG; on Windows they are left to the user profile.
    if (-not $IsWindows) {
        Set-Default 'XDG_DATA_HOME' (Join-Path $cache 'xdg-data')
        # A child PowerShell writes its startup profile to XDG_CACHE_HOME as about 10,000 tiny writes. On a
        # WSL /mnt (drvfs) checkout that takes 45-90 s per start, so this one folder lives in the system
        # temporary folder (every sandbox allows it), named by the checkout so worktrees do not share it.
        $checkoutId = [BitConverter]::ToString([Security.Cryptography.SHA256]::HashData(
            [Text.Encoding]::UTF8.GetBytes([IO.Path]::GetFullPath($RepoRoot)))).Replace('-', '').Substring(0, 12).ToLowerInvariant()
        Set-Default 'XDG_CACHE_HOME' (Join-Path ([IO.Path]::GetTempPath()) "motif-xdg-cache-$checkoutId")
    }
}

<#
  .SYNOPSIS
  The folder a file-based tool's compiled program is kept in, inside this checkout.
#>
function Get-MotifToolArtifactsPath {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][string] $ToolName
    )

    Join-Path $RepoRoot "bin/.cache/runfile/$ToolName"
}

function Get-MotifIcuPayload {
    param([Parameter(Mandatory)][string] $RepoRoot)

    $rid = if ($IsMacOS) {
        if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'osx-arm64' } else { 'osx-x64' }
    } else { 'linux-x64' }
    $manifest = Get-Content -LiteralPath (Join-Path $RepoRoot 'tools/icu-payload.json') -Raw | ConvertFrom-Json
    [pscustomobject]@{ Rid = $rid; Payload = $manifest.rids.PSObject.Properties[$rid].Value }
}

<#
  .SYNOPSIS
  Throw, with the fix, unless MOTIF_SIL_ICU_STAGE names a staged SIL ICU folder that holds every library the payload lists. Off Windows only.

  .DESCRIPTION
  build.ps1 calls this before it restores or compiles, so a missing stage fails in seconds, not after the compile
  when the PanGloss interface gate cannot load libicu*.so.70.
#>
function Assert-MotifStagedIcu {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot)

    if ($IsWindows) { return }
    $info = Get-MotifIcuPayload -RepoRoot $RepoRoot
    $stage = $env:MOTIF_SIL_ICU_STAGE
    $how = if ($info.Rid -eq 'linux-x64') {
        "Stage it once with: bash tools/stage-sil-icu.sh (it prints the folder; no root needed)."
    } else {
        "Build it as the macOS legs of .github/workflows/ci.yml do (the payload is in tools/icu-payload.json)."
    }
    $fix = "Set MOTIF_SIL_ICU_STAGE to the staged SIL ICU folder: export it, or on a stile machine add it to the stile build env in machine.toml ([placements.<name>.build].env). $how See AGENTS.md, 'Linux and macOS need SIL ICU staged once'."
    if ([string]::IsNullOrWhiteSpace($stage)) {
        throw "MOTIF_SIL_ICU_STAGE is not set; the build would skip the SIL ICU libraries for $($info.Rid) and the PanGloss interface gate and every test that opens a FieldWorks project would fail. $fix"
    }
    if (-not (Test-Path -LiteralPath $stage -PathType Container)) {
        throw "MOTIF_SIL_ICU_STAGE is '$stage', which is not a folder. $fix"
    }
    $missing = @($info.Payload.libraries | ForEach-Object { [string] $_ } |
        Where-Object { -not (Test-Path -LiteralPath (Join-Path $stage $_)) })
    if ($missing.Count -gt 0) {
        throw "MOTIF_SIL_ICU_STAGE is '$stage', which lacks $($missing -join ', '). $fix"
    }
}

<#
  .SYNOPSIS
  Copy the staged SIL ICU libraries beside the product, the test hosts and the fault host, off Windows.

  .DESCRIPTION
  On Windows the SIL ICU package supplies its libraries through the build. On Linux and macOS they
  come from a staged folder named by MOTIF_SIL_ICU_STAGE, which CI fills and a developer fills once
  (the payload and its checksums are in tools/icu-payload.json). A missing or incomplete stage throws
  with the fix (Assert-MotifStagedIcu); nothing is skipped.
#>
function Copy-MotifStagedIcu {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][string] $Configuration
    )

    if ($IsWindows) { return $true }
    Assert-MotifStagedIcu -RepoRoot $RepoRoot
    $payload = (Get-MotifIcuPayload -RepoRoot $RepoRoot).Payload
    $libraries = @($payload.libraries | ForEach-Object { [string] $_ })
    $stage = $env:MOTIF_SIL_ICU_STAGE

    $pattern = if ($IsMacOS) { 'libicu*.dylib' } else { 'libicu*.so*' }
    foreach ($destination in @(
            (Join-Path $RepoRoot "bin/$Configuration/$($payload.nativeOutputDirectory)"),
            (Join-Path $RepoRoot "bin/$Configuration/tests/$($payload.nativeOutputDirectory)"),
            (Join-Path $RepoRoot "bin/$Configuration/tests/fault-host/$($payload.nativeOutputDirectory)"))) {
        [System.IO.Directory]::CreateDirectory($destination) | Out-Null
        # cp -a keeps the version symlinks the loader resolves.
        & cp -a (Get-ChildItem -LiteralPath $stage -Filter $pattern).FullName $destination
        if ($LASTEXITCODE -ne 0) { return $false }
        foreach ($library in $libraries) {
            if (-not (Test-Path -LiteralPath (Join-Path $destination $library))) {
                Write-Host "The staged SIL ICU folder $stage has no $library." -ForegroundColor Red
                return $false
            }
        }
    }
    return $true
}

# Measured 2026-12-14 (issue #1602): the peak bytes of test scratch one test.ps1 run holds at once, summed over its
# test processes, in a Worker + Commands -All run peaked at 1.01 GB over 6 test processes; 1.5 GB leaves room. The margin keeps the root from starving test hosts or tripping earlyoom.
$script:ScratchPeakBytesPerSlot = 1.5GB
$script:ScratchMarginBytes = 1GB
$script:ScratchRunPrefix = 'motif-run-'
$script:ScratchLockName = '.run.lock'
$script:ScratchLock = $null
# tmpfs is RAM: the machine keeps this much available beyond the scratch, so earlyoom stays quiet.
$script:ScratchMemoryReserveBytes = 6GB

<#
  .SYNOPSIS
  Linux: give this run's test scratch (TMPDIR) a folder on tmpfs when /dev/shm has room, else keep /tmp.

  .DESCRIPTION
  The suite makes thousands of short-lived project copies with SQLite wal/shm files; on the root SSD they are the
  biggest writer on the machine. tmpfs is RAM, so the folder is used only when /dev/shm has free space for
  Slots x the measured peak per run plus a margin. The run folder is <shm>/motif-run-<pid>; it also holds the
  run's XDG_CACHE_HOME, so child pwsh starts keep a startup profile without writing it to disk.
  Folders of dead runs (their lock is free) are swept first. Returns the folder, or $null when /tmp is kept. Remove-MotifLinuxScratchRoot
  deletes it at the end of the run.
#>
function Initialize-MotifLinuxScratchRoot {
    [CmdletBinding()]
    param(
        [int] $Slots = 1,
        [string] $SharedMemoryRoot = '/dev/shm',
        [long] $PeakBytesPerSlot = $script:ScratchPeakBytesPerSlot,
        [long] $MarginBytes = $script:ScratchMarginBytes,
        [long] $MemoryReserveBytes = $script:ScratchMemoryReserveBytes,
        [long] $MemAvailableBytes = -1
    )

    # tmpfs placement relies on GNU df, /proc/meminfo and Unix file modes: Linux only.
    if (-not $IsLinux) { return $null }
    if (-not (Test-Path -LiteralPath $SharedMemoryRoot -PathType Container)) {
        Write-Host "Test scratch: $SharedMemoryRoot is missing; using the system temporary folder."
        return $null
    }
    # A run holds an exclusive lock on its folder's lock file for its whole life, so a lock that can be taken
    # means the run is gone. This holds across PID namespaces that share the folder, which /proc/<pid> does not.
    foreach ($old in Get-ChildItem -LiteralPath $SharedMemoryRoot -Directory -Filter "$($script:ScratchRunPrefix)*" -ErrorAction SilentlyContinue) {
        $probe = $null
        try {
            $probe = [IO.File]::Open((Join-Path $old.FullName $script:ScratchLockName), [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        }
        catch { continue }
        try { Remove-Item -LiteralPath $old.FullName -Recurse -Force -ErrorAction SilentlyContinue }
        finally { $probe.Dispose() }
    }
    $free = [long] (& df -B1 --output=avail $SharedMemoryRoot 2>$null | Select-Object -Last 1)
    $needed = [long] [Math]::Max(1, $Slots) * $PeakBytesPerSlot + $MarginBytes
    if ($MemAvailableBytes -lt 0) {
        $line = Get-Content -LiteralPath '/proc/meminfo' -ErrorAction SilentlyContinue | Where-Object { $_ -match '^MemAvailable:\s+(\d+) kB' } | Select-Object -First 1
        $MemAvailableBytes = if ($line -match '(\d+) kB') { [long] $Matches[1] * 1024 } else { 0 }
    }
    if ($free -lt $needed -or $MemAvailableBytes -lt $needed + $MemoryReserveBytes) {
        Write-Host ("Test scratch: /tmp ({0:N0} MB free in $SharedMemoryRoot, {1:N0} MB RAM available; {2:N0} MB needed for {3} slot(s) plus {4:N0} MB RAM reserve); using the system temporary folder." -f
            ($free / 1MB), ($MemAvailableBytes / 1MB), ($needed / 1MB), [Math]::Max(1, $Slots), ($MemoryReserveBytes / 1MB))
        return $null
    }
    $directory = Join-Path $SharedMemoryRoot "$($script:ScratchRunPrefix)$PID"
    if (Test-Path -LiteralPath $directory) { Remove-Item -LiteralPath $directory -Recurse -Force -ErrorAction SilentlyContinue }
    $private = [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite -bor [IO.UnixFileMode]::UserExecute
    [IO.Directory]::CreateDirectory($directory, $private) | Out-Null
    $script:ScratchLock = [IO.File]::Open((Join-Path $directory $script:ScratchLockName), [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    $env:TMPDIR = $directory
    # A preset XDG_CACHE_HOME is a developer's choice; only the per-checkout default moves.
    if ($env:XDG_CACHE_HOME -and (Split-Path -Leaf $env:XDG_CACHE_HOME) -like 'motif-xdg-cache-*') {
        $cache = Join-Path $directory 'xdg-cache'
        [IO.Directory]::CreateDirectory($cache, $private) | Out-Null
        $env:XDG_CACHE_HOME = $cache
    }
    Write-Host ("Test scratch: tmpfs {0} ({1:N0} MB free, {2:N0} MB RAM available, {3:N0} MB needed for {4} slot(s))." -f $directory, ($free / 1MB), ($MemAvailableBytes / 1MB), ($needed / 1MB), [Math]::Max(1, $Slots))
    return $directory
}

<#
  .SYNOPSIS
  Release the run's lock and delete the run folder Initialize-MotifLinuxScratchRoot made; a path outside a motif-run-* folder is left alone.
#>
function Remove-MotifLinuxScratchRoot {
    [CmdletBinding()]
    param([string] $Directory)

    if ($script:ScratchLock) { $script:ScratchLock.Dispose(); $script:ScratchLock = $null }
    if ($Directory -and (Split-Path -Leaf $Directory) -like "$($script:ScratchRunPrefix)*" -and (Test-Path -LiteralPath $Directory)) {
        Remove-Item -LiteralPath $Directory -Recurse -Force -ErrorAction SilentlyContinue
    }
}

<#
  .SYNOPSIS
  On Windows, point TEMP and TMP for the whole test process tree at a folder inside this checkout.

  .DESCRIPTION
  The suite writes and deletes thousands of small files, SQLite databases and parser copies under the
  temporary folder, and Windows Defender scans each one as it is opened or closed. With TEMP in the
  user's Temp folder the Worker, Commands and LibLcm suites took two to three times as long as with TEMP
  inside a checkout under a folder Defender skips for build churn. A checkout is the place this
  repository already keeps every other per-run write. MOTIF_TEST_TEMP names another folder instead.
  macOS keeps the system folder: there is no on-access scanner. Linux uses tmpfs when it has room (Initialize-MotifLinuxScratchRoot).
  On macOS that folder is reached through a symbolic link ($TMPDIR is /var/folders/..., and /var is a link to
  /private/var). The product refuses any path that passes through a link, so every test that builds a scratch
  path under $TMPDIR would be refused, and a path compared after the system resolves it would not match the one
  the test built. macOS therefore keeps the system folder but names it by its real path.
  Returns the folder, or $null when the system folder is kept.
#>
function Initialize-MotifTestTemporaryDirectory {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [bool] $WindowsHost = $IsWindows,
        [bool] $MacHost = $IsMacOS,
        [int] $Slots = 1
    )

    if (-not $WindowsHost) {
        if ($MacHost) {
            $system = if ([string]::IsNullOrWhiteSpace($env:TMPDIR)) { '/tmp' } else { $env:TMPDIR }
            # pwd -P prints the physical directory, with every link resolved.
            $real = (& /bin/sh -c 'cd "$1" && pwd -P' sh $system 2>$null)
            if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($real)) { $env:TMPDIR = "$real".Trim() }
            return $null
        }
        return Initialize-MotifLinuxScratchRoot -Slots $Slots
    }
    $directory = $env:MOTIF_TEST_TEMP
    # A short name: tests build deep scratch paths below it and must stay under the Windows path limit.
    if ([string]::IsNullOrWhiteSpace($directory)) { $directory = Join-Path $RepoRoot 'bin/t' }
    $directory = [IO.Path]::GetFullPath($directory)
    [IO.Directory]::CreateDirectory($directory) | Out-Null
    $env:TEMP = $directory
    $env:TMP = $directory
    return $directory
}

Export-ModuleMember -Function Initialize-MotifToolEnvironment, Get-MotifToolArtifactsPath, Copy-MotifStagedIcu, Assert-MotifStagedIcu,
    Initialize-MotifTestTemporaryDirectory, Remove-MotifLinuxScratchRoot, Initialize-MotifLinuxScratchRoot
