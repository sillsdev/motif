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
            # Linux: tmpfs only with room in shared memory and RAM. Clock, memory and free space are faked.
            $shm = Join-Path $root 'shm'
            [IO.Directory]::CreateDirectory($shm) | Out-Null
            $script:now = 0.0
            $script:reads = 0
            $script:memory = @(64GB)
            $script:free = 1TB
            $place = @{
                SharedMemoryRoot = $shm; MinimumBytes = 2MB; BytesPerProcess = 1MB; MarginBytes = 0; MemoryReserveBytes = 6GB
                ArtifactBytes = 0; WaitSeconds = 20; PollSeconds = 5; UseDisk = $false
                Clock = { $script:now }
                Sleep = { param($Seconds) $script:now += $Seconds }
                ReadFreeBytes = { $script:free }
                ReadMemAvailable = { $script:memory[[Math]::Min($script:reads++, $script:memory.Count - 1)] }
            }
            function Invoke-Placement {
                param([int] $Processes = 1, [long[]] $Memory = @(64GB), [long] $Free = 1TB, [hashtable] $Extra = @{})
                $script:now = 0.0; $script:reads = 0; $script:memory = $Memory; $script:free = $Free
                $arguments = $place.Clone()
                foreach ($key in $Extra.Keys) { $arguments[$key] = $Extra[$key] }
                Initialize-MotifLinuxScratchRoot -Processes $Processes @arguments
            }
            $savedXdg = $env:XDG_CACHE_HOME
            $env:XDG_CACHE_HOME = '/tmp/motif-xdg-cache-abc123'
            $stale = Join-Path $shm 'motif-run-2147483000'
            [IO.Directory]::CreateDirectory($stale) | Out-Null
            [IO.File]::WriteAllText((Join-Path $stale '.run.lock'), '')
            [IO.File]::WriteAllText((Join-Path $stale '.claim'), [string] 1PB)

            $placed = Invoke-Placement
            $run = $placed.Directory
            Assert-Equal (Join-Path $shm "motif-run-$PID") $run 'Room at once gives the run folder.'
            Assert-Equal 'memory-fine' $placed.Record.reason 'Room at once is recorded.'
            Assert-Equal 0 $placed.Record.waitedSeconds 'Room at once waits for nothing.'
            $mode = [IO.File]::GetUnixFileMode($run)
            Assert-Equal ([IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite -bor [IO.UnixFileMode]::UserExecute) $mode 'The run folder is mode 0700.'
            Assert-Equal ([string] 2MB) (Get-Content -LiteralPath (Join-Path $run '.claim') -Raw) 'The run folder holds its claim.'
            Assert-Equal $run $env:TMPDIR 'TMPDIR names the run folder.'
            Assert-Equal (Join-Path $run 'xdg-cache') $env:XDG_CACHE_HOME 'The default pwsh cache moves into the run folder.'
            if (Test-Path -LiteralPath $stale) { throw 'The folder of a dead run is swept and its claim is not counted.' }
            foreach ($field in 'folder', 'reason', 'waitedSeconds', 'processesWanted', 'processes', 'freeBytes', 'memAvailableBytes', 'claimedBytes', 'neededBytes', 'reserveBytes') {
                if (-not $placed.Record.Contains($field) -or $null -eq $placed.Record[$field]) { throw "The receipt record lacks $field." }
            }
            Assert-Equal $run $placed.Record.folder 'The record names the folder.'
            Remove-MotifLinuxScratchRoot -Directory $run
            if (Test-Path -LiteralPath $run) { throw 'The run folder is removed at the end.' }
            $env:TMPDIR = $link

            # Room after a wait: the slot is taken only once there is room.
            $script:slotTaken = [Collections.Generic.List[double]]::new()
            $enter = { $script:slotTaken.Add($script:now); $null }
            $placed = Invoke-Placement -Memory 5GB, 5GB, 64GB -Extra @{ EnterSlot = $enter }
            Assert-Equal 'waited' $placed.Record.reason 'Room after a wait is recorded.'
            Assert-Equal 10 $placed.Record.waitedSeconds 'Two polls of five seconds.'
            Assert-Equal '10' ($script:slotTaken -join ',') 'No slot is taken while memory is short.'
            Remove-MotifLinuxScratchRoot -Directory $placed.Directory
            $env:TMPDIR = $link

            # Memory that goes away during the slot wait: the slot is given back before waiting again.
            $script:released = 0
            $giveBack = { [pscustomobject]@{} | Add-Member -PassThru -MemberType ScriptMethod -Name Dispose -Value { $script:released++ } }
            $placed = Invoke-Placement -Memory 64GB, 5GB, 64GB -Extra @{ EnterSlot = $giveBack }
            Assert-Equal 1 $script:released 'A slot is not held while waiting for memory.'
            Assert-Equal 'waited' $placed.Record.reason 'The run waits again after giving the slot back.'
            Remove-MotifLinuxScratchRoot -Directory $placed.Directory
            $env:TMPDIR = $link

            # Never room for twelve processes, room for eight.
            $placed = Invoke-Placement -Processes 12 -Memory (6GB + 9MB)
            Assert-Equal 'fewer-processes' $placed.Record.reason 'Room for fewer processes is recorded.'
            Assert-Equal 8 $placed.Processes 'The count that fits is returned.'
            Assert-Equal 12 $placed.Record.processesWanted 'The wanted count is recorded.'
            Assert-Equal 20 $placed.Record.waitedSeconds 'The wait is bounded.'
            Remove-MotifLinuxScratchRoot -Directory $placed.Directory
            $env:TMPDIR = $link

            function Assert-Refused {
                param([hashtable] $Arguments, [string] $Pattern, [string] $Message)
                $text = $null
                try { Invoke-Placement @Arguments | Out-Null } catch { $text = $_.Exception.Message }
                if ($null -eq $text) { throw "$Message It did not throw." }
                if ($text -notmatch $Pattern) { throw "$Message The text was: $text" }
                if ($text -notmatch 'MOTIF_TEST_NO_TMPFS=1') { throw "$Message It does not name the explicit disk switch: $text" }
                Assert-Equal $link $env:TMPDIR "$Message TMPDIR is untouched."
                if (@(Get-ChildItem -LiteralPath $shm -Directory -Filter "motif-run-$PID").Count -ne 0) { throw "$Message It left a run folder." }
            }
            $script:released = 0
            Assert-Refused @{ Processes = 12; Memory = 5GB; Extra = @{ EnterSlot = $giveBack } } `
                '(?s)after waiting 20 s.*5,120 MB' 'Never room fails after the wait, with the figures.'
            Assert-Equal 1 $script:released 'A refused run gives its slot back.'
            Assert-Refused @{ Free = 1MB } '\(1 MB free\)' 'A full shared-memory folder fails the run.'

            # The explicit switch is the one way to the disk, and it waits for nothing.
            $placed = Invoke-Placement -Memory 5GB -Extra @{ UseDisk = $true }
            Assert-Equal $null $placed.Directory 'The switch keeps the system temporary folder.'
            Assert-Equal 'disk' $placed.Record.reason 'The explicit choice is recorded.'
            Assert-Equal 'requested' $placed.Record.problem 'The record says it was asked for.'
            Assert-Equal 0 $placed.Record.waitedSeconds 'Asking for the disk waits for nothing.'
            Assert-Equal $link $env:TMPDIR 'The switch leaves TMPDIR alone.'

            # A run that puts nothing but scratch in the folder claims nothing else.
            $arguments = $place.Clone()
            $arguments.Remove('ArtifactBytes')
            $script:now = 0.0; $script:reads = 0; $script:memory = @(64GB); $script:free = 1TB
            $placed = Initialize-MotifLinuxScratchRoot -Processes 1 @arguments
            Assert-Equal ([string] 2MB) (Get-Content -LiteralPath (Join-Path $placed.Directory '.claim') -Raw) 'By default the claim is scratch alone.'
            Remove-MotifLinuxScratchRoot -Directory $placed.Directory
            $env:TMPDIR = $link

            # Results and the prepared package are claimed with the scratch when the caller says they are there.
            $placed = Invoke-Placement -Extra @{ ArtifactBytes = 3MB }
            Assert-Equal ([string] 5MB) (Get-Content -LiteralPath (Join-Path $placed.Directory '.claim') -Raw) 'The claim holds scratch and artifacts.'
            Remove-MotifLinuxScratchRoot -Directory $placed.Directory
            $env:TMPDIR = $link

            # Two live claims (runs in other PID namespaces hold their locks): what they have not written is counted.
            $live = foreach ($id in 2147483001, 2147483002) {
                $folder = Join-Path $shm "motif-run-$id"
                [IO.Directory]::CreateDirectory($folder) | Out-Null
                [IO.File]::WriteAllText((Join-Path $folder '.claim'), [string] 4MB)
                [IO.File]::Open((Join-Path $folder '.run.lock'), [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
            }
            # A run that wrote no claim (an older test.ps1) is kept and counts as nothing.
            $unclaimed = Join-Path $shm 'motif-run-2147483003'
            [IO.Directory]::CreateDirectory($unclaimed) | Out-Null
            $unclaimedLock = [IO.File]::Open((Join-Path $unclaimed '.run.lock'), [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
            $placed = Invoke-Placement -Processes 4 -Memory (6GB + 12MB)
            $unwritten = $placed.Record.claimedBytes
            if ($unwritten -gt 8MB -or $unwritten -lt 7MB) { throw "Both live claims are counted; got $unwritten." }
            Assert-Equal 3 $placed.Processes 'Claimed memory is not counted again.'
            if (@(Get-ChildItem -LiteralPath $shm -Directory -Filter 'motif-run-214748300*').Count -ne 3) { throw 'The folders of runs that hold their locks are kept.' }
            Remove-MotifLinuxScratchRoot -Directory $placed.Directory
            $env:TMPDIR = $link

            # Bytes a live run has written are already out of MemAvailable, so they come off its claim.
            [IO.File]::WriteAllBytes((Join-Path $shm 'motif-run-2147483001/data'), [byte[]]::new(3MB))
            [IO.File]::WriteAllBytes((Join-Path $shm 'motif-run-2147483002/data'), [byte[]]::new(5MB))
            $placed = Invoke-Placement
            $unwritten = $placed.Record.claimedBytes
            if ($unwritten -gt 1MB -or $unwritten -lt 512KB) { throw "Only the unwritten part of a claim counts, never below zero; got $unwritten." }
            Remove-MotifLinuxScratchRoot -Directory $placed.Directory
            $env:TMPDIR = $link
            $unclaimedLock.Dispose()
            $live.Dispose()

            # The real sizes: a run alone with 11 GB, and a second run beside one full run with 15.2 GB.
            $real = @{ MinimumBytes = 1.5GB; BytesPerProcess = 0.125GB; ArtifactBytes = 0.75GB; MarginBytes = 1GB }
            $placed = Invoke-Placement -Processes 12 -Memory 11GB -Extra $real
            Assert-Equal 'memory-fine' $placed.Record.reason 'A run alone with 11 GB gets memory at once.'
            Assert-Equal 12 $placed.Processes 'A run alone with 11 GB keeps its processes.'
            Remove-MotifLinuxScratchRoot -Directory $placed.Directory
            $env:TMPDIR = $link
            $full = Join-Path $shm 'motif-run-2147483004'
            [IO.Directory]::CreateDirectory($full) | Out-Null
            [IO.File]::WriteAllText((Join-Path $full '.claim'), [string] 3.75GB)
            $fullLock = [IO.File]::Open((Join-Path $full '.run.lock'), [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
            $placed = Invoke-Placement -Processes 12 -Memory 15.2GB -Extra $real
            Assert-Equal 'memory-fine' $placed.Record.reason 'A second run beside a full one with 15.2 GB gets memory at once.'
            Assert-Equal 12 $placed.Processes 'The second run keeps its processes.'
            Remove-MotifLinuxScratchRoot -Directory $placed.Directory
            $env:TMPDIR = $link
            $fullLock.Dispose()

            # A CI runner (8 GB shared memory, 14 GB of RAM) keeps its processes, and twelve would fit.
            foreach ($processes in 3, 12) {
                $placed = Invoke-Placement -Processes $processes -Memory 14300MB -Free 7993MB -Extra $real
                Assert-Equal 'memory-fine' $placed.Record.reason "A CI runner places $processes processes at once."
                Assert-Equal $processes $placed.Processes "A CI runner keeps $processes processes."
                Remove-MotifLinuxScratchRoot -Directory $placed.Directory
                $env:TMPDIR = $link
            }

            # The module's own sizes: one process needs clearly less than six, so fewer processes can help.
            $sizes = $place.Clone()
            foreach ($name in 'MinimumBytes', 'BytesPerProcess', 'MarginBytes', 'ArtifactBytes') { $sizes.Remove($name) }
            foreach ($case in @((1, 2560), (3, 2816), (6, 3200), (12, 3968))) {
                $script:now = 0.0; $script:reads = 0; $script:memory = @(64GB); $script:free = 1TB
                $placed = Initialize-MotifLinuxScratchRoot -Processes $case[0] @sizes
                Assert-Equal ($case[1] * 1MB) $placed.Record.neededBytes "The need of $($case[0]) processes."
                Remove-MotifLinuxScratchRoot -Directory $placed.Directory
                $env:TMPDIR = $link
            }

            # A claim lock that stays taken is waited for and then fails the run; nothing is claimed unlocked.
            $gate = [IO.File]::Open((Join-Path $shm ".motif-scratch-$([Environment]::UserName).lock"), [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
            try { Assert-Refused @{ Extra = @{ LockWaitSeconds = 5; PollSeconds = 5 } } 'claim lock' 'A lock that stays taken fails the run.' }
            finally { $gate.Dispose() }
            # The tries for the lock are part of the wait, so the whole is the limit and one last try.
            if ($script:now -lt 20 -or $script:now -gt 31) { throw "The lock is waited for up to the wait limit; got $($script:now)." }

            # A refusal carries its figures for the run receipt.
            $record = $null
            try { Invoke-Placement -Memory 5GB | Out-Null } catch { $record = $_.Exception.Data['scratch'] }
            if ($null -eq $record) { throw 'A refusal carries no record.' }
            Assert-Equal 'refused' $record.reason 'The record says the run was refused.'
            Assert-Equal 'no-room' $record.problem 'The record says why.'
            Assert-Equal 5GB $record.memAvailableBytes 'The record holds the memory seen.'
            Assert-Equal 20 $record.waitedSeconds 'The record holds the wait.'

            # A shared-memory folder that cannot be written.
            $closed = Join-Path $root 'closed-shm'
            [IO.Directory]::CreateDirectory($closed) | Out-Null
            [IO.File]::SetUnixFileMode($closed, [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserExecute)
            try { Assert-Refused @{ Extra = @{ SharedMemoryRoot = $closed } } 'cannot be written' 'An unwritable shared-memory folder fails the run.' }
            finally { [IO.File]::SetUnixFileMode($closed, [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite -bor [IO.UnixFileMode]::UserExecute) }

            $env:XDG_CACHE_HOME = '/preset/cache'
            $placed = Invoke-Placement
            Assert-Equal '/preset/cache' $env:XDG_CACHE_HOME 'A preset XDG_CACHE_HOME is kept.'
            Assert-Equal 0 $placed.Record.claimedBytes 'Claims of runs that ended are swept.'
            Remove-MotifLinuxScratchRoot -Directory $placed.Directory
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

        $savedData = $env:XDG_DATA_HOME
        $freshRoot = Join-Path ([IO.Path]::GetTempPath()) ('motif-tool-environment-data-' + [guid]::NewGuid().ToString('N'))
        try {
            $env:XDG_DATA_HOME = $null
            Initialize-MotifToolEnvironment -RepoRoot $freshRoot
            if (-not (Test-Path -LiteralPath $env:XDG_DATA_HOME -PathType Container)) {
                throw 'The default XDG_DATA_HOME must exist: dotnet run of a file fails without it.'
            }
        }
        finally {
            $env:XDG_DATA_HOME = $savedData
            Remove-Item -LiteralPath $freshRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
    if (-not $IsWindows) {
        $repoRoot = Split-Path -Parent $PSScriptRoot
        $savedStage = $env:MOTIF_SIL_ICU_STAGE
        function Assert-IcuRefusal {
            param([string] $Pattern, [string] $Message)
            $text = $null
            try { Assert-MotifStagedIcu -RepoRoot $repoRoot } catch { $text = $_.Exception.Message }
            if ($null -eq $text) { throw "$Message It did not throw." }
            if ($text -notmatch $Pattern -or $text -notmatch 'MOTIF_SIL_ICU_STAGE' -or $text -notmatch 'docs/build-and-test\.md') { throw "$Message The text was: $text" }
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

            # A stage holds version links and unlisted libraries; the output gets the listed names only, as files.
            $fakeRepo = Join-Path $root 'icu-repo'
            [IO.Directory]::CreateDirectory((Join-Path $fakeRepo 'tools')) | Out-Null
            Copy-Item -LiteralPath (Join-Path $repoRoot 'tools/icu-payload.json') -Destination (Join-Path $fakeRepo 'tools')
            $rid = if (-not $IsMacOS) { 'linux-x64' }
                elseif ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'osx-arm64' }
                else { 'osx-x64' }
            $listed = @((Get-Content -LiteralPath (Join-Path $repoRoot 'tools/icu-payload.json') -Raw |
                ConvertFrom-Json).rids.PSObject.Properties[$rid].Value.libraries)
            $full = Join-Path $root 'full-stage'
            [IO.Directory]::CreateDirectory($full) | Out-Null
            foreach ($library in $listed) {
                [IO.File]::WriteAllText((Join-Path $full "real-$library"), $library)
                New-Item -ItemType SymbolicLink -Path (Join-Path $full $library) -Target "real-$library" | Out-Null
            }
            [IO.File]::WriteAllText((Join-Path $full 'libicutest.unlisted'), 'unlisted')
            $env:MOTIF_SIL_ICU_STAGE = $full
            if (-not (Copy-MotifStagedIcu -RepoRoot $fakeRepo -Configuration 'Debug')) { throw 'Copying a complete stage failed.' }
            foreach ($output in 'bin/Debug', 'bin/Debug/tests') {
                $copied = @(Get-ChildItem -LiteralPath (Join-Path $fakeRepo $output) -File)
                Assert-Equal (($listed | Sort-Object) -join ' ') (($copied.Name | Sort-Object) -join ' ') "The names in $output."
                Assert-Equal 0 @($copied | Where-Object LinkType).Count "No copied library in $output is a link."
            }
            # A current copy is left alone; an older build's link is replaced, not written through.
            $kept = Join-Path $fakeRepo "bin/Debug/$($listed[0])"
            $time = (Get-Item -LiteralPath $kept).LastWriteTimeUtc
            [IO.File]::WriteAllText($kept, ('x' * $listed[0].Length))
            (Get-Item -LiteralPath $kept).LastWriteTimeUtc = $time
            $linked = Join-Path $fakeRepo "bin/Debug/$($listed[1])"
            $older = Join-Path $fakeRepo 'bin/Debug/older'
            [IO.File]::WriteAllText($older, 'older')
            Remove-Item -LiteralPath $linked
            New-Item -ItemType SymbolicLink -Path $linked -Target 'older' | Out-Null
            if (-not (Copy-MotifStagedIcu -RepoRoot $fakeRepo -Configuration 'Debug')) { throw 'Copying again failed.' }
            Assert-Equal ('x' * $listed[0].Length) ([IO.File]::ReadAllText($kept)) 'A current copy is not rewritten.'
            Assert-Equal $null (Get-Item -LiteralPath $linked).LinkType 'An old link is replaced by a file.'
            Assert-Equal 'older' ([IO.File]::ReadAllText($older)) 'Nothing is written through the old link.'
        }
        finally { $env:MOTIF_SIL_ICU_STAGE = $savedStage }
    }
    if ($IsLinux) {
        $names = 'PSModuleAnalysisCachePath', 'XDG_CACHE_HOME', 'XDG_DATA_HOME'
        $before = @{}
        foreach ($name in $names) { $before[$name] = [Environment]::GetEnvironmentVariable($name); [Environment]::SetEnvironmentVariable($name, $null) }
        try {
            $memory = Join-Path $root 'shared-memory'
            [IO.Directory]::CreateDirectory($memory) | Out-Null
            $gone = Join-Path $memory 'motif-tools-gone'
            $unrecorded = Join-Path $memory 'motif-tools-unrecorded'
            foreach ($other in $gone, $unrecorded) { [IO.Directory]::CreateDirectory($other) | Out-Null }
            [IO.File]::WriteAllText((Join-Path $gone '.checkout'), (Join-Path $root 'removed-checkout'))
            $unseen = Join-Path $memory 'motif-tools-unseen'
            [IO.Directory]::CreateDirectory($unseen) | Out-Null
            [IO.File]::WriteAllText((Join-Path $unseen '.checkout'), (Join-Path $root 'unmounted/checkout'))
            Initialize-MotifToolEnvironment -RepoRoot $root
            $folder = Use-MotifRamToolCache -RepoRoot $root -SharedMemoryRoot $memory
            Assert-Equal (Join-Path $folder 'ModuleAnalysisCache') $env:PSModuleAnalysisCachePath 'The default module cache moves to shared memory.'
            Assert-Equal (Join-Path $folder 'xdg-cache') $env:XDG_CACHE_HOME 'The default pwsh cache moves to shared memory.'
            Assert-Equal $folder (Use-MotifRamToolCache -RepoRoot $root -SharedMemoryRoot $memory) 'The next run finds the same folder.'
            if (Test-Path -LiteralPath $gone) { throw 'The folder of a removed checkout must be removed.' }
            if (-not (Test-Path -LiteralPath $unrecorded)) { throw 'A folder that records no checkout is left alone.' }
            if (-not (Test-Path -LiteralPath $unseen)) { throw 'A checkout whose parent cannot be read is not gone.' }
            $said = @()
            if (Use-MotifRamToolCache -RepoRoot $root -SharedMemoryRoot (Join-Path $root 'no-memory') -WarningVariable said -WarningAction SilentlyContinue) {
                throw 'Missing shared memory gives no folder.'
            }
            Assert-Equal 1 $said.Count 'Missing shared memory warns once.'
            $elsewhere = Join-Path $root 'elsewhere'
            [IO.Directory]::CreateDirectory($elsewhere) | Out-Null
            Remove-Item -LiteralPath $folder -Recurse -Force
            [IO.Directory]::CreateSymbolicLink($folder, $elsewhere) | Out-Null
            if (Use-MotifRamToolCache -RepoRoot $root -SharedMemoryRoot $memory -WarningAction SilentlyContinue) { throw 'A folder that is a link must be refused.' }
            if (Get-ChildItem -LiteralPath $elsewhere -Force) { throw 'Nothing may be written through the link.' }
            [IO.Directory]::Delete($folder)
            $env:PSModuleAnalysisCachePath = '/chosen/cache'
            $env:XDG_CACHE_HOME = '/chosen/xdg'
            Use-MotifRamToolCache -RepoRoot $root -SharedMemoryRoot $memory | Out-Null
            Assert-Equal '/chosen/cache' $env:PSModuleAnalysisCachePath 'A chosen module cache stays.'
            Assert-Equal '/chosen/xdg' $env:XDG_CACHE_HOME 'A chosen pwsh cache stays.'
        }
        finally { foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name, $before[$name]) } }
    }

    # Disk test-fixture cache cleanup (#2812): removes only bin/.cache/test-fixtures/<Configuration> and leaves siblings/outside paths alone.
    $fixtureRepo = Join-Path $root 'fixture-cleanup'
    $debugFixtures = Join-Path $fixtureRepo 'bin/.cache/test-fixtures/Debug'
    $releaseFixtures = Join-Path $fixtureRepo 'bin/.cache/test-fixtures/Release'
    $outsideFixtures = Join-Path $fixtureRepo 'outside/test-fixtures'
    [IO.Directory]::CreateDirectory((Join-Path $debugFixtures 'master-abc/MotifTestProj')) | Out-Null
    [IO.Directory]::CreateDirectory($releaseFixtures) | Out-Null
    [IO.Directory]::CreateDirectory($outsideFixtures) | Out-Null
    Set-Content -LiteralPath (Join-Path $debugFixtures 'master-abc/MotifTestProj/test.fwdata') -Value 'fwdata'
    Set-Content -LiteralPath (Join-Path $debugFixtures 'master-abc.lock') -Value 'lock'
    Set-Content -LiteralPath (Join-Path $releaseFixtures 'keep.fwdata') -Value 'keep'
    Set-Content -LiteralPath (Join-Path $outsideFixtures 'keep.fwdata') -Value 'keep'

    Remove-MotifDiskFixtureCache -RepoRoot $fixtureRepo -CachePath $outsideFixtures
    if (-not (Test-Path -LiteralPath (Join-Path $outsideFixtures 'keep.fwdata'))) {
        throw 'Remove-MotifDiskFixtureCache must leave paths outside bin/.cache/test-fixtures alone.'
    }
    Remove-MotifDiskFixtureCache -RepoRoot $fixtureRepo -CachePath $debugFixtures
    if (Test-Path -LiteralPath $debugFixtures) {
        throw 'Remove-MotifDiskFixtureCache must remove the target configuration fixture cache.'
    }
    if (-not (Test-Path -LiteralPath (Join-Path $releaseFixtures 'keep.fwdata'))) {
        throw 'Remove-MotifDiskFixtureCache must leave sibling configuration caches alone.'
    }
    Remove-MotifDiskFixtureCache -RepoRoot $fixtureRepo -CachePath $releaseFixtures
    if (Test-Path -LiteralPath (Join-Path $fixtureRepo 'bin/.cache/test-fixtures')) {
        throw 'Remove-MotifDiskFixtureCache must remove the empty bin/.cache/test-fixtures parent folder.'
    }
    $testScriptText = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '../test.ps1')
    if ($testScriptText -notmatch 'Remove-MotifDiskFixtureCache') {
        throw 'test.ps1 must call Remove-MotifDiskFixtureCache in its finally block.'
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
