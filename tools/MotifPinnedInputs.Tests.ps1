# Offline regression for the pinned test input cache (tools/MotifPinnedInputs.psm1).
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $repoRoot 'tools/MotifPinnedInputs.psm1') -Force

function Assert-True([bool] $Condition, [string] $Message) {
    if (-not $Condition) { throw "FAILED: $Message" }
}
function Assert-Throws([scriptblock] $Action, [string] $Pattern, [string] $Message) {
    try { & $Action }
    catch {
        Assert-True ($_.Exception.Message -match $Pattern) "$Message (got: $($_.Exception.Message))"
        return
    }
    throw "FAILED: $Message (nothing was thrown)"
}

$root = Join-Path ([IO.Path]::GetTempPath()) "motif-pinned-inputs-$([guid]::NewGuid().ToString('N'))"
$saved = @{}
foreach ($name in 'MOTIF_PINNED_INPUT_CACHE', 'MOTIF_TEST_CONFORMANCE', 'MOTIF_SYNTHETIC_SAMPLES', 'HTTPS_PROXY') {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name)
    [Environment]::SetEnvironmentVariable($name, $null)
}
try {
    $env:MOTIF_PINNED_INPUT_CACHE = Join-Path $root 'cache'
    $fills = Join-Path $root 'fills.log'
    $verify = { param($folder) if ((Get-Content -LiteralPath (Join-Path $folder 'a/data') -Raw) -ne 'pinned') { throw 'wrong checksum' } }
    $fill = {
        param($folder)
        Add-Content -LiteralPath $fills -Value 'fill'
        $null = New-Item -ItemType Directory -Path (Join-Path $folder 'a')
        Set-Content -LiteralPath (Join-Path $folder 'a/data') -Value 'pinned' -NoNewline
    }
    function Install([string] $Worktree, [scriptblock] $Fill = $fill, [string] $Key = 'pin') {
        Install-MotifPinnedInput -Set 'set' -Key $Key -Target (Join-Path $root "$Worktree/bin/set") -Verify $verify -Fill $Fill
    }
    function Count-Fills { @(Get-Content -LiteralPath $fills).Count }
    $entry = Join-Path $env:MOTIF_PINNED_INPUT_CACHE 'set/pin'

    # Miss, then hit.
    $first = Install 'one'
    Assert-True ((Count-Fills) -eq 1) 'a miss fills the cache once'
    $null = Install 'two'
    Assert-True ((Count-Fills) -eq 1) 'a hit does not fill again'
    $item = Get-Item -LiteralPath (Join-Path $root 'two/bin/set/a/data')
    Assert-True (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'the worktree holds a regular file'
    Set-Content -LiteralPath (Join-Path $first 'a/data') -Value 'edited' -NoNewline
    Assert-True ((Get-Content -LiteralPath (Join-Path $entry 'a/data') -Raw) -eq 'pinned') 'editing a worktree copy leaves the cache alone'
    Assert-Throws { Install 'one' } 'wrong checksum' 'a wrong checksum in a worktree is refused'

    # Wrong checksum in the cache.
    Set-Content -LiteralPath (Join-Path $entry 'a/data') -Value 'damaged' -NoNewline
    $null = Install 'three' 3> $null
    Assert-True ((Count-Fills) -eq 2) 'a damaged cache entry is discarded and filled again'
    $bad = { param($folder) $null = New-Item -ItemType Directory -Path (Join-Path $folder 'a'); Set-Content (Join-Path $folder 'a/data') 'other' }
    Assert-Throws { Install 'four' $bad 'bad' } 'wrong checksum' 'a fill that fails verification is refused'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $env:MOTIF_PINNED_INPUT_CACHE 'set/bad'))) 'a failed fill leaves no entry'

    # A fill that dies half way.
    $half = { param($folder) $null = New-Item -ItemType Directory -Path (Join-Path $folder 'a'); throw 'connection lost' }
    Assert-Throws { Install 'four' $half 'half' } 'connection lost' 'a failed fill reports its cause'
    Assert-True (@(Get-ChildItem -LiteralPath (Join-Path $env:MOTIF_PINNED_INPUT_CACHE 'set') -Directory).Count -eq 1) 'a failed fill leaves no partial folder'

    # Two processes at once: one fills, the other waits for it.
    $script = Join-Path $root 'race.ps1'
    Set-Content -LiteralPath $script -Value @'
param($Module, $Root, $Worktree)
Import-Module $Module
Install-MotifPinnedInput -Set 'set' -Key 'race' -Target (Join-Path $Root "$Worktree/bin/set") `
    -Verify { param($folder) if (-not (Test-Path (Join-Path $folder 'done'))) { throw 'half filled' } } `
    -Fill { param($folder) Add-Content (Join-Path $Root 'race.log') 'fill'; Start-Sleep -Seconds 3; Set-Content (Join-Path $folder 'done') 'x' }
