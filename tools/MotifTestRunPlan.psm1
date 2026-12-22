Set-StrictMode -Version Latest

Import-Module (Join-Path $PSScriptRoot 'MotifIdleClass.psm1') -Force

function Get-MotifTestArtifactRequirements {
    [CmdletBinding()]
    param(
        [switch] $All,
        [switch] $System,
        [Parameter(Mandatory)][string[]] $SelectedProjects,
        [string] $Filter
    )

    $fullyQualifiedNameOnly = $false
    if (-not [string]::IsNullOrWhiteSpace($Filter)) {
        $remaining = [regex]::Replace($Filter, '(?i)FullyQualifiedName\s*(?:~|=)\s*[^&|()]*', '')
        $remaining = $remaining -replace '[&|()\s]', ''
        $fullyQualifiedNameOnly = $remaining.Length -eq 0 -and
            $Filter -match '(?i)FullyQualifiedName\s*(?:~|=)'
    }

    $prepareAllSelectedTests = [string]::IsNullOrWhiteSpace($Filter) -or -not $fullyQualifiedNameOnly
    $portableSelected = $SelectedProjects -contains 'SIL.Motif.Tests.Cli' -and
        ($prepareAllSelectedTests -or $Filter -match 'PortableWorkerPackageTests')

    [pscustomobject]@{
        PortableWorkerPackage = ($All -or $System) -and $portableSelected
    }
}

<#
  .SYNOPSIS
  Whether a selected portable package test is left to CI: outside CI, unless -Filter names its class.
#>
function Test-MotifPortablePackageLeftToCi {
    [CmdletBinding()]
    param([bool] $Selected, [string] $Filter, [string] $CiVariable)

    $Selected -and $CiVariable -notmatch '^(?i:true|1|yes)$' -and $Filter -notmatch 'PortableWorkerPackageTests'
}

<#
  .SYNOPSIS
  How many test processes run at once.

  .DESCRIPTION
  MOTIF_TEST_PROCESSES, a positive whole number, wins. Otherwise a developer machine, which shares its processors
  with other worktrees, gets 0.6 of them, rounded down, and no more than one per 2 GiB of memory, never fewer than
  two and never more than twelve; machine-wide test slots bound how many suites share it. CI owns
  its runner, so it gets one fewer than the processors (at least two, at most eight) and no more than one per 2 GiB
  of memory.
#>
function Get-MotifTestProcessConcurrency {
    [CmdletBinding()]
    param(
        [int] $ProcessorCount = [Environment]::ProcessorCount,
        [long] $MemoryBytes = [GC]::GetGCMemoryInfo().TotalAvailableMemoryBytes
    )

    $processes = 0
    if ([int]::TryParse([string] $env:MOTIF_TEST_PROCESSES, [ref] $processes) -and $processes -gt 0) { return $processes }
    if ($env:CI -match '^(?i:true|1|yes)$') {
        $byMemory = [int][Math]::Floor($MemoryBytes / 2GB)
        return [Math]::Min(8, [Math]::Max(2, [Math]::Min($ProcessorCount - 1, $byMemory)))
    }
    $byMemory = [int][Math]::Floor($MemoryBytes / 2GB)
    return [Math]::Min(12, [Math]::Max(2, [Math]::Min([int][Math]::Floor($ProcessorCount * 0.6), $byMemory)))
}

<#
  .SYNOPSIS
  The xUnit MaxParallelThreads for one test process; 0 means leave it to xUnit.

  .DESCRIPTION
  xUnit defaults to one thread per processor in every host, so three hosts at once on 20 processors would
  ask for 60. MOTIF_TEST_THREADS, a positive whole number, wins; otherwise CI gets 0, meaning xUnit's own
  default, and each developer-machine host gets its share, the
  processors divided by how many hosts run at once, and never fewer than two. An idle-class process (see
  Test-MotifIdleClass) is sized from the hosts that really run, not the cap, and by memory too: one thread per
  0.5 GiB shared across them.
#>
function Get-MotifTestThreadCount {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][int] $ProjectConcurrency,
        [int] $ProcessorCount = [Environment]::ProcessorCount,
        [long] $MemoryBytes = [GC]::GetGCMemoryInfo().TotalAvailableMemoryBytes
    )

    $threads = 0
    if ([int]::TryParse([string] $env:MOTIF_TEST_THREADS, [ref] $threads) -and $threads -gt 0) { return $threads }
    if ($env:CI -match '^(?i:true|1|yes)$') { return 0 }
    $hosts = [Math]::Max(1, $ProjectConcurrency)
    $byCores = [int][Math]::Floor($ProcessorCount / $hosts)
    if (Test-MotifIdleClass) {
        $byMemory = [int][Math]::Floor($MemoryBytes / (0.5 * 1GB) / $hosts)
        return [Math]::Max(2, [Math]::Min($byCores, $byMemory))
    }
    return [Math]::Max(2, $byCores)
}

<#
  .SYNOPSIS
  How many CI shards a set of test runs is worth: the recorded seconds over a target, within 1 and the cap.

  .DESCRIPTION
  A shard job pays a fixed setup cost, so a small selection runs in fewer shards. Never more shards than runs,
  since an empty shard would report zero results.
#>
function Get-MotifShardCount {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]] $Run,
        [Parameter(Mandatory)][int] $Maximum,
        [double] $TargetSeconds = 1000
    )

    if ($Maximum -lt 1) { throw 'The shard cap must be at least 1.' }
    if ($Run.Count -eq 0) { return 0 }
    $total = ($Run | Measure-Object -Property Weight -Sum).Sum
    $wanted = [int][Math]::Ceiling($total / [Math]::Max(1.0, $TargetSeconds))
    return [Math]::Min([Math]::Min($Maximum, $Run.Count), [Math]::Max(1, $wanted))
}

