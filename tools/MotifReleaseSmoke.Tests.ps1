Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'MotifReleaseSmoke.psm1') -Force

function Assert-Refused {
    param([scriptblock] $Action, [string] $Reason)
    $failure = $null
    try { & $Action } catch { $failure = $_.Exception.Message }
    if ($null -eq $failure -or -not $failure.Contains($Reason)) {
        throw "Expected refusal containing '$Reason'; got '$failure'."
    }
}

function New-Summary {
    param([int] $Words = 5, [int] $Analysed = 5, [int] $Accepted = 5, [int] $NoAnalysis = 0, [int] $Capped = 0)
    @{ counts = @{ words = $Words; analysed = $Analysed; noAnalysis = $NoAnalysis; timedOut = 0; capped = $Capped; skipped = 0; accepted = $Accepted; guessOnly = 0 }
       assessment = 'assessment/AaJnUBrZ93RPIUVzXcJlDw' } | ConvertTo-Json -Depth 4
}

$ok = Assert-ParseSummary -Json (New-Summary) -WordCount 5
if (-not $ok.Contains('parsed 5 of 5')) { throw "Unexpected success text: $ok" }
Assert-Refused { Assert-ParseSummary -Json (New-Summary -Words 4) -WordCount 5 } 'Expected 5 words measured'
Assert-Refused { Assert-ParseSummary -Json (New-Summary -Analysed 4 -Accepted 4 -NoAnalysis 1) -WordCount 5 } 'Expected 0 noAnalysis'
Assert-Refused { Assert-ParseSummary -Json (New-Summary -Accepted 3) -WordCount 5 } 'analysed and accepted'
Assert-Refused { Assert-ParseSummary -Json '{}' -WordCount 5 } 'no counts'

$wordsFile = Join-Path $PSScriptRoot 'ReleaseSmoke/tam-words.txt'
$words = @(Get-Content -LiteralPath $wordsFile -Encoding utf8 | Where-Object { $_.Trim() })
if ($words.Count -ne 5) { throw "Expected 5 smoke words, found $($words.Count)." }

$root = Join-Path ([IO.Path]::GetTempPath()) ('motif-release-smoke-test-' + [Guid]::NewGuid().ToString('N'))
try {
    $source = Join-Path $root 'src/tam/project'
    New-Item -ItemType Directory -Force -Path $source | Out-Null
    Set-Content -LiteralPath (Join-Path $source 'tam.fwdata') -Value 'x'
    $archive = Join-Path $root 'tam.zip'
    Compress-Archive -Path (Join-Path $root 'src/tam') -DestinationPath $archive
    $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
    $project = Expand-SampleGrammar -Archive $archive -Destination (Join-Path $root 'out') -ExpectedSha256 $hash
    if (-not $project.EndsWith('tam.fwdata')) { throw "Unexpected project path $project." }
    Assert-Refused { Expand-SampleGrammar -Archive $archive -Destination (Join-Path $root 'out2') } 'not the pinned'
    Assert-Refused { Expand-SampleGrammar -Archive $archive -Destination (Join-Path $root 'out') -ExpectedSha256 $hash } 'not empty'
}
finally { Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue }

if ((Get-SampleGrammarPin).Sha256 -notmatch '^[0-9a-f]{64}$') { throw 'The pinned sha256 is not 64 lowercase hex digits.' }
Write-Host 'MotifReleaseSmoke tests passed.'
