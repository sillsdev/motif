<#
  .SYNOPSIS
  Fails when a CI run's shards together wrote more to disk than -LimitBytes, the portable package step apart.

  .DESCRIPTION
  Reads each shard's disk-writes.json under -ResultsDirectory. The limit covers everything but the package
  preparation, which CI leaves on its disposable disk. A shard with no record fails too. Writes a shard could not
  count, such as those of a process that outlives its step, only warn: the check then holds what was counted.
#>
param(
    [Parameter(Mandatory)][string] $ResultsDirectory,
    [Parameter(Mandatory)][int] $Shards,
    [Parameter(Mandatory)][long] $LimitBytes
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$records = @(Get-ChildItem -LiteralPath $ResultsDirectory -Filter 'disk-writes.json' -File -Recurse |
    Sort-Object FullName | ForEach-Object {
        [pscustomobject]@{ Shard = $_.Directory.Name; Writes = Get-Content -LiteralPath $_.FullName -Raw | ConvertFrom-Json }
    })

$problems = [Collections.Generic.List[string]]::new()
$warnings = [Collections.Generic.List[string]]::new()
if ($records.Count -ne $Shards) {
    $problems.Add("INCOMPLETE: $($records.Count) of $Shards shards recorded their disk writes; open the log of the shard with no shard-results artifact holding disk-writes.json")
}

$total = [long] 0
$rows = foreach ($record in $records) {
    foreach ($line in @($record.Writes.uncounted)) {
        $warnings.Add("INCOMPLETE: $($record.Shard): $line; make it end with its step (disk-writes.json in artifact $($record.Shard) lists the steps)")
    }
    $total += $record.Writes.grossBytes
    foreach ($row in @($record.Writes.steps)) {
        if ($row.step -match '^portable package preparation( \(incomplete\))?$') { $total -= $row.grossBytes }
        else { [pscustomobject]@{ Bytes = [long] $row.grossBytes; Step = $row.step; Shard = $record.Shard } }
    }
}
$rows = @($rows | Sort-Object Bytes -Descending)

Write-Host ('Disk writes without the package step: {0:N0} bytes over {1} shard(s), limit {2:N0} bytes.' -f $total, $records.Count, $LimitBytes)
if ($total -gt $LimitBytes) {
    $largest = if ($rows) { "; the largest writer is $($rows[0].Step) ($($rows[0].Shard), $('{0:N0}' -f $rows[0].Bytes) bytes); compare disk-writes.json in artifact $($rows[0].Shard), which lists bytes by step (#2014)" }
    $problems.Add(("the run wrote {0:N0} bytes, over the limit of {1:N0} bytes{2}" -f $total, $LimitBytes, $largest))
}
Write-Host '      bytes  shard            step'
foreach ($row in $rows | Where-Object Bytes -ge 50000) { Write-Host ('  {0,9:N0}  {1,-15}  {2}' -f $row.Bytes, $row.Shard, $row.Step) }
foreach ($warning in $warnings) { Write-Host "::warning::$warning" }
if ($problems.Count -eq 0) { exit 0 }

foreach ($problem in $problems) { Write-Host "::error::$problem" }
exit 1
