Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# A dry run edits nothing, --apply rewrites by the table, and a call with no equivalent is left alone.
$tool = Join-Path $PSScriptRoot 'rewrite-corpus-forms-calls.cs'
$root = Join-Path ([IO.Path]::GetTempPath()) "motif-corpus-forms-rewrite-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $root | Out-Null
try {
    function Assert-True($condition, [string] $message) { if (-not $condition) { throw "FAILED: $message" } }
    $script = Join-Path $root 'calls.sh'
    $lines = @(
        'M query corpus forms --corpus a.tsv,b.tsv forms --grammar g.fwdata --baseline-grammar b.fwdata --group-by change --sum tokens --json',
        'M query corpus forms --corpus a.tsv forms where "change = gained" --at P --vs baseline --write-words w.txt --with-counts --force --limit 5',
        'M query corpus forms --corpus a.tsv --where "tokens > 0" --at P --vs baseline --out rows.jsonl --force --limit 300000 --json',
        'M query corpus forms --corpus a.tsv forms --at P --vs baseline --limit 300000 > rows.txt',
        'M query corpus forms --corpus a.tsv forms --where "tokens > 1" --sample 5 --seed 7 --approved ok.jsonl',
        'M query corpus forms --corpus a.tsv forms --group-by cause --at P',
        'M query corpus forms --corpus a.tsv forms --count-by morph-seq --at P',
        'H(){ M query corpus forms --corpus a.tsv "$@" --project P; }',
        'H forms --where "tokens > 2" --at baseline'
    )
    Set-Content -LiteralPath $script -Value $lines
    $before = Get-Content -LiteralPath $script -Raw

    $diff = (& dotnet run $tool -- $root 2>$null) -join "`n"
    Assert-True ((Get-Content -LiteralPath $script -Raw) -eq $before) 'a dry run edits nothing'
    Assert-True ($diff.Contains('--- a/calls.sh')) 'the dry run prints a unified diff'

    & dotnet run $tool -- $root --apply 2>$null | Out-Null
    $after = Get-Content -LiteralPath $script
    Assert-True ($after[0] -eq 'M query words --in corpus:a.tsv,b.tsv --at file:g.fwdata --vs file:b.fwdata --group change.kind --json') "old flags are renamed: $($after[0])"
    Assert-True ($after[1] -eq 'M query words --in corpus:a.tsv --where "change.kind = gained" --at P --vs baseline --out w.txt --force --format words --select form,tokens') "write-words becomes out: $($after[1])"
    Assert-True ($after[2] -eq 'M query words --in corpus:a.tsv --where "tokens > 0" --at P --vs baseline --out rows.jsonl --force --json --format jsonl') "out keeps jsonl and drops the limit: $($after[2])"
    Assert-True ($after[3] -eq 'M query words --in corpus:a.tsv --at P --vs baseline --out rows.txt --format jsonl --force') "rows beyond 200 on standard output become out: $($after[3])"
    Assert-True ($after[4] -eq 'M query words --in corpus:a.tsv --where "tokens > 1" --sample 5:7 --vs approved:ok.jsonl --limit 100') "sample, seed and approved: $($after[4])"
    Assert-True ($after[5] -eq $lines[5]) 'group-by cause is left alone'
    Assert-True ($after[6] -eq $lines[6]) 'count-by is left alone'
    Assert-True ($after[7] -eq 'H(){ M query words --in corpus:a.tsv "$@" --project P; }') "a wrapper function is rewritten: $($after[7])"
    Assert-True ($after[8] -eq 'H --where "tokens > 2" --at baseline --limit 100') "and its caller: $($after[8])"
    Write-Host 'CorpusFormsRewrite tests passed'
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
