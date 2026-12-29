$ErrorActionPreference = 'Stop'
$checker = Join-Path $PSScriptRoot 'Check-Docs.ps1'
$root = Join-Path ([IO.Path]::GetTempPath()) ('motif-docs-hygiene-' + [guid]::NewGuid())
try {
    New-Item -ItemType Directory -Path (Join-Path $root 'docs/adr') -Force | Out-Null
    & git -C $root init --quiet
    if ($LASTEXITCODE) { throw 'Could not initialize fixture repository.' }
    $adr = Join-Path $root 'docs/adr/0001-first.md'
    Set-Content -LiteralPath $adr -Value "# First`n`n### D1 One`n" -Encoding utf8
    Set-Content -LiteralPath (Join-Path $root 'docs/adr/README.md') -Value '# Crosswalk' -Encoding utf8
    $page = Join-Path $root 'page.md'
    function Check([bool]$shouldPass, [string]$case) {
        & pwsh -NoProfile -File $checker -Root $root | Out-Null
        if (($LASTEXITCODE -eq 0) -ne $shouldPass) { throw "Unexpected result: $case" }
        Write-Host "PASS $case"
    }
    Set-Content $page '[first](docs/adr/0001-first.md#d1-one) and ADR 0001 decision 1' -Encoding utf8
    Check $true 'valid link, anchor and decision'
    Set-Content $page '[missing](missing.md)' -Encoding utf8
    Check $false 'missing file'
    Set-Content $page '![missing](missing.png)' -Encoding utf8
    Check $false 'missing image'
    Set-Content $page '[missing](docs/adr/0001-first.md#absent)' -Encoding utf8
    Check $false 'missing anchor'
    Set-Content $page ('ADR ' + '9999') -Encoding utf8
    Check $false 'unknown ADR'
    Set-Content $page ('ADR ' + '0001 decision 2') -Encoding utf8
    Check $false 'unknown decision'
    Set-Content $page ('ADR ' + '0001 decisions 1 and 2') -Encoding utf8
    Check $false 'unknown subsequent decision'
    Set-Content $page 'ADR 0001' -Encoding utf8
    Set-Content (Join-Path $root 'docs/adr/0001-duplicate.md') '# Duplicate' -Encoding utf8
    Check $false 'duplicate ADR number'
    Remove-Item -LiteralPath (Join-Path $root 'docs/adr/0001-duplicate.md') -Force

    # Release-note fragments under docs/release-notes/unreleased.d/
    $fragDir = Join-Path $root 'docs/release-notes/unreleased.d'
    New-Item -ItemType Directory -Path $fragDir -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $fragDir 'README.md') '# Fragments' -Encoding utf8
    Check $true 'unreleased.d README allowed'
    Set-Content -LiteralPath (Join-Path $fragDir '2691-valid-bullet.md') '- Fixed thing (#2691); see [notes](../0.2.0.md) and [ADR](../../adr/0001-first.md).' -Encoding utf8
    Set-Content -LiteralPath (Join-Path $root 'docs/release-notes/0.2.0.md') '# 0.2.0' -Encoding utf8
    Check $true 'valid bullet fragment'
    Set-Content -LiteralPath (Join-Path $fragDir '2692-valid-heading.md') "## Section`n`nDetails." -Encoding utf8
    Check $true 'valid heading fragment'
    Set-Content -LiteralPath (Join-Path $fragDir '2693-empty.md') "   `n" -Encoding utf8
    Check $false 'empty fragment rejected'
    Remove-Item -LiteralPath (Join-Path $fragDir '2693-empty.md') -Force
    Set-Content -LiteralPath (Join-Path $fragDir '2694-plain.md') 'Plain text without bullet or heading.' -Encoding utf8
    Check $false 'plain fragment rejected'
    Remove-Item -LiteralPath (Join-Path $fragDir '2694-plain.md') -Force
    Set-Content -LiteralPath (Join-Path $fragDir 'BadName.md') '- Uppercase filename.' -Encoding utf8
    Check $false 'uppercase fragment filename rejected'
    Remove-Item -LiteralPath (Join-Path $fragDir 'BadName.md') -Force

    # Assemble-ReleaseNotes.ps1 merges fragments + legacy unreleased.md entries.
    $assembler = Join-Path $PSScriptRoot '../Assemble-ReleaseNotes.ps1'
    $legacy = Join-Path $root 'docs/release-notes/unreleased.md'
    Set-Content -LiteralPath $legacy -Value "# Unreleased`n`n> New PRs add a fragment file under [``unreleased.d/``](unreleased.d/README.md).`n`n- Legacy item." -Encoding utf8
    & pwsh -NoProfile -File $assembler -Version '0.3.0-test' -Root $root | Out-Null
    if ($LASTEXITCODE) { throw 'Assemble-ReleaseNotes.ps1 failed.' }
    $assembled = Get-Content -Raw -LiteralPath (Join-Path $root 'docs/release-notes/0.3.0-test.md')
    if ($assembled -notmatch 'Fixed thing' -or $assembled -notmatch '## Section' -or $assembled -notmatch 'Legacy item') {
        throw "Unexpected assembled release notes: $assembled"
    }
    if ($assembled -notmatch '\[notes\]\(0\.2\.0\.md\)' -or $assembled -notmatch '\[ADR\]\(\.\./adr/0001-first\.md\)') {
        throw "Relative links were not rewritten up one directory: $assembled"
    }
    if (Test-Path -LiteralPath (Join-Path $fragDir '2691-valid-bullet.md')) {
        throw 'Consumed fragment was not removed.'
    }
    Write-Host 'PASS release-note fragment assembly'
}
finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
