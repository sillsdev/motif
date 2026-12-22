Set-StrictMode -Version Latest

# The pinned test inputs: one verified copy per user in a machine cache, and a copy of that in each worktree.

$script:Sets = @(
    [pscustomobject]@{
        Name = 'conformance fixture'; Script = 'evals/Get-ConformanceFixture.ps1'; Arguments = @{}
        Variable = 'MOTIF_TEST_CONFORMANCE'; Use = 'new ConformanceProject\(\s*\)'
    }
    [pscustomobject]@{
        Name = 'synthetic samples'; Script = 'evals/Get-SyntheticSamples.ps1'; Arguments = @{ Download = $true }
        Variable = 'MOTIF_SYNTHETIC_SAMPLES'; Use = 'SyntheticSampleInputs\.(SampleDirectory|ResolveRoot)\('
    }
)
$script:FixCommand = 'pwsh ./evals/Get-PinnedInputs.ps1'

<#
  .SYNOPSIS
  The per-user folder that holds the pinned inputs; MOTIF_PINNED_INPUT_CACHE names another.

  .DESCRIPTION
  XDG_CACHE_HOME is not consulted: test.ps1 moves it to a folder per checkout.
#>
function Get-MotifPinnedInputCacheRoot {
    [CmdletBinding()]
    param()
    if ($env:MOTIF_PINNED_INPUT_CACHE) { return [IO.Path]::GetFullPath($env:MOTIF_PINNED_INPUT_CACHE) }
    if ($IsWindows) { return Join-Path $env:LOCALAPPDATA 'motif\pinned-inputs' }
    return Join-Path $env:HOME '.cache/motif/pinned-inputs'
}

# A reflink copy where the file system offers one, else a plain copy. Never a link: the verifiers refuse linked paths.
function Copy-MotifPinnedTree {
    param([Parameter(Mandatory)][string] $From, [Parameter(Mandatory)][string] $To)
    if (-not $IsWindows) {
        $flags = if ($IsMacOS) { @('-c', '-R') } else { @('-R', '--reflink=auto') }
        $null = & cp @flags -- $From $To 2>&1
        if ($LASTEXITCODE -eq 0) { return }
        if (Test-Path -LiteralPath $To) { Remove-Item -LiteralPath $To -Recurse -Force }
    }
    Copy-Item -LiteralPath $From -Destination $To -Recurse -Force
}

# Waits for the one process that may fill or read this cache entry. The lock frees itself when its holder exits.
function Enter-MotifPinnedInputLock {
    param([Parameter(Mandatory)][string] $Path, [int] $TimeoutSeconds = 300)
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        try { return [IO.File]::Open($Path, 'OpenOrCreate', 'ReadWrite', 'None') }
        catch [IO.IOException] {
            if ($clock.Elapsed.TotalSeconds -ge $TimeoutSeconds) {
                throw "Another process has held $Path for $TimeoutSeconds seconds."
            }
            Start-Sleep -Milliseconds 100
        }
    }
}

<#
  .SYNOPSIS
  Make Target a verified copy of one pinned input set, filling the machine cache first when it lacks the set.

  .DESCRIPTION
  An existing Target is only verified. Otherwise one process at a time takes the entry <Set>/<Key>: an entry that
  fails Verify is discarded; a missing one is built by Fill in a temporary folder, verified, then renamed into
  place, so a partly filled entry is never read. Verify and Fill are each given a folder.

  A script that Initialize-MotifPinnedInputs runs lives in this module's scope, so its Verify and Fill blocks see
  this function's variables; the pinned prefix keeps them from hiding the script's own.
