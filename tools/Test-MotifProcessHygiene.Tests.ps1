param(
    [switch] $LockOwner,
    [switch] $AncestorProbe,
    [string] $RepoRoot,
    [string] $ReadyFile
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$scriptRepoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
Import-Module (Join-Path $PSScriptRoot 'MotifProcessHygiene.psm1') -Force

if ($LockOwner) {
    $lock = Enter-MotifWorktreeLock -RepoRoot $RepoRoot -Context 'lock owner test'
    [IO.File]::WriteAllText($ReadyFile, 'ready')
    [System.Threading.Thread]::Sleep([System.Threading.Timeout]::Infinite)
    exit 0
}

if ($AncestorProbe) {
    $lock = Enter-MotifWorktreeLock -RepoRoot $RepoRoot -Context 'ancestor probe'
    Stop-MotifStaleProcesses -RepoRoot $RepoRoot -LockHandle $lock -AdditionalProcessNames @('pwsh')
    exit 0
}

function Assert-True {
    param([bool] $Condition, [string] $Message)
    if (-not $Condition) { throw $Message }
}

$compilerPipe = 'motif-cc-0123456789ab-01234567'
$compiler = '/sdk/Roslyn/bincore/VBCSCompiler'
Assert-True (Test-MotifCompilerServerCommandLine -CommandLine "$compiler -pipename:$compilerPipe" -PipeName $compilerPipe) `
    'The server on this pipe was not recognised.'
Assert-True (Test-MotifCompilerServerCommandLine -CommandLine "dotnet VBCSCompiler.dll `"-pipename:$compilerPipe`"" `
        -PipeName $compilerPipe) 'A quoted pipe argument was not recognised.'
Assert-True (Test-MotifCompilerServerCommandLine -CommandLine "$compiler -pipename:$compilerPipe" `
        -PipeName 'motif-cc-0123456789ab-') 'A killed build''s server was not found by its worktree.'
Assert-True (-not (Test-MotifCompilerServerCommandLine -CommandLine "$compiler -pipename:${compilerPipe}ff" `
            -PipeName $compilerPipe)) 'A longer pipe name was taken for this one.'
