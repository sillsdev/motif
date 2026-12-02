Set-StrictMode -Version Latest

<#
  .SYNOPSIS
  Stamps that let build.ps1 skip a gate whose inputs are byte-identical to the inputs of its last pass.

  .DESCRIPTION
  A stamp is written only when its gate passes, and is deleted before the gate runs again, so a gate that failed
  or died never has one. A gate is skipped only when the hash of everything it reads equals the hash stored at
  its last pass, and the output files it was run against still have the size and time recorded then. Any doubt
  (git failing, a file that cannot be hashed, an output gone) runs the gate. Stamps live under bin/.cache and are
  never committed. CI starts from a clean checkout and neither reads nor writes them unless MOTIF_GATE_STAMPS=1;
  MOTIF_GATE_STAMPS=0 turns them off everywhere.
#>

function Test-MotifGateStampsEnabled {
    [CmdletBinding()]
    param()
    if ($env:MOTIF_GATE_STAMPS -eq '0') { return $false }
    if ($env:MOTIF_GATE_STAMPS -eq '1') { return $true }
    return $env:CI -notmatch '^(?i:true|1|yes)$'
}

function Get-MotifSha256 {
    param([Parameter(Mandatory)][string] $Text)
    $bytes = [Text.Encoding]::UTF8.GetBytes($Text)
    $digest = [Security.Cryptography.SHA256]::HashData($bytes)
    return [Convert]::ToHexString($digest).ToLowerInvariant()
}

<#
  .SYNOPSIS
  The git blob hash of every file in the working tree that git tracks or would add (edits included), or $null.

  .DESCRIPTION
  Tracked files plus untracked files git does not ignore, minus tracked files deleted from disk. `git
  hash-object` reads each file's current content, so an uncommitted edit changes the hash exactly as a commit
  would. Returns $null when git cannot answer, so the caller runs its gate.
#>
function Get-MotifTreeSnapshot {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot)

    Push-Location -LiteralPath $RepoRoot
    try {
        $listed = (& git ls-files -z -c -o --exclude-standard 2>$null) -join ''
        if ($LASTEXITCODE -ne 0) { return $null }
        $deletedText = (& git ls-files -z -d 2>$null) -join ''
        if ($LASTEXITCODE -ne 0) { return $null }
        $deleted = [Collections.Generic.HashSet[string]]::new([string[]] @($deletedText -split "`0" | Where-Object { $_ }), [StringComparer]::Ordinal)
        $names = @($listed -split "`0" | Where-Object { $_ -and -not $deleted.Contains($_) } | Sort-Object -Unique -CaseSensitive)
        if ($names.Count -eq 0) { return $null }
        $hashes = @($names | & git hash-object --stdin-paths 2>$null)
        if ($LASTEXITCODE -ne 0 -or $hashes.Count -ne $names.Count) { return $null }
        $files = [ordered]@{}
        $builder = [Text.StringBuilder]::new()
        for ($index = 0; $index -lt $names.Count; $index++) {
            $files[$names[$index]] = $hashes[$index]
            [void] $builder.Append($names[$index]).Append("`0").Append($hashes[$index]).Append("`n")
        }
        return [pscustomobject]@{ Files = $files; Hash = Get-MotifSha256 $builder.ToString() }
    }
    finally { Pop-Location }
}

# The hash of the snapshot's files whose repository-relative path matches the pattern.
function Get-MotifSubsetHash {
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Snapshot, [Parameter(Mandatory)][string] $Pattern)

    $builder = [Text.StringBuilder]::new()
    foreach ($name in $Snapshot.Files.Keys) {
        if ($name -cmatch $Pattern) { [void] $builder.Append($name).Append("`0").Append($Snapshot.Files[$name]).Append("`n") }
    }
    return Get-MotifSha256 $builder.ToString()
}

# One key from the parts that, with the tree hash, decide a gate's verdict.
function Get-MotifGateKey {
    [CmdletBinding()]
    param([Parameter(Mandatory)][AllowEmptyString()][AllowNull()][string[]] $Part)
    return Get-MotifSha256 ($Part -join "`n")
}

# Size and last-write ticks of the named files, as "relative|size|ticks" lines; a missing file has no line.
function Get-MotifFileState {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][AllowEmptyCollection()][string[]] $RelativePath)

    foreach ($relative in $RelativePath) {
        $info = [IO.FileInfo]::new((Join-Path $RepoRoot $relative))
        if ($info.Exists) { '{0}|{1}|{2}' -f $relative, $info.Length, $info.LastWriteTimeUtc.Ticks }
    }
}

