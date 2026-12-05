<#
  .SYNOPSIS
  Proves that a seeded worktree builds what a cold one does and acts on its own files. Takes about 30 minutes; run it by hand.

  .DESCRIPTION
  Part 1 compares assemblies. Every build runs with PathMap=<worktree>=/_/ so a build's assemblies do not depend on the
  folder it ran in and the hashes of a seeded and a cold tree can be compared. Commit C0 is HEAD plus a probe source file;
  the seed is C0's build. Each case runs in the same folder (work), which is deleted and made again between cases:
    (a) C0 seeded, plus one Model edit, hashes like a cold build of the same tree;
    (b) the commit with that edit seeded from the ancestor seed C0 hashes like the same cold build;
    (c) a commit that changes a .csproj is refused the ancestor seed and the worktree stays cold;
    (e) the commit that deletes the probe file, seeded from C0, lacks the probe type and hashes like a cold build of it.
  Part 2 builds the way real builds run, with no PathMap, so the seeded assemblies name the saving worktree:
    - after the restore and one build no assembly holds the old root, except the debug directory's pdb path;
    - a plain ./build.ps1 afterwards rewrites no assembly (skipped with -SkipBuildScript);
    - a test that finds its golden file through [CallerFilePath] reads the new worktree's golden: an edited golden fails it.
  Nothing here touches the clone's real seeds (MOTIF_BUILD_SEED_DIR points at a scratch folder).

  .EXAMPLE
  nice -n 10 pwsh tools/Test-BuildSeed.ps1
#>
[CmdletBinding()]
param([switch] $SkipBuildScript, [switch] $Keep, [int] $Nodes = 8, [ValidateSet('Both', '1', '2')][string] $Part = 'Both')

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($IsWindows) { throw 'Build seeds are for Linux and macOS.' }
$repoRoot = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $PSScriptRoot 'MotifBuildSeed.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'MotifToolEnvironment.psm1') -Force