<#
  .SYNOPSIS
  Deals test runs (one process each, with a Label and a Weight in seconds) into Count shards, longest first.

  .DESCRIPTION
  Deterministic: runs sort by weight descending then label, and each goes to the shard with the least load so far
  (lowest index on a tie). FirstShardLoad is seconds of other work already waiting in shard 0 (the tooling regressions).
  Returns an array of Count string arrays of labels. A label that is not unique is an error: every run must be
  selectable by name.
#>
function Get-MotifRunPartition {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object[]] $Run,
        [Parameter(Mandatory)][int] $Count,
        [double] $FirstShardLoad = 0
    )

    if ($Count -lt 1) { throw 'A partition needs at least one shard.' }
    $duplicate = @($Run | Group-Object Label | Where-Object Count -gt 1)
    if ($duplicate.Count -gt 0) { throw "Run labels must be unique: $($duplicate.Name -join ', ')" }
    $load = [double[]]::new($Count)
    $load[0] = $FirstShardLoad
    $bins = @(for ($i = 0; $i -lt $Count; $i++) { , [System.Collections.Generic.List[string]]::new() })
    foreach ($item in ($Run | Sort-Object @{ Expression = { [double] $_.Weight }; Descending = $true }, @{ Expression = { [string] $_.Label } })) {
        $target = 0
        for ($i = 1; $i -lt $Count; $i++) { if ($load[$i] -lt $load[$target]) { $target = $i } }
        $bins[$target].Add([string] $item.Label)
        $load[$target] += [double] $item.Weight
    }
    return , @($bins | ForEach-Object { , @($_ | Sort-Object) })
}

<#
  .SYNOPSIS
  Throws unless every run label appears in exactly one shard of the partition and no shard holds a label that is not a run.
#>
function Assert-MotifRunPartition {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string[]] $Label,
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]] $Partition
    )

    $assigned = @($Partition | ForEach-Object { $_ })
    $twice = @($assigned | Group-Object | Where-Object Count -gt 1 | ForEach-Object Name)
    $missing = @($Label | Where-Object { $_ -cnotin $assigned })
    $unknown = @($assigned | Where-Object { $_ -cnotin $Label })
    if ($twice.Count -gt 0 -or $missing.Count -gt 0 -or $unknown.Count -gt 0) {
        throw ("The shards do not cover the test runs exactly once. In two shards: [$($twice -join ', ')]. " +
            "In none: [$($missing -join ', ')]. Not a run: [$($unknown -join ', ')].")
    }
}

<#
  .SYNOPSIS
  Returns the shard index (0..ShardCount-1) that ShardedTestFramework.Assign deals TargetClass to, or -1 if absent.

  .DESCRIPTION
  Matches ShardedTestFramework.Assign exactly: distinct class names are sorted by weight descending (1.0 when missing),
  breaking ties ascending with StringComparer.Ordinal, and each class goes to the lightest shard so far (lowest index
  on a tie). Used to prepare the portable Worker package only on the CLI shard running PortableWorkerPackageTests.
#>
function Get-MotifClassShard {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string[]] $ClassNames,
        [Parameter(Mandatory)][string] $TargetClass,
        [Parameter(Mandatory)][int] $ShardCount,
        [hashtable] $Weights
    )

    if ($ShardCount -lt 1) { throw 'ShardCount must be at least 1.' }
    $distinct = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($name in $ClassNames) {
        if (-not [string]::IsNullOrWhiteSpace($name)) { [void] $distinct.Add($name) }
    }
    if (-not $distinct.Contains($TargetClass)) { return -1 }
    if ($ShardCount -eq 1) { return 0 }

    $items = [string[]]::new($distinct.Count)
    $distinct.CopyTo($items)
    $weightLookup = [System.Collections.Generic.Dictionary[string, double]]::new([StringComparer]::Ordinal)
    if ($Weights) {
        foreach ($entry in $Weights.GetEnumerator()) {
            $weightLookup[[string] $entry.Key] = [double] $entry.Value
        }
    }
    [Array]::Sort($items, [Comparison[string]] {
        param($left, $right)
        $lw = if ($weightLookup.ContainsKey($left)) { $weightLookup[$left] } else { 1.0 }
        $rw = if ($weightLookup.ContainsKey($right)) { $weightLookup[$right] } else { 1.0 }
        $byWeight = $rw.CompareTo($lw)
        if ($byWeight -ne 0) { return $byWeight }
        return [StringComparer]::Ordinal.Compare($left, $right)
    })

    $load = [double[]]::new($ShardCount)
    foreach ($name in $items) {
        $lightest = 0
        for ($shard = 1; $shard -lt $ShardCount; $shard++) {
            if ($load[$shard] -lt $load[$lightest]) { $lightest = $shard }
        }
        if ($name -ceq $TargetClass) { return $lightest }
        $weight = if ($weightLookup.ContainsKey($name)) { $weightLookup[$name] } else { 1.0 }
        $load[$lightest] += $weight
    }
    return -1
}

Export-ModuleMember -Function Get-MotifTestArtifactRequirements, Test-MotifPortablePackageLeftToCi, Get-MotifClassShard, Get-MotifTestProcessConcurrency, Get-MotifTestThreadCount, Get-MotifShardCount, Get-MotifRunPartition, Assert-MotifRunPartition
