Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# The selection rules, on a throwaway repository and a hand-written coverage map.
Import-Module (Join-Path $PSScriptRoot 'MotifChangedTests.psm1') -Force

$root = Join-Path ([IO.Path]::GetTempPath()) "motif-changed-tests-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $root | Out-Null
try {
    function Invoke-Git { & git -C $root @args | Out-Null; if ($LASTEXITCODE -ne 0) { throw "git $args failed" } }
    function Write-RepoFile([string] $relative, [string] $text) {
        $path = Join-Path $root $relative
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $path) | Out-Null
        Set-Content -LiteralPath $path -Value $text
    }
    Invoke-Git init -q -b main
    Invoke-Git config user.email t@example.org
    Invoke-Git config user.name t
    Write-RepoFile 'src/SIL.Motif.A/One.cs' 'class One {}'
    Write-RepoFile 'src/SIL.Motif.A/Two.cs' 'class Two {}'
    Write-RepoFile 'src/SIL.Motif.B/Three.cs' 'class Three {}'
    Write-RepoFile 'tests/SIL.Motif.Tests.A/OneTests.cs' "namespace T;`nclass OneTests {}"
    Write-RepoFile 'tests/SIL.Motif.Tests.Support/Helper.cs' 'class Helper {}'
    Write-RepoFile 'docs/notes.md' 'notes'
    Write-RepoFile 'samples/data.json' '{}'
    Write-RepoFile 'tests/SIL.Motif.Tests.A/ReadsData.cs' 'class ReadsData { string p = "samples/data.json"; }'
    Invoke-Git add -A
    Invoke-Git commit -q -m base
    $commit = (& git -C $root rev-parse HEAD).Trim()

    $files = @('src/SIL.Motif.A/One.cs', 'src/SIL.Motif.A/Two.cs', 'src/SIL.Motif.B/Three.cs', 'tests/SIL.Motif.Tests.A/OneTests.cs', 'tests/SIL.Motif.Tests.A/ReadsData.cs', 'src/SIL.Motif.D/Data.cs')
    $map = [ordered]@{
        version = 1; commit = $commit; files = $files
        classes = [ordered]@{
            'T.OneTests' = [ordered]@{ p = 'SIL.Motif.Tests.A'; s = 1.5; t = 2; k = 0; x = 0; f = @(0, 3) }
            'T.TwoTests' = [ordered]@{ p = 'SIL.Motif.Tests.A'; s = 2.0; t = 2; k = 0; x = 0; f = @(1, 2) }
            'T.ReadsData' = [ordered]@{ p = 'SIL.Motif.Tests.A'; s = 1.0; t = 1; k = 0; x = 0; f = @(4, 5) }
            'T.Smoke' = [ordered]@{ p = 'SIL.Motif.Tests.A'; s = 0.1; t = 1; k = 0; x = 0; f = @(2) }
        }
    }
    $outside = Join-Path ([IO.Path]::GetTempPath()) "motif-changed-tests-data-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $outside | Out-Null
