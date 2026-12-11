# Helpers for tools/Invoke-ReleaseSmoke.ps1: the parse step of docs/agent-plugin-release-smoke.md.
Set-StrictMode -Version Latest

# The sample grammar the parse step uses: johnml1135/motif-sample-grammars release tam-v0.1.0 (CC BY-SA 4.0).
$script:SampleGrammarUrl = 'https://github.com/johnml1135/motif-sample-grammars/releases/download/tam-v0.1.0/tam-v0.1.0.zip'
$script:SampleGrammarSha256 = '90d18a711bbb6680b7144d356175d056a47ae3b0ecffceb6da197ffa37623fd2'

function Get-SampleGrammarPin {
    [pscustomobject]@{ Url = $script:SampleGrammarUrl; Sha256 = $script:SampleGrammarSha256 }
}

# Checks the archive against the pinned sha256, extracts it into an empty folder and returns the .fwdata path.
function Expand-SampleGrammar {
    param(
        [Parameter(Mandatory)] [string] $Archive,
        [Parameter(Mandatory)] [string] $Destination,
        [string] $ExpectedSha256 = $script:SampleGrammarSha256
    )
    $actual = (Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -cne $ExpectedSha256.ToLowerInvariant()) {
        throw "The sample grammar archive has sha256 $actual, not the pinned $ExpectedSha256."
    }
    if ((Test-Path -LiteralPath $Destination) -and @(Get-ChildItem -LiteralPath $Destination -Force).Count -gt 0) {
        throw "Destination is not empty: $Destination"
    }
    Expand-Archive -LiteralPath $Archive -DestinationPath $Destination
    $project = @(Get-ChildItem -LiteralPath $Destination -Recurse -Filter '*.fwdata')
    if ($project.Count -ne 1) { throw "Expected one .fwdata file in the sample grammar archive, found $($project.Count)." }
    return $project[0].FullName
}

# Reads `motif assess ... --summary --json` output and throws unless every given word was parsed to an accepted reading.
function Assert-ParseSummary {
    param(
        [Parameter(Mandatory)] [string] $Json,
        [Parameter(Mandatory)] [int] $WordCount
    )
    $summary = $Json | ConvertFrom-Json
    $counts = $summary.PSObject.Properties['counts']?.Value
    if ($null -eq $counts) { throw 'The assess output has no counts.' }
    if ($counts.words -ne $WordCount) { throw "Expected $WordCount words measured, got $($counts.words)." }
    foreach ($name in 'noAnalysis', 'capped', 'timedOut', 'skipped') {
        if ($counts.$name -ne 0) { throw "Expected 0 $name words, got $($counts.$name)." }
    }
    if ($counts.analysed -ne $WordCount -or $counts.accepted -ne $WordCount) {
        throw "Expected all $WordCount words analysed and accepted; got analysed $($counts.analysed), accepted $($counts.accepted)."
    }
    return "parsed $WordCount of $WordCount words; assessment $($summary.assessment)"
}

Export-ModuleMember -Function Get-SampleGrammarPin, Expand-SampleGrammar, Assert-ParseSummary
