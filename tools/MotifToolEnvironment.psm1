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
        # .NET reports no local application data folder until it exists, and `dotnet run` of a file then fails.
        if ($env:XDG_DATA_HOME -eq (Join-Path $cache 'xdg-data')) { [IO.Directory]::CreateDirectory($env:XDG_DATA_HOME) | Out-Null }
        # A child PowerShell writes its startup profile to XDG_CACHE_HOME as about 10,000 tiny writes. On a
        # WSL /mnt (drvfs) checkout that takes 45-90 s per start, so this one folder lives in the system
        # temporary folder (every sandbox allows it), named by the checkout so worktrees do not share it.
        Set-Default 'XDG_CACHE_HOME' (Join-Path ([IO.Path]::GetTempPath()) "motif-xdg-cache-$(Get-MotifCheckoutId $RepoRoot)")
    }
}

function Get-MotifCheckoutId {
    param([Parameter(Mandatory)][string] $RepoRoot)

    [BitConverter]::ToString([Security.Cryptography.SHA256]::HashData(
        [Text.Encoding]::UTF8.GetBytes([IO.Path]::GetFullPath($RepoRoot)))).Replace('-', '').Substring(0, 12).ToLowerInvariant()
}

# /dev/shm is writable by every user, and the grammar-data guard's program is run from a folder there.
function Test-MotifOwnFolder {
    param([Parameter(Mandatory)][string] $Path)

    $item = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    if (-not $item -or -not $item.PSIsContainer -or $item.LinkTarget) { return $false }
    # The item's User property needs PowerShell 7.4.
    return "$(& stat -c %u -- $Path 2>$null)" -ceq "$(& id -u)"
}

<#
  .SYNOPSIS
  Point this run's PowerShell caches at one RAM folder for this checkout, and return that folder.

  .DESCRIPTION
  Every pwsh a test run starts rewrites its module analysis cache and startup profile; in RAM that costs the disk
  nothing, and the folder outlives the run so the next one finds it warm. Only the checkout's own defaults from
  Initialize-MotifToolEnvironment move: a value the developer chose stays. A folder that is a link or another
  user's is refused. The folder records its checkout, and folders whose checkout is gone are removed.
  $null, with one warning, where shared memory is missing, full, read-only or not this user's.
