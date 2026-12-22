Import-Module (Join-Path $PSScriptRoot 'MotifIdleClass.psm1') -Force

function Get-MotifPackageVersion {
    param(
        [Parameter(Mandatory)][string] $ProjectPath,
        [Parameter(Mandatory)][string] $PackageId
    )

    if (-not (Test-Path -LiteralPath $ProjectPath)) { return $null }

    $metadata = @(& dotnet msbuild $ProjectPath -getItem:PackageReference -nologo 2>$null)
    if ($LASTEXITCODE -ne 0) { return $null }

    try { $evaluation = ($metadata -join [Environment]::NewLine) | ConvertFrom-Json }
    catch { return $null }

    foreach ($package in @($evaluation.Items.PackageReference)) {
        if ($package.Identity -eq $PackageId -and -not [string]::IsNullOrWhiteSpace($package.Version)) {
            return [string]$package.Version
        }
    }

    return $null
}

<#
  .SYNOPSIS
  The MSBuild node count a restore or build passes as -m:N, or 0 for no cap.

  .DESCRIPTION
  MOTIF_BUILD_NODES, a positive whole number, wins. Otherwise CI (CI set to true, 1 or yes, any case) gets
  no cap, because a CI runner is one build on its own machine. Otherwise a developer machine gets a quarter
  of its processors, at least two: a dozen worktrees building at once would each start one node per
  processor and starve one another. An idle-class process (see Test-MotifIdleClass) starves no one, so it gets up
  to one node per processor, bounded by one node per 1.25 GiB of its memory budget. -Filtered, a build of a few
  projects, caps either developer count at two; MOTIF_BUILD_NODES and CI are unchanged by it.
#>
function Get-MotifBuildNodeLimit {
    [CmdletBinding()]
    param(
        [int] $ProcessorCount = [Environment]::ProcessorCount,
        [long] $MemoryBytes = [GC]::GetGCMemoryInfo().TotalAvailableMemoryBytes,
        [switch] $Filtered
    )

    $nodes = 0
    if ([int]::TryParse([string] $env:MOTIF_BUILD_NODES, [ref] $nodes) -and $nodes -gt 0) { return $nodes }
    if ($env:CI -match '^(?i:true|1|yes)$') { return 0 }
    if ($Filtered) { return 2 }
    if (Test-MotifIdleClass) {
        $byMemory = [int][Math]::Floor($MemoryBytes / (1.25 * 1GB))
        return [Math]::Max(2, [Math]::Min($ProcessorCount, $byMemory))
    }
    return [Math]::Max(2, [int][Math]::Floor($ProcessorCount / 4))
}


# The NuGet files a restore writes into each project's obj folder. A compile is up to date only when none is newer than its output.
function Get-MotifRestoreOutputFiles {
    param([Parameter(Mandatory)][string] $RepoRoot)
    $directories = [Collections.Generic.HashSet[string]]::new()
    foreach ($name in @((& git -C $RepoRoot ls-files -z -- '*.csproj' 2>$null) -split "`0" | Where-Object { $_ })) {
        $directory = [IO.Path]::GetDirectoryName($name)
        [void] $directories.Add([IO.Path]::Combine($RepoRoot, $directory, 'obj'))
    }
    [void] $directories.Add([IO.Path]::Combine($RepoRoot, 'textediting', 'obj'))
    foreach ($directory in $directories) {
        if (-not [IO.Directory]::Exists($directory)) { continue }
        foreach ($file in [IO.Directory]::EnumerateFiles($directory, '*', [IO.SearchOption]::TopDirectoryOnly)) {
            $leaf = [IO.Path]::GetFileName($file)
            if ($leaf -like '*.nuget.g.props' -or $leaf -like '*.nuget.g.targets' -or $leaf -like '*.nuget.dgspec.json' -or $leaf -eq 'project.assets.json' -or $leaf -eq 'project.nuget.cache') { $file }
        }
    }
}

