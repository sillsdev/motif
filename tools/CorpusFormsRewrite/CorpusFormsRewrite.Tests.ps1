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
        'H forms --where "tokens > 2" --at baseline',
        'M query --corpus a.tsv forms where "change = gained" --grammar g.fwdata --limit 5',
        'M query --corpus a.tsv --project P --at baseline forms --group-by readings --sum tokens --json',
        'M query forms --corpus a.tsv --where "tokens > 0" --out r.jsonl --force',
        'M query --json --corpus a.tsv --at P --vs baseline forms where "signature ~ x" --limit 300000 > rows.txt',
        'M query corpus --corpus a.tsv forms --at P',
        'M query --corpus a.tsv forms --at P --by-morph',
        'M query forms --at P --where "tokens > 0"',
        'M query --corpus a.tsv --corpus b.tsv forms --at P',
        'M query pairs --corpus a.tsv --where "x" forms',
        'M query --corpus a.tsv forms --group-by readings --write-words w.txt --at P',
        '# M query --corpus a.tsv forms --write-words \\<file> --at P',
        'M query --corpus a.tsv forms --where "realizes(a/b, attested)" --at P --by-morph',
        '$H $M query --corpus a.tsv forms --where ''morph(VOC)'' --grammar g.fwdata --project P --group-by readings --sum tokens > v.out 2>&1',
        '$H $M query --corpus a.tsv forms --where ''morph(VOC)'' --grammar g.fwdata --project P --count-by morph-seq --limit 150 > m.out 2>&1',
        'M query --corpus a.tsv forms --where "tokens > 5" --at P --out rows.jsonl --force --limit 300000',
        'M query --corpus a.tsv forms where "seq(entry:E, SM, adjacent=true)" --group-by readings --sum tokens --write-words w.txt --with-counts --force --grammar g.fwdata'
    )
    Set-Content -LiteralPath $script -Value $lines
    $before = Get-Content -LiteralPath $script -Raw

    $diff = (& dotnet run $tool -- $root 2>$null) -join "`n"
    Assert-True ((Get-Content -LiteralPath $script -Raw) -eq $before) 'a dry run edits nothing'
    Assert-True ($diff.Contains('--- a/calls.sh')) 'the dry run prints a unified diff'

    $unhandled = (& dotnet run $tool -- $root --apply 2>&1 | Where-Object { $_ -is [System.Management.Automation.ErrorRecord] }) -join "`n"
    $after = Get-Content -LiteralPath $script
    Assert-True ($after[0] -eq 'M query words --in corpus:a.tsv,b.tsv --at file:g.fwdata --vs file:b.fwdata --group change.kind --json') "old flags are renamed: $($after[0])"
    Assert-True ($after[1] -eq 'M query words --in corpus:a.tsv --where "change.kind = gained" --at P --vs baseline --out w.txt --force --format words --select form,tokens') "write-words becomes out: $($after[1])"
    Assert-True ($after[2] -eq 'M query words --in corpus:a.tsv --where "tokens > 0" --at P --vs baseline --out rows.jsonl --force --json --format jsonl') "out keeps jsonl and drops the limit: $($after[2])"
    Assert-True ($after[3] -eq 'M query words --in corpus:a.tsv --at P --vs baseline --out rows.txt --format jsonl --force') "rows beyond 200 on standard output become out: $($after[3])"
    Assert-True ($after[4] -eq 'M query words --in corpus:a.tsv --where "tokens > 1" --sample 5:7 --vs approved:ok.jsonl --limit 100') "sample, seed and approved: $($after[4])"
    Assert-True ($after[5] -eq "M query words --in corpus:a.tsv --group cause,cause.detail --at P --where 'readings > 1'") "group-by cause: $($after[5])"
    Assert-True ($after[6] -eq "M query words --in corpus:a.tsv --group morph-seq --at P --where 'readings > 0'") "count-by morph-seq: $($after[6])"
    Assert-True ($after[7] -eq 'H(){ M query words --in corpus:a.tsv "$@" --project P; }') "a wrapper function is rewritten: $($after[7])"
    Assert-True ($after[8] -eq 'H --where "tokens > 2" --at baseline --limit 100') "and its caller: $($after[8])"
    Assert-True ($after[9] -eq 'M query words --in corpus:a.tsv --where "change.kind = gained" --at file:g.fwdata --limit 5') "subject after the corpus flag, where W positional: $($after[9])"
    Assert-True ($after[10] -eq 'M query words --in corpus:a.tsv --project P --at baseline --group readings --json') "flags before the subject: $($after[10])"
    Assert-True ($after[11] -eq 'M query words --in corpus:a.tsv --where "tokens > 0" --out r.jsonl --force --format jsonl') "subject before the corpus flag: $($after[11])"
    Assert-True ($after[12] -eq 'M query words --json --in corpus:a.tsv --at P --vs baseline --where "signatures ~ x" --out rows.txt --format jsonl --force') "a leading switch and a big limit to a file: $($after[12])"
    Assert-True ($after[13] -eq 'M query words --in corpus:a.tsv --at P --limit 100') "corpus word before a flag: $($after[13])"
    Assert-True ($after[14] -eq $lines[14]) 'by-morph without a realizes where is left alone'
    Assert-True ($after[15] -eq $lines[15]) 'query forms without --corpus is the Trial query, never touched'
    Assert-True ($after[16] -eq $lines[16]) 'a repeated --corpus is left alone'
    Assert-True ($after[17] -eq $lines[17]) 'query pairs is not a forms call'
    Assert-True ($after[18] -eq $lines[18]) 'group-by with write-words is left alone'
    Assert-True ($after[19] -eq $lines[19]) 'a flag value running into a placeholder is left alone'
    Assert-True ($after[20] -eq 'M query words --in corpus:a.tsv --where "realizes(a/b, attested)" --at P --group realizes') "by-morph with realizes: $($after[20])"
    Assert-True ($after[21] -eq '$H $M query words --in corpus:a.tsv --where ''morph(VOC)'' --at file:g.fwdata --project P --group readings > v.out 2>&1') "group-by readings --sum tokens with a morph where: $($after[21])"
    Assert-True ($after[22] -eq '$H $M query words --in corpus:a.tsv --where ''morph(VOC)'' --at file:g.fwdata --project P --group morph-seq --limit 150 > m.out 2>&1') "count-by morph-seq with a morph where: $($after[22])"
    Assert-True ($after[23] -eq 'M query words --in corpus:a.tsv --where "tokens > 5" --at P --out rows.jsonl --force --format jsonl') "out, force and a big limit: $($after[23])"
    Assert-True ($after[24] -eq $lines[24]) 'group-by readings with write-words in one call is left for two calls'
    Assert-True ($unhandled -match 'calls found 22, rewritten 17') "counts: $unhandled"
    Assert-True ($unhandled -match 'note: --limit dropped') 'dropping --limit with --out is said'
    $noteLines = @($unhandled -split "`n" | Where-Object { $_ -match 'calls\.sh:\d+: note: stdout keys renamed: matched->total, baselineInfo->vsInfo, rowsWritten->out' })
    Assert-True ($noteLines.Count -eq 4) "one note per rewritten --json call (lines 1, 3, 11, 13): $($noteLines.Count)"
    Assert-True (@($noteLines | Where-Object { $_ -match 'calls\.sh:(2|4|5|8|9|10|12|14):' }).Count -eq 0) 'calls without --json get no note'
    Assert-True ($noteLines[0] -match '> F\.summary\.json') 'the note says to capture stdout'
    Write-Host 'CorpusFormsRewrite tests passed'
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
