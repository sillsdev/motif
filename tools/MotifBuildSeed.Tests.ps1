# File-handling tests for MotifBuildSeed.psm1; no dotnet build. tools/Test-BuildSeed.ps1 is the build proof.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($IsWindows) { Write-Host 'MotifBuildSeed tests skipped on Windows.'; return }

Import-Module (Join-Path $PSScriptRoot 'MotifBuildSeed.psm1') -Force

function Assert-True { param($Condition, [string] $Message) if (-not $Condition) { throw $Message } }
function Assert-Equal {
    param($Expected, $Actual, [string] $Message)
    if ($Expected -ne $Actual) { throw "$Message Expected '$Expected', got '$Actual'." }
}
# The message a seed function throws when an attempted seed fails; $null when it returned normally.
function Get-Failure {
    param([scriptblock] $Action)
    try { & $Action | Out-Null; return $null } catch { return $_.Exception.Message }
}
function Invoke-Git {
    param([string] $Root, [string[]] $Arguments)
    & git -C $Root -c user.name=t -c user.email=t@t @Arguments | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "git $Arguments failed." }
}

# MOTIF_BUILD_SEED_TEST_DIR names a reflink-capable folder (btrfs, XFS, APFS); the temp folder is often ext4.
$scratchParent = if ($env:MOTIF_BUILD_SEED_TEST_DIR) { $env:MOTIF_BUILD_SEED_TEST_DIR } else { [IO.Path]::GetTempPath() }
$base = Join-Path $scratchParent ("motif-build-seed-test-" + [guid]::NewGuid().ToString('N'))
$savedCap = $env:MOTIF_BUILD_SEED_CAP
$savedOff = $env:MOTIF_BUILD_SEED
$savedCi = $env:CI
$savedNuget = $env:LOCAL_NUGET_REPO
$savedFree = $env:MOTIF_BUILD_SEED_MIN_FREE_GB
try {
    New-Item -ItemType Directory -Path $base | Out-Null
    $env:MOTIF_BUILD_SEED = $null
    $env:MOTIF_BUILD_SEED_CAP = $null
    $env:CI = $null
    $env:LOCAL_NUGET_REPO = $null
    $env:MOTIF_BUILD_SEED_MIN_FREE_GB = $null
    $origin = Join-Path $base 'origin'
    $one = Join-Path $base 'one'
    $two = Join-Path $base 'two'
    New-Item -ItemType Directory -Path (Join-Path $origin 'src/A') | Out-Null
    & git -C $origin init -q -b main
    Set-Content -LiteralPath (Join-Path $origin 'src/A/A.csproj') -Value '<Project/>'
    Set-Content -LiteralPath (Join-Path $origin 'src/A/A.cs') -Value 'class A {}'
    Set-Content -LiteralPath (Join-Path $origin 'src/A/Gone.cs') -Value 'class Gone {}'
    Set-Content -LiteralPath (Join-Path $origin 'Directory.Build.props') -Value '<Project/>'
    Set-Content -LiteralPath (Join-Path $origin '.gitignore') -Value "bin/`nobj/"
    Invoke-Git $origin @('add', '-A'); Invoke-Git $origin @('commit', '-q', '-m', 'one')
    & git clone -q $origin $one
    $sha = (& git -C $one rev-parse HEAD).Trim()

    # The key: one value for one tree, a new one when a build-steering file changes, none for a source edit.
    $key = Get-MotifBuildSeedKey -RepoRoot $one
    Assert-Equal $key (Get-MotifBuildSeedKey -RepoRoot $one) 'The key is stable.'
    $env:LOCAL_NUGET_REPO = '/somewhere'
    Assert-True ($key -ne (Get-MotifBuildSeedKey -RepoRoot $one)) 'A local package feed changes the key.'
    $env:LOCAL_NUGET_REPO = $null

    # A built tree: bin/Debug and obj, with the root in a text file, a binary file and a pdb-like dll.
    $objA = Join-Path $one 'src/A/obj/Debug'
    New-Item -ItemType Directory -Path $objA, (Join-Path $one 'bin/Debug') | Out-Null
    Set-Content -LiteralPath (Join-Path $one 'src/A/obj/project.assets.json') -Value "{`"root`":`"$one/src/A`",`"sibling`":`"$one-other/x`"}" -NoNewline
    [IO.File]::WriteAllBytes((Join-Path $objA 'A.dll'), [Text.Encoding]::UTF8.GetBytes("MZ$one/obj/Debug/A.pdb`0"))
    [IO.File]::WriteAllBytes((Join-Path $objA 'A.csproj.AssemblyReference.cache'), [Text.Encoding]::UTF8.GetBytes("`0$one`0"))
    [IO.File]::WriteAllBytes((Join-Path $objA 'A.csproj.CoreCompileInputs.cache'), [Text.Encoding]::UTF8.GetBytes('abc'))
    [IO.File]::WriteAllBytes((Join-Path $one 'bin/Debug/A.dll'), [Text.Encoding]::UTF8.GetBytes('MZ'))
    [IO.File]::WriteAllBytes((Join-Path $one 'bin/Debug/pangloss'), [byte[]](1..10))
    $old = [DateTime]::UtcNow.AddHours(-3)
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $one 'src/A/obj'), (Join-Path $one 'bin/Debug') -Recurse -File) { $file.LastWriteTimeUtc = $old }

    # Without reflinks a save fails loudly and names the fix; the rest of this file needs the copy.
    $probe = Join-Path $base 'reflink-probe'
    Set-Content -LiteralPath $probe -Value 'x'
    $mode = if ($IsMacOS) { '-c' } else { '--reflink=always' }
    & cp $mode -- $probe "$probe.copy" 2>$null
    if ($LASTEXITCODE -ne 0) {
        $older = Join-Path (Get-MotifBuildSeedDirectory -RepoRoot $one) ('a' * 40)
        New-Item -ItemType Directory -Path $older | Out-Null
        Set-Content -LiteralPath (Join-Path $older 'MANIFEST.json') -Value '{}'
        $env:MOTIF_BUILD_SEED_CAP = '1'
        $answer = Get-Failure { Save-MotifBuildSeed -RepoRoot $one }
        $env:MOTIF_BUILD_SEED_CAP = $null
        Assert-True ($null -ne $answer) 'A save without reflinks throws; it does not return a line.'
        Assert-True (Test-Path $older) 'A save that cannot copy evicts nothing.'
        Assert-True ($answer -match 'save FAILED' -and $answer -match 'reflink-capable filesystem' -and $answer -match 'same one' -and $answer -match 'MOTIF_BUILD_SEED=0') "A save without reflinks fails loudly with the fix: $answer"
        Assert-True (-not (Test-Path (Join-Path (Get-MotifBuildSeedDirectory -RepoRoot $one) $sha))) 'A failed save leaves no seed.'
        # MOTIF_BUILD_SEED=0 stays the explicit opt-out: no copy, no failure.
        $env:MOTIF_BUILD_SEED = '0'
        Assert-True ((Save-MotifBuildSeed -RepoRoot $one) -match 'disabled here') 'MOTIF_BUILD_SEED=0 opts out of a save.'
        $env:MOTIF_BUILD_SEED = $null
        Write-Warning "MotifBuildSeed tests INCOMPLETE: $scratchParent has no reflinks, so the file-handling tests (eviction, ancestors, stamps, restore) were SKIPPED; only the loud-failure test ran. Set MOTIF_BUILD_SEED_TEST_DIR to a btrfs, XFS or APFS folder."
        Write-Host 'MotifBuildSeed tests: 2 passed, file-handling tests SKIPPED (no reflink filesystem).'
        $script:partial = $true
        return
    }

    # Saving is skipped for a Release build, a dirty tree and a commit not on origin/main.
    Assert-True ((Save-MotifBuildSeed -RepoRoot $one) -match 'saved') 'A clean build of a commit on origin/main is saved.'
    $seedRoot = Get-MotifBuildSeedDirectory -RepoRoot $one
    Assert-True (Test-Path (Join-Path $seedRoot "$sha/MANIFEST.json")) 'The manifest is written last, by the rename.'
    Assert-True (-not (Test-Path (Join-Path $seedRoot "$sha/tree/bin/Debug/pangloss"))) 'The staged PanGloss is not carried.'
    Assert-True ((Save-MotifBuildSeed -RepoRoot $one) -match 'already saved') 'A second save is a no-op.'
    Assert-True ((Save-MotifBuildSeed -RepoRoot $one -Configuration Release) -match 'Debug only') 'Release is not saved.'
    Set-Content -LiteralPath (Join-Path $one 'src/A/A.cs') -Value 'class A { int x; }'
    Remove-Item -LiteralPath (Join-Path $seedRoot $sha) -Recurse
    Assert-True ((Save-MotifBuildSeed -RepoRoot $one) -match 'has changes') 'A dirty worktree is not saved.'
    Invoke-Git $one @('checkout', '--', 'src/A/A.cs')
    Invoke-Git $one @('checkout', '-q', '-b', 'topic'); Set-Content -LiteralPath (Join-Path $one 'topic.txt') -Value 'x'
    Invoke-Git $one @('add', '-A'); Invoke-Git $one @('commit', '-q', '-m', 'topic')
    Assert-True ((Save-MotifBuildSeed -RepoRoot $one) -match 'not on origin/main') 'A commit not on origin/main is not saved.'
    Invoke-Git $one @('checkout', '-q', 'main')
    $env:CI = 'true'
    Assert-True ((Save-MotifBuildSeed -RepoRoot $one) -match 'not saved \(CI\)') 'CI does not save.'
    $env:CI = $null
    $env:MOTIF_BUILD_SEED_MIN_FREE_GB = '99999999'
    Assert-True ((Get-Failure { Save-MotifBuildSeed -RepoRoot $one }) -match 'save FAILED \(.*GB free') 'A nearly full disk fails the save loudly.'
    $env:MOTIF_BUILD_SEED_MIN_FREE_GB = $null
    # With the cap at one, the older seed goes before the new one is copied, so two never coexist.
    $env:MOTIF_BUILD_SEED_CAP = '1'
    $older = Join-Path $seedRoot ('a' * 40)
    New-Item -ItemType Directory -Path $older | Out-Null
    Set-Content -LiteralPath (Join-Path $older 'MANIFEST.json') -Value '{}'
    Assert-True ((Save-MotifBuildSeed -RepoRoot $one) -match 'saved') 'Saved with the cap at one.'
    Assert-True (-not (Test-Path $older)) 'The older seed was evicted.'
    Assert-Equal 1 @(Get-MotifSeedList -SeedRoot $seedRoot).Count 'One seed remains.'
    $env:MOTIF_BUILD_SEED_CAP = $null

    # Restore into a second worktree of the same clone, exact commit.
    & git -C $one worktree add -q $two -b second
    $answer = Restore-MotifBuildSeed -RepoRoot $two -SkipPrime
    Assert-True ($answer -match 'restored .* \(exact;') "The exact seed is restored: $answer"
    $assets = Get-Content -LiteralPath (Join-Path $two 'src/A/obj/project.assets.json') -Raw
    Assert-True ($assets.Contains("`"root`":`"$two/src/A`"")) 'The root is rewritten.'
    Assert-True ($assets.Contains("$one-other/x")) 'A path that only shares the root as a prefix is left alone.'
    Assert-True (-not (Test-Path (Join-Path $two 'src/A/obj/Debug/A.csproj.AssemblyReference.cache'))) 'The binary reference cache is deleted.'
    Assert-True (Test-Path (Join-Path $two 'src/A/obj/Debug/A.dll')) 'The dll is kept.'
    Assert-True (-not (Test-Path (Join-Path $two 'bin/Debug/pangloss'))) 'No PanGloss comes with the seed.'
    $dll = Get-Item -LiteralPath (Join-Path $two 'src/A/obj/Debug/A.dll')
    foreach ($source in 'src/A/A.cs', 'src/A/A.csproj', 'Directory.Build.props') {
        Assert-True ((Get-Item -LiteralPath (Join-Path $two $source)).LastWriteTimeUtc -le $dll.LastWriteTimeUtc) "$source is not newer than the outputs."
    }
    Assert-True ((Restore-MotifBuildSeed -RepoRoot $two -SkipPrime) -match 'cold \(bin/Debug exists; .*-CleanBuildOutput') 'A built worktree is left alone and the message names the fix.'
    $markerPath = Join-Path $two 'obj/.build-seed.json'
    Assert-True (Test-Path $markerPath) 'A restore leaves a marker in the worktree.'
    $receiptLines = @(Get-Content -LiteralPath (Join-Path (Split-Path -Parent $seedRoot) 'motif-build-receipts/restore.jsonl'))
    Assert-True ($receiptLines.Count -ge 2) 'Every restore attempt appends a receipt line.'
    Assert-True (@($receiptLines | Where-Object { $_ -match '"result":"exact"' -and $_ -match '"seedSha"' }).Count -ge 1) 'The receipt names the outcome and the seed.'
    Assert-True ($receiptLines[-1] -match '"miss"') 'A miss is a receipt too.'
    # A non-bin/Debug blocker is named; -CleanBuildOutput deletes build output only, then restores.
    Remove-Item -LiteralPath (Join-Path $two 'bin/Debug') -Recurse -Force
    Assert-True ((Restore-MotifBuildSeed -RepoRoot $two -SkipPrime) -match 'an obj folder exists: src/A/obj;') 'The blocking obj folder is named.'
    $cleaned = Restore-MotifBuildSeed -RepoRoot $two -SkipPrime -CleanBuildOutput
    Assert-True ($cleaned -match 'deleted \d+ build output folders: .*src/A/obj' -and $cleaned -match 'restored') "Clean then restore: $cleaned"
    Assert-True (Test-Path (Join-Path $two 'src/A/A.cs')) 'Source is never deleted.'
    Assert-True (Test-Path (Join-Path $two 'bin/Debug')) 'The worktree is seeded again.'
    Assert-True (-not (Test-Path (Join-Path $two 'bin/.seed-incomplete'))) 'A finished restore removes its marker.'

    # A restore killed halfway leaves the marker; the next restore (or build.ps1) cleans up and goes cold.
    $half = Join-Path $base 'half'
    & git -C $one worktree add -q $half -b half
    New-Item -ItemType Directory -Path (Join-Path $half 'bin/Debug') | Out-Null
    Set-Content -LiteralPath (Join-Path $half 'bin/.seed-incomplete') -Value 'x'
    Assert-True ((Restore-MotifBuildSeed -RepoRoot $half -SkipPrime) -match 'unfinished restore was cleaned') 'The marker makes the restore clean up.'
    Assert-True (-not (Test-Path (Join-Path $half 'bin/Debug')) -and -not (Test-Path (Join-Path $half 'bin/.seed-incomplete'))) 'The unfinished copy is gone.'

    # A dll holding the old root as a string marks its project; a pdb path alone does not.
    $baked = Join-Path $base 'baked'
    & git -C $one worktree add -q $baked -b baked
    [IO.File]::WriteAllBytes((Join-Path $seedRoot "$sha/tree/src/A/obj/Debug/A.Baked.dll"), [Text.Encoding]::Unicode.GetBytes("$one/src/A/A.cs"))
    $answer = Restore-MotifBuildSeed -RepoRoot $baked -SkipPrime
    Assert-True ($answer -match '1 projects hold the old root') "A baked root is found: $answer"
    Assert-True ((Get-Item -LiteralPath (Join-Path $baked 'src/A/A.csproj')).LastWriteTimeUtc -gt (Get-Item -LiteralPath (Join-Path $baked 'src/A/obj/Debug/A.dll')).LastWriteTimeUtc) 'The project holding the root is marked for recompile.'
    Remove-Item -LiteralPath (Join-Path $seedRoot "$sha/tree/src/A/obj/Debug/A.Baked.dll")
    Assert-True ((Get-Item -LiteralPath (Join-Path $two 'src/A/A.csproj')).LastWriteTimeUtc -le $dll.LastWriteTimeUtc) 'A pdb path alone does not mark a project.'

    # A grep that cannot search must not let a seed with unscanned assemblies through.
    $fake = Join-Path $base 'fake-bin'
    New-Item -ItemType Directory -Path $fake | Out-Null
    $savedPath = $env:PATH
    $six = Join-Path $base 'six'
    & git -C $one worktree add -q $six -b sixth
    try {
        Set-Content -LiteralPath (Join-Path $fake 'grep') -Value "#!/bin/sh`nexit 2"
        & chmod +x (Join-Path $fake 'grep')
        $env:PATH = "$fake$([IO.Path]::PathSeparator)$savedPath"
        $answer = Get-Failure { Restore-MotifBuildSeed -RepoRoot $six -SkipPrime }
        Assert-True ($answer -match 'restore FAILED .*grep exit 2.*MOTIF_BUILD_SEED=0') "A failing grep fails the restore with the fix: $answer"
        # The script that the hook runs turns that failure into exit 1 with the cause on stderr, and cleans up.
        $scriptOut = & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'Restore-BuildSeed.ps1') -RepoRoot $six 2>&1
        Assert-Equal 1 $LASTEXITCODE 'Restore-BuildSeed.ps1 exits 1 when an attempted restore fails.'
        Assert-True (($scriptOut -join "`n") -match 'restore FAILED .*grep exit 2') "The script prints the cause: $scriptOut"
        Assert-True (-not (Test-Path (Join-Path $six 'bin/Debug')) -and -not (Test-Path (Join-Path $six 'src/A/obj')) -and -not (Test-Path (Join-Path $six 'bin/.seed-incomplete'))) 'A failed grep leaves no half-made folders.'
    }
    finally { $env:PATH = $savedPath }

    # An ancestor seed touches the diff; a project-file diff goes cold.
    Set-Content -LiteralPath (Join-Path $one 'src/A/A.cs') -Value 'class A { int y; }'
    Invoke-Git $one @('rm', '-q', 'src/A/Gone.cs')
    Invoke-Git $one @('commit', '-q', '-am', 'edit source and delete a file')
    & git -C $origin pull -q $one main 2>$null
    $three = Join-Path $base 'three'
    & git -C $one worktree add -q $three -b third
    $answer = Restore-MotifBuildSeed -RepoRoot $three -SkipPrime
    Assert-True ($answer -match 'restored .* \(ancestor, 2 changed files;') "An ancestor seed is used: $answer"
    Assert-True ((Get-Item -LiteralPath (Join-Path $three 'src/A/A.cs')).LastWriteTimeUtc -gt (Get-Item -LiteralPath (Join-Path $three 'src/A/obj/Debug/A.dll')).LastWriteTimeUtc) 'The changed source is newer than the outputs.'
    Assert-True ((Get-Item -LiteralPath (Join-Path $three 'Directory.Build.props')).LastWriteTimeUtc -le (Get-Item -LiteralPath (Join-Path $three 'src/A/obj/Debug/A.dll')).LastWriteTimeUtc) 'An unchanged file is not newer.'
    Assert-True ((Get-Item -LiteralPath (Join-Path $three 'src/A/A.csproj')).LastWriteTimeUtc -gt (Get-Item -LiteralPath (Join-Path $three 'src/A/obj/Debug/A.dll')).LastWriteTimeUtc) 'The project of a deleted file is marked for recompile.'
    Assert-True ($answer -match '1 hold deleted files') "The deleted file is counted: $answer"

    Set-Content -LiteralPath (Join-Path $one 'src/A/A.csproj') -Value '<Project><!-- x --></Project>'
    Invoke-Git $one @('commit', '-q', '-am', 'edit project')
    $four = Join-Path $base 'four'
    & git -C $one worktree add -q $four -b fourth
    $answer = Restore-MotifBuildSeed -RepoRoot $four -SkipPrime
    Assert-True ($answer -match 'cold .*A\.csproj changed') "A project-file diff goes cold: $answer"
    Assert-True (-not (Test-Path (Join-Path $four 'bin/Debug')) -and -not (Test-Path (Join-Path $four 'src/A/obj'))) 'A refused seed copies nothing.'
    & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'Restore-BuildSeed.ps1') -RepoRoot $four | Out-Null
    Assert-Equal 0 $LASTEXITCODE 'Restore-BuildSeed.ps1 exits 0 on a normal miss.'
    $env:MOTIF_BUILD_SEED = '0'
    Assert-True ((Restore-MotifBuildSeed -RepoRoot $four -SkipPrime) -match 'cold \(disabled here\)') 'MOTIF_BUILD_SEED=0 opts out of a restore.'
    $env:MOTIF_BUILD_SEED = $null

    # A binary file with the root that is not a dll or pdb fails the restore and leaves nothing behind.
    $five = Join-Path $base 'five'
    & git -C $one worktree add -q $five -b fifth HEAD~1
    [IO.File]::WriteAllBytes((Join-Path $seedRoot "$sha/tree/src/A/obj/Debug/odd.bin"), [Text.Encoding]::UTF8.GetBytes("`0$one`0"))
    $answer = Get-Failure { Restore-MotifBuildSeed -RepoRoot $five -SkipPrime }
    Assert-True ($answer -match 'restore FAILED .*binary file') "An unrewritable binary file fails the restore: $answer"
    Assert-True (-not (Test-Path (Join-Path $five 'bin/Debug')) -and -not (Test-Path (Join-Path $five 'src/A/obj'))) 'A failed restore leaves no half-made folders.'
    Remove-Item -LiteralPath (Join-Path $seedRoot "$sha/tree/src/A/obj/Debug/odd.bin")

    # A corrupt manifest in the chain is a failure, not a miss.
    $corrupt = Join-Path $seedRoot "$sha/MANIFEST.json"
    $goodManifest = Get-Content -LiteralPath $corrupt -Raw
    Set-Content -LiteralPath $corrupt -Value '{not json'
    $seven = Join-Path $base 'seven'
    & git -C $one worktree add -q $seven -b seventh
    $answer = Get-Failure { Restore-MotifBuildSeed -RepoRoot $seven -SkipPrime }
    Assert-True ($answer -match 'restore FAILED .*corrupt') "A corrupt manifest fails the restore: $answer"
    Set-Content -LiteralPath $corrupt -Value $goodManifest

    # A different key (a build-steering file changed in the seed's commit range) means no seed.
    Assert-Equal $null (Find-MotifBuildSeed -RepoRoot $one -SeedRoot $seedRoot -Key 'different') 'A different key finds no seed.'

    # Cap and eviction: least recently used first, never a seed whose lock is held, never the one just saved.
    $env:MOTIF_BUILD_SEED_CAP = '2'
    $fakes = foreach ($i in 1..3) {
        $name = ('{0:x}' -f $i).PadLeft(40, '0')
        $folder = Join-Path $seedRoot $name
        New-Item -ItemType Directory -Path $folder | Out-Null
        Set-Content -LiteralPath (Join-Path $folder 'MANIFEST.json') -Value '{}'
        Set-Content -LiteralPath (Join-Path $folder 'USED') -Value 'x'
        (Get-Item -LiteralPath (Join-Path $folder 'USED')).LastWriteTimeUtc = [DateTime]::UtcNow.AddDays(-10 + $i)
        $name
    }
    $held = Open-MotifSeedLock -Path (Join-Path $seedRoot "$($fakes[0])/LOCK") -Exclusive $false
    try {
        Remove-MotifSeedsOverCap -SeedRoot $seedRoot -Keep $sha
        Assert-True (Test-Path (Join-Path $seedRoot $fakes[0])) 'A seed whose shared lock is held is not evicted.'
        Assert-True (-not (Test-Path (Join-Path $seedRoot $fakes[1]))) 'The next least recently used seed is evicted instead.'
        Assert-True (Test-Path (Join-Path $seedRoot $sha)) 'The kept seed is not evicted.'
    }
    finally { $held.Dispose() }
    Assert-True (@(Get-MotifSeedList -SeedRoot $seedRoot).Count -ge 2) 'The cap leaves the seeds that must stay.'
}
finally {
    $env:MOTIF_BUILD_SEED_CAP = $savedCap
    $env:CI = $savedCi
    $env:LOCAL_NUGET_REPO = $savedNuget
    $env:MOTIF_BUILD_SEED_MIN_FREE_GB = $savedFree
    $env:MOTIF_BUILD_SEED = $savedOff
    Remove-Item -LiteralPath $base -Recurse -Force -ErrorAction SilentlyContinue
}
if (-not (Test-Path variable:script:partial)) { Write-Host 'MotifBuildSeed tests passed.' }
