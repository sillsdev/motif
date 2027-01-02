Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# The selection rules, the local cap and the full-run refusal, on a throwaway repository.
Import-Module (Join-Path $PSScriptRoot 'MotifChangedTests.psm1') -Force

$root = Join-Path ([IO.Path]::GetTempPath()) "motif-changed-tests-$([guid]::NewGuid().ToString('N'))"
$outside = "$root-data"
New-Item -ItemType Directory -Path $root, $outside | Out-Null
try {
    function Invoke-Git { & git -C $root @args | Out-Null; if ($LASTEXITCODE -ne 0) { throw "git $args failed" } }
    function Write-RepoFile([string] $relative, [string] $text) {
        $path = Join-Path $root $relative
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $path) | Out-Null
        Set-Content -LiteralPath $path -Value $text
    }
    function Assert-True($condition, [string] $message) { if (-not $condition) { throw "FAILED: $message" } }
    function Write-TestClass([string] $name) { Write-RepoFile "tests/SIL.Motif.Tests.A/$name.cs" "namespace T;`npublic sealed class $name { [Fact] public void A() {} }" }
    Invoke-Git init -q -b main
    Invoke-Git config user.email t@example.org
    Invoke-Git config user.name t
    Write-RepoFile 'src/SIL.Motif.A/Two.cs' 'class Two {}'
    Write-RepoFile 'docs/notes.md' 'notes'
    Write-TestClass 'SmokeTests'
    Write-TestClass 'TwoTests'
    Write-TestClass 'UntouchedTests'
    Invoke-Git add -A
    Invoke-Git commit -q -m base
    $commit = (& git -C $root rev-parse HEAD).Trim()
    $smoke = Join-Path $outside 'smoke.txt'
    Set-Content -LiteralPath $smoke -Value @('# smoke', 'T.SmokeTests')
    $weights = Join-Path $outside 'weights.json'
    Set-Content -LiteralPath $weights -Value '{ "T.TwoTests": 20, "T.SmokeTests": 1 }'
    function Select-Now([string] $base = $commit) { Select-MotifTests -RepoRoot $root -Base $base -SmokePath $smoke -WeightsPath $weights }
    function Assert-Classes($selection, [string[]] $expected, [string] $message) {
        $actual = @($selection.Classes.Keys | Sort-Object) -join ','
        Assert-True ($actual -eq (($expected | Sort-Object) -join ',')) "${message}: got $actual expected $($expected -join ',')"
    }

    Add-Content -LiteralPath (Join-Path $root 'docs/notes.md') -Value 'edit'
    Assert-Classes (Select-Now) @('T.SmokeTests') 'a change no name matches runs the smoke set'
    Invoke-Git checkout -q -- .

    # Uncommitted and untracked work counts: an untracked partial of Two, and a new test file with a helper class.
    Write-RepoFile 'src/SIL.Motif.A/Two.Partial.cs' 'partial class Two {}'
    Write-RepoFile 'tests/SIL.Motif.Tests.A/NewTests.cs' "namespace T;`npublic sealed class NewTests { [Fact] public void A() {} }`nsealed class FakeOne {}"
    $local = Select-Now
    Assert-Classes $local @('T.NewTests', 'T.SmokeTests', 'T.TwoTests') 'uncommitted changes'
    Assert-True ($local.Classes['T.NewTests'].Seconds -eq 10) 'an untimed class counts the default'
    Invoke-Git add -A
    Invoke-Git commit -q -m change
    $selection = Select-Now
    Assert-Classes $selection @('T.NewTests', 'T.SmokeTests', 'T.TwoTests') 'committed changes'
    Assert-True (-not $selection.Tooling -and $selection.SelectionEntries -contains 'T.NewTests+*' -and $selection.Projects['SIL.Motif.Tests.A'].Shards -eq 1) 'nested classes run, one process per project'
    $missed = Get-MotifMissedClasses -Selection $selection -FailedTest @('T.TwoTests.A', 'T.NewTests+Nested.A', 'T.UntouchedTests.A', 'T.UntouchedTests.B')
    Assert-True (($missed -join ',') -eq 'T.UntouchedTests') "only the unselected class is a miss: $($missed -join ',')"

    # A partial part with no test of its own selects the class whose sibling part has one.
    Write-RepoFile 'tests/SIL.Motif.Tests.A/UntouchedTests.Data.cs' "namespace T;`npublic sealed partial class UntouchedTests { static int Row; }"
    Assert-True ((Select-Now HEAD).Classes.Contains('T.UntouchedTests')) 'a changed partial part selects its class'
    Remove-Item (Join-Path $root 'tests/SIL.Motif.Tests.A/UntouchedTests.Data.cs')

    # Core-stem sibling matching strips one role suffix (8+ chars left) to select *<Core>*Tests.
    Write-TestClass 'CorrectnessOnlyBeforeEvidenceTests'
    Write-RepoFile 'src/SIL.Motif.Host/Store/BeforeEvidenceStore.cs' 'class BeforeEvidenceStore {}'
    Assert-True ((Select-Now HEAD).Classes.Contains('T.CorrectnessOnlyBeforeEvidenceTests')) 'core-stem sibling test is selected'
    Remove-Item (Join-Path $root 'tests/SIL.Motif.Tests.A/CorrectnessOnlyBeforeEvidenceTests.cs'), (Join-Path $root 'src/SIL.Motif.Host/Store/BeforeEvidenceStore.cs')

    # Edits under src/SIL.Motif.Contract/ select SIL.Motif.Tests.Contract.
    Write-RepoFile 'tests/SIL.Motif.Tests.Contract/WireCheckTests.cs' "namespace TC;`npublic sealed class WireCheckTests { [Fact] public void A() {} }"
    Write-RepoFile 'src/SIL.Motif.Contract/SampleDto.cs' 'record SampleDto();'
    Assert-True ((Select-Now HEAD).Classes.Contains('TC.WireCheckTests')) 'contract edit selects SIL.Motif.Tests.Contract'
    Remove-Item (Join-Path $root 'tests/SIL.Motif.Tests.Contract/WireCheckTests.cs'), (Join-Path $root 'src/SIL.Motif.Contract/SampleDto.cs')

    # High-blast-radius paths escalate PR CI to the full suite; ordinary code edits stay on the guard set.
    foreach ($hot in @(
        'Directory.Build.props',
        'Directory.Build.Analyzers.props',
        'tests/Directory.Build.props',
        'SilVersions.props',
        'pangloss-release.json',
        'tests/SIL.Motif.Tests.Support/TestFixtures/Seed.cs',
        'tests/Shared/NoCrashDialogs.cs',
        'src/SIL.Motif.Host/Store/MotifSchema.cs',
        'src/SIL.Motif.Host/Store/StoreCarry.cs',
        'src/SIL.Motif.Commands/StoreMigrations.cs',
        'src/SIL.Motif.Commands/SchemaVersion.cs')) {
        Assert-True ([bool](Get-MotifFullSuiteReason -Paths @($hot))) "escalates to full suite: $hot"
    }
    Assert-True (-not (Get-MotifFullSuiteReason -Paths @('src/SIL.Motif.Cli/Program.cs', 'src/SIL.Motif.Contract/Foo.cs', 'docs/notes.md'))) 'ordinary edits stay on guard set'

    # The local cap: the changed class always runs, then what fits, and the rest is named.
    Assert-True ((Limit-MotifSelection -Selection $selection -CI $true -CapSeconds 1) -eq $selection) 'CI is never capped'
    Assert-True (-not (Limit-MotifSelection -Selection $selection -CI $false -CapSeconds 1000).Capped) 'under the cap nothing is cut'
    $cut = Limit-MotifSelection -Selection $selection -CI $false -CapSeconds 12
    Assert-Classes $cut @('T.NewTests', 'T.SmokeTests') 'changed first, then what fits'
    Assert-True ($cut.Capped.LeftOutSeconds -eq 20 -and ($cut.Capped.LeftOut -join ',') -eq 'T.TwoTests' -and -not $cut.Projects.ContainsKey('none')) 'what is left out is counted and named'
    $tiny = Limit-MotifSelection -Selection $selection -CI $false -CapSeconds 2
    Assert-True ($tiny.Classes.Contains('T.NewTests') -and $tiny.Capped.ChangedSeconds -eq 10) 'a changed class runs above the cap'
    $shown = (Write-MotifSelection -Selection $tiny 6>&1 | Out-String)
    Assert-True ($shown -match 'NOT A FULL CHECK' -and $shown -match 'changed test classes alone') "the output says it plainly: $shown"

    # More changed classes than one git command line takes.
    1..250 | ForEach-Object { Write-TestClass "Bulk${_}Tests" }
    Assert-True (@((Select-Now HEAD).Classes.Keys -like 'T.Bulk*').Count -eq 250) 'every class of a very large diff is selected'
    Remove-Item (Join-Path $root 'tests/SIL.Motif.Tests.A/Bulk*')

    Write-RepoFile 'tools/Some.ps1' 'x'
    Assert-True ((Select-Now).Tooling) 'a changed tool runs the tooling regressions'
    Remove-Item (Join-Path $root 'tools/Some.ps1')
    Set-Content -LiteralPath $smoke -Value 'T.GoneTests'
    $gone = try { Select-Now; '' } catch { $_.Exception.Message }
    Assert-True ($gone -match 'T\.GoneTests') "a smoke class that no longer exists fails the run: $gone"

    $projectSeconds = Join-Path $outside 'project-seconds.json'
    Set-Content -LiteralPath $projectSeconds -Value '{ "P.Small": 300, "P.Other": 800, "P.Big": 2000 }'
    function Get-Refusal([hashtable] $run) {
        $arguments = @{ CI = $false; ProjectSecondsPath = $projectSeconds } + @{}
        foreach ($key in $run.Keys) { $arguments[$key] = $run[$key] }
        Get-MotifFullRunRefusal @arguments
    }
    $refusal = Get-Refusal @{ All = $true }
    Assert-True ($refusal -match 'draft PR' -and $refusal -match 'CI' -and $refusal -match 'merge queue' -and $refusal -notmatch 'every PR push' -and $refusal -match '-AllHere "<reason>"') "-All is refused and says what to do: $refusal"
    Assert-True ((Get-Refusal @{ All = $true; Project = 'P.Big' }) -match '2000 recorded') 'a whole project over the cap is refused'
    Assert-True ((Get-Refusal @{ All = $true; Project = 'P.Small', 'P.Other' }) -match '1100 recorded') 'listed projects add up'
    Assert-True ([bool] (Get-Refusal @{ All = $true; AllHere = '  ' })) 'a blank reason is no reason'
    foreach ($refused in @(@{ Project = 'P.Big' }, @{ Project = 'p.big' }, @{ RunShard = '0/1' })) {
        Assert-True ((Get-Refusal $refused) -match '-AllHere "<reason>"') "refused: $($refused.Keys) $($refused.Values)"
    }
    Assert-True (((Confirm-MotifFullRun -All -CI $true 6>&1) | Out-String) -match 'CI is set') 'CI lifting the limit says so'
    foreach ($allowed in @(
        @{ All = $true; CI = $true }, @{ All = $true; Project = 'P.Big'; CI = $true },
        @{ All = $true; AllHere = 'CI is down' },
        @{ All = $true; Project = 'P.Small' }, @{ All = $true; Quarantined = $true }, @{ All = $true; PlanShards = 4 },
        @{ Project = 'P.Small' },
        @{ RunShard = '0/2'; Project = 'P.Small' }, @{ RunShard = '0/2'; CI = $true },
        @{ Project = 'P.Big'; AllHere = 'why' }, @{})) {
        Assert-True (-not (Get-Refusal $allowed)) "allowed: $(($allowed.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" }) -join ' ')"
    }
    # Recorded: TwoTests 20 and 5, SmokeTests 1; NewTests and UntouchedTests are untimed, so 10 each.
    Write-RepoFile 'tests/test-shard-weights.json' '{ "T.TwoTests": 20, "T.TwoTests+Nested": 5, "T.SmokeTests": 1 }'
    Set-Content -LiteralPath $projectSeconds -Value '{ "SIL.Motif.Tests.A": 2000, "P.Small": 300 }'
    function Get-Filtered([string] $filter, [hashtable] $more = @{}) {
        $run = @{ Project = 'sil.motif.tests.a'; Filter = $filter; RepoRoot = $root; CapSeconds = 15 }
        foreach ($key in $more.Keys) { $run[$key] = $more[$key] }
        (Get-Refusal $run 6>&1 | Out-String).Trim()
    }
    foreach ($over in @('FullyQualifiedName~TwoTests', 'twotests', 'FullyQualifiedName=T.TwoTests.A', 'Name=A',
            'FullyQualifiedName!~Smoke', '(Smoke|Two)&Name!=B', 'Smoke|Two&Name=A')) {
        $said = Get-Filtered $over
        Assert-True ($said -match 'does not run' -and $said -match '-AllHere "<reason>"') "refused: $over, got: $said"
    }
    Assert-True ((Get-Filtered 'TwoTests') -match '(?s)about 25 recorded.*25 s  T\.TwoTests') 'the total and the largest classes are printed'
    foreach ($under in @('FullyQualifiedName~SmokeTests', 'Untouched', 'Smoke&Two', 'NoSuchTest')) {
        Assert-True (-not (Get-Filtered $under)) "runs: $under, got: $(Get-Filtered $under)"
    }
    foreach ($unread in @('Category=Slow', 'TwoTests\(1\)', '(TwoTests')) {
        Assert-True ((Get-Filtered $unread) -match 'cannot be worked out' -and (Get-Filtered $unread) -notmatch 'does not run') "says so and runs: $unread"
    }
    Assert-True (-not (Get-Filtered 'TwoTests' @{ CI = $true })) 'CI is not limited'
    Assert-True (-not (Get-Filtered 'TwoTests' @{ AllHere = 'why' })) '-AllHere lifts the limit'
    Assert-True (-not (Get-Filtered 'TwoTests' @{ Project = 'P.Small'; CapSeconds = 500 })) 'a project under the limit is not counted'

    # A repo under bin/ (Windows TEMP is bin\t) must still scan; only bin/obj inside the project are skipped.
    $underBin = Join-Path $outside 'bin/t/repo'
    $binTestDir = Join-Path $underBin 'tests/SIL.Motif.Tests.A'
    New-Item -ItemType Directory -Force -Path (Join-Path $binTestDir 'bin'), (Join-Path $binTestDir 'obj'), (Join-Path $binTestDir 'sub/bin'), (Join-Path $binTestDir 'sub/obj') | Out-Null
    Set-Content -LiteralPath (Join-Path $binTestDir 'TwoTests.cs') -Value "namespace T;`npublic sealed class TwoTests { [Fact] public void A() {} }"
    Set-Content -LiteralPath (Join-Path $binTestDir 'bin/GenBinTests.cs') -Value "namespace T;`npublic sealed class GenBinTests { [Fact] public void A() {} }"
    Set-Content -LiteralPath (Join-Path $binTestDir 'obj/GenObjTests.cs') -Value "namespace T;`npublic sealed class GenObjTests { [Fact] public void A() {} }"
    Set-Content -LiteralPath (Join-Path $binTestDir 'sub/bin/SubBinTests.cs') -Value "namespace T;`npublic sealed class SubBinTests { [Fact] public void A() {} }"
    Set-Content -LiteralPath (Join-Path $binTestDir 'sub/obj/SubObjTests.cs') -Value "namespace T;`npublic sealed class SubObjTests { [Fact] public void A() {} }"
    Set-Content -LiteralPath (Join-Path $underBin 'tests/test-shard-weights.json') -Value '{ "T.TwoTests": 20, "T.GenBinTests": 20, "T.GenObjTests": 20, "T.SubBinTests": 20, "T.SubObjTests": 20 }'
    Assert-True ((Get-Filtered 'TwoTests' @{ RepoRoot = $underBin }) -match 'does not run') 'repo under bin/t still refuses over-cap filter'
    Assert-True (-not (Get-Filtered 'GenBinTests' @{ RepoRoot = $underBin })) 'project bin/ subdirectory is still skipped'
    Assert-True (-not (Get-Filtered 'GenObjTests' @{ RepoRoot = $underBin })) 'project obj/ subdirectory is still skipped'
    Assert-True (-not (Get-Filtered 'SubBinTests' @{ RepoRoot = $underBin })) 'nested sub/bin/ subdirectory is still skipped'
    Assert-True (-not (Get-Filtered 'SubObjTests' @{ RepoRoot = $underBin })) 'nested sub/obj/ subdirectory is still skipped'

    # Read rather than run, so this check never starts a second test.ps1 inside a gate.
    $script = Get-Content -LiteralPath (Join-Path (Split-Path -Parent $PSScriptRoot) 'test.ps1') -Raw
    $asks = $script.IndexOf('Confirm-MotifFullRun -All')
    Assert-True ($asks -gt 0 -and $asks -lt $script.IndexOf('Enter-MotifWorktreeLock -RepoRoot')) 'test.ps1 asks before it locks'

    Write-Host 'Changed-files selection checks passed.'
}
finally {
    Remove-Item -LiteralPath $root, $outside -Recurse -Force -ErrorAction SilentlyContinue
}
