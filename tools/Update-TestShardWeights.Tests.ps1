Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# The weights tool merges a run into the file, on a throwaway results folder and weights file.
$root = Join-Path ([IO.Path]::GetTempPath()) "motif-shard-weights-$([guid]::NewGuid().ToString('N'))"
# Two test projects; a run folder is named for the project and shard that wrote it, as test.ps1 names them.
foreach ($name in 'T.A', 'T.B') {
    New-Item -ItemType Directory -Path (Join-Path $root "tests/$name"), (Join-Path $root 'src'), (Join-Path $root "results/$name.shard0") -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $root "tests/$name/$name.csproj") -Value '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>'
}
try {
    function Assert-Equal {
        param($Actual, $Expected, [string] $What)
        if ($Actual -ne $Expected) { throw "$What was '$Actual', expected '$Expected'." }
    }
    function Write-Trx([string] $project, [hashtable] $classSeconds) {
        $definitions = ''
        $results = ''
        $index = 0
        foreach ($class in $classSeconds.Keys) {
            $id = "00000000-0000-0000-0000-{0:D12}" -f $index++
            $definitions += "<UnitTest id=`"$id`"><TestMethod className=`"$class`" name=`"M`" /></UnitTest>"
            $span = [TimeSpan]::FromSeconds($classSeconds[$class]).ToString('c')
            $results += "<UnitTestResult testId=`"$id`" duration=`"$span`" outcome=`"Passed`" />"
        }
        Set-Content -LiteralPath (Join-Path $root "results/$project.shard0/one.trx") -Value (
            "<?xml version=`"1.0`"?><TestRun xmlns=`"http://microsoft.com/schemas/VisualStudio/TeamTest/2010`">" +
            "<Results>$results</Results><TestDefinitions>$definitions</TestDefinitions></TestRun>")
    }
    function Read-Weights([string] $path) {
        $weights = @{}
        foreach ($property in (Get-Content -LiteralPath $path -Raw | ConvertFrom-Json).PSObject.Properties) { $weights[$property.Name] = [double] $property.Value }
        return $weights
    }
    $tool = Join-Path $PSScriptRoot 'Update-TestShardWeights.ps1'
    $target = Join-Path $root 'weights.json'
    $other = Join-Path $root 'other-weights.json'
    $existing = @'
{
  "Other.Project.Kept": 7.5,
  "Other.Project.Gone": 3.0,
  "This.Project.Old": 9.0
}
'@
    Write-Trx 'T.A' @{ 'This.Project.Old' = 2.5; 'This.Project.New' = 1.0 }

    # A run of one project keeps the other projects' timings and refreshes its own.
    Set-Content -LiteralPath $target -Value $existing
    & $tool -RepoRoot $root -ResultsDirectory (Join-Path $root 'results') -Target $target | Out-Null
    $merged = Read-Weights $target
    Assert-Equal $merged.Count 4 'merged entries'
    Assert-Equal $merged['Other.Project.Kept'] 7.5 'another project keeps its timing'
    Assert-Equal $merged['Other.Project.Gone'] 3.0 'a class not in the run keeps its timing'
    Assert-Equal $merged['This.Project.Old'] 2.5 'a class in the run takes the new timing'
    Assert-Equal $merged['This.Project.New'] 1.0 'a new class is added'
    $names = @((Get-Content -LiteralPath $target -Raw | ConvertFrom-Json).PSObject.Properties.Name)
    Assert-Equal ($names -join ',') (($names | Sort-Object) -join ',') 'entries stay sorted'

    # A second run changes nothing it did not measure.
    Write-Trx 'T.A' @{ 'Other.Project.Kept' = 8.0 }
    & $tool -RepoRoot $root -ResultsDirectory (Join-Path $root 'results') -Target $target | Out-Null
    $merged = Read-Weights $target
    Assert-Equal $merged.Count 4 'entries after the second run'
    Assert-Equal $merged['Other.Project.Kept'] 8.0 'the second run refreshes its class'
    Assert-Equal $merged['This.Project.Old'] 2.5 'the first run survives the second'

    # With T.B missing from the results, -Replace is refused and the file stays as it was.
    $before = Get-Content -LiteralPath $target -Raw
    $refused = $false
    try { & $tool -RepoRoot $root -ResultsDirectory (Join-Path $root 'results') -Target $target -Replace | Out-Null }
    catch { $refused = $_.Exception.Message -match 'T\.B' }
    Assert-Equal $refused $true '-Replace refuses a run that lacks a test project, naming it'
    Assert-Equal (Get-Content -LiteralPath $target -Raw) $before 'a refused -Replace leaves the file alone'
    Write-Trx 'T.B' @{ 'B.Class' = 1.0 }
    & $tool -RepoRoot $root -ResultsDirectory (Join-Path $root 'results') -Target $target -Replace | Out-Null
    $replaced = Read-Weights $target
    Assert-Equal $replaced.Count 2 'a replaced file holds only the run'
    Assert-Equal $replaced['Other.Project.Kept'] 8.0 'the replaced entry'

    # No file yet: the run alone is written.
    & $tool -RepoRoot $root -ResultsDirectory (Join-Path $root 'results') -Target $other | Out-Null
    Assert-Equal (Read-Weights $other).Count 2 'a missing file starts from the run'

    # Load normalisation still scales what the run measured, and only that.
    Set-Content -LiteralPath $target -Value $existing
    Write-Trx 'T.A' @{ 'This.Project.Old' = 4.0 }
    & $tool -RepoRoot $root -ResultsDirectory (Join-Path $root 'results') -Target $target -RunLoad ([Environment]::ProcessorCount * 2) | Out-Null
    $scaled = Read-Weights $target
    Assert-Equal $scaled['This.Project.Old'] 2.0 'a run at twice the processors is halved'
    Assert-Equal $scaled['Other.Project.Kept'] 7.5 'normalisation leaves the kept entries alone'

    # Several runs: a class takes its median, and the newest run's deal gives the run lines.
    Set-Content -LiteralPath (Join-Path $root 'tests/T.A/T.A.csproj') -Value '<Project><PropertyGroup><IsTestProject>true</IsTestProject><MotifTestShards>2</MotifTestShards></PropertyGroup></Project>'
    $runs = @(
        @{ Slow = 100.0; Mid = 40.0; Small = 30.0; Gone = 9.0 },
        @{ Slow = 10.0; Mid = 50.0; Small = 35.0 },
        @{ Slow = 90.0; Mid = 90.0; Small = 40.0 },
        @{ Slow = 80.0; Mid = 60.0; Small = 20.0 })
    $folders = @(for ($i = 0; $i -lt $runs.Count; $i++) {
        Write-Trx 'T.A' $runs[$i]
        $folder = Join-Path $root "history/$i"
        New-Item -ItemType Directory -Force -Path (Join-Path $folder 'shard-results-0/T.A.shard1') | Out-Null
        Move-Item -LiteralPath (Join-Path $root 'results/T.A.shard0/one.trx') -Destination (Join-Path $folder 'shard-results-0/T.A.shard1/T.A.shard1.trx')
        Write-Trx 'T.A' @{ Small = 0.0 }
        New-Item -ItemType Directory -Force -Path (Join-Path $folder 'shard-results-1/T.A.shard0') | Out-Null
        Move-Item -LiteralPath (Join-Path $root 'results/T.A.shard0/one.trx') -Destination (Join-Path $folder 'shard-results-1/T.A.shard0/T.A.shard0.trx')
        $folder
    })
    $median = Join-Path $root 'median-weights.json'
    $runTarget = Join-Path $root 'test-run-seconds.json'
    Set-Content -LiteralPath $runTarget -Value '{ "T.A": 500, "T.B": 7 }'
    & $tool -RepoRoot $root -ResultsDirectory $folders -Target $median | Out-Null
    $weights = Read-Weights $median
    Assert-Equal $weights['Slow'] 85.0 'the median of four runs'
    Assert-Equal $weights['Mid'] 55.0 'the median of the middle two'
    Assert-Equal $weights['Gone'] 9.0 'a class in one run keeps that run'
    $lines = Read-Weights $runTarget
    Assert-Equal (($lines.Keys | Sort-Object) -join ',') 'T.A.shard0,T.A.shard1,T.B' 'run lines, the other project kept'
    Assert-Equal $lines['T.A.shard0'] 85.0 'the heaviest class alone'
    Assert-Equal $lines['T.A.shard1'] 88.0 'the other two, without the class the newest run dropped'
}
finally { Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue }

# A filtered or partial run is refused and writes nothing.
$root = Join-Path ([IO.Path]::GetTempPath()) "motif-shard-weights-$([guid]::NewGuid().ToString('N'))"
try {
    New-Item -ItemType Directory -Force -Path (Join-Path $root 'tests/T.A'), (Join-Path $root 'results/T.A.shard0'),
        (Join-Path $root '123/T.A') | Out-Null
    $project = Join-Path $root 'tests/T.A/T.A.csproj'
    Set-Content -LiteralPath $project -Value '<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>'
    Set-Content -LiteralPath (Join-Path $root 'tests/T.A/Tests.cs') -Value "namespace T.A;`npublic sealed class One { }`npublic class Two { }"
    $target = Join-Path $root 'weights.json'
    $weights = '{ "T.A.One": 100, "T.A.Two": 200, "T.A.Renamed": 5 }'
    Set-Content -LiteralPath $target -Value $weights -NoNewline
    function Assert-Refused([string] $pattern, [string] $what) {
        $message = try { & $tool -RepoRoot $root -ResultsDirectory (Join-Path $root 'results') -Target $target | Out-Null; '' } catch { "$_" }
        if ($message -notmatch $pattern) { throw "$what was not refused: '$message'" }
        Assert-Equal (Get-Content -LiteralPath $target -Raw) $weights "$what left the weights"
    }
    Write-Trx 'T.A' @{ 'T.A.One' = 1.0 }
    Assert-Refused 'lacks 1 of the 2' 'a filtered run'
    Write-Trx 'T.A' @{ 'T.A.One' = 1.0; 'T.A.Two' = 2.0 }
    Set-Content -LiteralPath $project -Value '<Project><PropertyGroup><IsTestProject>true</IsTestProject><MotifTestShards>2</MotifTestShards></PropertyGroup></Project>'
    Assert-Refused 'holds 1 of 2 shards' 'a run missing a shard'
    Set-Content -LiteralPath $project -Value '<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>'
    Move-Item -LiteralPath (Join-Path $root 'results/T.A.shard0/one.trx') -Destination (Join-Path $root '123/T.A/one.trx')
    & $tool -RepoRoot $root -ResultsDirectory (Join-Path $root '123') -Target $target | Out-Null
    Assert-Equal ((Get-Content -LiteralPath (Join-Path $root 'weights.runs.json') -Raw | ConvertFrom-Json).runs -join ',') '123' 'the runs recorded'
}
finally { Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue }

Write-Host 'Shard weight merge checks passed.' -ForegroundColor Green
