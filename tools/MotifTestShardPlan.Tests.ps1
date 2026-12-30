Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'MotifTestRunPlan.psm1') -Force

function Assert-True([bool] $Condition, [string] $Message) { if (-not $Condition) { throw $Message } }
function Assert-Throws([scriptblock] $Block, [string] $Pattern, [string] $Message) {
    $thrown = $null
    try { & $Block } catch { $thrown = $_.Exception.Message }
    Assert-True ($null -ne $thrown -and $thrown -match $Pattern) "$Message (got: $thrown)"
}
function New-Run([string] $Label, [double] $Weight) { [pscustomobject]@{ Label = $Label; Project = ($Label -split '\.shard')[0]; Weight = $Weight } }

$runs = @(
    (New-Run 'Cli.shard0' 185), (New-Run 'Cli.shard1' 185), (New-Run 'Cli.shard2' 185), (New-Run 'Cli.shard3' 185), (New-Run 'Cli.shard4' 185),
    (New-Run 'Commands.shard0' 253), (New-Run 'Commands.shard1' 253), (New-Run 'Commands.shard2' 253),
    (New-Run 'LibLcm.shard0' 65), (New-Run 'LibLcm.shard1' 65), (New-Run 'LibLcm.shard2' 65),
    (New-Run 'Worker.shard0' 125), (New-Run 'Worker.shard1' 125), (New-Run 'Mcp.shard0' 56), (New-Run 'Mcp.shard1' 56),
    (New-Run 'RecordStore' 143), (New-Run 'Contract' 8), (New-Run 'ListCrdt' 4), (New-Run 'Scripture' 5)
)
$labels = @($runs.Label)

# Every count from 1 to the number of runs deals each run to exactly one shard, in no shard twice.
foreach ($count in 1..$runs.Count) {
    $partition = Get-MotifRunPartition -Run $runs -Count $count
    Assert-True ($partition.Count -eq $count) "Expected $count shards, got $($partition.Count)."
    Assert-MotifRunPartition -Label $labels -Partition $partition
    $again = Get-MotifRunPartition -Run ($runs | Sort-Object { Get-Random }) -Count $count
    Assert-True ((($partition | ForEach-Object { $_ -join ',' }) -join '|') -ceq (($again | ForEach-Object { $_ -join ',' }) -join '|')) "The partition for $count shards depends on input order."
}

# The in-project deal is ShardedTestFramework.Assign's: these cases are also its C# tests.
$deal = Get-MotifClassDeal -ClassName 'D', 'C', 'B', 'A', 'E' -Count 2 -Weight @{ A = 100; B = 90; C = 20; D = 10 }
Assert-True ((($deal.Keys | Sort-Object | ForEach-Object { "$_=$($deal[$_])" }) -join ' ') -ceq 'A=0 B=1 C=1 D=0 E=0') 'The class deal differs from the test framework.'
$tied = Get-MotifClassDeal -ClassName 'a', 'B' -Count 2 -Weight @{}
Assert-True ($tied['B'] -eq 0 -and $tied['a'] -eq 1) 'Equal seconds must sort by ordinal name, as the test framework does.'

# Balanced: the heaviest of four shards is within 15% of the mean.
$partition = Get-MotifRunPartition -Run $runs -Count 4
$loads = @($partition | ForEach-Object { $shard = $_; ($runs | Where-Object { $_.Label -in $shard } | Measure-Object Weight -Sum).Sum })
$mean = ($loads | Measure-Object -Average).Average
Assert-True (($loads | Measure-Object -Maximum).Maximum -le $mean * 1.15) "Shards are unbalanced: $($loads -join ', ')."

# The first shard's extra load moves work away from it.
$loaded = Get-MotifRunPartition -Run $runs -Count 4 -FirstShardLoad 400
Assert-True ($loaded[0].Count -lt $partition[0].Count) 'A loaded first shard was dealt as many runs as an empty one.'

# The check names a run in no shard, a run in two shards, and a run that does not exist.
Assert-Throws { Assert-MotifRunPartition -Label $labels -Partition @(, @($labels | Select-Object -Skip 1)) } 'In none: \[Cli\.shard0\]' 'A dropped run was not caught.'
Assert-Throws { Assert-MotifRunPartition -Label $labels -Partition @(@($labels), @('Contract')) } 'In two shards: \[Contract\]' 'A duplicated run was not caught.'
Assert-Throws { Assert-MotifRunPartition -Label $labels -Partition @(, @($labels + 'Ghost')) } 'Not a run: \[Ghost\]' 'An unknown run was not caught.'
Assert-Throws { Get-MotifRunPartition -Run @((New-Run 'A' 1), (New-Run 'A' 2)) -Count 2 } 'must be unique' 'A duplicate label was accepted.'

