# Offline standalone tests for MotifCompareBuilds.psm1 and Compare-Builds.ps1 (ADR 0050, ADR 0053).
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $PSScriptRoot 'MotifCompareBuilds.psm1') -Force

$script:passed = 0
$script:failed = 0

function Assert-Equal {
    param($Expected, $Actual, [string] $Message)
    if ($Expected -ne $Actual) {
        throw "$Message Expected '$Expected', got '$Actual'."
    }
}

function Assert-True {
    param([bool] $Condition, [string] $Message)
    if (-not $Condition) { throw $Message }
}

function Assert-Contains {
    param([string] $Text, [string] $Substring, [string] $Message)
    if (-not $Text.Contains($Substring, [StringComparison]::Ordinal)) {
        throw "$Message Expected text to contain '$Substring'. Got:`n$Text"
    }
}

function Assert-NotContains {
    param([string] $Text, [string] $Substring, [string] $Message)
    if ($Text.Contains($Substring, [StringComparison]::Ordinal)) {
        throw "$Message Expected text NOT to contain '$Substring'. Got:`n$Text"
    }
}

function Invoke-Test {
    param([Parameter(Mandatory)][string] $Name, [Parameter(Mandatory)][scriptblock] $Body)
    try {
        & $Body
        $script:passed++
        Write-Host "PASS: $Name" -ForegroundColor Green
    }
    catch {
        $script:failed++
        Write-Host "FAIL: $Name -> $($_.Exception.Message)" -ForegroundColor Red
    }
}

$compareScript = Join-Path $PSScriptRoot 'Compare-Builds.ps1'
$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ("motif-compare-tests-" + [guid]::NewGuid().ToString('N'))