# The seed copy needs reflinks: MOTIF_BUILD_SEED_TEST_DIR names a btrfs, XFS or APFS folder.
$scratchParent = if ($env:MOTIF_BUILD_SEED_TEST_DIR) { $env:MOTIF_BUILD_SEED_TEST_DIR } else { [IO.Path]::GetTempPath() }
$scratch = Join-Path $scratchParent ("motif-build-seed-proof-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $scratch | Out-Null
$env:MOTIF_BUILD_NODES = [string] $Nodes
$head = ((& git -C $repoRoot rev-parse HEAD) | Select-Object -First 1).Trim()
$results = [Collections.Generic.List[object]]::new()
$work = Join-Path $scratch 'work'
$modelFile = 'src/SIL.Motif.Model/Snapshot/ReferenceFieldAlternatives.cs'
$probeFile = 'src/SIL.Motif.Model/SeedProofProbe.cs'
$edit = "`ninternal static class SeedProofEdit { internal static int Value() => 7; }`n"
$script:PathMapOn = $true
$savedIdentity = @{}
foreach ($name in 'GIT_AUTHOR_NAME', 'GIT_AUTHOR_EMAIL', 'GIT_COMMITTER_NAME', 'GIT_COMMITTER_EMAIL') { $savedIdentity[$name] = [Environment]::GetEnvironmentVariable($name) }

function Add-Result { param([string] $Case, [bool] $Pass, [string] $Detail)
    $results.Add([pscustomobject]@{ Case = $Case; Result = if ($Pass) { 'PASS' } else { 'FAIL' }; Detail = $Detail })
    Write-Host ("{0,-4} {1}  {2}" -f $(if ($Pass) { 'PASS' } else { 'FAIL' }), $Case, $Detail) -ForegroundColor $(if ($Pass) { 'Green' } else { 'Red' })
}
function New-ProofWorktree { param([string] $Path, [string] $Commit)
    & git -C $repoRoot worktree add -q --detach $Path $Commit
    if ($LASTEXITCODE -ne 0) { throw "git worktree add $Path failed." }
}
function Remove-ProofWorktree { param([string] $Path)
    & git -C $repoRoot worktree remove --force $Path 2>$null
    if (Test-Path -LiteralPath $Path) { Remove-Item -LiteralPath $Path -Recurse -Force }
}
function Use-Worktree { param([string] $Root, [scriptblock] $Script)
    $savedPathMap = $env:PathMap
    if ($script:PathMapOn) { $env:PathMap = "$Root=/_/" } else { $env:PathMap = $null }
    Push-Location $Root
    try { Initialize-MotifToolEnvironment -RepoRoot $Root; & $Script }
    finally { Pop-Location; $env:PathMap = $savedPathMap }
}
# Restore and build; returns the number of projects that ran the compiler.
function Invoke-ColdBuild { param([string] $Root)
    Use-Worktree $Root {
        & dotnet restore Motif.sln -v q -m:$Nodes | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'restore failed' }
    }
    return Invoke-Build -Root $Root
}
function Invoke-Build { param([string] $Root)
    $log = Join-Path $scratch ((Split-Path -Leaf $Root) + '-build.log')
    Use-Worktree $Root {
        & dotnet build Motif.sln --no-restore -nologo -m:$Nodes -clp:PerformanceSummary > $log
        if ($LASTEXITCODE -ne 0) { throw "build failed; see $log" }
    }
    $line = Select-String -LiteralPath $log -Pattern '^\s*\d+ ms  Csc\s+(\d+) calls' | Select-Object -First 1
    return $(if ($line) { [int] $line.Matches[0].Groups[1].Value } else { 0 })
}
function Get-AssemblyHashes { param([string] $Root)
    $table = [ordered]@{}
    foreach ($folder in 'bin/Debug', 'src', 'tests', 'textediting', 'tools', 'spikes', 'evals') {
        $full = Join-Path $Root $folder
        if (-not (Test-Path -LiteralPath $full)) { continue }
        foreach ($file in Get-ChildItem -LiteralPath $full -Recurse -File -Include *.dll, *.pdb -ErrorAction SilentlyContinue |
                Where-Object { $_.FullName -match '/(bin/Debug|obj/Debug)/' }) {
            $relative = [IO.Path]::GetRelativePath($Root, $file.FullName)
            # Package assemblies copied in several versions to one folder vary by build order; compare SIL.* only.
            if ($relative.StartsWith('bin/Debug/') -and -not $file.Name.StartsWith('SIL.')) { continue }
            $table[$relative] = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        }
    }
    return $table
}
function Compare-Hashes { param($Left, $Right, [string] $Case)
    $different = @($Left.Keys | Where-Object { $Right.Contains($_) -and $Left[$_] -ne $Right[$_] })
    $onlyLeft = @($Left.Keys | Where-Object { -not $Right.Contains($_) })
    $onlyRight = @($Right.Keys | Where-Object { -not $Left.Contains($_) })
    $detail = "$($Left.Count) files compared, $($different.Count) differ, $($onlyLeft.Count) only seeded, $($onlyRight.Count) only cold"
    if ($different.Count -gt 0) { $detail += "; first: $($different[0])" }
    Add-Result $Case (($different.Count + $onlyLeft.Count + $onlyRight.Count) -eq 0 -and $Left.Count -gt 100) $detail
}
# Restore in a fresh work folder at Commit; returns the answer line.
function Start-SeededWork { param([string] $Commit)
    New-ProofWorktree $work $Commit
    return (Use-Worktree $work { Restore-MotifBuildSeed -RepoRoot $work })
}
function Test-FileHoldsText { param([string] $Path, [string] $Text)
    & grep -qaF -- $Text $Path
    return ($LASTEXITCODE -eq 0)
}

