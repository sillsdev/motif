Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'MotifSurfaceDelta.psm1') -Force

function Assert-True([bool] $Condition, [string] $Message) { if (-not $Condition) { throw $Message } }

# A fixture repository with the same file layout the report reads, committed once per fixture state.
$repo = Join-Path ([System.IO.Path]::GetTempPath()) ("surface-fixture-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $repo | Out-Null
try {
    function Fx { & git -C $repo -c user.name=t -c user.email=t@example.invalid @args | Out-Null; if ($LASTEXITCODE -ne 0) { throw "git $args failed" } }
    function Put([string] $Path, [string] $Text) {
        $full = Join-Path $repo $Path
        New-Item -ItemType Directory -Force -Path (Split-Path $full -Parent) | Out-Null
        Set-Content -LiteralPath $full -Value $Text -Encoding UTF8
    }
    function Write-State([string] $Usage, [string] $Codes, [string] $Tools, [string] $Fields) {
        Put 'tests/SIL.Motif.Tests.Cli/Golden/commands/project.txt' "open: motif open --project <p>$Usage [--json]"
        Put 'src/SIL.Motif.Contract/Commands/Refusals/Refusals.Word.cs' "public static partial class RefusalCodes {`n public const string A = `"word.a`";$Codes`n}"
        Put 'tests/SIL.Motif.Tests.Mcp/Golden/tools/default/_index.json' "[`"motif_open`"$Tools]"
        Put 'tests/SIL.Motif.Tests.Mcp/Golden/tools/default/motif_open.json' '{"name":"motif_open","inputSchema":{"type":"object","properties":{"project":{"type":"string"}}}}'
        Put 'tests/SIL.Motif.Tests.Cli/Golden/open.json' "{`"project`":`"x`",`"items`":[{`"id`":1}]$Fields}"
    }
    Fx init -q -b main
    Write-State '' '' '' ''
    Fx add -A; Fx commit -q -m base
    Fx tag base

    # Acceptance 1: one flag and one refusal code are exactly two items, net +2.
    Write-State ' [--force]' "`n public const string B = `"word.b`";" '' ''
    Fx add -A; Fx commit -q -m 'flag and code'
    Fx tag flag-code
    $d = Get-SurfaceDelta -Repo $repo -Base base -Head flag-code
    Assert-True ($d.Net -eq 2) "Expected net +2, got $($d.Net): $($d.Added -join ' | ')"
    Assert-True ($d.Removed.Count -eq 0) 'Nothing was removed.'
    Assert-True ($d.Added.Count -eq 2 -and ($d.Added -contains 'flag|open --force') -and ($d.Added -contains 'refusal|word.b')) "Wrong items: $($d.Added -join ' | ')"
    $md = Format-SurfaceDelta -Delta $d
    Assert-True ($md -match '\*\*Net \+2\*\*') 'The comment must state the net count.'
    Assert-True ($md -match '<!-- surface-delta -->') 'The comment must carry the sticky marker.'
    Assert-True ($md -match 'open --force' -and $md -match 'word\.b') 'The comment must list both items.'

    # Acceptance 2: no surface touched.
    Put 'README.md' 'docs only'
    Fx add -A; Fx commit -q -m docs
    $d = Get-SurfaceDelta -Repo $repo -Base flag-code -Head HEAD
    Assert-True ($d.Net -eq 0 -and $d.Added.Count -eq 0 -and $d.Removed.Count -eq 0) 'A docs-only change must show no surface.'
    Assert-True ((Format-SurfaceDelta -Delta $d) -match 'No surface change') 'Expected "No surface change".'

    # Removal, a tool, a tool parameter and an output field.
    Write-State '' '' ',"motif_close"' ',"extra":true'
    Put 'tests/SIL.Motif.Tests.Mcp/Golden/tools/default/motif_close.json' '{"name":"motif_close","inputSchema":{"type":"object","properties":{"id":{"type":"string"}}}}'
    Fx add -A; Fx commit -q -m 'tool, field, and the flag and code removed'
    $d = Get-SurfaceDelta -Repo $repo -Base flag-code -Head HEAD
    Assert-True ($d.Removed -contains 'flag|open --force' -and $d.Removed -contains 'refusal|word.b') "Removals missing: $($d.Removed -join ' | ')"
    Assert-True ($d.Added -contains 'tool|default/motif_close' -and $d.Added -contains 'param|default/motif_close.id') "Tool or parameter missing: $($d.Added -join ' | ')"
    Assert-True (@($d.Added | Where-Object { $_ -like 'field|*extra' }).Count -eq 1) 'The new output field must be listed once.'
    $md = Format-SurfaceDelta -Delta $d
    Assert-True ($md -match 'MCP tools') 'The tools category must appear.'

    # A list that grows adds no field: arrays collapse.
    Put 'tests/SIL.Motif.Tests.Cli/Golden/open.json' '{"project":"x","items":[{"id":1},{"id":2},{"id":3}],"extra":true}'
    Fx add -A; Fx commit -q -m 'longer list'
    $d2 = Get-SurfaceDelta -Repo $repo -Base HEAD~1 -Head HEAD
    Assert-True ($d2.Net -eq 0) 'A longer array must not change the surface.'

    # A side without the command list (the old layout) is not compared, in either direction.
    Fx rm -rq 'tests/SIL.Motif.Tests.Cli/Golden/commands'
    Fx commit -q -m 'old layout'
    foreach ($pair in @(@('HEAD', 'base'), @('base', 'HEAD'))) {
        $d = Get-SurfaceDelta -Repo $repo -Base $pair[0] -Head $pair[1]
        Assert-True (-not $d.Comparable -and $d.Added.Count -eq 0 -and $d.Removed.Count -eq 0) "Base $($pair[0]) must not be compared with head $($pair[1])."
        $md = Format-SurfaceDelta -Delta $d
        Assert-True ($md -match 'cannot be compared' -and $md -notmatch '<details>|No surface change') "The comment must only say why: $md"
    }

    # Legacy single-file Golden/commands.txt compares cleanly against per-family Golden/commands/*.txt.
    Put 'tests/SIL.Motif.Tests.Cli/Golden/commands.txt' "open: motif open --project <p> [--json]"
    Fx add -A; Fx commit -q -m 'legacy layout'
    $d = Get-SurfaceDelta -Repo $repo -Base HEAD -Head HEAD~2
    Assert-True ($d.Comparable -and $d.Net -eq 0 -and $d.Added.Count -eq 0 -and $d.Removed.Count -eq 0) "Legacy commands.txt must match per-family commands/: $($d.Added -join ' | ') / $($d.Removed -join ' | ')"

    # A Golden/commands/ directory with no *.txt files is ignored (falls back to legacy or not comparable).
    Put 'tests/SIL.Motif.Tests.Cli/Golden/commands/README.md' 'no txt files here'
    Fx add -A; Fx commit -q -m 'non-txt in commands dir'
    $d = Get-SurfaceDelta -Repo $repo -Base HEAD -Head HEAD~3
    Assert-True ($d.Comparable -and $d.Net -eq 0 -and $d.Added.Count -eq 0 -and $d.Removed.Count -eq 0) "Non-txt file in Golden/commands/ must not hide legacy commands.txt."
    Fx rm -q 'tests/SIL.Motif.Tests.Cli/Golden/commands.txt'
    Fx commit -q -m 'only non-txt in commands dir'
    $d = Get-SurfaceDelta -Repo $repo -Base HEAD -Head HEAD~4
    Assert-True (-not $d.Comparable) 'A Golden/commands/ directory with no *.txt files must not be comparable.'
}
finally {
    Remove-Item -LiteralPath $repo -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host 'MotifSurfaceDelta tests passed.'