# The count follows the weight, within the cap and the number of runs.
Assert-True ((Get-MotifShardCount -Run $runs -Maximum 4 -TargetSeconds 450) -eq 4) 'The full suite should use the cap.'
Assert-True ((Get-MotifShardCount -Run @((New-Run 'A' 10), (New-Run 'B' 10)) -Maximum 4 -TargetSeconds 450) -eq 1) 'A small selection should use one shard.'
Assert-True ((Get-MotifShardCount -Run @((New-Run 'A' 1000), (New-Run 'B' 1000)) -Maximum 4 -TargetSeconds 450) -eq 2) 'Shards past the number of runs would be empty.'
Assert-True ((Get-MotifShardCount -Run @() -Maximum 4) -eq 0) 'No runs need no shards.'

# Assert-ShardResults.ps1 over fake results: complete passes, each fault fails.
$root = Join-Path ([IO.Path]::GetTempPath()) ("MotifShardResults-" + [guid]::NewGuid().ToString('N'))
try {
    $small = @((New-Run 'A.shard0' 10), (New-Run 'A.shard1' 10), (New-Run 'B' 5))
    $smallPartition = Get-MotifRunPartition -Run $small -Count 2
    $planPath = Join-Path $root 'plan.json'
    New-Item -ItemType Directory -Path $root -Force | Out-Null
    [ordered]@{ shards = 2; runs = @($small | ForEach-Object { [ordered]@{ label = $_.Label; project = $_.Project; weight = $_.Weight } }); partition = @($smallPartition | ForEach-Object { , @($_) }) } |
        ConvertTo-Json -Depth 5 | Set-Content $planPath
    function New-ShardFolder([string] $Name, [string] $Shard, [string[]] $Labels, [string[]] $WithResults) {
        $folder = Join-Path $root "$Name/test-results"
        New-Item -ItemType Directory -Path $folder -Force | Out-Null
        [ordered]@{ shard = $Shard; labels = $Labels } | ConvertTo-Json | Set-Content (Join-Path $folder 'run-shard.json')
        foreach ($label in $WithResults) {
            New-Item -ItemType Directory -Path (Join-Path $folder $label) -Force | Out-Null
            Set-Content (Join-Path $folder "$label/$label.trx") '<TestRun><Results><UnitTestResult testName="t1" outcome="Passed" /><UnitTestResult testName="t2" outcome="Passed" /></Results></TestRun>'
        }
    }
    function Invoke-Check([string] $Case, [int] $Floor = 0) {
        & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'Assert-ShardResults.ps1') -PlanPath $planPath -ResultsDirectory (Join-Path $root $Case) -MinimumTotal $Floor *> $null
        return $LASTEXITCODE
    }
    $okRoot = 'ok'
    foreach ($i in 0..1) { New-ShardFolder "$okRoot/s$i" "$i/2" $smallPartition[$i] $smallPartition[$i] }
    Assert-True ((Invoke-Check 'ok') -eq 0) 'A complete set of shard results was refused.'
    New-ShardFolder 'missing/s0' '0/2' $smallPartition[0] $smallPartition[0]
    Assert-True ((Invoke-Check 'missing') -ne 0) 'A missing shard was accepted.'
    New-ShardFolder 'dropped/s0' '0/2' $smallPartition[0] $smallPartition[0]
    New-ShardFolder 'dropped/s1' '1/2' @($smallPartition[1] | Select-Object -Skip 1) @($smallPartition[1] | Select-Object -Skip 1)
    Assert-True ((Invoke-Check 'dropped') -ne 0) 'A shard that dropped a run was accepted.'
    New-ShardFolder 'empty/s0' '0/2' $smallPartition[0] $smallPartition[0]
    New-ShardFolder 'empty/s1' '1/2' $smallPartition[1] @($smallPartition[1] | Select-Object -Skip 1)
    Assert-True ((Invoke-Check 'empty') -ne 0) 'A run with no results was accepted.'
    foreach ($i in 0..1) { New-ShardFolder "zero/s$i" "$i/2" $smallPartition[$i] $smallPartition[$i] }
    $zeroTrx = Get-ChildItem -LiteralPath (Join-Path $root 'zero/s0') -Filter '*.trx' -Recurse | Select-Object -First 1
    Set-Content -LiteralPath $zeroTrx.FullName '<TestRun><Results></Results></TestRun>'
    Assert-True ((Invoke-Check 'zero') -ne 0) 'A run whose TRX holds no results was accepted.'
    $total = 2 * $small.Count
    Assert-True ((Invoke-Check 'ok' $total) -eq 0) 'A total at the floor was refused.'
    Assert-True ((Invoke-Check 'ok' ($total + 1)) -ne 0) 'A total below the floor was accepted.'
}
finally { Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue }

Write-Host 'Test shard plan checks passed.'