try {
    New-Item -ItemType Directory -Force -Path $tempRoot | Out-Null

    Invoke-Test 'job catalog covers compose, check, trial, apply, report in small and large variants' {
        $catalog = @(Get-MotifComparisonJobCatalog)
        Assert-Equal 10 $catalog.Count 'Catalog should contain 10 fixed jobs.'
        foreach ($op in @('compose', 'check', 'trial', 'apply', 'report')) {
            foreach ($size in @('small', 'large')) {
                $match = @($catalog | Where-Object { $_.Operation -eq $op -and $_.Size -eq $size })
                Assert-Equal 1 $match.Count "Catalog must contain exactly one '$op' '$size' job."
            }
        }
        $composeSmall = @($catalog | Where-Object Name -eq 'compose-small')[0]
        $composeLarge = @($catalog | Where-Object Name -eq 'compose-large')[0]
        Assert-True ($composeLarge.EntryCount -gt $composeSmall.EntryCount) 'Large compose job must be larger than small.'
        $checkSmall = @($catalog | Where-Object Name -eq 'check-small')[0]
        $checkLarge = @($catalog | Where-Object Name -eq 'check-large')[0]
        Assert-True ($checkLarge.WordCount -gt $checkSmall.WordCount) 'Large check job must check more words than small.'
    }

    Invoke-Test 'normalization ignores timestamps, GUIDs, paths, timings, and digests while keeping semantics' {
        $old = @{
            verdict = 'green'
            completedUtc = '2026-12-01T10:00:00Z'
            jobId = '11111111-1111-1111-1111-111111111111'
            seconds = 4.2
            megabytesWritten = 12.5
            phases = @(@{ name = 'parse-after'; seconds = 3.1; counts = @{ parserProcesses = 4; wordsParsed = 100 } })
            wordResults = @(
                @{ word = 'kata'; readings = @('kat:cut + -a:sg') }
                @{ word = 'lupa'; readings = @('lup:forget + -a:sg') }
            )
            note = 'saved to /tmp/run-old/project.fwdata at 2026-12-01T10:00:00Z id 11111111-1111-1111-1111-111111111111'
        }
        $new = @{
            verdict = 'green'
            completedUtc = '2026-12-02T15:30:45+02:00'
            jobId = '22222222-2222-2222-2222-222222222222'
            seconds = 1.9
            megabytesWritten = 3.2
            phases = @(@{ name = 'parse-after'; seconds = 1.1; counts = @{ parserProcesses = 2; wordsParsed = 50 } })
            wordResults = @(
                @{ word = 'kata'; readings = @('kat:cut + -a:sg') }
                @{ word = 'lupa'; readings = @('lup:forget + -a:sg') }
            )
            note = 'saved to /tmp/run-new/project.fwdata at 2026-12-02T15:30:45+02:00 id 22222222-2222-2222-2222-222222222222'
        }
        $cmp = Compare-MotifJobResults -OldResult $old -NewResult $new -KnownPaths @('/tmp/run-old', '/tmp/run-new')
        Assert-Equal 'same' $cmp.verdict 'Volatile differences must normalize to same.'
        Assert-Equal $false $cmp.hasDifference 'No semantic difference should be recorded.'
        Assert-Equal $cmp.oldDigest $cmp.newDigest 'Normalized digests must match.'
    }

    Invoke-Test 'AvailableTrialResult volatile keys are stripped and report sections/page rows extracted' {
        $oldTrial = @{
            state = 'report'
            gate = @{ state = 'green'; reason = 'all green' }
            totalSeconds = 12.3
            parserWaitSeconds = 1.4
            beforeParsedAgain = 'cache expired'
            latestWorkingSetTrial = 'ws-old'
            report = @{
                reportId = 'rep-old'
                reportDigest = 'sha256:aaa'
                judgedUtc = '2027-01-01T00:00:00Z'
                stoppedProjectArg = '/tmp/old/proj.fwdata'
                pins = @{
                    projectKey = 'pk-old'
                    proposalId = 'prop-old'
                    trialJobId = 'job-old'
                    evidenceManifestDigest = 'ev-old'
                    setsDigest = 'sets-old'
                    expectationsDigest = 'exp-old'
                    warningCheckIds = @{ dropped = 'wc-1' }
                }
                sections = @(
                    @{
                        id = 'changed'
                        scopeDigest = 'scope-old'
                        links = @(@{ action = 'page' })
                        groups = @(
                            @{
                                cause = 'gained'
                                link = @{ action = 'page' }
                                samples = @(
                                    @{ word = 'talo'; after = @{ completion = 'complete'; observedReadingCount = 1 } }
                                )
                            }
                        )
                    }
                )
                page = @{
                    filterDigest = 'filt-old'
                    nextCursor = 'cur-old'
                    items = @(
                        @{ word = 'kivi'; after = @{ completion = 'complete'; observedReadingCount = 2 } }
                    )
                }
            }
        }
        $newTrial = @{
            state = 'report'
            gate = @{ state = 'green'; reason = 'all green' }
            totalSeconds = 4.5
            parserWaitSeconds = 0.2
            beforeParsedAgain = $null
            latestWorkingSetTrial = 'ws-new'
            report = @{
                reportId = 'rep-new'
                reportDigest = 'sha256:bbb'
                judgedUtc = '2027-01-02T00:00:00Z'
                stoppedProjectArg = '/tmp/new/proj.fwdata'
                pins = @{
                    projectKey = 'pk-new'
                    proposalId = 'prop-new'
                    trialJobId = 'job-new'
                    evidenceManifestDigest = 'ev-new'
                    setsDigest = 'sets-new'
                    expectationsDigest = 'exp-new'
                    warningCheckIds = @{ dropped = 'wc-2' }
                }
                sections = @(
                    @{
                        id = 'changed'
                        scopeDigest = 'scope-new'
                        links = @(@{ action = 'page-2' })
                        groups = @(
                            @{
                                cause = 'gained'
                                link = @{ action = 'page-2' }
                                samples = @(
                                    @{ word = 'talo'; after = @{ completion = 'complete'; observedReadingCount = 1 } }
                                )
                            }
                        )
                    }
                )
                page = @{
                    filterDigest = 'filt-new'
                    nextCursor = 'cur-new'
                    items = @(
                        @{ word = 'kivi'; after = @{ completion = 'complete'; observedReadingCount = 2 } }
                    )
                }
            }
        }
        $norm = ConvertTo-MotifNormalizedResult -Result $oldTrial
        Assert-Equal 'green' $norm.verdict 'Gate state should be extracted from AvailableTrialResult.'
        Assert-Equal 2 $norm.words.Count 'Words should be extracted from report.sections and report.page.'
        Assert-True ($norm.words -contains 'talo' -and $norm.words -contains 'kivi') 'Both report words must be extracted.'
        $cmp = Compare-MotifJobResults -OldResult $oldTrial -NewResult $newTrial
        Assert-Equal 'same' $cmp.verdict 'Volatile AvailableTrialResult fields must normalize to same.'
        Assert-Equal $false $cmp.hasDifference 'No diff expected when only volatile AvailableTrialResult fields differ.'

        $changedReading = ConvertFrom-Json ($newTrial | ConvertTo-Json -Depth 12) -AsHashtable
        $changedReading.report.page.items[0].after.observedReadingCount = 3
        $diffCmp = Compare-MotifJobResults -OldResult $oldTrial -NewResult $changedReading
        Assert-Equal 'worse' $diffCmp.verdict 'Reading count change in report.page must be detected.'
        Assert-Contains $diffCmp.summary 'readings differ' 'Summary must report reading diff.'
    }

    Invoke-Test 'CheckResponse verdict is derived from serialized fields without verdict property' {
        $greenCheck = @{
            comparedWith = 'baseline'
            words = 10
            stoppedParsing = @{ total = 0; rows = @() }
            lostApproved = @{ total = 0; rows = @() }
            never = @{ named = 1; judged = 1; parsing = @(); unknown = @() }
            unknown = @{ total = 0; rows = @() }
            hold = $null
            droppedGrammar = @{ checked = $true; checkNotNeeded = $false; introduced = @() }
        }
        Assert-Equal 'green' (ConvertTo-MotifNormalizedResult -Result $greenCheck).verdict 'Clean check must derive green.'

        $lossCheck = ConvertFrom-Json ($greenCheck | ConvertTo-Json -Depth 8) -AsHashtable
        $lossCheck.stoppedParsing = @{ total = 1; rows = @(@{ word = 'sana'; readings = @() }) }
        Assert-Equal 'loss' (ConvertTo-MotifNormalizedResult -Result $lossCheck).verdict 'stoppedParsing>0 must derive loss.'

        $droppedCheck = ConvertFrom-Json ($greenCheck | ConvertTo-Json -Depth 8) -AsHashtable
        $droppedCheck.droppedGrammar.introduced = @(@{ kind = 'rule' })
        Assert-Equal 'dropped-grammar' (ConvertTo-MotifNormalizedResult -Result $droppedCheck).verdict 'introduced dropped grammar must derive dropped-grammar.'

        $unmeasuredCheck = ConvertFrom-Json ($greenCheck | ConvertTo-Json -Depth 8) -AsHashtable
        $unmeasuredCheck.unknown = @{ total = 2; rows = @() }
        Assert-Equal 'unmeasured' (ConvertTo-MotifNormalizedResult -Result $unmeasuredCheck).verdict 'unknown>0 must derive unmeasured.'

        $cmp = Compare-MotifJobResults -OldResult $greenCheck -NewResult $lossCheck
        Assert-Equal 'worse' $cmp.verdict 'green -> loss check must be worse.'
    }

    Invoke-Test 'result difference forces worse before speed and appears first in formatted output' {
        $old = @{
            verdict = 'green'
            wordResults = @(@{ word = 'baba'; readings = @('bab:father + -a:sg') })
            wordsParsed = 100
        }
        $new = @{
            verdict = 'loss'
            wordResults = @(@{ word = 'baba'; readings = @('bab:wrong + -a:sg') })
            wordsParsed = 20
        }
        $resultsCmp = Compare-MotifJobResults -OldResult $old -NewResult $new
        Assert-Equal 'worse' $resultsCmp.verdict 'Result difference must be worse.'
        Assert-True ($resultsCmp.summary -match 'verdict') 'Summary should mention verdict difference.'
        Assert-True ($resultsCmp.summary -match 'readings') 'Summary should mention reading difference.'

        $workCmp = Compare-MotifWorkCounters -OldCounters @{ wordsParsed = 100 } -NewCounters @{ wordsParsed = 20 }
        Assert-Equal 'better' $workCmp.verdict 'Fewer words parsed should be better on work.'

        $timeCmp = Get-MotifPairedTimingVerdict -OldValues @(10.0, 10.1, 9.9) -NewValues @(2.0, 2.1, 1.9) -Metric 'seconds'
        $rssCmp = Get-MotifPairedTimingVerdict -OldValues @(100MB, 100MB, 100MB) -NewValues @(50MB, 50MB, 50MB) -Metric 'peakRssBytes'
        Assert-Equal 'better' $timeCmp.verdict 'Faster run should be better on time.'
        Assert-Equal 'better' $rssCmp.verdict 'Lower RSS should be better on rss.'

        $jobEntry = [ordered]@{ name = 'trial-small'; operation = 'trial'; size = 'small'; results = $resultsCmp; work = $workCmp; time = $timeCmp; rss = $rssCmp }
        $overall = Get-MotifOverallVerdict -JobComparisons @($jobEntry)
        Assert-Equal 'worse' $overall.verdict 'A faster wrong answer must be overall worse.'

        $report = [ordered]@{
            timestampUtc = '2027-01-02T00:00:00Z'; oldLabel = 'old'; newLabel = 'new'
            privateProject = $false; rounds = 3; verdict = $overall.verdict
            results = $overall.results; work = $overall.work; time = $overall.time; rss = $overall.rss
            resultChangeAllowed = $false; allowReason = $null; trendLine = $null; jobs = @($jobEntry)
        }
        $text = Format-MotifComparisonReport -Report $report
        $idxResults = $text.IndexOf('1. Results:', [StringComparison]::Ordinal)
        $idxWork = $text.IndexOf('2. Counted work:', [StringComparison]::Ordinal)
        $idxTime = $text.IndexOf('3. Time and peak memory', [StringComparison]::Ordinal)
        Assert-True ($idxResults -ge 0 -and $idxResults -lt $idxWork -and $idxWork -lt $idxTime) `
            'Report must show Results before Counted work and Time/RSS.'
    }

    Invoke-Test 'AllowResultChange names intended reason and lets work/time decide verdict' {
        $old = @{ verdict = 'green'; wordResults = @(@{ word = 'pato'; readings = @('pat:duck') }) }
        $new = @{ verdict = 'green'; wordResults = @(@{ word = 'pato'; readings = @('pat:bird') }) }
        $reason = 'intended gloss fix'
        $resultsCmp = Compare-MotifJobResults -OldResult $old -NewResult $new -AllowResultChange $reason
        Assert-Equal 'same' $resultsCmp.verdict 'Allowed result change must not force worse.'
        Assert-Equal $true $resultsCmp.allowedChange 'allowedChange flag must be true.'
        Assert-Contains $resultsCmp.summary $reason 'Summary must name the AllowResultChange reason.'

        $workCmp = Compare-MotifWorkCounters -OldCounters @{ parserProcesses = 8 } -NewCounters @{ parserProcesses = 4 }
        $timeCmp = Get-MotifPairedTimingVerdict -OldValues @(5.0, 5.0, 5.0) -NewValues @(5.0, 5.0, 5.0) -Metric 'seconds'
        $rssCmp = Get-MotifPairedTimingVerdict -OldValues @(50MB, 50MB, 50MB) -NewValues @(50MB, 50MB, 50MB) -Metric 'peakRssBytes'
        $jobEntry = [ordered]@{ name = 'trial-small'; operation = 'trial'; size = 'small'; results = $resultsCmp; work = $workCmp; time = $timeCmp; rss = $rssCmp }
        $overall = Get-MotifOverallVerdict -JobComparisons @($jobEntry) -AllowResultChange $reason
        Assert-Equal 'better' $overall.verdict 'With allowed result change and less work, overall should be better.'
        Assert-Equal $reason $overall.allowReason 'Overall verdict must keep the allow reason.'

        $report = [ordered]@{
            timestampUtc = '2027-01-02T00:00:00Z'; oldLabel = 'v1'; newLabel = 'v2'
            privateProject = $false; rounds = 3; verdict = $overall.verdict
            results = $overall.results; work = $overall.work; time = $overall.time; rss = $overall.rss
            resultChangeAllowed = $true; allowReason = $reason; trendLine = $null; jobs = @($jobEntry)
        }
        $trend = Format-MotifTrendLine -Report $report
        Assert-Contains $trend "allowed=$reason" 'Trend line must record the allowed result change reason.'
    }

    Invoke-Test 'work counter extraction reads exact Motif counter names and cost lines' {
        $trialJson = @{
            timings = @{ projectLoads = 2 }
            phases = @(
                @{ name = 'parse-before'; counts = @{ parserProcesses = 3; wordsParsed = 40; wordsScreened = 80; screenQueries = 4 } }
                @{ name = 'parse-after'; counts = @{ parserProcesses = 2; wordsParsed = 30; wordsScreened = 20; screenQueries = 1 } }
                @{ name = 'report-publish'; counts = @{ rows = 15; statements = 30; casesRead = 12; readingsBuilt = 25 } }
            )
            recordsRead = 120
            recordsWritten = 15
            bytesWritten = 4096
        }
        $stdout = 'cost: trial projectLoads=9 grammarExports=1 keptBytes=1250000 parserProcesses=99'
        $counters = Get-MotifWorkCounters -Result $trialJson -StdOut $stdout
        Assert-Equal 2 $counters.projectLoads 'timings.projectLoads takes precedence over fallback cost line.'
        Assert-Equal 1 $counters.grammarExports 'grammarExports should be parsed from cost line.'
        Assert-Equal 1250000 $counters.keptBytes 'keptBytes should be parsed from cost line.'
        Assert-Equal 5 $counters.parserProcesses 'parserProcesses should sum across phases.'
        Assert-Equal 70 $counters.wordsParsed 'wordsParsed should sum across phases.'
        Assert-Equal 100 $counters.wordsScreened 'wordsScreened should sum across phases.'
        Assert-Equal 5 $counters.screenQueries 'screenQueries should sum across phases.'
        Assert-Equal 15 $counters.rows 'rows should come from report-publish phase counts.'
        Assert-Equal 30 $counters.statements 'statements should come from report-publish phase counts.'
        Assert-Equal 12 $counters.casesRead 'casesRead should come from report-publish phase counts.'
        Assert-Equal 25 $counters.readingsBuilt 'readingsBuilt should come from report-publish phase counts.'
        Assert-Equal 120 $counters.recordsRead 'recordsRead should be extracted.'
        Assert-Equal 15 $counters.recordsWritten 'recordsWritten should be extracted.'
        Assert-Equal 4096 $counters.bytesWritten 'bytesWritten should be extracted.'

        $checkJson = @{
            words = 25
            wordsParsedBefore = 10
            wordsParsedAfter = 15
            wordsReusedBefore = 5
            megabytesWritten = 1.5
            parserWork = @{ before = 1000; after = 900 }
        }
        $cc = Get-MotifWorkCounters -Result $checkJson
        Assert-Equal 10 $cc.wordsParsedBefore 'wordsParsedBefore extracted.'
        Assert-Equal 15 $cc.wordsParsedAfter 'wordsParsedAfter extracted.'
        Assert-Equal 25 $cc.wordsParsed 'wordsParsed summed from before+after.'
        Assert-Equal 5 $cc.wordsReusedBefore 'wordsReusedBefore extracted.'
        Assert-Equal 1.5 $cc.megabytesWritten 'megabytesWritten extracted.'
        Assert-Equal 1000 $cc.parserWorkBefore 'parserWork.before extracted.'
        Assert-Equal 900 $cc.parserWorkAfter 'parserWork.after extracted.'
    }

    Invoke-Test 'work counter comparison reports better, same, worse, and notCompared' {
        $same = Compare-MotifWorkCounters -OldCounters @{ parserProcesses = 4; keptBytes = 100 } -NewCounters @{ parserProcesses = 4; keptBytes = 100 }
        Assert-Equal 'same' $same.verdict 'Equal counters must be same.'

        $better = Compare-MotifWorkCounters -OldCounters @{ parserProcesses = 8; wordsParsed = 100 } -NewCounters @{ parserProcesses = 4; wordsParsed = 100 }
        Assert-Equal 'better' $better.verdict 'Strictly fewer work should be better.'

        $worse = Compare-MotifWorkCounters -OldCounters @{ parserProcesses = 4; wordsParsed = 100; onlyOld = 1 } -NewCounters @{ parserProcesses = 5; wordsParsed = 50; onlyNew = 2 }
        Assert-Equal 'worse' $worse.verdict 'Any increased work counter makes work worse.'
        Assert-Equal 2 @($worse.notCompared).Count 'One-sided counters must be listed as notCompared.'
    }

    Invoke-Test 'interleaved schedule alternates old and new order across rounds' {
        $sched = @(Get-MotifInterleavedSchedule -Rounds 4)
        Assert-Equal 4 $sched.Count 'Schedule must contain 4 rounds.'
        Assert-Equal 'old,new' ($sched[0].Order -join ',') 'Round 1 runs old then new.'
        Assert-Equal 'new,old' ($sched[1].Order -join ',') 'Round 2 runs new then old.'
        Assert-Equal 'old,new' ($sched[2].Order -join ',') 'Round 3 runs old then new.'
        Assert-Equal 'new,old' ($sched[3].Order -join ',') 'Round 4 runs new then old.'
    }

    Invoke-Test 'paired timing verdict returns cannot tell when noisy, better/worse when clear, same when identical' {
        $noisy = Get-MotifPairedTimingVerdict -OldValues @(10.0, 14.0, 11.0) -NewValues @(13.0, 10.0, 12.0) -Metric 'seconds'
        Assert-Equal 'cannot tell' $noisy.verdict 'Noisy runs must return cannot tell.'

        $driftingSpeedup = Get-MotifPairedTimingVerdict -OldValues @(10.0, 12.0, 14.0) -NewValues @(8.0, 10.0, 12.0) -Metric 'seconds'
        Assert-Equal 'better' $driftingSpeedup.verdict 'Consistent paired speedup under load drift must be better.'

        $clearRegression = Get-MotifPairedTimingVerdict -OldValues @(10.0, 10.2, 9.8) -NewValues @(13.0, 13.1, 12.9) -Metric 'seconds'
        Assert-Equal 'worse' $clearRegression.verdict 'Consistent regression exceeding jitter must be worse.'

        $identical = Get-MotifPairedTimingVerdict -OldValues @(5.0, 5.0, 5.0) -NewValues @(5.0, 5.0, 5.0) -Metric 'seconds'
        Assert-Equal 'same' $identical.verdict 'Identical measurements must be same.'

        $singleRound = Get-MotifPairedTimingVerdict -OldValues @(5.0) -NewValues @(2.0) -Metric 'seconds'
        Assert-Equal 'cannot tell' $singleRound.verdict 'A single round cannot estimate variance.'
    }

    Invoke-Test 'private project redaction hides words, glosses, readings, paths, unknown verdicts, counters, and digests' {
        $secretWord = 'zzqSecretWord'
        $secretGloss = 'zzqSecretGloss'
        $secretReading = 'zzqRoot:zzqSecretGloss'
        $secretPath = '/tmp/secret-private-lang/my-private.fwdata'
        $secretVerdict = 'zzqWeirdStatus'
        $secretCounter = 'zzqCounterName'
        $old = @{ verdict = 'green'; wordResults = @(@{ word = $secretWord; readings = @($secretReading) }) }
        $new = @{ verdict = $secretVerdict; wordResults = @(@{ word = 'zzqOtherWord'; readings = @("zzqOther:$secretGloss") }) }
        $res = Compare-MotifJobResults -OldResult $old -NewResult $new -KnownPaths @($secretPath) -Redact
        Assert-Equal $null $res.oldDigest 'Redacted result must omit oldDigest.'
        Assert-Equal $null $res.newDigest 'Redacted result must omit newDigest.'
        Assert-Equal '<other>' $res.newVerdict 'Unknown verdict strings must be redacted to <other>.'

        $work = Compare-MotifWorkCounters -OldCounters @{ wordsParsed = 10; $secretCounter = 1 } -NewCounters @{ wordsParsed = 10 }
        $time = Get-MotifPairedTimingVerdict -OldValues @(2.0, 2.0, 2.0) -NewValues @(2.0, 2.0, 2.0) -Metric 'seconds'
        $rss = Get-MotifPairedTimingVerdict -OldValues @(40MB, 40MB, 40MB) -NewValues @(40MB, 40MB, 40MB) -Metric 'peakRssBytes'
        $job = [ordered]@{ name = 'check-small'; operation = 'check'; size = 'small'; results = $res; work = $work; time = $time; rss = $rss }
        $report = [ordered]@{
            timestampUtc = '2027-01-02T00:00:00Z'; oldLabel = 'old'; newLabel = 'new'
            privateProject = $true; rounds = 3; verdict = 'worse'
            results = 'worse'; work = 'same'; time = 'same'; rss = 'same'
            resultChangeAllowed = $false; allowReason = $null; trendLine = $null; jobs = @($job)
        }
        $report.trendLine = Format-MotifTrendLine -Report $report -Redact
        $text = Format-MotifComparisonReport -Report $report -Redact
        foreach ($secret in @($secretWord, $secretGloss, $secretReading, 'zzqOtherWord', $secretPath, $secretVerdict, $secretCounter)) {
            Assert-NotContains $text $secret 'Redacted text report leaked a private string.'
            Assert-NotContains $report.trendLine $secret 'Redacted trend line leaked a private string.'
        }
        Assert-Contains $report.trendLine 'project=private' 'Trend line must mark private project.'
        Assert-Contains $text 'counts and times only' 'Report header must indicate private mode.'
    }

    if (-not $IsWindows) {
        Invoke-Test 'end-to-end smoke test covers setup bootstrap, verdict exits, unparseable JSON, FailOnWorse, and redaction' {
            $projectDir = New-Item -ItemType Directory -Force -Path (Join-Path $tempRoot 'secret-lang-dir')
            $projectFile = Join-Path $projectDir 'secret-lang.fwdata'
            Set-Content -LiteralPath $projectFile -Value '<languageproject><rt class="PartOfSpeech" guid="11111111-2222-3333-4444-555555555555" /></languageproject>'

            $oldExe = Join-Path $tempRoot 'fake-old'
            $newExe = Join-Path $tempRoot 'fake-new'
            $callLog = Join-Path $tempRoot 'calls.log'
            $scriptBody = @'
#!/usr/bin/env python3
import json, os, sys
mode = os.environ.get('FAKE_MODE', 'same')
log_path = os.environ.get('FAKE_LOG')
verb = sys.argv[1] if len(sys.argv) > 1 else ''
side = 'old' if 'old' in os.path.basename(sys.argv[0]) else 'new'
if log_path:
    with open(log_path, 'a', encoding='utf-8') as f:
        f.write(os.path.basename(sys.argv[0]) + ' ' + ' '.join(sys.argv[1:]) + '\n')

if verb == 'new':
    print(json.dumps({'ok': True, 'draft': 'created'}))
    sys.exit(0)
if verb == 'finalize':
    print(json.dumps({'ok': True, 'proposalId': 'prop-fake-001'}))
    sys.exit(0)
if verb == 'dry-run':
    print(json.dumps({'ok': True, 'status': 'completed'}))
    sys.exit(0)

if mode == 'unparseable' and side == 'new':
    print('not json at all')
    sys.exit(0)

if verb == 'check':
    stopped = 1 if (side == 'new' and mode == 'check-loss-exit6') else 0
    doc = {
        'comparedWith': 'baseline',
        'words': 10,
        'stoppedParsing': {'total': stopped, 'rows': [{'word': 'vernSecretWord', 'readings': []}] if stopped else []},
        'lostApproved': {'total': 0, 'rows': []},
        'never': {'named': 0, 'judged': 0, 'parsing': [], 'unknown': []},
        'unknown': {'total': 0, 'rows': []},
        'hold': None,
        'droppedGrammar': {'checked': True, 'checkNotNeeded': False, 'introduced': []},
        'wordsParsedBefore': 5,
        'wordsParsedAfter': 5,
    }
    print(json.dumps(doc))
    sys.exit(6 if stopped else 0)

if verb == 'trial':
    verdict = 'green'
    words_parsed = 100
    reading = 'root:glossSecret'
    exit_code = 0
    if side == 'new' and mode == 'better-work':
        words_parsed = 40
    elif side == 'new' and mode == 'wrong-answer':
        verdict = 'loss'
        words_parsed = 10
        reading = 'wrong:glossLeak'
        exit_code = 6
    elif side == 'new' and mode == 'private-diff':
        verdict = 'loss'
        reading = 'otherSecretWord:otherSecretGloss'
        exit_code = 6
    doc = {
        'verdict': verdict,
        'completedUtc': '2027-01-01T00:00:00Z' if side == 'old' else '2027-01-02T00:00:00Z',
        'jobId': '11111111-1111-1111-1111-111111111111' if side == 'old' else '22222222-2222-2222-2222-222222222222',
        'phases': [{'name': 'parse-after', 'seconds': 0.1, 'counts': {'parserProcesses': 4 if words_parsed == 100 else 2, 'wordsParsed': words_parsed}}],
        'wordResults': [{'word': 'vernSecretWord', 'readings': [reading]}],
    }
    print(json.dumps(doc))
    sys.exit(exit_code)

print(json.dumps({'ok': True, 'verb': verb, 'status': 'completed', 'words': ['syn1']}))
'@
            Set-Content -LiteralPath $oldExe -Value $scriptBody -NoNewline
            Set-Content -LiteralPath $newExe -Value $scriptBody -NoNewline
            & chmod +x $oldExe $newExe

            $history = Join-Path $tempRoot 'history.tsv'
            $savedMode, $savedLog = $env:FAKE_MODE, $env:FAKE_LOG
            try {
                $env:FAKE_LOG = $callLog

                # ListJobs
                $listOut = (@(& pwsh -NoProfile -File $compareScript -ListJobs) -join "`n")
                Assert-Equal 0 $LASTEXITCODE '-ListJobs should exit 0.'
                Assert-Contains $listOut 'compose-small' '-ListJobs should list compose-small.'
                Assert-Contains $listOut 'report-large' '-ListJobs should list report-large.'

                # Setup prerequisite ordering across compose, check, trial, apply, report-small/large
                $env:FAKE_MODE = 'same'
                Set-Content -LiteralPath $callLog -Value ''
                $allOut = (@(& pwsh -NoProfile -File $compareScript -OldBuild $oldExe -NewBuild $newExe -SampleProject $projectFile -Jobs 'compose-small,check-small,trial-small,apply-small,report-small,report-large' -Rounds 1 -Json) -join "`n")
                Assert-Equal 0 $LASTEXITCODE 'All-job smoke run should exit 0.'
                $logText = Get-Content -LiteralPath $callLog -Raw
                Assert-Contains $logText 'fake-old new ' 'Setup must create draft with new.'
                Assert-Contains $logText 'fake-old finalize ' 'Setup must finalize proposal for trial/apply.'
                Assert-Contains $logText 'fake-old dry-run ' 'Setup must run dry-run for apply.'
                Assert-Contains $logText 'prop-fake-001' 'Trial/apply must use proposalId returned by finalize.'
                Assert-Contains $logText 'query forms' 'Report jobs without assessment id must run query forms.'
                Assert-Contains $logText '--limit 10 ' 'report-small must request --limit 10.'
                Assert-Contains $logText '--limit 100 ' 'report-large must request --limit 100.'

                # Better work + interleaved order verification (excluding unmeasured setup calls)
                $env:FAKE_MODE = 'better-work'
                Set-Content -LiteralPath $callLog -Value ''
                $jsonOut = (@(& pwsh -NoProfile -File $compareScript -OldBuild $oldExe -NewBuild $newExe -SampleProject $projectFile -Jobs 'trial-small' -Rounds 3 -HistoryFile $history -OldLabel 'v1' -NewLabel 'v2' -Json) -join "`n")
                Assert-Equal 0 $LASTEXITCODE 'Better comparison must exit 0.'
                $parsed = $jsonOut | ConvertFrom-Json
                Assert-Equal 'better' $parsed.verdict 'Fewer parser processes/words parsed must yield better.'
                Assert-Equal 'same' $parsed.results 'Normalized outputs must match.'
                $measuredOrder = @(Get-Content -LiteralPath $callLog | Where-Object { $_ -match ' trial ' } | ForEach-Object { ($_ -split ' ')[0] })
                Assert-Equal 'fake-old,fake-new,fake-new,fake-old,fake-old,fake-new' ($measuredOrder -join ',') `
                    'Measured runs must take turns in alternating interleaved order.'

                # Non-zero check exit code (6 = loss) with valid JSON is compared instead of crashing
                $env:FAKE_MODE = 'check-loss-exit6'
                $chkOut = (@(& pwsh -NoProfile -File $compareScript -OldBuild $oldExe -NewBuild $newExe -SampleProject $projectFile -Jobs 'check-small' -Rounds 2 -FailOnWorse) -join "`n")
                Assert-Equal 1 $LASTEXITCODE 'check exit 6 regression with -FailOnWorse must report worse and exit 1.'
                Assert-Contains $chkOut '1. Results: worse' 'check exit 6 must report Results: worse.'
                Assert-Contains $chkOut "from 'green' to 'loss'" 'check verdict must be derived from serialized fields.'

                # Faster/less-work wrong answer (trial exit 6): default exit 0, -FailOnWorse exit 1
                $env:FAKE_MODE = 'wrong-answer'
                $defaultOut = (@(& pwsh -NoProfile -File $compareScript -OldBuild $oldExe -NewBuild $newExe -SampleProject $projectFile -Jobs 'trial-small' -Rounds 2 -HistoryFile $history -OldLabel 'v1' -NewLabel 'v3') -join "`n")
                Assert-Equal 0 $LASTEXITCODE 'Default mode is non-blocking (exit 0 even when worse).'
                Assert-Contains $defaultOut '[verdict: worse]' 'Header must show verdict worse.'
                Assert-True ($defaultOut.IndexOf('1. Results:') -lt $defaultOut.IndexOf('2. Counted work:')) 'Results must appear before Counted work.'

                # Unparseable stdout MUST fail with exit 2 (never silently same)
                $env:FAKE_MODE = 'unparseable'
                $null = & pwsh -NoProfile -File $compareScript -OldBuild $oldExe -NewBuild $newExe -SampleProject $projectFile -Jobs 'trial-small' -Rounds 1 2>&1
                Assert-Equal 2 $LASTEXITCODE 'Unparseable stdout must fail with exit code 2.'

                # Intended result change allowed via -AllowResultChange
                $env:FAKE_MODE = 'wrong-answer'
                $allowedOut = (@(& pwsh -NoProfile -File $compareScript -OldBuild $oldExe -NewBuild $newExe -SampleProject $projectFile -Jobs 'trial-small' -Rounds 2 -AllowResultChange 'expected change' -OldLabel 'v1' -NewLabel 'v3' -FailOnWorse) -join "`n")
                Assert-Equal 0 $LASTEXITCODE 'Allowed result change with less work must exit 0.'
                Assert-Contains $allowedOut 'Allowed result change: expected change' 'Output must name the allowed reason.'

                # Private -Project redaction (text + JSON)
                $env:FAKE_MODE = 'private-diff'
                $privOut = (@(& pwsh -NoProfile -File $compareScript -OldBuild $oldExe -NewBuild $newExe -Project $projectFile -Jobs 'trial-small' -Rounds 2 -HistoryFile $history -OldLabel 'v1' -NewLabel 'v4' -FailOnWorse) -join "`n")
                Assert-Equal 1 $LASTEXITCODE 'Unallowed private result diff with -FailOnWorse must exit 1.'
                foreach ($secret in @('vernSecretWord', 'glossSecret', 'otherSecretWord', 'otherSecretGloss', $projectFile, 'secret-lang.fwdata')) {
                    Assert-NotContains $privOut $secret 'Private -Project run leaked sensitive data.'
                }
                Assert-Contains $privOut 'project=private' 'Private run trend line must record project=private.'

                # History log appended cleanly (3 runs passed -HistoryFile)
                $histLines = @(Get-Content -LiteralPath $history | Where-Object { $_ })
                Assert-Equal 3 $histLines.Count 'History file should contain 3 appended trend lines.'
            }
            finally {
                $env:FAKE_MODE = $savedMode
                $env:FAKE_LOG = $savedLog
            }
        }
    }
}
finally {
    if (Test-Path -LiteralPath $tempRoot) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host "Compare-Builds tests finished: Passed=$script:passed Failed=$script:failed"
if ($script:failed -gt 0) { exit 1 }
exit 0