# The assemblies a compile leaves directly in bin/<Configuration> and bin/<Configuration>/tests.
function Get-MotifOutputAssemblies {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][string] $Configuration)

    foreach ($directory in @("bin/$Configuration", "bin/$Configuration/tests")) {
        $full = Join-Path $RepoRoot $directory
        if (-not [IO.Directory]::Exists($full)) { continue }
        foreach ($file in [IO.Directory]::GetFiles($full, '*.dll')) { "$directory/$([IO.Path]::GetFileName($file))" }
    }
}

# The restore result of every project: its obj/project.assets.json.
function Get-MotifAssetsFiles {
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Snapshot)
    foreach ($name in $Snapshot.Files.Keys) {
        if ($name -cmatch '\.csproj$') {
            $directory = [IO.Path]::GetDirectoryName($name)
            if ($directory) { "$directory/obj/project.assets.json" -replace '\\', '/' } else { 'obj/project.assets.json' }
        }
    }
}

<#
  .SYNOPSIS
  Opens a gate: returns Skip=$true when its stamp is current, otherwise removes the stamp so only a pass can write one.
#>
function Start-MotifGate {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][string] $Name,
        [string] $Key,
        [switch] $Force,
        [switch] $Peek
    )

    $enabled = Test-MotifGateStampsEnabled
    $directory = Join-Path $RepoRoot 'bin/.cache/gate-stamps'
    $path = Join-Path $directory ($Name -replace '[^A-Za-z0-9._-]', '_')
    $gate = [pscustomobject]@{ Name = $Name; Key = $Key; Path = $path; Enabled = $enabled; Skip = $false }
    if (-not $enabled) { return $gate }

    if (-not $Force -and $Key -and [IO.File]::Exists($path)) {
        try {
            $stamp = [IO.File]::ReadAllText($path) | ConvertFrom-Json
            if ($stamp.key -ceq $Key) {
                $current = @(Get-MotifFileState -RepoRoot $RepoRoot -RelativePath @($stamp.state | ForEach-Object { ($_ -split '\|')[0] }))
                $recorded = @($stamp.state)
                $same = $current.Count -eq $recorded.Count -and ($current.Count -eq 0 -or @(Compare-Object $current $recorded -CaseSensitive).Count -eq 0)
                if ($same) {
                    $gate.Skip = $true
                    return $gate
                }
            }
        }
        catch { }
    }
    if (-not $Peek) { Remove-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue }
    return $gate
}

<#
  .SYNOPSIS
  The compile gate of one target (a repository-relative project path or Motif.sln), shared by build.ps1 and test.ps1.

  .DESCRIPTION
  The key holds the tree hash and the newest source time, so a touched source recompiles. -Peek reads the stamp
  without removing it, which is how test.ps1 -SkipBuild asks whether build.ps1 already vouched for the binaries.
#>
function Get-MotifCompileGate {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][string] $Configuration,
        [Parameter(Mandatory)][string] $Target,
        $Snapshot,
        [switch] $Force,
        [switch] $Peek
    )

    if ($null -eq $Snapshot) { $Snapshot = Get-MotifTreeSnapshot -RepoRoot $RepoRoot }
    $key = if ($Snapshot) {
        Get-MotifGateKey -Part @('compile', $Snapshot.Hash, $Configuration, $Target, $env:LOCAL_NUGET_REPO,
            "newest=$(Get-MotifNewestSourceTicks -RepoRoot $RepoRoot)")
    }
    Start-MotifGate -RepoRoot $RepoRoot -Name "compile-$($Target -replace '[/\\]', '_')-$Configuration" -Key $key -Force:$Force -Peek:$Peek
}

# Records a pass. State is the Get-MotifFileState lines of the files the gate ran against, read after it ran.
function Complete-MotifGate {
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Gate, [AllowEmptyCollection()][string[]] $State = @())

    if (-not $Gate.Enabled -or [string]::IsNullOrEmpty($Gate.Key)) { return }
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Gate.Path) | Out-Null
    $temporary = "$($Gate.Path).tmp-$PID"
    [IO.File]::WriteAllText($temporary, ([ordered]@{ key = $Gate.Key; state = @($State) } | ConvertTo-Json -Compress))
    Move-Item -LiteralPath $temporary -Destination $Gate.Path -Force
}

<#
  .SYNOPSIS
  The grammar-data worktree guard's gate. It reads what differs from the merge-base with origin/main, so that commit
  is one of its inputs next to the tree.