function Get-MotifRestoreSnapshot {
    param([Parameter(Mandatory)][string] $RepoRoot)
    $snapshot = @{}
    try {
        foreach ($file in @(Get-MotifRestoreOutputFiles -RepoRoot $RepoRoot)) {
            $snapshot[$file] = [pscustomobject]@{ Time = [IO.File]::GetLastWriteTimeUtc($file); Bytes = [IO.File]::ReadAllBytes($file) }
        }
    }
    catch { }
    return $snapshot
}

# A restore rewrites its files even when nothing changed, which makes every project look as if its NuGet inputs changed and
# recompile. A file whose bytes are what they were gets its old time back; a file that really changed keeps its new one.
function Restore-MotifUnchangedTimes {
    param([Parameter(Mandatory)][hashtable] $Snapshot)
    $kept = 0
    try {
        foreach ($file in $Snapshot.Keys) {
            if (-not [IO.File]::Exists($file)) { continue }
            $before = $Snapshot[$file]
            if ([IO.File]::GetLastWriteTimeUtc($file) -eq $before.Time) { continue }
            $after = [IO.File]::ReadAllBytes($file)
            if ([System.Linq.Enumerable]::SequenceEqual([byte[]] $after, [byte[]] $before.Bytes)) {
                [IO.File]::SetLastWriteTimeUtc($file, $before.Time)
                $kept++
            }
        }
    }
    catch { }
    return $kept
}

function Invoke-MotifRestore {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $Target,
        [string] $ConfigFile,
        [int] $MaxNodes = 0,
        [string] $RepoRoot
    )

    if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
        $targetDirectory = if (Test-Path -LiteralPath $Target -PathType Container) { $Target } else { Split-Path -Parent $Target }
        $RepoRoot = ((& git -C $targetDirectory rev-parse --show-toplevel 2>$null) | Select-Object -First 1)
    }
    $snapshot = if ($RepoRoot) { Get-MotifRestoreSnapshot -RepoRoot $RepoRoot } else { @{} }

    $arguments = @('restore', $Target, '--ignore-failed-sources', '--verbosity', 'minimal')
    if ($MaxNodes -gt 0) { $arguments += "-m:$MaxNodes" }
    if (-not [string]::IsNullOrWhiteSpace($ConfigFile)) {
        $arguments += @('--configfile', $ConfigFile)
    }

    $restoreOutput = @(& dotnet @arguments 2>&1 | ForEach-Object { [string]$_ })
    $restoreExitCode = $LASTEXITCODE
    $unchangedFiles = Restore-MotifUnchangedTimes -Snapshot $snapshot
    $friendlyMessages = [System.Collections.Generic.List[string]]::new()
    $reportedPackages = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)

    foreach ($line in $restoreOutput) {
        if ($line -notmatch '(?i)\berror\s+NU1101:\s+Unable to find package\s+(?<id>\S+?)\.\s+No packages exist') { continue }

        $packageId = $Matches.id
        $projectPath = $Target
        if ($line -match '^(?<project>.+?\.csproj)\s*:\s*error\s+NU1101:') {
            $projectPath = $Matches.project
        }
        $version = Get-MotifPackageVersion -ProjectPath $projectPath -PackageId $packageId
        $messageKey = if ($version) { "$packageId $version" } else { $packageId }
        if (-not $reportedPackages.Add($messageKey)) { continue }

        if ($version) {
            $friendlyMessages.Add("Package $packageId $version is not in the local cache; restore with network once.")
        }
        else {
            $friendlyMessages.Add("Package $packageId is not in the local cache; restore with network once.")
        }
    }

    [pscustomobject]@{
        ExitCode = $restoreExitCode
        UnchangedFiles = $unchangedFiles
        Output = @($restoreOutput) + @($friendlyMessages)
    }
}

Export-ModuleMember -Function Invoke-MotifRestore, Get-MotifBuildNodeLimit