#>
function Use-MotifRamToolCache {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot, [string] $SharedMemoryRoot = '/dev/shm')

    if (-not $IsLinux) { return $null }
    $folder = Join-Path $SharedMemoryRoot "motif-tools-$(Get-MotifCheckoutId $RepoRoot)"
    $moved = @{}
    if ($env:PSModuleAnalysisCachePath -eq (Join-Path $RepoRoot 'bin/.cache/powershell/ModuleAnalysisCache')) {
        $moved.PSModuleAnalysisCachePath = Join-Path $folder 'ModuleAnalysisCache'
    }
    if ($env:XDG_CACHE_HOME -and (Split-Path -Leaf $env:XDG_CACHE_HOME) -like 'motif-xdg-cache-*') {
        $moved.XDG_CACHE_HOME = Join-Path $folder 'xdg-cache'
    }
    $private = [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite -bor [IO.UnixFileMode]::UserExecute
    try {
        if (-not (Test-Path -LiteralPath $SharedMemoryRoot -PathType Container)) { throw "$SharedMemoryRoot is missing" }
        [IO.Directory]::CreateDirectory($folder, $private) | Out-Null
        if (-not (Test-MotifOwnFolder $folder)) { throw "$folder is a link or another user's" }
        [IO.File]::SetUnixFileMode($folder, $private)
        [IO.File]::WriteAllText((Join-Path $folder '.checkout'), [IO.Path]::GetFullPath($RepoRoot))
    }
    catch {
        Write-Warning "Tool caches stay out of shared memory: $($_.Exception.Message)"
        return $null
    }

    foreach ($other in Get-ChildItem -LiteralPath $SharedMemoryRoot -Directory -Filter 'motif-tools-*' -ErrorAction SilentlyContinue) {
        if (-not (Test-MotifOwnFolder $other.FullName)) { continue }
        $checkout = Get-Content -LiteralPath (Join-Path $other.FullName '.checkout') -Raw -ErrorAction SilentlyContinue
        if (-not $checkout) { continue }
        # A checkout whose parent cannot be listed is unseen (unmounted, hidden, no permission), not gone.
        try { $siblings = [IO.Directory]::GetFileSystemEntries((Split-Path -Parent $checkout)) }
        catch { continue }
        if ($siblings -cnotcontains $checkout) {
            Remove-Item -LiteralPath $other.FullName -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
    foreach ($entry in $moved.GetEnumerator()) { [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value) }
    return $folder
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

    $root = if ($env:MOTIF_TOOL_ARTIFACTS_ROOT) { $env:MOTIF_TOOL_ARTIFACTS_ROOT } else { Join-Path $RepoRoot 'bin/.cache/runfile' }
    Join-Path $root $ToolName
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
    $fix = "Set MOTIF_SIL_ICU_STAGE to the staged SIL ICU folder: export it, or on a stile machine add it to the stile build env in machine.toml ([placements.<name>.build].env). $how See docs/build-and-test.md, 'Linux and macOS need SIL ICU staged once'."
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
  Copy the staged SIL ICU libraries beside the product and the test hosts, off Windows.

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

    foreach ($destination in @(
            (Join-Path $RepoRoot "bin/$Configuration/$($payload.nativeOutputDirectory)"),
            (Join-Path $RepoRoot "bin/$Configuration/tests/$($payload.nativeOutputDirectory)"))) {
        [System.IO.Directory]::CreateDirectory($destination) | Out-Null
        # Only the names the payload lists: every load and dependency asks by those.
        foreach ($library in $libraries) {
            $source = Get-Item -LiteralPath (Join-Path $stage $library) -ErrorAction SilentlyContinue
            if ($source -and $source.LinkType) { $source = $source.ResolveLinkTarget($true) }
            $target = Join-Path $destination $library
            $current = Get-Item -LiteralPath $target -ErrorAction SilentlyContinue
            # cp -p keeps the source's time, so the same size and time mean this copy is current.
            if ($source -and $current -and -not $current.LinkType -and $current.Length -eq $source.Length -and
                [Math]::Abs(($current.LastWriteTimeUtc - $source.LastWriteTimeUtc).TotalSeconds) -lt 1) { continue }
            # An older build left a link here, and cp would write through it.
            Remove-Item -LiteralPath $target -Force -ErrorAction SilentlyContinue
            & cp -pL (Join-Path $stage $library) $target
            if ($LASTEXITCODE -ne 0) {
                Write-Host "Copying SIL ICU $library from $stage to $destination failed." -ForegroundColor Red
                return $false
            }
        }
    }
    return $true
}

# Measured 2026-12-22: a test process running a whole test project peaked at 1.18 GB, four such processes at 1.59 GB
# together; six sharded ones at 1.01 GB (PR #1606). One process is given 1.5 GB, each further one 0.125 GB.
$script:ScratchMinimumBytes = 1.5GB
$script:ScratchBytesPerProcess = 0.125GB
$script:ScratchMarginBytes = 1GB
$script:ScratchRunPrefix = 'motif-run-'
$script:ScratchLockName = '.run.lock'
$script:ScratchClaimName = '.claim'
$script:ScratchLock = $null
# tmpfs is RAM: the machine keeps this much available beyond the scratch, so earlyoom stays quiet.
$script:ScratchMemoryReserveBytes = 6GB

<#
  .SYNOPSIS
  Sweep dead runs' folders and add up what the live ones claim and have not written yet.
#>
function Get-MotifScratchClaimedBytes {
    param([Parameter(Mandatory)][string] $SharedMemoryRoot)

    # A run holds an exclusive lock on its folder's lock file for its whole life, so a lock that can be taken
    # means the run is gone. This holds across PID namespaces that share the folder, which /proc/<pid> does not.
    $claimed = [long] 0
    foreach ($old in Get-ChildItem -LiteralPath $SharedMemoryRoot -Directory -Filter "$($script:ScratchRunPrefix)*" -ErrorAction SilentlyContinue) {
        $probe = $null
        try {
            $probe = [IO.File]::Open((Join-Path $old.FullName $script:ScratchLockName), [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        }
        catch {
            $bytes = [long] 0
            $text = Get-Content -LiteralPath (Join-Path $old.FullName $script:ScratchClaimName) -Raw -ErrorAction SilentlyContinue
            if ([long]::TryParse("$text".Trim(), [ref] $bytes)) {
                # What the run has written is already gone from free space and MemAvailable.
                $written = [long] 0
                if ("$(& du -s -B1 -- $old.FullName 2>$null)" -match '^(\d+)') { $written = [long] $Matches[1] }
                $claimed += [Math]::Max([long] 0, $bytes - $written)
            }
            continue
        }
        try { Remove-Item -LiteralPath $old.FullName -Recurse -Force -ErrorAction SilentlyContinue }
        finally { $probe.Dispose() }
    }
    return $claimed
}

<#
  .SYNOPSIS
  Read the room, and claim it for this run when the most test processes that fit is at least -MinimumProcesses.

  .DESCRIPTION
  The read and the claim happen under one lock file, so two runs that start together cannot count the same room.
  Problem is 'lock-timeout' when that lock stayed taken for -LockWaitSeconds; nothing is read or claimed then.
#>
function Request-MotifScratchRoom {
    param(
        [string] $SharedMemoryRoot, [int] $Processes, [int] $MinimumProcesses, [long] $MinimumBytes, [long] $BytesPerProcess,
        [long] $ArtifactBytes, [long] $MarginBytes, [long] $MemoryReserveBytes, [double] $LockWaitSeconds, [scriptblock] $ReadMemAvailable, [scriptblock] $ReadFreeBytes,
        [scriptblock] $Clock, [scriptblock] $Sleep
    )

    $room = [pscustomobject]@{
        Directory = $null; Processes = 0; Problem = $null
        FreeBytes = [long] 0; MemAvailableBytes = [long] 0; ClaimedBytes = [long] 0; NeededBytes = [long] 0
    }
    $gatePath = Join-Path $SharedMemoryRoot ".motif-scratch-$([Environment]::UserName).lock"
    $deadline = (& $Clock) + $LockWaitSeconds
    $gate = $null
    while (-not $gate) {
        try { $gate = [IO.File]::Open($gatePath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None) }
        catch [IO.IOException] {
            if ((& $Clock) -ge $deadline) { $room.Problem = 'lock-timeout'; return $room }
            & $Sleep 0.05
        }
    }
    try {
        $room.ClaimedBytes = Get-MotifScratchClaimedBytes -SharedMemoryRoot $SharedMemoryRoot
        $room.FreeBytes = [long] (& $ReadFreeBytes $SharedMemoryRoot)
        $room.MemAvailableBytes = [long] (& $ReadMemAvailable)
        $others = $room.ClaimedBytes + $MarginBytes
        $room.NeededBytes = $others + $MinimumBytes + ($Processes - 1) * $BytesPerProcess + $ArtifactBytes
        for ($count = $Processes; $count -ge $MinimumProcesses; $count--) {
            $own = [long] ($MinimumBytes + ($count - 1) * $BytesPerProcess + $ArtifactBytes)
            $room.NeededBytes = $others + $own
            if ($room.FreeBytes -lt $others + $own -or $room.MemAvailableBytes -lt $others + $own + $MemoryReserveBytes) { continue }
            $directory = Join-Path $SharedMemoryRoot "$($script:ScratchRunPrefix)$PID"
            if (Test-Path -LiteralPath $directory) { Remove-Item -LiteralPath $directory -Recurse -Force -ErrorAction SilentlyContinue }
            $private = [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite -bor [IO.UnixFileMode]::UserExecute
            [IO.Directory]::CreateDirectory($directory, $private) | Out-Null
            $script:ScratchLock = [IO.File]::Open((Join-Path $directory $script:ScratchLockName), [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
            [IO.File]::WriteAllText((Join-Path $directory $script:ScratchClaimName), [string] $own)
            $room.Directory = $directory
            $room.Processes = $count
            break
        }
        return $room
    }
    finally { $gate.Dispose() }
}

<#
  .SYNOPSIS
  Point this process tree's TMPDIR at tmpfs, so test scratch stays off the disk; refuse a run that does not fit.

  .DESCRIPTION
  The suite makes thousands of short-lived project copies with SQLite wal/shm files; on the root SSD they are the
  biggest writer on the machine. tmpfs is RAM, so the folder is used only when /dev/shm has free space for this run's
  need (-MinimumBytes for one test process, -BytesPerProcess for each further one of -Processes, plus -ArtifactBytes,
  which a caller sets only when the run puts its results or prepared package in that folder) and a margin, on top of
  what live runs claim and have not yet written, and MemAvailable covers that plus a reserve.

  Short of room, or with the claim lock taken, the run waits up to -WaitSeconds, then takes the most test processes
  that fit. When not even one fits, or the shared-memory folder is missing or cannot be written, it throws with the
  figures, which the exception's Data['scratch'] also holds for the run receipt: scratch never moves to the disk
  unasked. -UseDisk (MOTIF_TEST_NO_TMPFS=1) asks for the system temporary folder. -EnterSlot takes the machine-wide
  test slot; it is not held while waiting for memory, and is given back when the run is refused.

  The run folder is <shm>/motif-run-<pid>; it holds the run's claim and its XDG_CACHE_HOME, so child pwsh starts
  keep a startup profile without writing it to disk. Folders of dead runs (their lock is free) are swept first.
  Returns Directory ($null with -UseDisk), Slot (what -EnterSlot returned), Processes (below -Processes the caller
  must run no more test processes than that) and Record (for the run receipt), or $null off Linux.
  Remove-MotifLinuxScratchRoot deletes the folder at the end of the run.
#>
function Initialize-MotifLinuxScratchRoot {
    [CmdletBinding()]
    param(
        [int] $Processes = 1,
        [string] $SharedMemoryRoot = '/dev/shm',
        [long] $MinimumBytes = $script:ScratchMinimumBytes,
        [long] $BytesPerProcess = $script:ScratchBytesPerProcess,
        [long] $ArtifactBytes = 0,
        [long] $MarginBytes = $script:ScratchMarginBytes,
        [long] $MemoryReserveBytes = $script:ScratchMemoryReserveBytes,
        [int] $WaitSeconds = 180,
        [int] $PollSeconds = 5,
        [double] $LockWaitSeconds = 5,
        [bool] $UseDisk = ($env:MOTIF_TEST_NO_TMPFS -eq '1'),
        [scriptblock] $EnterSlot,
        [scriptblock] $ReadMemAvailable = {
            $line = Get-Content -LiteralPath '/proc/meminfo' -ErrorAction SilentlyContinue | Where-Object { $_ -match '^MemAvailable:\s+(\d+) kB' } | Select-Object -First 1
            if ($line -match '(\d+) kB') { [long] $Matches[1] * 1024 } else { 0 }
        },
        [scriptblock] $ReadFreeBytes = { param($Root) & df -B1 --output=avail $Root 2>$null | Select-Object -Last 1 },
        [scriptblock] $Clock = { [Diagnostics.Stopwatch]::GetTimestamp() / [Diagnostics.Stopwatch]::Frequency },
        [scriptblock] $Sleep = { param($Seconds) Start-Sleep -Milliseconds ([int] ($Seconds * 1000)) }
    )

    # tmpfs placement relies on GNU df, /proc/meminfo and Unix file modes: Linux only.
    if (-not $IsLinux) { return $null }
    $wanted = [Math]::Max(1, $Processes)
    $slot = $null
    $room = $null
    $waited = 0.0
    if ($UseDisk) {
        if ($EnterSlot) { $slot = & $EnterSlot }
        $record = [ordered]@{
            folder = [IO.Path]::GetTempPath(); reason = 'disk'; problem = 'requested'; waitedSeconds = 0
            processesWanted = $wanted; processes = 0; freeBytes = $null; memAvailableBytes = $null
            claimedBytes = $null; neededBytes = $null; reserveBytes = $MemoryReserveBytes
        }
        Write-Host 'Test scratch: the system temporary folder (MOTIF_TEST_NO_TMPFS=1).'
        return [pscustomobject]@{ Directory = $null; Slot = $slot; Processes = $wanted; Record = $record }
    }
    $request = @{
        SharedMemoryRoot = $SharedMemoryRoot; Processes = $wanted; MinimumBytes = $MinimumBytes; BytesPerProcess = $BytesPerProcess
        ArtifactBytes = $ArtifactBytes; MarginBytes = $MarginBytes; MemoryReserveBytes = $MemoryReserveBytes
        LockWaitSeconds = $LockWaitSeconds; ReadMemAvailable = $ReadMemAvailable; ReadFreeBytes = $ReadFreeBytes; Clock = $Clock; Sleep = $Sleep
    }
    $switch = 'Free memory, or set MOTIF_TEST_NO_TMPFS=1 to put test scratch on the disk.'
    $start = & $Clock
    function Stop-Placement([string] $Why, [string] $Problem, $Room) {
        if ($slot) { $slot.Dispose() }
        $refusal = [InvalidOperationException]::new("Test scratch: $Why $switch")
        $refusal.Data['scratch'] = [ordered]@{
            folder = $null; reason = 'refused'; problem = $Problem; waitedSeconds = [Math]::Round((& $Clock) - $start, 1)
            processesWanted = $wanted; processes = 0; freeBytes = $(if ($Room) { $Room.FreeBytes }); memAvailableBytes = $(if ($Room) { $Room.MemAvailableBytes })
            claimedBytes = $(if ($Room) { $Room.ClaimedBytes }); neededBytes = $(if ($Room) { $Room.NeededBytes }); reserveBytes = $MemoryReserveBytes
        }
        throw $refusal
    }
    function Request-Room([int] $Minimum) {
        try { return Request-MotifScratchRoom @request -MinimumProcesses $Minimum }
        catch [UnauthorizedAccessException], [IO.IOException] {
            Stop-Placement "$SharedMemoryRoot cannot be written: $($_.Exception.Message)" 'unwritable'
        }
    }
    if (-not (Test-Path -LiteralPath $SharedMemoryRoot -PathType Container)) { Stop-Placement "$SharedMemoryRoot is missing." 'missing' }

    $announced = $null
    while ($true) {
        # A look that claims nothing: the slot is taken only once there is room, and given back if it went.
        $look = Request-Room ($wanted + 1)
        if (-not $look.Problem -and $look.FreeBytes -ge $look.NeededBytes -and $look.MemAvailableBytes -ge $look.NeededBytes + $MemoryReserveBytes) {
            if ($EnterSlot) { $slot = & $EnterSlot }
            $found = Request-Room $wanted
            if ($found.Directory) { $room = $found; break }
            if ($slot) { $slot.Dispose(); $slot = $null }
            $look = $found
        }
        $waited = (& $Clock) - $start
        if ($waited -ge $WaitSeconds) { break }
        $waitingFor = if ($look.Problem) { "the claim lock in $SharedMemoryRoot, which another run holds" } else { 'room in memory' }
        if ($announced -ne $waitingFor) {
            $figures = if ($look.Problem) { '' } else {
                " ({0:N0} MB RAM available, {1:N0} MB free in $SharedMemoryRoot; {2:N0} MB needed for {3} test process(es), {4:N0} MB of it claimed by other runs, plus {5:N0} MB RAM reserve)" -f
                    ($look.MemAvailableBytes / 1MB), ($look.FreeBytes / 1MB), ($look.NeededBytes / 1MB), $wanted, ($look.ClaimedBytes / 1MB), ($MemoryReserveBytes / 1MB)
            }
            Write-Host "Test scratch: waiting up to $WaitSeconds s for $waitingFor$figures." -ForegroundColor Yellow
            $announced = $waitingFor
        }
        & $Sleep $PollSeconds
    }
    if (-not $room) {
        if ($EnterSlot) { $slot = & $EnterSlot }
        $found = Request-Room 1
        if ($found.Problem) { Stop-Placement ("another run still held the claim lock in $SharedMemoryRoot after waiting {0:N0} s." -f $waited) 'lock-timeout' $found }
        if (-not $found.Directory) {
            Stop-Placement (("no room in memory after waiting {0:N0} s: one test process needs {1:N0} MB in $SharedMemoryRoot ({2:N0} MB free) and {3:N0} MB of available RAM ({4:N0} MB available); {5:N0} MB of that is claimed by other runs." -f
                $waited, ($found.NeededBytes / 1MB), ($found.FreeBytes / 1MB), (($found.NeededBytes + $MemoryReserveBytes) / 1MB), ($found.MemAvailableBytes / 1MB), ($found.ClaimedBytes / 1MB))) 'no-room' $found
        }
        $room = $found
    }

    $waited = [Math]::Round((& $Clock) - $start, 1)
    $directory = $room.Directory
    $count = $room.Processes
    $reason = if ($count -lt $wanted) { 'fewer-processes' } elseif ($announced) { 'waited' } else { 'memory-fine' }
    $record = [ordered]@{
        folder = $directory
        reason = $reason
        problem = $null
        waitedSeconds = $waited
        processesWanted = $wanted
        processes = $count
        freeBytes = $room.FreeBytes
        memAvailableBytes = $room.MemAvailableBytes
        claimedBytes = $room.ClaimedBytes
        neededBytes = $room.NeededBytes
        reserveBytes = $MemoryReserveBytes
    }
    $env:TMPDIR = $directory
    # A preset XDG_CACHE_HOME is a developer's choice; only the per-checkout default moves.
    if ($env:XDG_CACHE_HOME -and (Split-Path -Leaf $env:XDG_CACHE_HOME) -like 'motif-xdg-cache-*') {
        $cache = Join-Path $directory 'xdg-cache'
        [IO.Directory]::CreateDirectory($cache, [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite -bor [IO.UnixFileMode]::UserExecute) | Out-Null
        $env:XDG_CACHE_HOME = $cache
    }
    Write-Host ("Test scratch: tmpfs {0} ({1}; waited {2:N0} s; {3:N0} MB free, {4:N0} MB RAM available, {5:N0} MB needed for {6} test process(es))." -f
        $directory, $reason, $waited, ($room.FreeBytes / 1MB), ($room.MemAvailableBytes / 1MB), ($room.NeededBytes / 1MB), $count)
    return [pscustomobject]@{ Directory = $directory; Slot = $slot; Processes = $count; Record = $record }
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
  Removes the disk test-fixture cache under bin/.cache/test-fixtures (and its parent when empty), leaving RAM scratch,
  sibling configurations, and paths outside bin/.cache/test-fixtures alone.
#>
function Remove-MotifDiskFixtureCache {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [string] $CachePath
    )

    if ([string]::IsNullOrWhiteSpace($CachePath)) { return }
    $cacheRoot = [IO.Path]::GetFullPath((Join-Path $RepoRoot 'bin/.cache/test-fixtures')).TrimEnd(
        [IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
    $target = [IO.Path]::GetFullPath($CachePath).TrimEnd(
        [IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
    $underRoot = $target.StartsWith($cacheRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
        [string]::Equals($target, $cacheRoot, [StringComparison]::OrdinalIgnoreCase)
    if (-not $underRoot) { return }
    if (Test-Path -LiteralPath $target) {
        Remove-Item -LiteralPath $target -Recurse -Force -ErrorAction SilentlyContinue
    }
    if (-not [string]::Equals($target, $cacheRoot, [StringComparison]::OrdinalIgnoreCase) -and
        (Test-Path -LiteralPath $cacheRoot) -and
        -not (Get-ChildItem -LiteralPath $cacheRoot -Force -ErrorAction SilentlyContinue | Select-Object -First 1)) {
        Remove-Item -LiteralPath $cacheRoot -Force -ErrorAction SilentlyContinue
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
  macOS keeps the system folder: there is no on-access scanner. Linux is placed later, just before the test hosts
  start, by Initialize-MotifLinuxScratchRoot.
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
        [bool] $MacHost = $IsMacOS
    )

    if (-not $WindowsHost) {
        if ($MacHost) {
            $system = if ([string]::IsNullOrWhiteSpace($env:TMPDIR)) { '/tmp' } else { $env:TMPDIR }
            # pwd -P prints the physical directory, with every link resolved.
            $real = (& /bin/sh -c 'cd "$1" && pwd -P' sh $system 2>$null)
            if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($real)) { $env:TMPDIR = "$real".Trim() }
            return $null
        }
        return $null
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

Export-ModuleMember -Function Initialize-MotifToolEnvironment, Use-MotifRamToolCache, Get-MotifToolArtifactsPath, Copy-MotifStagedIcu, Assert-MotifStagedIcu,
    Initialize-MotifTestTemporaryDirectory, Remove-MotifLinuxScratchRoot, Remove-MotifDiskFixtureCache, Initialize-MotifLinuxScratchRoot