'@
    $module = Join-Path $repoRoot 'tools/MotifPinnedInputs.psm1'
    $racers = @('five', 'six' | ForEach-Object {
        Start-Process pwsh -PassThru -NoNewWindow -ArgumentList '-NoProfile', '-File', "`"$script`"", "`"$module`"", "`"$root`"", $_ `
            -RedirectStandardOutput (Join-Path $root "$_.out")
    })
    $racers | Wait-Process -Timeout 120
    Assert-True (@($racers | Where-Object ExitCode -ne 0).Count -eq 0) 'both racing processes succeed'
    Assert-True (@(Get-Content -LiteralPath (Join-Path $root 'race.log')).Count -eq 1) 'two processes at once fill once'
    foreach ($worktree in 'five', 'six') {
        Assert-True (Test-Path -LiteralPath (Join-Path $root "$worktree/bin/set/done")) "$worktree got the whole set"
    }

    # The provisioning scripts run inside the module, where their blocks must still see their own variables.
    $inside = Join-Path $root 'inside.ps1'
    Set-Content -LiteralPath $inside -Value @'
param($Root)
$lock = $folder = $entry = $partial = $parent = $staged = 'mine'
$check = { if (@($lock, $folder, $entry, $partial, $parent, $staged) -ne 'mine') { throw 'a variable of the module hides one of the script' } }
Install-MotifPinnedInput -Set 'set' -Key 'scope' -Target (Join-Path $Root 'seven/bin/set') `
    -Verify { param($unused) & $check } -Fill { param($unused) & $check }
'@
    $null = & (Get-Module MotifPinnedInputs) { param($path, $at) & $path $at } $inside $root

    # No network: a fresh checkout and an empty cache report what is missing and leave nothing behind.
    $checkout = Join-Path $root 'checkout'
    foreach ($relative in 'evals/Get-ConformanceFixture.ps1', 'evals/conformance.lock.json', 'evals/Get-PinnedInputs.ps1',
            'evals/Get-SyntheticSamples.ps1', 'evals/synthetic-samples.lock.json', 'tools/SyntheticSamples.psm1', 'tools/MotifPinnedInputs.psm1') {
        $destination = Join-Path $checkout $relative
        $null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination)
        Copy-Item -LiteralPath (Join-Path $repoRoot $relative) -Destination $destination
    }
    $env:MOTIF_SYNTHETIC_SAMPLES = Join-Path $root 'absent-samples'
    $env:HTTPS_PROXY = 'http://127.0.0.1:9'
    $output = @(& pwsh -NoProfile -File (Join-Path $checkout 'evals/Get-PinnedInputs.ps1') 2>&1) -join "`n"
    Assert-True ($LASTEXITCODE -eq 1) 'a missing set exits 1'
    Assert-True ($output -match 'conformance fixture MISSING' -and $output -match 'synthetic samples MISSING') "both missing sets are named: $output"
    Assert-True (@(Get-ChildItem -LiteralPath (Join-Path $env:MOTIF_PINNED_INPUT_CACHE 'conformance') -Directory).Count -eq 0) 'no half-filled cache is left'

    # A run that reads a missing set stops; one that does not goes on.
    $env:MOTIF_TEST_CONFORMANCE = Join-Path $root 'absent-conformance'
    Assert-Throws { Assert-MotifPinnedInputs -RepoRoot $repoRoot -Project 'SIL.Motif.Tests.Commands' 3> $null } 'Get-PinnedInputs\.ps1' `
        'a run that reads a missing set stops and names the fix'
    Assert-MotifPinnedInputs -RepoRoot $repoRoot -Project 'SIL.Motif.Tests.Contract' 3> $null

    # Which sets a selection reads.
    function Needs([hashtable] $Selection) { @(Get-MotifPinnedInputNeeds -RepoRoot $repoRoot @Selection | Sort-Object) -join ',' }
    $both = 'conformance fixture,synthetic samples'
    Assert-True ((Needs @{}) -eq $both) 'a full run reads both sets'
    Assert-True ((Needs @{ Project = 'SIL.Motif.Tests.LibLcm' }) -eq 'synthetic samples') 'LibLcm reads the samples'
    Assert-True ((Needs @{ Project = 'SIL.Motif.Tests.Commands' }) -eq 'conformance fixture') 'Commands reads the fixture'
    Assert-True ((Needs @{ Filter = 'FullyQualifiedName~SyntheticBantuSampleTests' }) -eq 'synthetic samples') 'a class filter'
    Assert-True ((Needs @{ Filter = 'FullyQualifiedName~ConformanceProjectFixtureTests|Name=SyntheticSampleWordsParseThroughMotifAssess' }) -eq $both) 'a filter of two names'
    Assert-True ((Needs @{ Filter = 'FullyQualifiedName~NoSuchThing' }) -eq '') 'an unrelated filter reads neither'
    Assert-True ((Needs @{ Filter = 'Category=Anything' }) -eq $both) 'a filter that cannot be read counts as selecting'
    Assert-True ((Needs @{ SelectedOnly = $true; ClassSelection = @('SIL.Motif.Tests.Commands.ConformanceGrammarAssessTests+*') }) -eq 'conformance fixture') 'a changed selection'
    Assert-True ((Needs @{ SelectedOnly = $true; ClassSelection = @() }) -eq '') 'an empty changed selection reads neither'
}
finally {
    foreach ($entry in $saved.GetEnumerator()) { [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value) }
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
Write-Host 'Pinned test input regression OK.'