try {
    Write-Host "Build seed proof at $head, scratch $scratch" -ForegroundColor Cyan
    $env:GIT_AUTHOR_NAME = 'proof'; $env:GIT_AUTHOR_EMAIL = 'proof@example.com'
    $env:GIT_COMMITTER_NAME = 'proof'; $env:GIT_COMMITTER_EMAIL = 'proof@example.com'

    # Proof commits: c0 adds a probe file to HEAD, c1 deletes it again, c2 edits Model, c3 edits a project file.
    $maker = Join-Path $scratch 'maker'
    New-ProofWorktree $maker $head
    Set-Content -LiteralPath (Join-Path $maker $probeFile) -Value 'internal static class SeedProofProbe { internal static int Value() => 1; }'
    & git -C $maker add -A; & git -C $maker commit -q -m 'proof: add a probe file'
    $c0 = ((& git -C $maker rev-parse HEAD) | Select-Object -First 1).Trim()
    & git -C $maker rm -q $probeFile; & git -C $maker commit -q -m 'proof: delete the probe file'
    $c1 = ((& git -C $maker rev-parse HEAD) | Select-Object -First 1).Trim()
    & git -C $maker reset -q --hard $c0
    Add-Content -LiteralPath (Join-Path $maker $modelFile) -Value $edit
    & git -C $maker commit -q -am 'proof: a Model source edit'
    $c2 = ((& git -C $maker rev-parse HEAD) | Select-Object -First 1).Trim()
    & git -C $maker reset -q --hard $c0
    Add-Content -LiteralPath (Join-Path $maker 'src/SIL.Motif.Model/SIL.Motif.Model.csproj') -Value '<!-- proof -->'
    & git -C $maker commit -q -am 'proof: a project file edit'
    $c3 = ((& git -C $maker rev-parse HEAD) | Select-Object -First 1).Trim()
    Remove-ProofWorktree $maker

    if ($Part -ne '2') {
    # ---- Part 1: hashes, with PathMap ----
    Write-Host '--- Part 1: assembly hashes (PathMap on) ---' -ForegroundColor Cyan
    $env:MOTIF_BUILD_SEED_DIR = Join-Path $scratch 'seeds1'
    $producer = Join-Path $scratch 'producer1'
    New-ProofWorktree $producer $c0
    $producerCsc = Invoke-ColdBuild -Root $producer
    $saved = Save-MotifBuildSeed -RepoRoot $producer -AnyCommit
    Add-Result 'cold build and save' ($saved -match 'saved') "$producerCsc projects compiled; $saved"

    $answer = Start-SeededWork $c0
    Add-Result '(a) exact seed restored' ($answer -match 'restored .* \(exact;') $answer
    $cscRestored = Invoke-Build -Root $work
    Add-Result '(a) seeded build recompiles only what held the old root' ($cscRestored -lt 37) "$cscRestored projects compiled"
    Add-Content -LiteralPath (Join-Path $work $modelFile) -Value $edit
    $cscEdit = Invoke-Build -Root $work
    Add-Result '(a) one Model edit recompiles part of the graph' ($cscEdit -gt 0 -and $cscEdit -lt 37) "$cscEdit projects compiled"
    $seededHashes = Get-AssemblyHashes -Root $work
    Remove-ProofWorktree $work

    $answer = Start-SeededWork $c2
    Add-Result '(b) ancestor seed restored' ($answer -match 'restored .* \(ancestor, 1 changed files;') $answer
    $ancestorCsc = Invoke-Build -Root $work
    Add-Result '(b) ancestor build recompiles part of the graph' ($ancestorCsc -gt 0 -and $ancestorCsc -lt 37) "$ancestorCsc projects compiled"
    $ancestorHashes = Get-AssemblyHashes -Root $work
    Remove-ProofWorktree $work

    New-ProofWorktree $work $c2
    $coldCsc = Invoke-ColdBuild -Root $work
    Add-Result 'cold build of the edited tree' ($coldCsc -ge 30) "$coldCsc projects compiled"
    $coldHashes = Get-AssemblyHashes -Root $work
    Remove-ProofWorktree $work
    Compare-Hashes $seededHashes $coldHashes '(a) seeded + edit equals cold'
    Compare-Hashes $ancestorHashes $coldHashes '(b) ancestor-seeded equals cold'

    $answer = Start-SeededWork $c3
    $isCold = -not (Test-Path (Join-Path $work 'bin/Debug')) -and @(Get-MotifObjDirectories -RepoRoot $work).Count -eq 0
    Add-Result '(c) a .csproj diff falls back cold' ($answer -match 'cold .*csproj' -and $isCold) $answer
    Remove-ProofWorktree $work

    $answer = Start-SeededWork $c1
    Add-Result '(e) a deleted file marks its project' ($answer -match 'restored .* \(ancestor, 1 changed files;' -and $answer -match '1 hold deleted files') $answer
    $deleteCsc = Invoke-Build -Root $work
    $model = Join-Path $work 'bin/Debug/SIL.Motif.Model.dll'
    $stale = (Test-Path -LiteralPath $model) -and (Test-FileHoldsText $model 'SeedProofProbe')
    Add-Result '(e) the deleted type is gone from the rebuilt assembly' ($deleteCsc -gt 0 -and (Test-Path -LiteralPath $model) -and -not $stale) "$deleteCsc projects compiled; probe type in the dll: $stale"
    $deletedHashes = Get-AssemblyHashes -Root $work
    Remove-ProofWorktree $work
    New-ProofWorktree $work $c1
    [void] (Invoke-ColdBuild -Root $work)
    $coldDeleted = Get-AssemblyHashes -Root $work
    Remove-ProofWorktree $work
    Compare-Hashes $deletedHashes $coldDeleted '(e) seeded after a deletion equals cold'
    Remove-ProofWorktree $producer
    }

    if ($Part -ne '1') {
    # ---- Part 2: real builds, no PathMap ----
    Write-Host '--- Part 2: real builds (no PathMap) ---' -ForegroundColor Cyan
    $script:PathMapOn = $false
    $env:MOTIF_BUILD_SEED_DIR = Join-Path $scratch 'seeds2'
    $producer = Join-Path $scratch 'producer2'
    New-ProofWorktree $producer $c0
    $producerCsc = Invoke-ColdBuild -Root $producer
    $saved = Save-MotifBuildSeed -RepoRoot $producer -AnyCommit
    Add-Result 'cold build and save, no PathMap' ($saved -match 'saved') "$producerCsc projects compiled; $saved"
    $oldRoot = $producer

    $answer = Start-SeededWork $c0
    Add-Result 'restore, no PathMap' ($answer -match 'restored .* \(exact;') $answer
    $holding = if ($answer -match '(\d+) projects hold the old root') { [int] $Matches[1] } else { -1 }
    Add-Result 'assemblies held the old root before the build' ($holding -gt 0) "$holding projects"
    $cscAfter = Invoke-Build -Root $work
    $stopwatch = [Diagnostics.Stopwatch]::StartNew()
    $stillHolding = @(Use-Worktree $work { Find-MotifProjectsHoldingRoot -RepoRoot $work -OldRoot $oldRoot -ObjDirectory @(Get-MotifObjDirectories -RepoRoot $work) })
    Add-Result 'no assembly holds the old root after the build' ($stillHolding.Count -eq 0) "$cscAfter projects compiled; still holding: $($stillHolding -join ', ')"
    $seededObj = @{}
    foreach ($file in Get-ChildItem -LiteralPath $work -Recurse -File -Filter '*.dll' | Where-Object { $_.FullName -match '/obj/Debug/[^/]+\.dll$' }) { $seededObj[$file.FullName] = $file.LastWriteTimeUtc.Ticks }

    if (-not $SkipBuildScript) {
        $log = Join-Path $scratch 'build-ps1.log'
        Use-Worktree $work { & pwsh -NoProfile -File ./build.ps1 *> $log; $script:buildExit = $LASTEXITCODE }
        $buildExit = $script:buildExit
        $moved = @($seededObj.Keys | Where-Object { (Get-Item -LiteralPath $_).LastWriteTimeUtc.Ticks -ne $seededObj[$_] })
        Add-Result 'plain ./build.ps1 after seeding rebuilds nothing' ($buildExit -eq 0 -and $seededObj.Count -gt 30 -and $moved.Count -eq 0) "exit $buildExit; $($seededObj.Count) obj assemblies, $($moved.Count) rewritten$(if ($buildExit -ne 0) { '; ' + ((Get-Content -LiteralPath $log -Tail 4) -join ' | ') })"
    }

    # A test that finds its golden through [CallerFilePath] must read the golden of the worktree it runs in.
    if (-not $SkipBuildScript) {
        $golden = Join-Path $work 'tests/SIL.Motif.Tests.Contract/Golden/query.schema.json'
        $runTest = {
            Use-Worktree $work {
                $output = @(& pwsh -NoProfile -File ./test.ps1 -SkipBuild -Project SIL.Motif.Tests.Contract -Filter TheGeneratedSchemaMatchesTheGolden 2>&1)
                $script:testExit = $LASTEXITCODE
                $script:testTail = ($output | Select-Object -Last 6) -join ' | '
            }
            return $script:testExit
        }
        $before = & $runTest
        Add-Result 'golden test passes on the unedited golden' ($before -eq 0) "exit $before $(if ($before -ne 0) { $script:testTail })"
        Add-Content -LiteralPath $golden -Value ' '
        $after = & $runTest
        Add-Result 'golden test reads the NEW worktree golden (an edit there fails it)' ($before -eq 0 -and $after -ne 0) "exit $after after editing the golden in the new worktree"
    }
    Remove-ProofWorktree $work
    Remove-ProofWorktree $producer
    }
}
finally {
    foreach ($pair in $savedIdentity.GetEnumerator()) { [Environment]::SetEnvironmentVariable($pair.Key, $pair.Value) }
    $env:MOTIF_BUILD_SEED_DIR = $null
    if (-not $Keep) {
        foreach ($name in 'maker', 'producer1', 'producer2', 'work') { Remove-ProofWorktree (Join-Path $scratch $name) }
        Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue
    }
}
$results | Format-Table -AutoSize -Wrap | Out-String | Write-Host
if (@($results | Where-Object Result -eq 'FAIL').Count -gt 0) { exit 1 }
Write-Host 'Build seed proof passed.' -ForegroundColor Green
exit 0