Assert-True (-not (Test-MotifCompilerServerCommandLine -CommandLine "$compiler -pipename:motif-cc-ba9876543210-01234567" `
            -PipeName 'motif-cc-0123456789ab-')) 'Another worktree''s server was taken for this one.'
Assert-True (-not (Test-MotifCompilerServerCommandLine -CommandLine "grep -pipename:$compilerPipe" -PipeName $compilerPipe)) `
    'A process that is not a compiler server was matched.'

$savedCompilation = @($env:UseSharedCompilation, $env:SharedCompilationId)
$savedCi = $env:CI
$savedNoServer = $env:MOTIF_NO_COMPILER_SERVER
try {
    $env:MOTIF_NO_COMPILER_SERVER = $null
    $env:CI = $null
    $env:UseSharedCompilation = $null
    $env:SharedCompilationId = $null
    function Get-Pipe {
        param([string] $Configuration = 'Debug', [long] $Available = 32GB, [string] $Root = $scriptRepoRoot,
            [string] $Class = 'Normal|0|normal')
        $env:UseSharedCompilation = $env:SharedCompilationId = $null
        $pipe = Set-MotifCompilerServerPolicy -RepoRoot $Root -Configuration $Configuration -AvailableMemoryBytes $Available -SchedulingClass $Class
        Assert-True ($env:UseSharedCompilation -eq 'true' -and $env:SharedCompilationId -eq $pipe) 'The build got no compiler server.'
        $pipe
    }
    $ownPrefix = Get-MotifCompilerPipePrefix -RepoRoot $scriptRepoRoot
    $warm = Get-Pipe
    Assert-True (Test-MotifWarmCompilerPipe $warm) 'A developer Debug build did not use the warm server.'
    Assert-True ($warm -eq (Get-Pipe -Root (Split-Path -Parent $scriptRepoRoot))) 'Two checkouts did not share the warm server.'
    Assert-True (-not (Test-MotifCompilerServerCommandLine -CommandLine "$compiler -pipename:$warm" -PipeName $ownPrefix)) `
        'A build would stop the warm server as one of its killed builds.'
    Assert-True ($warm -ne (Get-Pipe -Class 'Normal|0|background')) 'A background run and a normal one shared a server.'
    $inSlice = Get-MotifSchedulingClass -CgroupText '0::/u/stile.slice/stile-background.slice/x.scope' -StatText ('1 (a b) ' + ('0 ' * 50))
    Assert-True ($inSlice.EndsWith('|0|background')) "The stile slice was not read: $inSlice"
    Assert-True ((Get-Pipe -Configuration 'Release').StartsWith($ownPrefix)) 'A Release build used the warm server.'
    $env:CI = 'true'
    Assert-True ((Get-Pipe).StartsWith($ownPrefix)) 'A CI build used the warm server.'
    $env:CI = $null
    $short = Get-Pipe -Available 1GB
    if (Get-MotifCompilerServerProcessId -PipeName $warm) { Assert-True ($short -eq $warm) 'A running warm server was not used.' }
    else { Assert-True ($short.StartsWith($ownPrefix)) 'A warm server was started with little memory free.' }
    $env:UseSharedCompilation = 'false'
    $env:SharedCompilationId = $null
    $inherited = Set-MotifCompilerServerPolicy -RepoRoot $scriptRepoRoot -AvailableMemoryBytes 32GB
    Assert-True ($inherited -and $env:UseSharedCompilation -eq 'true') `
        'An inherited UseSharedCompilation=false turned the compiler server off.'
    $env:UseSharedCompilation = 'false'
    $env:SharedCompilationId = 'caller-pipe'
    Assert-True (-not (Set-MotifCompilerServerPolicy -RepoRoot $scriptRepoRoot) -and
        $env:UseSharedCompilation -eq 'false' -and $env:SharedCompilationId -eq 'caller-pipe') `
        'A caller-selected pipe was replaced.'
    $env:SharedCompilationId = $null
    $env:UseSharedCompilation = $null
    $env:MOTIF_NO_COMPILER_SERVER = '1'
    Assert-True (-not (Set-MotifCompilerServerPolicy -RepoRoot $scriptRepoRoot) -and
        $env:UseSharedCompilation -eq 'false' -and -not $env:SharedCompilationId) `
        'MOTIF_NO_COMPILER_SERVER=1 still gave the build a server.'
}
finally {
    $env:UseSharedCompilation = $savedCompilation[0]
    $env:SharedCompilationId = $savedCompilation[1]
    $env:CI = $savedCi
    $env:MOTIF_NO_COMPILER_SERVER = $savedNoServer
}

# Starting the server leaves the caller's variables as they were: an unset one stays unset.
$fakeSdk = Join-Path ([IO.Path]::GetTempPath()) ('motif-fake-sdk-' + [guid]::NewGuid().ToString('N'))
$savedServerVariables = @{}
foreach ($name in 'DOTNET_GCConserveMemory', 'DOTNET_gcServer') {
    $savedServerVariables[$name] = [Environment]::GetEnvironmentVariable($name)
    Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue
}
try {
    New-Item -ItemType Directory -Force -Path (Join-Path $fakeSdk '1.0.0/Roslyn/bincore') | Out-Null
    Set-Content -LiteralPath (Join-Path $fakeSdk '1.0.0/Roslyn/bincore/csc.dll') -Value ''
    $global:MotifFakeSdk = $fakeSdk
    function global:dotnet { if ($args[0] -eq '--version') { '1.0.0' } elseif ($args[0] -eq '--list-sdks') { "1.0.0 [$global:MotifFakeSdk]" }; $global:LASTEXITCODE = 0 }
    Import-Module (Join-Path $PSScriptRoot 'MotifProcessHygiene.psm1') -Force
    Start-MotifCompilerServer -PipeName 'motif-warm-000000000000'
    foreach ($name in $savedServerVariables.Keys) {
        Assert-True (-not (Test-Path -LiteralPath "Env:$name")) "Starting the server left $name set."
    }
}
finally {
    Remove-Item -LiteralPath Function:\dotnet -ErrorAction SilentlyContinue
    Remove-Variable -Name MotifFakeSdk -Scope Global -ErrorAction SilentlyContinue
    foreach ($name in $savedServerVariables.Keys) {
        if ($null -ne $savedServerVariables[$name]) { [Environment]::SetEnvironmentVariable($name, $savedServerVariables[$name]) }
    }
    Remove-Item -LiteralPath $fakeSdk -Recurse -Force -ErrorAction SilentlyContinue
    Import-Module (Join-Path $PSScriptRoot 'MotifProcessHygiene.psm1') -Force
}

function Test-ProcessAlive {
    param([int] $ProcessId)
    try {
        $process = [Diagnostics.Process]::GetProcessById($ProcessId)
        try { return -not $process.HasExited } finally { $process.Dispose() }
    }
    catch [ArgumentException] { return $false }
}

function Start-TestProcess {
    param([string] $WorkingDirectory, [string] $ReadyPath)
    $startInfo = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.WorkingDirectory = $WorkingDirectory
    $startInfo.ArgumentList.Add('-NoProfile')
    $startInfo.ArgumentList.Add('-Command')
    $startInfo.ArgumentList.Add("[IO.File]::WriteAllText('$ReadyPath','ready'); Start-Sleep -Seconds 7200")
    [void] $startInfo.Environment.Remove('MOTIF_WORKTREE_LOCK_HELD')
    return [Diagnostics.Process]::Start($startInfo)
}

# Loaded machines slow a pwsh start 10 to 20 times: waits are 30 min x MOTIF_TEST_DEADLINE_SCALE (1 to 20).
$script:DeadlineScale = 1.0
$scaleText = $env:MOTIF_TEST_DEADLINE_SCALE
if (-not [string]::IsNullOrWhiteSpace($scaleText)) {
    $parsedScale = 0.0
    if ([double]::TryParse($scaleText, [System.Globalization.NumberStyles]::Float,
            [System.Globalization.CultureInfo]::InvariantCulture, [ref] $parsedScale) -and
        [double]::IsFinite($parsedScale) -and $parsedScale -ge 1) {
        $script:DeadlineScale = [Math]::Min($parsedScale, 20.0)
    }
}
$script:ChildStartTimeoutSeconds = [int][Math]::Ceiling(1800 * $script:DeadlineScale)
$script:ChildExitTimeoutSeconds = [int][Math]::Ceiling(1800 * $script:DeadlineScale)

function Wait-ForFile {
    param([string] $Path, [Diagnostics.Process] $Process)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        if ($Process.HasExited) { throw "Test process exited with code $($Process.ExitCode) before it was ready." }
        if ($timer.Elapsed.TotalSeconds -ge $script:ChildStartTimeoutSeconds) {
            throw "Test process did not become ready within $($script:ChildStartTimeoutSeconds) s: $Path"
        }
        Start-Sleep -Milliseconds 50
    }
}

# An exited process or kernel thread has an empty command line: the sweep must skip it, not throw.
$emptyOwned = & (Get-Module MotifProcessHygiene) {
    param($repo)
    $info = [pscustomobject]@{ Paths = @(); CommandLine = '' }
    Test-MotifProcessOwnedByRoot -Information $info -RepoRoot $repo
} $scriptRepoRoot
Assert-True (-not $emptyOwned) 'An empty command line must not be treated as owned by this checkout.'
$nullOwned = & (Get-Module MotifProcessHygiene) {
    param($repo)
    $info = [pscustomobject]@{ Paths = @(); CommandLine = $null }
    Test-MotifProcessOwnedByRoot -Information $info -RepoRoot $repo
} $scriptRepoRoot
Assert-True (-not $nullOwned) 'A null command line must not be treated as owned by this checkout.'

$rootLock = Enter-MotifWorktreeLock -RepoRoot $scriptRepoRoot -Context 'process hygiene tests'
$savedPolicy = @{}
foreach ($name in @('MSBUILDDISABLENODEREUSE', 'UseSharedCompilation', 'DOTNET_CLI_USE_MSBUILD_SERVER')) {
    $savedPolicy[$name] = [Environment]::GetEnvironmentVariable($name)
    [Environment]::SetEnvironmentVariable($name, $null)
}

$scenarioRoot = Join-Path $scriptRepoRoot "bin/.cache/process-hygiene-tests/$([guid]::NewGuid().ToString('N'))"
$lockRoot = Join-Path $scenarioRoot 'lock-worktree'
$sweepRoot = Join-Path $scenarioRoot 'motif'
$insideRoot = Join-Path $sweepRoot 'bin/.cache/inside'
$worktreeSibling = Join-Path $scenarioRoot 'motif.worktrees/x'
$hyphenSibling = Join-Path $scenarioRoot 'motif-2'
$ownerReady = Join-Path $scenarioRoot 'owner.ready'
$processes = [Collections.Generic.List[Diagnostics.Process]]::new()
$ownerProcess = $null
$ancestorProcess = $null

try {
    New-Item -ItemType Directory -Force -Path $lockRoot, $insideRoot, $worktreeSibling, $hyphenSibling | Out-Null

    Set-MotifBuildProcessPolicy
    Assert-True ($env:MSBUILDDISABLENODEREUSE -eq '1') 'The MSBuild node-reuse default was not set.'
    Assert-True ($env:UseSharedCompilation -eq 'false') 'The shared-compilation default was not set.'
    Assert-True ($env:DOTNET_CLI_USE_MSBUILD_SERVER -eq '0') 'The MSBuild server default was not set.'
    $env:MSBUILDDISABLENODEREUSE = 'caller-value'
    Set-MotifBuildProcessPolicy
    Assert-True ($env:MSBUILDDISABLENODEREUSE -eq 'caller-value') 'A caller-selected process policy was replaced.'

    $ownerStart = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
    $ownerStart.UseShellExecute = $false
    $ownerStart.CreateNoWindow = $true
    $ownerStart.WorkingDirectory = $scriptRepoRoot
    foreach ($argument in @('-NoProfile', '-File', $PSCommandPath, '-LockOwner', '-RepoRoot', $lockRoot,
            '-ReadyFile', $ownerReady)) { $ownerStart.ArgumentList.Add($argument) }
    [void] $ownerStart.Environment.Remove('MOTIF_WORKTREE_LOCK_HELD')
    $ownerProcess = [Diagnostics.Process]::Start($ownerStart)
    Wait-ForFile -Path $ownerReady -Process $ownerProcess

    $ownerData = Get-Content -LiteralPath (Join-Path $lockRoot 'bin/.cache/run.lock.json') -Raw | ConvertFrom-Json
    Assert-True ($ownerData.pid -eq $ownerProcess.Id) 'The lock owner PID was not recorded.'
    Assert-True ($null -ne $ownerData.startTimeUtc) 'The lock owner start time was not recorded.'
    Assert-True ($ownerData.context -eq 'lock owner test') 'The lock owner context was not recorded.'

    $refusal = $null
    try { $null = Enter-MotifWorktreeLock -RepoRoot $lockRoot -Context 'second lock test' }
    catch { $refusal = $_.Exception.Message }
    Assert-True ($refusal -and $refusal.Contains([string] $ownerProcess.Id) -and $refusal.Contains('lock owner test')) `
        'A second run was not refused with the current lock owner.'

    $ownerProcess.Kill()
    [void] $ownerProcess.WaitForExit($script:ChildExitTimeoutSeconds * 1000)
    Assert-True ($ownerProcess.HasExited) "The test lock owner (pid $($ownerProcess.Id)) did not exit within $($script:ChildExitTimeoutSeconds) s after Kill."
    $afterOwnerExit = Enter-MotifWorktreeLock -RepoRoot $lockRoot -Context 'lock recovery test'
    Exit-MotifWorktreeLock -LockHandle $afterOwnerExit

    $insideReady = Join-Path $insideRoot 'ready'
    $worktreeReady = Join-Path $worktreeSibling 'ready'
    $hyphenReady = Join-Path $hyphenSibling 'ready'
    $processes.Add((Start-TestProcess -WorkingDirectory $insideRoot -ReadyPath $insideReady))
    $processes.Add((Start-TestProcess -WorkingDirectory $worktreeSibling -ReadyPath $worktreeReady))
    $processes.Add((Start-TestProcess -WorkingDirectory $hyphenSibling -ReadyPath $hyphenReady))
    for ($index = 0; $index -lt $processes.Count; $index++) {
        Wait-ForFile -Path @($insideReady, $worktreeReady, $hyphenReady)[$index] -Process $processes[$index]
    }

    $sweepClock = [Diagnostics.Stopwatch]::StartNew()
    $sweepLock = Enter-MotifWorktreeLock -RepoRoot $sweepRoot -Context 'process sweep test'
    try {
        Stop-MotifStaleProcesses -RepoRoot $sweepRoot -LockHandle $sweepLock -AdditionalProcessNames @('pwsh')
    }
    finally { Exit-MotifWorktreeLock -LockHandle $sweepLock }
    $sweepSeconds = $sweepClock.Elapsed.TotalSeconds

    Assert-True (-not (Test-ProcessAlive $processes[0].Id)) 'A process inside the worktree survived the sweep.'
    Assert-True (Test-ProcessAlive $processes[1].Id) 'A process in the .worktrees sibling was swept.'
    Assert-True (Test-ProcessAlive $processes[2].Id) 'A process in the hyphen sibling was swept.'

    $ancestorMarker = Join-Path $scenarioRoot 'ancestor-survived'
    $ancestorStart = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
    $ancestorStart.UseShellExecute = $false
    $ancestorStart.CreateNoWindow = $true
    $ancestorStart.WorkingDirectory = $scriptRepoRoot
    foreach ($argument in @('-NoProfile', '-File', $PSCommandPath, '-AncestorProbe', '-RepoRoot', $scriptRepoRoot)) {
        $ancestorStart.ArgumentList.Add($argument)
    }
    $ancestorStart.RedirectStandardOutput = $true
    $ancestorStart.RedirectStandardError = $true
    # Allow 40 times the sweep just measured, never under 30 min x MOTIF_TEST_DEADLINE_SCALE.
    $probeTimeoutSeconds = [Math]::Max($script:ChildExitTimeoutSeconds, [Math]::Ceiling(40 * $sweepSeconds))
    $probeClock = [Diagnostics.Stopwatch]::StartNew()
    $ancestorProcess = [Diagnostics.Process]::Start($ancestorStart)
    # Drain both pipes so a chatty probe cannot block on a full pipe.
    $stdoutTask = $ancestorProcess.StandardOutput.ReadToEndAsync()
    $stderrTask = $ancestorProcess.StandardError.ReadToEndAsync()
    if (-not $ancestorProcess.WaitForExit($probeTimeoutSeconds * 1000)) {
        $ancestorProcess.Kill($true)
        throw "The ancestor process probe did not finish within $probeTimeoutSeconds s (in-process sweep took $([Math]::Round($sweepSeconds, 1)) s)."
    }
    $ancestorProcess.WaitForExit()
    $probeOutput = $stdoutTask.GetAwaiter().GetResult() + $stderrTask.GetAwaiter().GetResult()
    Write-Host ("Ancestor probe finished in {0:n1} s (limit {1} s, in-process sweep {2:n1} s)." -f
        $probeClock.Elapsed.TotalSeconds, $probeTimeoutSeconds, $sweepSeconds)
    Assert-True ($ancestorProcess.ExitCode -eq 0) "The ancestor process probe failed: $probeOutput"
    [IO.File]::WriteAllText($ancestorMarker, 'parent alive')
    Assert-True (Test-ProcessAlive $PID) 'The current process did not survive the process sweep.'
    Assert-True (Test-Path -LiteralPath $ancestorMarker) 'The ancestor process did not survive the process sweep.'

    Write-Host 'Process hygiene checks passed.' -ForegroundColor Green
}
finally {
    foreach ($process in $processes) {
        try {
            if (-not $process.HasExited) { $process.Kill(); [void] $process.WaitForExit($script:ChildExitTimeoutSeconds * 1000) }
        }
        catch { }
        $process.Dispose()
    }
    if ($ownerProcess) {
        try {
            if (-not $ownerProcess.HasExited) { $ownerProcess.Kill(); [void] $ownerProcess.WaitForExit($script:ChildExitTimeoutSeconds * 1000) }
        }
        catch { }
        $ownerProcess.Dispose()
    }
    if ($ancestorProcess) { $ancestorProcess.Dispose() }
    foreach ($name in $savedPolicy.Keys) { [Environment]::SetEnvironmentVariable($name, $savedPolicy[$name]) }
    try { Remove-Item -LiteralPath $scenarioRoot -Recurse -Force -ErrorAction SilentlyContinue }
    catch { }
    if ($rootLock.IsOwner) { Exit-MotifWorktreeLock -LockHandle $rootLock }
}