#>
function Get-MotifGrammarGuardGate {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot, $Snapshot, [switch] $FullScan, [switch] $Force)

    if ($null -eq $Snapshot) { $Snapshot = Get-MotifTreeSnapshot -RepoRoot $RepoRoot }
    $mergeBase = ([string] (& git -C $RepoRoot merge-base HEAD origin/main 2>$null)).Trim()
    $global:LASTEXITCODE = 0
    $key = if ($Snapshot) { Get-MotifGateKey -Part @('grammar-guard', $Snapshot.Hash, "full=$FullScan", "base=$mergeBase", "ci=$($env:CI)") }
    Start-MotifGate -RepoRoot $RepoRoot -Name "grammar-guard-$(if ($FullScan) { 'full' } else { 'changed' })" -Key $key -Force:$Force
}

<#
  .SYNOPSIS
  Throws when a built test assembly is missing or older than a source that feeds the build.

  .DESCRIPTION
  test.ps1 -SkipBuild runs whatever is in bin/. A source edited after the compile means those binaries are not
  the tree's, and the run would pass or fail on old code. Sources are the files that feed MSBuild: src, tests,
  tools/SampleProjects and the root build files, never documentation.
#>
function Assert-MotifBuildOutputsCurrent {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][string[]] $AssemblyPath,
        [Parameter(Mandatory)][string] $Configuration
    )

    $oldest = $null
    foreach ($assembly in $AssemblyPath) {
        if (-not [IO.File]::Exists($assembly)) {
            throw "-SkipBuild: $assembly does not exist. Build it first: pwsh ./build.ps1 -Configuration $Configuration -Project <name>."
        }
        $written = [IO.File]::GetLastWriteTimeUtc($assembly)
        if ($null -eq $oldest -or $written -lt $oldest.Time) { $oldest = [pscustomobject]@{ Path = $assembly; Time = $written } }
    }

    $snapshotNames = Get-MotifSourceFiles -RepoRoot $RepoRoot
    if ($null -eq $snapshotNames) { return }
    $newest = $null
    foreach ($name in $snapshotNames) {
        $written = [IO.File]::GetLastWriteTimeUtc((Join-Path $RepoRoot $name))
        if ($null -eq $newest -or $written -gt $newest.Time) { $newest = [pscustomobject]@{ Path = $name; Time = $written } }
    }
    if ($newest -and $newest.Time -gt $oldest.Time) {
        throw ("-SkipBuild refused: $($newest.Path) changed at $($newest.Time.ToString('u')), after $($oldest.Path) was built at " +
            "$($oldest.Time.ToString('u')), so the binaries are stale. Run pwsh ./build.ps1 -Configuration $Configuration -Project <name> " +
            '(unchanged gates are skipped) and then test.ps1 -SkipBuild, or drop -SkipBuild.')
    }
}

# The newest last-write time among the compile's source files, so a touched source recompiles and stays newer than its outputs.
function Get-MotifNewestSourceTicks {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot)

    $newest = 0L
    foreach ($name in @(Get-MotifSourceFiles -RepoRoot $RepoRoot)) {
        $ticks = [IO.File]::GetLastWriteTimeUtc((Join-Path $RepoRoot $name)).Ticks
        if ($ticks -gt $newest) { $newest = $ticks }
    }
    return $newest
}

# Repository-relative paths of the files that feed a compile, or $null when git cannot list them.
function Get-MotifSourceFiles {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot)

    Push-Location -LiteralPath $RepoRoot
    try {
        $listed = (& git ls-files -z -c -o --exclude-standard 2>$null) -join ''
        if ($LASTEXITCODE -ne 0) { return $null }
        $deleted = (& git ls-files -z -d 2>$null) -join ''
        $gone = [Collections.Generic.HashSet[string]]::new([string[]] @($deleted -split "`0" | Where-Object { $_ }), [StringComparer]::Ordinal)
        @($listed -split "`0" | Where-Object {
            $_ -and -not $gone.Contains($_) -and
            ($_ -cmatch '^(src|tests|tools/SampleProjects)/' -or $_ -cmatch '^[^/]+\.(props|targets|csproj|sln|json|config)$' -or $_ -cmatch '^Directory\.') -and
            $_ -cnotmatch '\.md$'
        })
    }
    finally { Pop-Location }
}

Export-ModuleMember -Function Test-MotifGateStampsEnabled, Get-MotifSha256, Get-MotifTreeSnapshot, Get-MotifSubsetHash,
    Get-MotifGateKey, Get-MotifFileState, Get-MotifOutputAssemblies, Get-MotifAssetsFiles, Start-MotifGate,
    Complete-MotifGate, Assert-MotifBuildOutputsCurrent, Get-MotifSourceFiles, Get-MotifGrammarGuardGate, Get-MotifNewestSourceTicks, Get-MotifCompileGate