$mapPath = Join-Path $outside 'map.json'
    $map | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $mapPath
    $smoke = Join-Path $outside 'smoke.txt'
    Set-Content -LiteralPath $smoke -Value @('# smoke', 'T.Smoke')

    function Select-Now([hashtable] $extra = @{}) {
        Select-MotifChangedTests -RepoRoot $root -MapPath $mapPath -Base $commit -SmokePath $smoke @extra
    }
    function Assert-True($condition, [string] $message) { if (-not $condition) { throw "FAILED: $message" } }
    function Assert-Classes($selection, [string[]] $expected, [string] $message) {
        $actual = @($selection.Classes.Keys | Sort-Object)
        Assert-True (-not $selection.Full) "${message}: unexpected full run: $($selection.FullReasons -join '; ')"
        Assert-True (($actual -join ',') -eq (($expected | Sort-Object) -join ',')) "${message}: got $($actual -join ',') expected $($expected -join ',')"
    }

    # A changed source file selects the classes that cover it, plus the smoke set.
    Add-Content -LiteralPath (Join-Path $root 'src/SIL.Motif.A/One.cs') -Value '// edit'
    Assert-Classes (Select-Now) @('T.OneTests', 'T.Smoke') 'one source file'
    Invoke-Git checkout -q -- .

    # A file two classes cover selects both.
    Add-Content -LiteralPath (Join-Path $root 'src/SIL.Motif.A/Two.cs') -Value '// edit'
    Assert-Classes (Select-Now) @('T.TwoTests', 'T.Smoke') 'shared file'
    Invoke-Git checkout -q -- .

    # A new test file selects the classes it declares, even though the map has never seen them.
    Write-RepoFile 'tests/SIL.Motif.Tests.A/NewTests.cs' "namespace T;`npublic sealed class NewTests { }"
    $new = Select-Now
    Assert-True (-not $new.Full) "new test file: $($new.FullReasons -join '; ')"
    Assert-True (@($new.DeclaredEntries.Entry) -contains 'T.NewTests') 'a new test class is declared'
    $plan = Get-MotifChangedPlan -Selection $new
    Assert-True ($plan.SelectionEntries -contains 'T.NewTests+*') 'the plan keeps the nested-class prefix'
    Assert-True ($plan.Projects.ContainsKey('SIL.Motif.Tests.A')) 'the new class puts its project in the plan'
    Remove-Item (Join-Path $root 'tests/SIL.Motif.Tests.A/NewTests.cs')

    # Old tests reach a new source file only through a changed file, which selects them, so it adds no class itself.
    Write-RepoFile 'src/SIL.Motif.A/Fresh.cs' 'class Fresh {}'
    Assert-Classes (Select-Now) @('T.Smoke') 'new file in a covered project'
    Remove-Item (Join-Path $root 'src/SIL.Motif.A/Fresh.cs')

    # A new source file in a project nothing covers, and shared test code that is not in the map, run everything.
    Write-RepoFile 'src/SIL.Motif.C/Lost.cs' 'class Lost {}'
    Assert-True (Select-Now).Full 'a file in an uncovered project must fall back'
    Remove-Item -Recurse (Join-Path $root 'src/SIL.Motif.C')
    Write-RepoFile 'tests/SIL.Motif.Tests.Support/NewHelper.cs' 'class NewHelper {}'
    Assert-True (Select-Now).Full 'a new shared test helper must fall back'
    Remove-Item (Join-Path $root 'tests/SIL.Motif.Tests.Support/NewHelper.cs')

    # Build files, project files and tooling scripts run everything, and say why.
    foreach ($path in @('Directory.Build.props', 'src/SIL.Motif.A/SIL.Motif.A.csproj', 'build.ps1', 'tools/Some.ps1')) {
        Write-RepoFile $path 'x'
        $full = Select-Now
        Assert-True ($full.Full -and ($full.FullReasons -join ' ') -match [regex]::Escape($path)) "$path must fall back with its name in the reason"
        Remove-Item (Join-Path $root $path)
    }

    # Store schema and upgrade code are .cs files but run everything.
    foreach ($path in @('src/SIL.Motif.Host/Store/MotifSchema.cs', 'src/SIL.Motif.Host/Store/StoreUpgradeSteps.cs', 'src/SIL.Motif.RecordStore/RecordSqlite.cs')) {
        Write-RepoFile $path 'class X {}'
        $full = Select-Now
        Assert-True ($full.Full -and ($full.FullReasons -join ' ') -match [regex]::Escape($path)) "$path must fall back"
        Remove-Item (Join-Path $root $path)
    }

    # Non-code inputs: a named file selects its readers, documentation is ignored, a stranger runs everything.
    Add-Content -LiteralPath (Join-Path $root 'samples/data.json') -Value ' '
    Assert-Classes (Select-Now) @('T.ReadsData', 'T.Smoke') 'a data file a test names'
    Invoke-Git checkout -q -- .
    Add-Content -LiteralPath (Join-Path $root 'docs/notes.md') -Value 'more'
    Assert-Classes (Select-Now) @('T.Smoke') 'documentation'
    Invoke-Git checkout -q -- .
    Write-RepoFile 'samples/other.json' '{}'
    Assert-Classes (Select-Now) @('T.ReadsData', 'T.Smoke') 'a new file in a directory a test names'
    Remove-Item (Join-Path $root 'samples/other.json')
    Write-RepoFile 'strangers/other.json' '{}'
    Assert-True (Select-Now).Full 'an unnamed data file must fall back'
    Remove-Item -Recurse (Join-Path $root 'strangers')
    # A data file named only by code no mapped class executes cannot be shown inert, so it runs everything.
    Write-RepoFile 'extras/unmapped.json' '{}'
    Write-RepoFile 'src/SIL.Motif.A/Reader.cs' 'class Reader { string p = "unmapped.json"; }'
    Invoke-Git add -A
    Invoke-Git commit -q -m reader
    $readerBase = (& git -C $root rev-parse HEAD).Trim()
    Add-Content -LiteralPath (Join-Path $root 'extras/unmapped.json') -Value ' '
    $unmapped = Select-MotifChangedTests -RepoRoot $root -MapPath $mapPath -Base $readerBase -SmokePath $smoke -IgnoreMapAge
    Assert-True ($unmapped.Full -and ($unmapped.FullReasons -join ' ') -match 'unmapped\.json') 'a data file read only by unmapped code must fall back'
    Invoke-Git reset -q --hard $commit

    # A missing, foreign or old map runs everything.
    Assert-True (Select-MotifChangedTests -RepoRoot $root -MapPath (Join-Path $outside 'none.json') -Base $commit).Full 'no map'
    Assert-True ((Select-MotifChangedTests -RepoRoot $root -MapPath (Join-Path $outside 'none.json') -Base $commit).MapProblem -match 'no coverage map') 'no map is a map problem test.ps1 stops on'
    Assert-True (-not (Select-Now).MapProblem) 'a usable map has no problem'
    Add-Content -LiteralPath (Join-Path $root 'src/SIL.Motif.A/One.cs') -Value '// edit'
    Assert-True (Select-Now @{ MaxMapAge = -1 }).Full 'a map older than the limit'
    Assert-True ((Select-Now @{ MaxMapAge = -1 }).MapProblem -match 'commits old') 'a map older than the limit is a map problem'
    Invoke-Git checkout -q -- .
    $stale = $map | ConvertTo-Json -Depth 5 | ConvertFrom-Json -AsHashtable
    $stale.commit = '0' * 40
    $stalePath = Join-Path $outside 'stale.json'
    $stale | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $stalePath
    Assert-True (Select-MotifChangedTests -RepoRoot $root -MapPath $stalePath -Base $commit).Full 'a map from another history'

    # A class whose measured run failed or was all skipped has partial coverage: any code change selects it.
    $partial = $map | ConvertTo-Json -Depth 5 | ConvertFrom-Json -AsHashtable
    $partial.classes['T.Failed'] = @{ p = 'SIL.Motif.Tests.A'; s = 5.0; t = 1; k = 0; x = 0; u = 1; f = @(4) }
    $partial.classes['T.Skipped'] = @{ p = 'SIL.Motif.Tests.A'; s = 0.0; t = 2; k = 2; x = 0; f = @(4) }
    $partialPath = Join-Path $outside 'partial.json'
    $partial | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $partialPath
    Add-Content -LiteralPath (Join-Path $root 'src/SIL.Motif.A/One.cs') -Value '// edit'
    Assert-Classes (Select-MotifChangedTests -RepoRoot $root -MapPath $partialPath -Base $commit -SmokePath $smoke) @('T.OneTests', 'T.Smoke', 'T.Failed', 'T.Skipped') 'partial classes on a code change'
    Invoke-Git checkout -q -- .
    Add-Content -LiteralPath (Join-Path $root 'docs/notes.md') -Value 'more'
    Assert-Classes (Select-MotifChangedTests -RepoRoot $root -MapPath $partialPath -Base $commit -SmokePath $smoke) @('T.Smoke') 'partial classes on a docs change'
    Invoke-Git checkout -q -- .

    # A file that changed after the map was built has unreliable coverage and widens to its project.
    Add-Content -LiteralPath (Join-Path $root 'src/SIL.Motif.A/One.cs') -Value '// landed after the map'
    Invoke-Git commit -q -am landed
    $baseNow = (& git -C $root rev-parse HEAD).Trim()
    Add-Content -LiteralPath (Join-Path $root 'src/SIL.Motif.A/One.cs') -Value '// my edit'
    $drift = Select-MotifChangedTests -RepoRoot $root -MapPath $mapPath -Base $baseNow -SmokePath $smoke
    Assert-Classes $drift @('T.OneTests', 'T.TwoTests', 'T.Smoke') 'a drifted file'
    Invoke-Git checkout -q -- .

    # The ways an unchanged test can reach a new file or a content file, on their own base and map.
    $before = (& git -C $root rev-parse HEAD).Trim()
    Write-RepoFile 'src/SIL.Motif.A/Marker.cs' 'public class Marker {}'
    Write-RepoFile 'src/SIL.Motif.H/Help.cs' 'class Help { object R() => typeof(Help).Assembly.GetManifestResourceNames(); string Folder = "commands"; }'
    Write-RepoFile 'src/SIL.Motif.H/Keys.cs' 'class Keys { object R() => typeof(Keys).Assembly.GetManifestResourceStream("help/shortcuts.json"); }'
    Write-RepoFile 'src/SIL.Motif.H/Other.cs' 'class Other {}'
    Write-RepoFile 'src/SIL.Motif.H/Content/en/commands/x.md' 'x'
    Write-RepoFile 'src/SIL.Motif.H/Content/en/commands/y.md' 'y'
    Write-RepoFile 'src/SIL.Motif.H/Content/shortcuts.json' '{}'
    Write-RepoFile 'src/SIL.Motif.N/Lonely.cs' 'class Lonely {}'
    Write-RepoFile 'src/SIL.Motif.N/Content/n.txt' 'n'
    Write-RepoFile 'tests/SIL.Motif.Tests.A/PageTests.cs' "namespace T;`npublic class PageTests { [Fact] public void A() => Read(`"commands/x.md`"); }"
    Write-RepoFile 'tests/SIL.Motif.Tests.A/LoaderTests.cs' "namespace T;`npublic class LoaderTests { [Fact] public void A() => new Help(); }"
    Invoke-Git add -A
    Invoke-Git commit -q -m fixtures
    $contentBase = (& git -C $root rev-parse HEAD).Trim()
    $wider = $map | ConvertTo-Json -Depth 5 | ConvertFrom-Json -AsHashtable
    $wider.commit = $contentBase
    $wider.files = @($wider.files) + @('src/SIL.Motif.A/Marker.cs', 'src/SIL.Motif.H/Help.cs', 'src/SIL.Motif.H/Keys.cs', 'src/SIL.Motif.H/Other.cs', 'src/SIL.Motif.N/Lonely.cs')
    $at = @{}; for ($i = 0; $i -lt $wider.files.Count; $i++) { $at[$wider.files[$i]] = $i }
    foreach ($pair in @(
            @('T.MarkerUser', 'src/SIL.Motif.A/Marker.cs'), @('T.HelpUser', 'src/SIL.Motif.H/Help.cs'), @('T.KeysUser', 'src/SIL.Motif.H/Keys.cs'),
            @('T.OtherUser', 'src/SIL.Motif.H/Other.cs'), @('T.LonelyUser', 'src/SIL.Motif.N/Lonely.cs'), @('T.PageTests', 'src/SIL.Motif.B/Three.cs'),
            @('T.LoaderTests', 'src/SIL.Motif.B/Three.cs'), @('T.ScanUser', 'src/SIL.Motif.B/Three.cs'), @('T.ReflectTests', 'src/SIL.Motif.B/Three.cs'),
            @('T.SourceTests', 'src/SIL.Motif.B/Three.cs'))) {
        $wider.classes[$pair[0]] = @{ p = 'SIL.Motif.Tests.A'; s = 1.0; t = 1; k = 0; x = 0; f = @($at[$pair[1]]) }
    }
    $widerPath = Join-Path $outside 'wider.json'
    function Save-Wider { $wider | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $widerPath }
    Save-Wider
    function Select-Content { Select-MotifChangedTests -RepoRoot $root -MapPath $widerPath -Base $contentBase -SmokePath $smoke }
    function Assert-New([string] $text, [string[]] $expected, [string] $message, [string] $path = 'src/SIL.Motif.A/Fresh.cs') {
        Write-RepoFile $path $text
        Assert-Classes (Select-Content) $expected $message
        Remove-Item (Join-Path $root $path)
    }
    $wholeA = @('T.OneTests', 'T.TwoTests', 'T.MarkerUser', 'T.Smoke')

    Assert-New 'class Fresh {}' @('T.Smoke') 'a plain new file'
    Assert-New 'partial class Fresh {}' @('T.Smoke') 'a new partial type of its own'
    Assert-New 'public partial class Marker { }' $wholeA 'a new part of an existing type'
    Assert-New 'global using System;' $wholeA 'a global using'
    Assert-New '[assembly: System.CLSCompliant(true)]' $wholeA 'an assembly attribute'
    Assert-New 'class Fresh { [System.Runtime.CompilerServices.ModuleInitializer] internal static void Go() {} }' $wholeA 'a module initializer'

    # A registration by assembly scan anywhere in the product picks up new types with no changed line.
    Write-RepoFile 'src/SIL.Motif.B/Register.cs' 'class Register { void Go(object b) => b.WithToolsFromAssembly(); }'
    Invoke-Git add -A
    Invoke-Git commit -q -m register
    $contentBase = (& git -C $root rev-parse HEAD).Trim(); $wider.commit = $contentBase; Save-Wider
    Assert-New 'class Fresh {}' $wholeA 'a new file beside a dependency-injection scan'
    Invoke-Git rm -q src/SIL.Motif.B/Register.cs

    # A reflection scan reaches a new type only through the file that scans: its classes run, not the whole project.
    Write-RepoFile 'src/SIL.Motif.B/Three.cs' "class Three {`n  object T() => typeof(Marker)`n    .Assembly`n    .GetTypes();`n}"
    Invoke-Git add -A
    Invoke-Git commit -q -m scan
    $contentBase = (& git -C $root rev-parse HEAD).Trim(); $wider.commit = $contentBase; Save-Wider
    $threeUsers = @($wider.classes.Keys | Where-Object { $wider.classes[$_].f -contains $at['src/SIL.Motif.B/Three.cs'] })
    Assert-New 'class Fresh {}' (@($threeUsers) + 'T.Smoke' | Select-Object -Unique) 'a new file in a scanned project'
    Assert-New 'class Fresh {}' @('T.Smoke') 'a new file in a project nothing scans' 'src/SIL.Motif.N/Fresh.cs'
    Write-RepoFile 'src/SIL.Motif.B/Three.cs' 'class Three { object T(System.Reflection.Assembly a) => a.GetTypes(); }'
    Invoke-Git commit -q -am unresolved
    $contentBase = (& git -C $root rev-parse HEAD).Trim(); $wider.commit = $contentBase; Save-Wider
    Assert-New 'class Fresh {}' $wholeA 'a scan of an assembly nothing names keeps the wide rule'
    Write-RepoFile 'src/SIL.Motif.B/Three.cs' 'class Three {}'

    # Tests that reflect over a product assembly or read the product's sources run for any new file.
    Write-RepoFile 'tests/SIL.Motif.Tests.A/ReflectTests.cs' "namespace T;`npublic class ReflectTests { [Fact] public void A() => typeof(Marker).Assembly.GetTypes(); }"
    Write-RepoFile 'tests/SIL.Motif.Tests.A/SourceTests.cs' "namespace T;`npublic class SourceTests { [Fact] public void A() => Directory.EnumerateFiles(Path.Combine(Root, `"src`"), `"*.cs`"); }"
    Invoke-Git add -A
    Invoke-Git commit -q -m scanners
    $contentBase = (& git -C $root rev-parse HEAD).Trim(); $wider.commit = $contentBase; Save-Wider
    Assert-New 'class Fresh {}' @('T.ReflectTests', 'T.SourceTests', 'T.Smoke') 'reflecting and source-reading tests'

    # Content runs what reads it: the loaders' classes and the tests that name the file or a loader.
    function Assert-Content([string] $path, [string[]] $expected, [string] $message) {
        Add-Content -LiteralPath (Join-Path $root $path) -Value ' '
        Assert-Classes (Select-Content) $expected $message
        Invoke-Git checkout -q -- $path
    }
    Assert-Content 'src/SIL.Motif.H/Content/en/commands/x.md' @('T.HelpUser', 'T.PageTests', 'T.LoaderTests', 'T.Smoke') 'a page a test names'
    Assert-Content 'src/SIL.Motif.H/Content/en/commands/y.md' @('T.HelpUser', 'T.LoaderTests', 'T.Smoke') 'a page only its loader reaches'
    Assert-Content 'src/SIL.Motif.H/Content/shortcuts.json' @('T.KeysUser', 'T.Smoke') 'a file one loader names'
    Assert-Content 'src/SIL.Motif.N/Content/n.txt' @('T.LonelyUser', 'T.Smoke') 'content with no known reader keeps the whole project'
    Invoke-Git reset -q --hard $before

    # The shared map folder: only the newest ancestor map within the limit is found.
    $shared = Join-Path $outside 'shared'
    New-Item -ItemType Directory -Path $shared | Out-Null
    Assert-True ($null -eq (Find-MotifTestMap -RepoRoot $root -Directory $shared)) 'an empty folder has no map'
    Set-Content -LiteralPath (Join-Path $shared "coverage-map-$('0' * 40).json") -Value '{}'
    Set-Content -LiteralPath (Join-Path $shared 'coverage-map.json') -Value '{}'
    Assert-True ($null -eq (Find-MotifTestMap -RepoRoot $root -Directory $shared)) 'a stranger and an unkeyed file are skipped'
    Set-Content -LiteralPath (Join-Path $shared "coverage-map-$commit.json") -Value '{}'
    Assert-True ((Find-MotifTestMap -RepoRoot $root -Directory $shared) -like "*coverage-map-$commit.json") 'the ancestor map is found'
    Assert-True ($null -eq (Find-MotifTestMap -RepoRoot $root -Directory $shared -MaxMapAge -1)) 'a map over the age limit is not found'
    Assert-True ((Get-MotifTestMapDirectory -RepoRoot $root) -like '*motif-test-map') 'the shared folder sits in the git directory'
    Remove-MotifOldTestMaps -Directory $shared -Keep 1
    Assert-True (@(Get-ChildItem $shared -Filter 'coverage-map-*.json').Count -eq 1) 'old maps are pruned'

    # A sharded build: two partial maps merge into one; a missing shard or a map of another commit is refused.
    $parts = Join-Path $outside 'parts'
    New-Item -ItemType Directory -Path $parts | Out-Null
    $partA = [ordered]@{ version = 1; commit = $commit; shard = '0/2'; projects = @('P.A'); incompleteRuns = @(); failedTests = 0; files = @('src/SIL.Motif.A/One.cs', 'src/SIL.Motif.A/Two.cs'); classes = [ordered]@{
        'T.A1' = [ordered]@{ p = 'P.A'; s = 1.0; t = 2; k = 0; x = 0; u = 0; f = @(0, 1) }
        'T.Cli' = [ordered]@{ p = 'P.A'; s = 2.0; t = 3; k = 0; x = 1; u = 0; f = @(1) } } }
    $partB = [ordered]@{ version = 1; commit = $commit; shard = '1/2'; projects = @('P.B'); incompleteRuns = @(); failedTests = 1; files = @('src/SIL.Motif.B/Three.cs', 'src/SIL.Motif.A/Two.cs'); classes = [ordered]@{
        'T.B1' = [ordered]@{ p = 'P.B'; s = 3.0; t = 1; k = 0; x = 0; u = 1; f = @(0, 1) } } }
    $partA | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $parts 'a.json')
    $partB | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $parts 'b.json')
    $mergedPath = Join-Path $outside 'merged/coverage-map.json'
    $result = Merge-MotifCoverageMapFiles -InputDirectory $parts -OutputPath $mergedPath -Commit $commit -ExpectedCount 2 -ExpectedProjects @('P.A', 'P.B')
    Assert-True ($result.Classes -eq 3 -and $result.Files -eq 3) "merged partials: $($result.Classes) classes, $($result.Files) files"
    $mergedMap = Get-Content -LiteralPath $mergedPath -Raw | ConvertFrom-Json -AsHashtable
    Assert-True ((@($mergedMap.projects) -join ',') -eq 'P.A,P.B' -and $mergedMap.failedTests -eq 1) 'the merged map records the projects that ran and the failed test count'
    Assert-True ($mergedMap.commit -eq $commit) 'the merged map keeps the commit'
    Assert-True ($mergedMap.classes['T.B1'].u -eq 1 -and $mergedMap.classes['T.Cli'].x -eq 1) 'the failed and spawning flags survive'
    $filesOf = { param($name) @($mergedMap.classes[$name].f | ForEach-Object { $mergedMap.files[$_] } | Sort-Object) -join ',' }
    Assert-True ((& $filesOf 'T.B1') -eq 'src/SIL.Motif.A/Two.cs,src/SIL.Motif.B/Three.cs') 'file indices are remapped across partials'
    Assert-True ((& $filesOf 'T.Cli') -eq 'src/SIL.Motif.A/Two.cs') 'a shared file keeps one index'
    $merged = Select-MotifChangedTests -RepoRoot $root -MapPath $mergedPath -Base $commit -SmokePath $smoke -IgnoreMapAge
    Assert-True ($null -ne $merged) 'Get-TestMap reads the merged map'
    $refused = $false
    try { Merge-MotifCoverageMapFiles -InputDirectory $parts -OutputPath $mergedPath -Commit $commit -ExpectedCount 3 -ExpectedProjects @('P.A', 'P.B') } catch { $refused = $true }
    Assert-True $refused 'a missing shard is refused'
    $refused = $false
    try { Merge-MotifCoverageMapFiles -InputDirectory $parts -OutputPath $mergedPath -Commit ('1' * 40) -ExpectedCount 2 -ExpectedProjects @('P.A', 'P.B') } catch { $refused = $true }
    Assert-True $refused 'a partial of another commit is refused'
    foreach ($case in @(
        @{ Name = 'a duplicated shard'; Shard = '0/2'; Classes = $partB.classes }
        @{ Name = 'an unstamped partial'; Shard = $null; Classes = $partB.classes }
        @{ Name = 'a partial for another shard count'; Shard = '1/3'; Classes = $partB.classes }
        @{ Name = 'an empty partial'; Shard = '1/2'; Classes = [ordered]@{} })) {
        $bad = Join-Path $outside 'bad-parts'
        Remove-Item -LiteralPath $bad -Recurse -Force -ErrorAction SilentlyContinue
        New-Item -ItemType Directory -Path $bad | Out-Null
        Copy-Item (Join-Path $parts 'a.json') (Join-Path $bad 'a.json')
        $second = [ordered]@{ version = 1; commit = $commit; projects = @('P.B'); incompleteRuns = @(); files = @('x.cs'); classes = $case.Classes }
        if ($case.Shard) { $second.shard = $case.Shard }
        $second | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $bad 'b.json')
        $refused = $false
        try { Merge-MotifCoverageMapFiles -InputDirectory $bad -OutputPath $mergedPath -Commit $commit -ExpectedCount 2 -ExpectedProjects @('P.A', 'P.B') } catch { $refused = $true }
        Assert-True $refused "$($case.Name) is refused"
    }

    # A failed or skipped run, a partial that hides what ran, and a union short of a project are refused.
    $partials = @{ A = $partA; B = $partB }
    foreach ($case in @(
        @{ Name = 'a shard reporting an incomplete run'; Edit = { param($b) $b.incompleteRuns = @('P.B.shard1') } }
        @{ Name = 'a shard reporting a skipped project'; Edit = { param($b) $b.incompleteRuns = @('P.B'); $b.projects = @() } }
        @{ Name = 'a partial that does not record its projects'; Edit = { param($b) $b.Remove('projects'); $b.Remove('incompleteRuns') } }
        @{ Name = 'a shard that ran too few projects'; Edit = { param($b) $b.projects = @() } })) {
        $bad = Join-Path $outside 'bad-parts'
        Remove-Item -LiteralPath $bad -Recurse -Force -ErrorAction SilentlyContinue
        New-Item -ItemType Directory -Path $bad | Out-Null
        $partA | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $bad 'a.json')
        $edited = $partB | ConvertTo-Json -Depth 5 | ConvertFrom-Json -AsHashtable
        & $case.Edit $edited
        $edited | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $bad 'b.json')
        $refused = ''
        try { Merge-MotifCoverageMapFiles -InputDirectory $bad -OutputPath (Join-Path $outside 'never.json') -Commit $commit -ExpectedCount 2 -ExpectedProjects @('P.A', 'P.B') } catch { $refused = $_.Exception.Message }
        Assert-True ($refused -and -not (Test-Path (Join-Path $outside 'never.json'))) "$($case.Name) is refused and writes no map"
    }
    $refused = ''
    try { Merge-MotifCoverageMapFiles -InputDirectory $parts -OutputPath (Join-Path $outside 'never.json') -Commit $commit -ExpectedCount 2 -ExpectedProjects @('P.A', 'P.B', 'P.Cli') } catch { $refused = $_.Exception.Message }
    Assert-True ($refused -match 'P\.Cli') "a union missing a test project is refused and names it: $refused"

    # The expected set comes from the commit's tests/ folder: IsTestProject true only.
    Write-RepoFile 'tests/P.One/P.One.csproj' '<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>'
    Write-RepoFile 'tests/P.Two/P.Two.csproj' '<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>'
    Write-RepoFile 'tests/P.Support/P.Support.csproj' '<Project><PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup></Project>'
    Invoke-Git add -A
    Invoke-Git commit -q -m projects
    Assert-True ((@(Get-MotifTestProjectNames -RepoRoot $root -Commit HEAD) -join ',') -eq 'P.One,P.Two') 'test projects are read from the commit'
    Invoke-Git reset -q --hard HEAD~1

    # A class that spawns a child and has no product source recorded is always selected on a code change.
    $spawnMap = [ordered]@{ version = 1; commit = $commit; files = $files; classes = [ordered]@{
        'T.Blind' = [ordered]@{ p = 'SIL.Motif.Tests.A'; s = 1.0; t = 2; k = 0; x = 1; f = @(3) }
        'T.Seen' = [ordered]@{ p = 'SIL.Motif.Tests.A'; s = 1.0; t = 2; k = 0; x = 1; f = @(1) } } }
    $spawnPath = Join-Path $outside 'spawn.json'
    $spawnMap | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $spawnPath
    Add-Content -LiteralPath (Join-Path $root 'src/SIL.Motif.B/Three.cs') -Value '// edit'
    $spawn = Select-MotifChangedTests -RepoRoot $root -MapPath $spawnPath -Base $commit -SmokePath $smoke
    Assert-True ($spawn.Classes.Contains('T.Blind') -and -not $spawn.Classes.Contains('T.Seen')) "blind child-process class selected: $(@($spawn.Classes.Keys) -join ',')"
    Invoke-Git checkout -q -- .

    # Unnamed embedded Help text selects its project's covering classes; test data selects its test project.
    New-Item -ItemType Directory -Force -Path (Join-Path $root 'src/SIL.Motif.A/Content/en') | Out-Null
    Set-Content -LiteralPath (Join-Path $root 'src/SIL.Motif.A/Content/en/page.md') -Value 'help text'
    Set-Content -LiteralPath (Join-Path $root 'src/SIL.Motif.A/Content/commands.json') -Value '{}'
    $help = Select-Now
    Assert-True (-not $help.Full -and $help.Classes.Contains('T.OneTests') -and $help.Classes.Contains('T.TwoTests')) "embedded help content selects its project's covering classes: $(@($help.Classes.Keys) -join ',') $($help.FullReasons -join ';')"
    Remove-Item -LiteralPath (Join-Path $root 'src/SIL.Motif.A/Content') -Recurse -Force

    # A resource one project owns and another embeds selects the embedder's classes too.
    Write-RepoFile 'src/SIL.Motif.B/SIL.Motif.B.csproj' '<Project><ItemGroup><EmbeddedResource Include="..\SIL.Motif.A\Strings.resx" /></ItemGroup></Project>'
    Invoke-Git add -A
    Invoke-Git commit -q -m embedder
    $embedBase = (& git -C $root rev-parse HEAD).Trim()
    Write-RepoFile 'src/SIL.Motif.A/Strings.resx' '<root/>'
    $embedded = Select-MotifChangedTests -RepoRoot $root -MapPath $mapPath -Base $embedBase -SmokePath $smoke -IgnoreMapAge
    Assert-True (-not $embedded.Full -and $embedded.Classes.Contains('T.OneTests') -and $embedded.Classes.Contains('T.TwoTests')) "an embedded resx selects the embedder: $(@($embedded.Classes.Keys) -join ',') $($embedded.FullReasons -join ';')"
    Remove-Item -LiteralPath (Join-Path $root 'src/SIL.Motif.A/Strings.resx') -Force
    Invoke-Git reset -q --hard HEAD~1
    New-Item -ItemType Directory -Force -Path (Join-Path $root 'tests/SIL.Motif.Tests.A/Golden') | Out-Null
    Set-Content -LiteralPath (Join-Path $root 'tests/SIL.Motif.Tests.A/Golden/x.txt') -Value 'golden'
    $golden = Select-Now
    Assert-True (-not $golden.Full -and $golden.Classes.Contains('T.OneTests') -and $golden.Classes.Contains('T.ReadsData')) "a golden selects its test project's classes: $($golden.FullReasons -join ';')"
    Remove-Item -LiteralPath (Join-Path $root 'tests/SIL.Motif.Tests.A/Golden') -Recurse -Force

    # The map run folder links the instrumented assemblies by hard link, never symbolic link.
    $layout = Join-Path ([IO.Path]::GetTempPath()) "motif-map-layout-$([guid]::NewGuid().ToString('N'))"
    try {
        $product = Join-Path $layout 'product'; $built = Join-Path $layout 'out'
        New-Item -ItemType Directory -Force -Path $product, $built | Out-Null
        foreach ($name in 'SIL.Motif.Worker.dll', 'SIL.Motif.Worker.pdb', 'motif.dll') { Set-Content -LiteralPath (Join-Path $product $name) -Value "original $name" }
        foreach ($name in 'SIL.LCModel.dll', 'SIL.Motif.Worker.runtimeconfig.json', 'SIL.Motif.Worker', 'motif') { Set-Content -LiteralPath (Join-Path $product $name) -Value "product $name" }
        Set-Content -LiteralPath (Join-Path $built 'SIL.Motif.Tests.A.dll') -Value 'tests'
        $assembly = New-MotifMapRunDirectory -ProductDirectory $product -Destination (Join-Path $layout 'bin') -Label 'a' -Assembly (Join-Path $built 'SIL.Motif.Tests.A.dll')
        $runRoot = Join-Path $layout 'bin/map-run-a'
        Assert-True ($assembly -eq (Join-Path $runRoot 'tests/SIL.Motif.Tests.A.dll')) "the test assembly is in tests/: $assembly"
        foreach ($name in 'SIL.Motif.Worker.dll', 'SIL.Motif.Worker.pdb', 'motif.dll') {
            $item = Get-Item -LiteralPath (Join-Path $runRoot $name)
            Assert-True (-not $item.LinkType -or $item.LinkType -eq 'HardLink') "$name at the run root is a real file or hard link, not a symbolic link: $($item.LinkType)"
            # The collector rewrites the copy in tests/ in place; the root name must see the rewrite.
            Add-Content -LiteralPath (Join-Path $runRoot "tests/$name") -Value 'instrumented'
            Assert-True ((Get-Content -LiteralPath $item.FullName -Raw) -match 'instrumented') "$name at the run root is the file the collector rewrites"
        }
        foreach ($name in 'SIL.Motif.Worker', 'motif', 'SIL.Motif.Worker.runtimeconfig.json') {
            Assert-True (-not (Get-Item -LiteralPath (Join-Path $runRoot $name)).LinkType) "$name at the run root is a real file"
        }
        Assert-True ((Get-Item -LiteralPath (Join-Path $runRoot 'SIL.LCModel.dll')).LinkType -eq 'SymbolicLink') 'other product files stay symbolic links'

        if (-not ($IsWindows -or $env:OS -eq 'Windows_NT')) {
            $good = Join-Path $layout 'good'; $bad = Join-Path $layout 'bad'
            New-Item -ItemType Directory -Force -Path $good, $bad | Out-Null
            foreach ($name in 'SIL.Motif.Worker', 'motif') {
                Set-Content -LiteralPath (Join-Path $good $name) -Value "#!/bin/sh`necho ok"
                Set-Content -LiteralPath (Join-Path $bad $name) -Value "#!/bin/sh`necho 'Failed to run as a self-contained app' >&2`nexit 131"
                & chmod +x (Join-Path $good $name) (Join-Path $bad $name)
            }
            Test-MotifMapRunDirectory -Root $good
            $message = try { Test-MotifMapRunDirectory -Root $bad; '' } catch { $_.Exception.Message }
            Assert-True ($message -match 'is broken' -and $message -match 'self-contained app' -and $message -match 'SIL\.Motif\.Worker') "a run folder whose children die fails the smoke check with their stderr: $message"
        }
    }
    finally { Remove-Item -LiteralPath $layout -Recurse -Force -ErrorAction SilentlyContinue }

    # A test class the map does not know, or one with no src/ coverage, is selected by any code change.
    Write-RepoFile 'tests/SIL.Motif.Tests.A/UnmappedTests.cs' "namespace T;`npublic sealed class UnmappedTests { [Fact] public void A() {} }`npublic abstract class BaseTests { [Fact] public void B() {} }`npublic sealed class MappedOuter { [Fact] public void C() {} public sealed class Inner { [Fact] public void D() {} } }`npublic sealed class Helper { }"
    Write-RepoFile 'tests/SIL.Motif.Tests.A/ContractTests.cs' "namespace T;`npublic sealed class ContractTests { [Theory] public void E() {} }"
    Invoke-Git add -A
    Invoke-Git commit -q -m 'unmapped classes'
    $withUnmapped = (& git -C $root rev-parse HEAD).Trim()
    $unmappedMap = [ordered]@{ version = 1; commit = $commit; files = $files; classes = [ordered]@{} }
    foreach ($key in $map.classes.Keys) { $unmappedMap.classes[$key] = $map.classes[$key] }
    $unmappedMap.classes['T.MappedOuter+Inner'] = [ordered]@{ p = 'SIL.Motif.Tests.A'; s = 0.5; t = 1; k = 0; x = 0; f = @(0) }
    $unmappedMap.classes['T.ContractTests'] = [ordered]@{ p = 'SIL.Motif.Tests.A'; s = 0.2; t = 1; k = 0; x = 0; f = @() }
    $unmappedPath = Join-Path $outside 'unmapped-map.json'
    $unmappedMap | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $unmappedPath
    Add-Content -LiteralPath (Join-Path $root 'src/SIL.Motif.B/Three.cs') -Value '// edit'
    $unmapped = Select-MotifChangedTests -RepoRoot $root -MapPath $unmappedPath -Base $withUnmapped -SmokePath $smoke -IgnoreMapAge
    Assert-True (-not $unmapped.Full) "unmapped: $($unmapped.FullReasons -join '; ')"
    Assert-True ($unmapped.Classes.Contains('T.ContractTests')) "a mapped class with no src coverage is selected: $(@($unmapped.Classes.Keys) -join ',')"
    Assert-True (@($unmapped.DeclaredEntries.Entry) -contains 'T.UnmappedTests' -and @($unmapped.DeclaredEntries.Entry) -contains 'T.UnmappedTests+*') "a class missing from the map is selected with its nested classes: $(@($unmapped.DeclaredEntries.Entry) -join ',')"
    foreach ($skipped in 'T.BaseTests', 'T.Helper', 'T.MappedOuter') { Assert-True (@($unmapped.DeclaredEntries.Entry) -notcontains $skipped -and -not $unmapped.Classes.Contains($skipped)) "$skipped is abstract, has no tests or is mapped through a nested class" }
    Assert-True ($unmapped.UnmappedCount -eq 2) "the count covers the unmapped and the no-coverage class: $($unmapped.UnmappedCount)"
    $plan = Get-MotifChangedPlan -Selection $unmapped
    Assert-True ($plan.SelectionEntries -contains 'T.UnmappedTests+*') 'the plan runs the unmapped class'
    # A diff with no code in it selects nothing extra.
    Invoke-Git checkout -q -- .
    Add-Content -LiteralPath (Join-Path $root 'docs/notes.md') -Value 'x'
    $docsOnly = Select-MotifChangedTests -RepoRoot $root -MapPath $unmappedPath -Base $withUnmapped -SmokePath $smoke -IgnoreMapAge
    Assert-True ($docsOnly.UnmappedCount -eq 0 -and -not $docsOnly.Classes.Contains('T.ContractTests')) 'a documentation-only diff selects no unmapped class'
    Invoke-Git checkout -q -- .
    Invoke-Git reset -q --hard $commit

    # Full runs: refused on a developer machine, allowed in CI, with a reason, or when narrow.
    $projectSeconds = Join-Path $outside 'project-seconds.json'
    Set-Content -LiteralPath $projectSeconds -Value '{ "P.Small": 300, "P.Other": 800, "P.Big": 2000 }'
    function Get-Refusal([hashtable] $run) {
        $arguments = @{ CI = $false; ProjectSecondsPath = $projectSeconds } + @{}
        foreach ($key in $run.Keys) { $arguments[$key] = $run[$key] }
        Get-MotifFullRunRefusal @arguments
    }
    $refusal = Get-Refusal @{ All = $true }
    Assert-True ($refusal -match 'draft PR' -and $refusal -match 'CI' -and $refusal -match '-AllHere "<reason>"') "-All is refused and says what to do: $refusal"
    Assert-True ((Get-Refusal @{ BuildMap = $true }) -match '-BuildMap -AllHere') '-BuildMap is a full run too'
    Assert-True ((Get-Refusal @{ All = $true; Project = 'P.Big' }) -match '2000 recorded') 'a whole project over the cap is refused'
    Assert-True ((Get-Refusal @{ All = $true; Project = 'P.Small', 'P.Other' }) -match '1100 recorded') 'listed projects add up'
    Assert-True ([bool] (Get-Refusal @{ All = $true; AllHere = '  ' })) 'a blank reason is no reason'
    foreach ($refused in @(@{ Project = 'P.Big' }, @{ Project = 'p.big' }, @{ Coverage = $true }, @{ RunShard = '0/1' })) {
        Assert-True ((Get-Refusal $refused) -match '-AllHere "<reason>"') "refused: $($refused.Keys) $($refused.Values)"
    }
    Assert-True (((Confirm-MotifFullRun -All -CI $true 6>&1) | Out-String) -match 'CI is set') 'CI lifting the limit says so'
    foreach ($allowed in @(
        @{ All = $true; CI = $true }, @{ BuildMap = $true; CI = $true }, @{ All = $true; Project = 'P.Big'; CI = $true },
        @{ All = $true; AllHere = 'CI is down' }, @{ All = $true; Project = 'P.Big'; Filter = 'FullyQualifiedName~X' },
        @{ All = $true; Project = 'P.Small' }, @{ All = $true; Quarantined = $true }, @{ All = $true; PlanShards = 4 },
        @{ Project = 'P.Small' }, @{ Project = 'P.Big'; Filter = 'FullyQualifiedName~X' }, @{ Coverage = $true; Project = 'P.Small' },
        @{ RunShard = '0/2'; Project = 'P.Small' }, @{ Coverage = $true; CI = $true }, @{ RunShard = '0/2'; CI = $true },
        @{ Project = 'P.Big'; AllHere = 'why' }, @{})) {
        Assert-True (-not (Get-Refusal $allowed)) "allowed: $(($allowed.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" }) -join ' ')"
    }
    # Read rather than run, so this check never starts a second test.ps1 inside a gate.
    $script = Get-Content -LiteralPath (Join-Path (Split-Path -Parent $PSScriptRoot) 'test.ps1') -Raw
    $asks = $script.IndexOf('Confirm-MotifFullRun -All')
    Assert-True ($asks -gt 0 -and $asks -lt $script.IndexOf('Enter-MotifWorktreeLock -RepoRoot')) 'test.ps1 asks before it locks'

    # The local cap. Weights override the map's seconds; NewTests has no record and counts 10.
    $capWeights = Join-Path $outside 'weights.json'
    Set-Content -LiteralPath $capWeights -Value '{ "T.OneTests": 30, "T.TwoTests": 20, "T.ReadsData": 5, "T.Smoke": 1 }'
    function Limit-Now($selection, [double] $cap, [bool] $ci = $false) {
        Limit-MotifChangedSelection -Selection $selection -RepoRoot $root -MapPath $mapPath -WeightsPath $capWeights -CI $ci -CapSeconds $cap
    }
    Add-Content -LiteralPath (Join-Path $root 'src/SIL.Motif.A/Two.cs') -Value '// edit'
    $two = Select-Now
    Assert-True (-not (Limit-Now $two 1000).PSObject.Properties['Capped']) 'a selection under the cap is left alone'
    # T.TwoTests covers Two.cs (share 1/2); T.Smoke covers only Three.cs (share 0).
    $cut = Limit-Now $two 20.5
    Assert-True ((@($cut.Classes.Keys) -join ',') -eq 'T.TwoTests') "the closest class is taken first: $(@($cut.Classes.Keys) -join ',')"
    Assert-True ($cut.Capped.LeftOutClasses -eq 1 -and $cut.Capped.LeftOutSeconds -eq 1 -and ($cut.Capped.LeftOut -join ',') -eq 'T.Smoke') 'what is left out is counted and named'
    $notice = (Get-MotifCapNotice -Capped $cut.Capped) -join "`n"
    Assert-True ($notice -match 'NOT A FULL CHECK' -and $notice -match 'LEFT OUT 1 classes, 1 test-seconds') "the notice says it plainly: $notice"
    $shown = (Write-MotifChangedSelection -Selection $cut -Plan (Get-MotifChangedPlan -Selection $cut -WeightsPath $capWeights) 6>&1 | Out-String)
    Assert-True ($shown -match 'NOT A FULL CHECK') 'the selection output carries the notice'
    Assert-True ((Limit-Now $two 0.5 $true).Classes.Count -eq $two.Classes.Count -and -not (Limit-Now $two 0.5 $true).PSObject.Properties['Capped']) 'CI is never capped'
    Invoke-Git checkout -q -- .

    # A changed test class always runs, even above the cap, and an untimed one counts the default.
    Write-RepoFile 'tests/SIL.Motif.Tests.A/NewTests.cs' "namespace T;`npublic sealed class NewTests { [Fact] public void A() {} }"
    Add-Content -LiteralPath (Join-Path $root 'src/SIL.Motif.A/Two.cs') -Value '// edit'
    $changed = Limit-Now (Select-Now) 2
    Assert-True ($changed.Classes.Contains('T.NewTests') -and $changed.Classes['T.NewTests'].Seconds -eq 10) "the changed class runs at the default 10 s: $(@($changed.Classes.Keys) -join ',')"
    Assert-True ($changed.Capped.ChangedSeconds -eq 10 -and -not $changed.Classes.Contains('T.TwoTests')) 'nothing else fits past it'
    Assert-True (((Get-MotifCapNotice -Capped $changed.Capped) -join ' ') -match 'changed test classes alone') 'the notice says the changed classes exceed the cap'
    Assert-True ((Get-MotifChangedPlan -Selection $changed -WeightsPath $capWeights).SelectionEntries -contains 'T.NewTests+*') 'its nested classes run too'
    Remove-Item (Join-Path $root 'tests/SIL.Motif.Tests.A/NewTests.cs')
    Invoke-Git checkout -q -- .

    # A new nested class of a changed test class runs even when the cap cuts.
    Write-RepoFile 'tests/SIL.Motif.Tests.A/OneTests.cs' "namespace T;`nclass OneTests {`n    [Fact] public void A() {}`n    public sealed class NewNested { [Fact] public void B() {} }`n}"
    Add-Content -LiteralPath (Join-Path $root 'src/SIL.Motif.A/Two.cs') -Value '// edit'
    $nested = Limit-Now (Select-Now) 2
    Assert-True ($nested.PSObject.Properties['Capped'] -and (Get-MotifChangedPlan -Selection $nested -WeightsPath $capWeights).SelectionEntries -contains 'T.OneTests+*') 'nested classes of a changed class run'
    Invoke-Git checkout -q -- .

    # Helpers and fakes in a changed test file cost nothing.
    Write-RepoFile 'tests/SIL.Motif.Tests.A/NewTests.cs' "namespace T;`npublic sealed class NewTests {`n    [Fact] public void A() {}`n    private sealed class Nested {}`n}`nsealed class FakeOne {}`nsealed class FakeTwo {}"
    Add-Content -LiteralPath (Join-Path $root 'src/SIL.Motif.A/Two.cs') -Value '// edit'
    $fakes = Limit-Now (Select-Now) 30
    Assert-True ($fakes.Capped.ChangedSeconds -eq 10 -and $fakes.Classes.Contains('T.TwoTests')) "only the test class counts: $($fakes.Capped.ChangedSeconds) $(@($fakes.Classes.Keys) -join ',')"
    Assert-True (-not $fakes.Classes.Contains('T.FakeOne')) 'a helper is not a class that runs'
    Remove-Item (Join-Path $root 'tests/SIL.Motif.Tests.A/NewTests.cs')
    Invoke-Git checkout -q -- .

    # A full-suite selection is cut from every class, so none vanishes from the count.
    Write-RepoFile 'tools/Some.ps1' 'x'
    Add-Content -LiteralPath (Join-Path $root 'src/SIL.Motif.A/One.cs') -Value '// edit'
    $full = Select-Now
    Assert-True $full.Full 'a tooling file asks for the full suite'
    $cut = Limit-Now $full 31
    Assert-True (-not $cut.Full -and $cut.Capped.WasFull) 'the full suite is capped'
    Assert-True ($cut.Classes.Contains('T.OneTests') -and $cut.Capped.RunClasses + $cut.Capped.LeftOutClasses -eq 4) "closest first, all four counted: $(@($cut.Classes.Keys) -join ',')"
    Assert-True (Limit-Now $full 1000).Full 'a full suite that fits stays full'
    Assert-True (Limit-Now $full 1 $true).Full 'CI keeps the full suite'
    Remove-Item (Join-Path $root 'tools/Some.ps1')
    Invoke-Git checkout -q -- .

    Write-Host 'Changed-files selection checks passed.' -ForegroundColor Green
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
    if (Test-Path variable:outside) { Remove-Item -LiteralPath $outside -Recurse -Force -ErrorAction SilentlyContinue }
}