#>
function Install-MotifPinnedInput {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $Set,
        [Parameter(Mandatory)][string] $Key,
        [Parameter(Mandatory)][string] $Target,
        [Parameter(Mandatory)][scriptblock] $Verify,
        [Parameter(Mandatory)][scriptblock] $Fill
    )
    if (Test-Path -LiteralPath $Target) {
        $null = & $Verify $Target
        return $Target
    }

    $pinnedFolder = Join-Path (Get-MotifPinnedInputCacheRoot) $Set
    $null = New-Item -ItemType Directory -Force -Path $pinnedFolder
    $pinnedEntry = Join-Path $pinnedFolder $Key
    $pinnedLock = Enter-MotifPinnedInputLock -Path "$pinnedEntry.lock"
    try {
        # Only the lock holder writes these, so any that exist were left by a process that died.
        Get-ChildItem -LiteralPath $pinnedFolder -Force -Filter "$Key.partial-*" | Remove-Item -Recurse -Force
        if (Test-Path -LiteralPath $pinnedEntry) {
            try { $null = & $Verify $pinnedEntry }
            catch {
                Write-Warning "Discarding a damaged cache entry ${pinnedEntry}: $($_.Exception.Message)"
                Remove-Item -LiteralPath $pinnedEntry -Recurse -Force
            }
        }
        if (-not (Test-Path -LiteralPath $pinnedEntry)) {
            $pinnedPartial = "$pinnedEntry.partial-$([guid]::NewGuid().ToString('N'))"
            try {
                $null = New-Item -ItemType Directory -Path $pinnedPartial
                $null = & $Fill $pinnedPartial
                $null = & $Verify $pinnedPartial
                [IO.Directory]::Move($pinnedPartial, $pinnedEntry)
            }
            finally {
                if (Test-Path -LiteralPath $pinnedPartial) { Remove-Item -LiteralPath $pinnedPartial -Recurse -Force }
            }
        }

        $pinnedParent = Split-Path -Parent $Target
        $null = New-Item -ItemType Directory -Force -Path $pinnedParent
        $pinnedStaged = Join-Path $pinnedParent ".partial-$([guid]::NewGuid().ToString('N'))"
        try {
            Copy-MotifPinnedTree -From $pinnedEntry -To $pinnedStaged
            $null = & $Verify $pinnedStaged
            try { [IO.Directory]::Move($pinnedStaged, $Target) }
            catch {
                # Another process in this worktree got there first.
                if (-not (Test-Path -LiteralPath $Target)) { throw }
                $null = & $Verify $Target
            }
        }
        finally {
            if (Test-Path -LiteralPath $pinnedStaged) { Remove-Item -LiteralPath $pinnedStaged -Recurse -Force }
        }
    }
    finally { $pinnedLock.Dispose() }
    return $Target
}

<#
  .SYNOPSIS
  Try to provision every pinned input set into the checkout; return one record for each set still missing.
#>
function Initialize-MotifPinnedInputs {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot)
    foreach ($set in $script:Sets) {
        try {
            $configured = [Environment]::GetEnvironmentVariable($set.Variable)
            if ($set.Variable -eq 'MOTIF_SYNTHETIC_SAMPLES' -and -not [string]::IsNullOrWhiteSpace($configured)) {
                Import-Module (Join-Path $RepoRoot 'tools/SyntheticSamples.psm1')
                $null = Resolve-SyntheticSampleRoot $RepoRoot
            }
            else {
                $arguments = $set.Arguments
                $null = & (Join-Path $RepoRoot $set.Script) @arguments
            }
        }
        catch {
            [pscustomobject]@{ Name = $set.Name; Reason = $_.Exception.Message }
        }
    }
}

# True unless the filter can be read as naming tests and names none of these.
function Test-MotifFilterMaySelect {
    param([string] $Filter, [string[]] $Name)
    if (-not $Filter) { return $true }
    $names = [Collections.Generic.List[object]]::new()
    $others = 0
    foreach ($term in @($Filter -split '[|&()]' | ForEach-Object { $_.Trim() } | Where-Object { $_ })) {
        if ($term -match '^(?:(?:FullyQualifiedName|Name|DisplayName)\s*(?<op>[=~])\s*)?(?<value>[^=~!]+)$') {
            $names.Add(@{ Exact = ($Matches.ContainsKey('op') -and $Matches['op'] -eq '='); Value = $Matches['value'] })
        }
        else { $others++ }
    }
    if ($names.Count -eq 0 -or ($others -gt 0 -and $Filter.Contains('|'))) { return $true }
    foreach ($term in $names) {
        foreach ($candidate in $Name) {
            if ($term.Exact) {
                if ($candidate -eq $term.Value -or $candidate.EndsWith(".$($term.Value)")) { return $true }
            }
            elseif ($candidate.Contains($term.Value, [StringComparison]::OrdinalIgnoreCase)) { return $true }
        }
    }
    return $false
}

<#
  .SYNOPSIS
  The names of the pinned input sets that the selected tests read.

  .DESCRIPTION
  A test source file reads a set when it builds the fixture for it, and every class in that file counts.
  -ClassSelection, used with -SelectedOnly, holds the class entries of a -Changed run.
#>
function Get-MotifPinnedInputNeeds {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [string[]] $Project,
        [string] $Filter,
        [switch] $Quarantined,
        [switch] $SelectedOnly,
        [string[]] $ClassSelection
    )
    $testsRoot = Join-Path $RepoRoot 'tests'
    $selected = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($entry in @($ClassSelection)) { if ($entry) { $null = $selected.Add(($entry -split '\+')[0]) } }
    $needed = [Collections.Generic.List[string]]::new()
    $files = Get-ChildItem -LiteralPath $testsRoot -Filter '*.cs' -File -Recurse | Where-Object {
        $_.FullName -notmatch '[\\/](obj|bin)[\\/]' -and $_.FullName -notmatch '[\\/]SIL\.Motif\.Tests\.Support[\\/]'
    }
    foreach ($file in $files) {
        $text = [IO.File]::ReadAllText($file.FullName)
        $used = @($script:Sets | Where-Object { $text -match $_.Use })
        if ($used.Count -eq 0) { continue }
        $projectName = [IO.Path]::GetRelativePath($testsRoot, $file.FullName).Split([char[]]@('\', '/'))[0]
        if ($Project -and $Project -notcontains $projectName) { continue }
        if ($Quarantined -and $text -notmatch 'Trait\("Quarantine') { continue }
        $namespace = [regex]::Match($text, '(?m)^namespace\s+([\w.]+)').Groups[1].Value
        $classes = @([regex]::Matches($text, '(?m)^\s*(?:public|internal)\s[^(\r\n]*?\bclass\s+(\w+)') |
            ForEach-Object { "$namespace.$($_.Groups[1].Value)" })
        if ($SelectedOnly -and -not @($classes | Where-Object { $selected.Contains($_) })) { continue }
        $methods = @([regex]::Matches($text, '(?m)^\s*(?:public|internal)\s+(?:async\s+)?(?:void|Task)\s+(\w+)\s*\(') |
            ForEach-Object { $_.Groups[1].Value })
        $names = @(foreach ($class in $classes) { $class; foreach ($method in $methods) { "$class.$method" } })
        if (-not (Test-MotifFilterMaySelect -Filter $Filter -Name $names)) { continue }
        foreach ($set in $used) { if (-not $needed.Contains($set.Name)) { $needed.Add($set.Name) } }
    }
    return $needed.ToArray()
}

<#
  .SYNOPSIS
  Provision the pinned inputs, then throw if a set the selected tests read is still missing.
#>
function Assert-MotifPinnedInputs {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [string[]] $Project,
        [string] $Filter,
        [switch] $Quarantined,
        [switch] $SelectedOnly,
        [string[]] $ClassSelection
    )
    $missing = @(Initialize-MotifPinnedInputs -RepoRoot $RepoRoot)
    if ($missing.Count -eq 0) { return }
    $needed = @(Get-MotifPinnedInputNeeds -RepoRoot $RepoRoot -Project $Project -Filter $Filter -Quarantined:$Quarantined `
        -SelectedOnly:$SelectedOnly -ClassSelection $ClassSelection)
    $blocking = @($missing | Where-Object { $needed -contains $_.Name })
    foreach ($set in @($missing | Where-Object { $needed -notcontains $_.Name })) {
        Write-Warning "Pinned $($set.Name) missing; the selected tests do not read them. $($set.Reason)"
    }
    if ($blocking.Count -eq 0) { return }
    $detail = @($blocking | ForEach-Object { "  $($_.Name): $($_.Reason)" }) -join [Environment]::NewLine
    throw "The selected tests read pinned inputs that are missing:$([Environment]::NewLine)$detail$([Environment]::NewLine)Fix: $script:FixCommand"
}

Export-ModuleMember -Function Get-MotifPinnedInputCacheRoot, Install-MotifPinnedInput, Initialize-MotifPinnedInputs,
    Get-MotifPinnedInputNeeds, Assert-MotifPinnedInputs
