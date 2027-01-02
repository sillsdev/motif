# Comparison, normalization, counter, variance, redaction, and trend helpers (ADR 0050, ADR 0053).
Set-StrictMode -Version Latest

$script:Invariant = [cultureinfo]::InvariantCulture

$script:VolatileKeys = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($key in @(
    'seconds', 'elapsedSeconds', 'totalSeconds', 'assessmentElapsedSeconds', 'elapsed', 'duration',
    'parserWaitSeconds', 'beforeParsedAgain',
    'stages', 'phases', 'timings', 'megabytesWritten', 'bytesWritten',
    'recordsRead', 'recordsWritten', 'wordsParsed', 'wordsParsedBefore', 'wordsParsedAfter',
    'wordsReusedBefore', 'wordsScreened', 'screenQueries', 'parserProcesses', 'parserWork',
    'projectLoads', 'grammarExports', 'keptBytes', 'queries',
    'rows', 'statements', 'casesRead', 'readingsBuilt',
    'jobId', 'trialJobId', 'proposalId', 'intentDigest', 'wordListDigest', 'answersDigest',
    'assessmentId', 'assessmentIds', 'grammarCheckId', 'dryRun', 'build', 'authorizes',
    'reportId', 'reportDigest', 'evidenceManifestDigest', 'setsDigest', 'expectationsDigest',
    'projectKey', 'scopeDigest', 'filterDigest', 'nextCursor', 'latestWorkingSetTrial',
    'warningCheckIds', 'links', 'link', 'readingPage', 'stoppedProjectArg',
    'revision', 'grammarFingerprint', 'selectionFingerprint', 'baseline', 'baselineToken',
    'completedUtc', 'assessedUtc', 'capturedUtc', 'createdUtc', 'judgedUtc', 'motifStoreCreatedUtc',
    'lastFieldWorksSaveUtc', 'baselineCapturedUtc', 'baselineSourceLastWriteUtc',
    'wordOrigins', 'beforeReuseReason'
)) {
    [void] $script:VolatileKeys.Add($key)
}

$script:AllowedVerdictValues = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($v in @(
    'green', 'loss', 'dropped-grammar', 'unmeasured', 'applied', 'not-applied',
    'ok', 'failed', 'completed', 'cancelled', 'report', '<none>'
)) {
    [void] $script:AllowedVerdictValues.Add($v)
}

# Exact counter names from Motif (ADR 0050, CostTally, TrialPhase.Counts) plus ADR 0053 counters.
$script:KnownWorkCounters = @(
    'projectLoads',
    'grammarExports',
    'keptBytes',
    'parserProcesses',
    'wordsParsed',
    'wordsParsedBefore',
    'wordsParsedAfter',
    'wordsReusedBefore',
    'wordsScreened',
    'screenQueries',
    'parserWorkBefore',
    'parserWorkAfter',
    'recordsRead',
    'recordsWritten',
    'bytesWritten',
    'queries',
    'rows',
    'statements',
    'casesRead',
    'readingsBuilt',
    'megabytesWritten'
)

function Get-MotifComparisonJobCatalog {
    <#
      .SYNOPSIS
      Returns the fixed synthetic comparison jobs covering compose, check, Trial, Apply,
      and a report, each in small and large variants.
    #>
    [CmdletBinding()]
    param()
    return @(
        [ordered]@{ Name = 'compose-small'; Operation = 'compose'; Size = 'small'; EntryCount = 10; WordCount = 0; MutatesProject = $true; Description = 'Compose a small batch of 10 synthetic lexical entries' }
        [ordered]@{ Name = 'compose-large'; Operation = 'compose'; Size = 'large'; EntryCount = 200; WordCount = 0; MutatesProject = $true; Description = 'Compose a large batch of 200 synthetic lexical entries' }
        [ordered]@{ Name = 'check-small'; Operation = 'check'; Size = 'small'; EntryCount = 10; WordCount = 10; MutatesProject = $true; Description = 'Check a draft against 10 synthetic words' }
        [ordered]@{ Name = 'check-large'; Operation = 'check'; Size = 'large'; EntryCount = 10; WordCount = 100; MutatesProject = $true; Description = 'Check a draft against 100 synthetic words' }
        [ordered]@{ Name = 'trial-small'; Operation = 'trial'; Size = 'small'; EntryCount = 10; WordCount = 10; MutatesProject = $true; Description = 'Run a Trial on a small proposal and 10-word scope' }
        [ordered]@{ Name = 'trial-large'; Operation = 'trial'; Size = 'large'; EntryCount = 10; WordCount = 100; MutatesProject = $true; Description = 'Run a Trial on a small proposal and 100-word scope' }
        [ordered]@{ Name = 'apply-small'; Operation = 'apply'; Size = 'small'; EntryCount = 10; WordCount = 0; MutatesProject = $true; Description = 'Apply a small batch of 10 synthetic lexical entries' }
        [ordered]@{ Name = 'apply-large'; Operation = 'apply'; Size = 'large'; EntryCount = 200; WordCount = 0; MutatesProject = $true; Description = 'Apply a large batch of 200 synthetic lexical entries' }
        [ordered]@{ Name = 'report-small'; Operation = 'report'; Size = 'small'; EntryCount = 10; WordCount = 10; MutatesProject = $false; Description = 'Generate a report over the small synthetic scope' }
        [ordered]@{ Name = 'report-large'; Operation = 'report'; Size = 'large'; EntryCount = 10; WordCount = 100; MutatesProject = $false; Description = 'Generate a report over the large synthetic scope' }
    )
}

function ConvertTo-MotifPlainDictionary {
    param([AllowNull()] $Value)
    if ($null -eq $Value) { return $null }
    if ($Value -is [System.Collections.IDictionary]) { return $Value }
    if ($Value -is [pscustomobject]) {
        $map = [ordered]@{}
        foreach ($prop in $Value.PSObject.Properties) {
            $map[$prop.Name] = $prop.Value
        }
        return $map
    }
    return $null
}

function Get-MotifPropertyValue {
    param([AllowNull()] $Object, [Parameter(Mandatory)][string] $Name)
    if ($null -eq $Object) { return $null }
    if ($Object -is [System.Collections.IDictionary]) {
        foreach ($key in $Object.Keys) {
            if ([string]::Equals([string] $key, $Name, [StringComparison]::OrdinalIgnoreCase)) {
                return $Object[$key]
            }
        }
        return $null
    }
    if ($Object -is [pscustomobject]) {
        foreach ($prop in $Object.PSObject.Properties) {
            if ([string]::Equals($prop.Name, $Name, [StringComparison]::OrdinalIgnoreCase)) {
                return $prop.Value
            }
        }
    }
    return $null
}

function Get-MotifNumericProperty {
    param([AllowNull()] $Object, [Parameter(Mandatory)][string] $Name)
    $raw = Get-MotifPropertyValue -Object $Object -Name $Name
    if ($null -eq $raw -or $raw -is [bool]) { return $null }
    $number = 0.0
    if ($raw -is [int] -or $raw -is [long] -or $raw -is [double] -or $raw -is [decimal] -or $raw -is [float] -or $raw -is [int16] -or $raw -is [uint32] -or $raw -is [uint64]) {
        return [double] $raw
    }
    if ([double]::TryParse([string] $raw, [System.Globalization.NumberStyles]::Float, $script:Invariant, [ref] $number)) {
        return $number
    }
    return $null
}

function Protect-MotifVolatileText {
    param(
        [Parameter(Mandatory)][string] $Text,
        [string[]] $KnownPaths = @()
    )
    $result = $Text
    foreach ($path in @($KnownPaths | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Sort-Object Length -Descending)) {
        $escaped = [regex]::Escape($path.TrimEnd([char[]] @('/', '\')))
        if ($escaped) {
            $result = [regex]::Replace($result, $escaped, '<path>', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
        }
        $slashForm = $path.TrimEnd([char[]] @('/', '\')).Replace('\', '/')
        if ($slashForm -ne $path.TrimEnd([char[]] @('/', '\'))) {
            $result = [regex]::Replace($result, [regex]::Escape($slashForm), '<path>', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
        }
    }
    # Normalize ISO-8601 timestamps before paths so colons/slashes stay clean.
    $result = [regex]::Replace($result, '\b\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:?\d{2})\b', '<timestamp>')
    # Normalize GUIDs.
    $result = [regex]::Replace($result, '\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b', '<guid>')
    # Normalize obvious absolute file paths (Unix, macOS /private/, Windows C:\ or C:/).
    $result = [regex]::Replace($result, '(?:[A-Za-z]:[\\/]|/(?:home|tmp|var|Users|opt|mnt|private)/)[^\s"''`,;)\]]+', '<path>')
    return $result
}

function ConvertTo-MotifCanonicalValue {
    param(
        [AllowNull()] $Value,
        [string[]] $KnownPaths = @()
    )
    if ($null -eq $Value) { return $null }
    if ($Value -is [bool] -or $Value -is [int] -or $Value -is [long] -or $Value -is [double] -or $Value -is [decimal] -or $Value -is [float]) {
        return $Value
    }
    if ($Value -is [string]) {
        return Protect-MotifVolatileText -Text $Value -KnownPaths $KnownPaths
    }
    if ($Value -is [System.DateTime] -or $Value -is [System.DateTimeOffset]) {
        return '<timestamp>'
    }
    if ($Value -is [guid]) {
        return '<guid>'
    }
    $dict = ConvertTo-MotifPlainDictionary $Value
    if ($null -ne $dict) {
        $sorted = [ordered]@{}
        foreach ($key in @($dict.Keys | ForEach-Object { [string] $_ } | Sort-Object)) {
            if ($script:VolatileKeys.Contains($key)) { continue }
            $sorted[$key] = ConvertTo-MotifCanonicalValue -Value $dict[$key] -KnownPaths $KnownPaths
        }
        return $sorted
    }
    if ($Value -is [System.Collections.IEnumerable]) {
        $items = @()
        foreach ($item in $Value) {
            $items += ,(ConvertTo-MotifCanonicalValue -Value $item -KnownPaths $KnownPaths)
        }
        return ,$items
    }
    return Protect-MotifVolatileText -Text ([string] $Value) -KnownPaths $KnownPaths
}

function Get-MotifRowsList {
    param([AllowNull()] $Container)
    if ($null -eq $Container) { return @() }
    $rows = Get-MotifPropertyValue -Object $Container -Name 'rows'
    if ($null -ne $rows -and $rows -is [System.Collections.IEnumerable] -and -not ($rows -is [string])) {
        return @($rows)
    }
    if ($Container -is [System.Collections.IEnumerable] -and -not ($Container -is [string]) -and -not ($Container -is [System.Collections.IDictionary])) {
        return @($Container)
    }
    return @()
}

function Add-MotifWord {
    param([System.Collections.Generic.HashSet[string]] $Set, [AllowNull()] $Word, [string[]] $KnownPaths)
    if ($null -eq $Word -or -not ($Word -is [string])) { return }
    if ([string]::IsNullOrWhiteSpace($Word)) { return }
    [void] $Set.Add((Protect-MotifVolatileText -Text $Word -KnownPaths $KnownPaths))
}

function Add-MotifWordReadings {
    param(
        [hashtable] $Map,
        [AllowNull()] $Word,
        [AllowNull()] $Readings,
        [string[]] $KnownPaths
    )
    if ($null -eq $Word -or -not ($Word -is [string]) -or [string]::IsNullOrWhiteSpace($Word)) { return }
    $normWord = Protect-MotifVolatileText -Text $Word -KnownPaths $KnownPaths
    if (-not $Map.ContainsKey($normWord)) {
        $Map[$normWord] = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    }
    if ($null -eq $Readings) { return }
    if ($Readings -is [string]) {
        [void] $Map[$normWord].Add((Protect-MotifVolatileText -Text $Readings -KnownPaths $KnownPaths))
        return
    }
    if ($Readings -is [System.Collections.IEnumerable]) {
        foreach ($r in $Readings) {
            if ($null -eq $r) { continue }
            $text = if ($r -is [string]) { $r } else {
                $form = Get-MotifPropertyValue -Object $r -Name 'reading'
                if ($null -ne $form) { [string] $form } else { ConvertTo-Json -InputObject (ConvertTo-MotifCanonicalValue -Value $r -KnownPaths $KnownPaths) -Depth 8 -Compress }
            }
            [void] $Map[$normWord].Add((Protect-MotifVolatileText -Text $text -KnownPaths $KnownPaths))
        }
    }
}

function Get-MotifCheckResponseVerdict {
    param([AllowNull()] $Result)
    if ($null -eq $Result) { return $null }
    $stopped = Get-MotifPropertyValue -Object $Result -Name 'stoppedParsing'
    $lostApproved = Get-MotifPropertyValue -Object $Result -Name 'lostApproved'
    $never = Get-MotifPropertyValue -Object $Result -Name 'never'
    # Only derive a CheckResponse verdict when the payload carries CheckResponse fields.
    if ($null -eq $stopped -and $null -eq $lostApproved -and $null -eq $never) { return $null }

    $stoppedTotal = Get-MotifNumericProperty -Object $stopped -Name 'total'
    $lostApprovedTotal = Get-MotifNumericProperty -Object $lostApproved -Name 'total'
    $negTotal = Get-MotifNumericProperty -Object (Get-MotifPropertyValue -Object $Result -Name 'negativeSetConflicts') -Name 'total'
    $neverParsingCount = @(Get-MotifRowsList (Get-MotifPropertyValue -Object $never -Name 'parsing')).Count
    if (($null -ne $stoppedTotal -and $stoppedTotal -gt 0) -or
        ($null -ne $lostApprovedTotal -and $lostApprovedTotal -gt 0) -or
        $neverParsingCount -gt 0 -or
        ($null -ne $negTotal -and $negTotal -gt 0)) {
        return 'loss'
    }

    $dropped = Get-MotifPropertyValue -Object $Result -Name 'droppedGrammar'
    $introduced = @(Get-MotifPropertyValue -Object $dropped -Name 'introduced' | Where-Object { $null -ne $_ })
    if ($introduced.Count -gt 0) {
        return 'dropped-grammar'
    }

    $hold = Get-MotifPropertyValue -Object $Result -Name 'hold'
    $unknownTotal = Get-MotifNumericProperty -Object (Get-MotifPropertyValue -Object $Result -Name 'unknown') -Name 'total'
    $neverNamed = Get-MotifNumericProperty -Object $never -Name 'named'
    $neverJudged = Get-MotifNumericProperty -Object $never -Name 'judged'
    $comparedWith = [string] (Get-MotifPropertyValue -Object $Result -Name 'comparedWith')
    $droppedChecked = Get-MotifPropertyValue -Object $dropped -Name 'checked'
    $droppedNotNeeded = Get-MotifPropertyValue -Object $dropped -Name 'checkNotNeeded'
    $droppedUnchecked = ($comparedWith -eq 'baseline') -and ($null -ne $dropped) -and ($droppedChecked -eq $false) -and ($droppedNotNeeded -ne $true)
    if (-not [string]::IsNullOrWhiteSpace([string] $hold) -or
        ($null -ne $unknownTotal -and $unknownTotal -gt 0) -or
        ($null -ne $neverNamed -and $null -ne $neverJudged -and $neverJudged -lt $neverNamed) -or
        $droppedUnchecked) {
        return 'unmeasured'
    }

    return 'green'
}

function Add-MotifReportRow {
    param(
        [AllowNull()] $Row,
        [System.Collections.Generic.HashSet[string]] $Words,
        [hashtable] $ReadingSets,
        [string[]] $KnownPaths
    )
    if ($null -eq $Row) { return }
    if ($Row -is [string]) { Add-MotifWord $Words $Row $KnownPaths; return }
    $wf = Get-MotifPropertyValue -Object $Row -Name 'word'
    if ($null -eq $wf) { $wf = Get-MotifPropertyValue -Object $Row -Name 'form' }
    if ($null -eq $wf) { return }
    Add-MotifWord $Words $wf $KnownPaths
    $rr = Get-MotifPropertyValue -Object $Row -Name 'readings'
    if ($null -ne $rr) { Add-MotifWordReadings $ReadingSets $wf $rr $KnownPaths; return }
    $after = Get-MotifPropertyValue -Object $Row -Name 'after'
    if ($null -ne $after) {
        $afterReadings = Get-MotifPropertyValue -Object $after -Name 'readings'
        if ($null -ne $afterReadings) {
            Add-MotifWordReadings $ReadingSets $wf $afterReadings $KnownPaths
        }
        else {
            $completion = [string] (Get-MotifPropertyValue -Object $after -Name 'completion')
            $obsCount = Get-MotifNumericProperty -Object $after -Name 'observedReadingCount'
            if ($completion -or $null -ne $obsCount) {
                $sig = if ($null -ne $obsCount) { "${completion}:${obsCount}" } else { $completion }
                Add-MotifWordReadings $ReadingSets $wf @($sig) $KnownPaths
            }
        }
    }
}

function Protect-MotifVerdictLabel {
    param([AllowNull()] $Value, [switch] $Redact)
    $raw = if ($null -eq $Value -or [string]::IsNullOrWhiteSpace([string] $Value)) { '<none>' } else { ([string] $Value).Trim().ToLowerInvariant() }
    if (-not $Redact) { return $raw }
    if ($script:AllowedVerdictValues.Contains($raw)) { return $raw }
    return '<other>'
}

function ConvertTo-MotifNormalizedResult {
    <#
      .SYNOPSIS
      Normalizes a Motif command's JSON output by removing volatile timestamps, GUIDs,
      paths, and timings, and extracts words, readings, and Trial verdict for comparison.
    #>
    [CmdletBinding()]
    param(
        [AllowNull()] $Result,
        [string[]] $KnownPaths = @()
    )
    $words = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $readingSets = @{}

    if ($null -ne $Result) {
        # Verdict: prefer explicit verdict/gateState/trialVerdict, then status, then applied/ok.
        $verdict = $null
        foreach ($key in @('verdict', 'trialVerdict', 'gateState')) {
            $v = Get-MotifPropertyValue -Object $Result -Name $key
            if ($null -ne $v -and [string]::IsNullOrWhiteSpace([string] $v) -eq $false) {
                $verdict = ([string] $v).Trim().ToLowerInvariant()
                break
            }
        }
        if ($null -eq $verdict) {
            $gate = Get-MotifPropertyValue -Object $Result -Name 'gate'
            $gateState = Get-MotifPropertyValue -Object $gate -Name 'state'
            if ($null -ne $gateState) { $verdict = ([string] $gateState).Trim().ToLowerInvariant() }
        }
        if ($null -eq $verdict) {
            $verdict = Get-MotifCheckResponseVerdict -Result $Result
        }
        if ($null -eq $verdict) {
            $status = Get-MotifPropertyValue -Object $Result -Name 'status'
            if ($null -ne $status -and [string]::IsNullOrWhiteSpace([string] $status) -eq $false) {
                $verdict = ([string] $status).Trim().ToLowerInvariant()
            }
        }
        if ($null -eq $verdict) {
            $applied = Get-MotifPropertyValue -Object $Result -Name 'applied'
            if ($null -ne $applied -and $applied -is [bool]) {
                $verdict = if ($applied) { 'applied' } else { 'not-applied' }
            }
        }
        if ($null -eq $verdict) {
            $ok = Get-MotifPropertyValue -Object $Result -Name 'ok'
            if ($null -ne $ok -and $ok -is [bool]) {
                $verdict = if ($ok) { 'ok' } else { 'failed' }
            }
        }

        # Top-level words array (guard against integer CheckResponse.words count).
        $topWords = Get-MotifPropertyValue -Object $Result -Name 'words'
        if ($null -ne $topWords -and $topWords -is [System.Collections.IEnumerable] -and -not ($topWords -is [string])) {
            foreach ($w in $topWords) {
                if ($w -is [string]) { Add-MotifWord $words $w $KnownPaths }
                else {
                    $wf = Get-MotifPropertyValue -Object $w -Name 'word'
                    if ($null -eq $wf) { $wf = Get-MotifPropertyValue -Object $w -Name 'form' }
                    Add-MotifWord $words $wf $KnownPaths
                    $wr = Get-MotifPropertyValue -Object $w -Name 'readings'
                    if ($null -ne $wr) { Add-MotifWordReadings $readingSets $wf $wr $KnownPaths }
                }
            }
        }

        # wordResults (TrialRecord / AssessCommandResponse).
        foreach ($wrItem in @(Get-MotifPropertyValue -Object $Result -Name 'wordResults' | Where-Object { $null -ne $_ })) {
            $wf = Get-MotifPropertyValue -Object $wrItem -Name 'word'
            if ($null -eq $wf) { $wf = Get-MotifPropertyValue -Object $wrItem -Name 'form' }
            Add-MotifWord $words $wf $KnownPaths
            $rr = Get-MotifPropertyValue -Object $wrItem -Name 'readings'
            if ($null -eq $rr) { $rr = Get-MotifPropertyValue -Object $wrItem -Name 'analyses' }
            if ($null -ne $rr) { Add-MotifWordReadings $readingSets $wf $rr $KnownPaths }
        }

        # CheckResponse row collections containing words and optional readings.
        foreach ($section in @('gained', 'lost', 'lostApproved', 'stoppedParsing')) {
            foreach ($row in (Get-MotifRowsList (Get-MotifPropertyValue -Object $Result -Name $section))) {
                $wf = Get-MotifPropertyValue -Object $row -Name 'word'
                Add-MotifWord $words $wf $KnownPaths
                $rr = Get-MotifPropertyValue -Object $row -Name 'readings'
                if ($null -ne $rr) { Add-MotifWordReadings $readingSets $wf $rr $KnownPaths }
            }
        }
        foreach ($section in @('doubled', 'unknown', 'alreadyBuilt', 'refusedListedStemGuesses', 'negativeSetConflicts')) {
            foreach ($row in (Get-MotifRowsList (Get-MotifPropertyValue -Object $Result -Name $section))) {
                Add-MotifWord $words (Get-MotifPropertyValue -Object $row -Name 'word') $KnownPaths
            }
        }
        foreach ($row in (Get-MotifRowsList (Get-MotifPropertyValue -Object $Result -Name 'sameReading'))) {
            $wf = Get-MotifPropertyValue -Object $row -Name 'word'
            Add-MotifWord $words $wf $KnownPaths
            $after = Get-MotifPropertyValue -Object $row -Name 'after'
            if ($null -ne $after) { Add-MotifWordReadings $readingSets $wf $after $KnownPaths }
        }
        foreach ($section in @('noReading', 'openWords')) {
            foreach ($row in (Get-MotifRowsList (Get-MotifPropertyValue -Object $Result -Name $section))) {
                if ($row -is [string]) { Add-MotifWord $words $row $KnownPaths }
                else { Add-MotifWord $words (Get-MotifPropertyValue -Object $row -Name 'word') $KnownPaths }
            }
        }
        $never = Get-MotifPropertyValue -Object $Result -Name 'never'
        if ($null -ne $never) {
            foreach ($row in (Get-MotifRowsList (Get-MotifPropertyValue -Object $never -Name 'parsing'))) {
                $wf = Get-MotifPropertyValue -Object $row -Name 'word'
                Add-MotifWord $words $wf $KnownPaths
                $rr = Get-MotifPropertyValue -Object $row -Name 'readings'
                if ($null -ne $rr) { Add-MotifWordReadings $readingSets $wf $rr $KnownPaths }
            }
            foreach ($row in (Get-MotifRowsList (Get-MotifPropertyValue -Object $never -Name 'unknown'))) {
                Add-MotifWord $words (Get-MotifPropertyValue -Object $row -Name 'word') $KnownPaths
            }
        }

        # Top-level readings map (word -> [readings...]) or list of { word, readings }.
        $topReadings = Get-MotifPropertyValue -Object $Result -Name 'readings'
        $topReadingsDict = ConvertTo-MotifPlainDictionary $topReadings
        if ($null -ne $topReadingsDict) {
            foreach ($k in $topReadingsDict.Keys) {
                Add-MotifWord $words ([string] $k) $KnownPaths
                Add-MotifWordReadings $readingSets ([string] $k) $topReadingsDict[$k] $KnownPaths
            }
        }
        elseif ($null -ne $topReadings -and $topReadings -is [System.Collections.IEnumerable] -and -not ($topReadings -is [string])) {
            foreach ($item in $topReadings) {
                $wf = Get-MotifPropertyValue -Object $item -Name 'word'
                if ($null -ne $wf) {
                    Add-MotifWord $words $wf $KnownPaths
                    Add-MotifWordReadings $readingSets $wf (Get-MotifPropertyValue -Object $item -Name 'readings') $KnownPaths
                }
            }
        }

        # AvailableTrialResult.report.{sections,page,stoppedWords,heldWords,doubledWords,...}.
        $reportObj = Get-MotifPropertyValue -Object $Result -Name 'report'
        if ($null -ne $reportObj) {
            foreach ($section in @(Get-MotifPropertyValue -Object $reportObj -Name 'sections' | Where-Object { $null -ne $_ })) {
                foreach ($group in @(Get-MotifPropertyValue -Object $section -Name 'groups' | Where-Object { $null -ne $_ })) {
                    foreach ($sample in @(Get-MotifPropertyValue -Object $group -Name 'samples' | Where-Object { $null -ne $_ })) {
                        Add-MotifReportRow -Row $sample -Words $words -ReadingSets $readingSets -KnownPaths $KnownPaths
                    }
                }
            }
            $pageObj = Get-MotifPropertyValue -Object $reportObj -Name 'page'
            if ($null -ne $pageObj) {
                foreach ($item in @(Get-MotifPropertyValue -Object $pageObj -Name 'items' | Where-Object { $null -ne $_ })) {
                    Add-MotifReportRow -Row $item -Words $words -ReadingSets $readingSets -KnownPaths $KnownPaths
                }
            }
            foreach ($listName in @('stoppedWords', 'heldWords', 'doubledWords', 'splitListedWords', 'openWords', 'expectedCappedWords', 'gainTargets')) {
                foreach ($entry in @(Get-MotifPropertyValue -Object $reportObj -Name $listName | Where-Object { $null -ne $_ })) {
                    Add-MotifReportRow -Row $entry -Words $words -ReadingSets $readingSets -KnownPaths $KnownPaths
                }
            }
        }

        $canonical = ConvertTo-MotifCanonicalValue -Value $Result -KnownPaths $KnownPaths
    }
    else {
        $verdict = $null
        $canonical = $null
    }

    $sortedWords = @($words | Sort-Object)
    $sortedReadings = [ordered]@{}
    foreach ($w in @($readingSets.Keys | Sort-Object)) {
        $sortedReadings[$w] = @($readingSets[$w] | Sort-Object)
    }

    $canonicalJson = if ($null -eq $canonical) { 'null' } else { ConvertTo-Json -InputObject $canonical -Depth 20 -Compress }
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($canonicalJson)
    $hashBytes = [System.Security.Cryptography.SHA256]::HashData($bytes)
    $digest = ([System.BitConverter]::ToString($hashBytes)).Replace('-', '').ToLowerInvariant()

    return [ordered]@{
        verdict = $verdict
        words = $sortedWords
        readings = $sortedReadings
        digest = $digest
        canonical = $canonical
    }
}

function Compare-MotifJobResults {
    <#
      .SYNOPSIS
      Compares normalized old and new results: Trial verdict, words, readings, and canonical payload.
      In -Redact mode, reports only counts and categories (never words, readings, or raw values).
    #>
    [CmdletBinding()]
    param(
        [AllowNull()] $OldResult,
        [AllowNull()] $NewResult,
        [string[]] $KnownPaths = @(),
        [string] $AllowResultChange,
        [switch] $Redact
    )
    $oldNorm = ConvertTo-MotifNormalizedResult -Result $OldResult -KnownPaths $KnownPaths
    $newNorm = ConvertTo-MotifNormalizedResult -Result $NewResult -KnownPaths $KnownPaths

    $diffs = [System.Collections.Generic.List[object]]::new()

    if ($oldNorm.verdict -ne $newNorm.verdict) {
        $oldV = Protect-MotifVerdictLabel -Value $oldNorm.verdict -Redact:$Redact
        $newV = Protect-MotifVerdictLabel -Value $newNorm.verdict -Redact:$Redact
        $diffs.Add([ordered]@{
            kind = 'verdict'
            message = if ($Redact) { "verdict differs ($oldV vs $newV)" } else { "verdict changed from '$oldV' to '$newV'" }
        })
    }

    $oldWordSet = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($w in $oldNorm.words) { [void] $oldWordSet.Add($w) }
    $newWordSet = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($w in $newNorm.words) { [void] $newWordSet.Add($w) }

    $addedWords = @($newNorm.words | Where-Object { -not $oldWordSet.Contains($_) })
    $removedWords = @($oldNorm.words | Where-Object { -not $newWordSet.Contains($_) })
    if ($addedWords.Count -gt 0 -or $removedWords.Count -gt 0) {
        $msg = if ($Redact) {
            "words differ ($($oldNorm.words.Count) vs $($newNorm.words.Count); $($addedWords.Count) added, $($removedWords.Count) removed)"
        }
        else {
            $parts = @()
            if ($addedWords.Count -gt 0) { $parts += "added: $((@($addedWords | Select-Object -First 5)) -join ', ')" }
            if ($removedWords.Count -gt 0) { $parts += "removed: $((@($removedWords | Select-Object -First 5)) -join ', ')" }
            "words differ ($($oldNorm.words.Count) vs $($newNorm.words.Count); $($parts -join '; '))"
        }
        $diffs.Add([ordered]@{
            kind = 'words'
            oldCount = $oldNorm.words.Count
            newCount = $newNorm.words.Count
            addedCount = $addedWords.Count
            removedCount = $removedWords.Count
            message = $msg
        })
    }

    $allReadingWords = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($k in $oldNorm.readings.Keys) { [void] $allReadingWords.Add($k) }
    foreach ($k in $newNorm.readings.Keys) { [void] $allReadingWords.Add($k) }
    $changedReadingWords = [System.Collections.Generic.List[string]]::new()
    foreach ($w in @($allReadingWords | Sort-Object)) {
        $oldR = if ($oldNorm.readings.Contains($w)) { (@($oldNorm.readings[$w]) -join "`n") } else { '' }
        $newR = if ($newNorm.readings.Contains($w)) { (@($newNorm.readings[$w]) -join "`n") } else { '' }
        if ($oldR -ne $newR) { $changedReadingWords.Add($w) }
    }
    if ($changedReadingWords.Count -gt 0) {
        $msg = if ($Redact) {
            "readings differ on $($changedReadingWords.Count) word(s)"
        }
        else {
            $sample = (@($changedReadingWords | Select-Object -First 5)) -join ', '
            "readings differ on $($changedReadingWords.Count) word(s): $sample"
        }
        $diffs.Add([ordered]@{
            kind = 'readings'
            changedWordCount = $changedReadingWords.Count
            message = $msg
        })
    }

    if ($diffs.Count -eq 0 -and $oldNorm.digest -ne $newNorm.digest) {
        $diffs.Add([ordered]@{
            kind = 'payload'
            message = if ($Redact) { 'normalized result payload differs' } else { "normalized result digest differs ($($oldNorm.digest.Substring(0, 12)) vs $($newNorm.digest.Substring(0, 12)))" }
        })
    }

    $allowed = -not [string]::IsNullOrWhiteSpace($AllowResultChange)
    $hasDiff = $diffs.Count -gt 0
    $verdict = if (-not $hasDiff) { 'same' } elseif ($allowed) { 'same' } else { 'worse' }
    $summary = if (-not $hasDiff) {
        'same results'
    }
    elseif ($allowed) {
        "result changed (allowed: $AllowResultChange): " + (($diffs | ForEach-Object { $_.message }) -join '; ')
    }
    else {
        'result differs: ' + (($diffs | ForEach-Object { $_.message }) -join '; ')
    }

    return [ordered]@{
        verdict = $verdict
        hasDifference = $hasDiff
        allowedChange = ($hasDiff -and $allowed)
        allowReason = if ($allowed) { $AllowResultChange } else { $null }
        oldWordCount = $oldNorm.words.Count
        newWordCount = $newNorm.words.Count
        oldVerdict = Protect-MotifVerdictLabel -Value $oldNorm.verdict -Redact:$Redact
        newVerdict = Protect-MotifVerdictLabel -Value $newNorm.verdict -Redact:$Redact
        oldDigest = if ($Redact) { $null } else { $oldNorm.digest }
        newDigest = if ($Redact) { $null } else { $newNorm.digest }
        differences = $diffs.ToArray()
        summary = $summary
    }
}

function Add-MotifCounter {
    param([System.Collections.IDictionary] $Counters, [string] $Name, [double] $Value)
    if ($Counters.Contains($Name)) {
        $Counters[$Name] = [double] $Counters[$Name] + $Value
    }
    else {
        $Counters[$Name] = $Value
    }
}

function Get-MotifWorkCounters {
    <#
      .SYNOPSIS
      Extracts Motif's exact work counters from a command's JSON response and optional stdout
      cost lines (matching ADR 0050 / tools/Report-Costs.ps1 / CostTally / TrialPhase.Counts).
    #>
    [CmdletBinding()]
    param(
        [AllowNull()] $Result,
        [string] $StdOut = ''
    )
    $counters = [ordered]@{}

    if ($null -ne $Result) {
        # Top-level exact counters.
        foreach ($name in @('projectLoads', 'grammarExports', 'keptBytes', 'parserProcesses',
            'wordsParsed', 'wordsParsedBefore', 'wordsParsedAfter', 'wordsReusedBefore',
            'wordsScreened', 'screenQueries', 'recordsRead', 'recordsWritten', 'bytesWritten',
            'queries', 'rows', 'statements', 'casesRead', 'readingsBuilt', 'megabytesWritten')) {
            $val = Get-MotifNumericProperty -Object $Result -Name $name
            if ($null -ne $val) { $counters[$name] = $val }
        }

        # ApplyTimings.projectLoads (apply --json).
        if (-not $counters.Contains('projectLoads')) {
            $timings = Get-MotifPropertyValue -Object $Result -Name 'timings'
            $tLoads = Get-MotifNumericProperty -Object $timings -Name 'projectLoads'
            if ($null -ne $tLoads) { $counters['projectLoads'] = $tLoads }
        }

        # Top-level counts dictionary (if emitted directly).
        $topCounts = ConvertTo-MotifPlainDictionary (Get-MotifPropertyValue -Object $Result -Name 'counts')
        if ($null -ne $topCounts) {
            foreach ($k in $topCounts.Keys) {
                $v = Get-MotifNumericProperty -Object $topCounts -Name ([string] $k)
                if ($null -ne $v -and -not $counters.Contains([string] $k)) {
                    $counters[[string] $k] = $v
                }
            }
        }

        # TrialPhase[].projectLoads and counts.* summed across phases.
        $phases = Get-MotifPropertyValue -Object $Result -Name 'phases'
        if ($null -ne $phases -and $phases -is [System.Collections.IEnumerable] -and -not ($phases -is [string])) {
            $phaseTotals = [ordered]@{}
            foreach ($phase in $phases) {
                $pLoads = Get-MotifNumericProperty -Object $phase -Name 'projectLoads'
                if ($null -ne $pLoads) { Add-MotifCounter $phaseTotals 'projectLoads' $pLoads }
                $pCounts = ConvertTo-MotifPlainDictionary (Get-MotifPropertyValue -Object $phase -Name 'counts')
                if ($null -ne $pCounts) {
                    foreach ($k in $pCounts.Keys) {
                        $v = Get-MotifNumericProperty -Object $pCounts -Name ([string] $k)
                        if ($null -ne $v) { Add-MotifCounter $phaseTotals ([string] $k) $v }
                    }
                }
            }
            foreach ($k in $phaseTotals.Keys) {
                if (-not $counters.Contains($k)) { $counters[$k] = $phaseTotals[$k] }
            }
        }

        # CheckResponse.parserWork.{before,after}.
        $parserWork = Get-MotifPropertyValue -Object $Result -Name 'parserWork'
        if ($null -ne $parserWork) {
            $pwBefore = Get-MotifNumericProperty -Object $parserWork -Name 'before'
            $pwAfter = Get-MotifNumericProperty -Object $parserWork -Name 'after'
            if ($null -ne $pwBefore) { $counters['parserWorkBefore'] = $pwBefore }
            if ($null -ne $pwAfter) { $counters['parserWorkAfter'] = $pwAfter }
        }

        # If CheckResponse emitted wordsParsedBefore/After without wordsParsed, sum them for convenience.
        if (-not $counters.Contains('wordsParsed') -and ($counters.Contains('wordsParsedBefore') -or $counters.Contains('wordsParsedAfter'))) {
            $b = if ($counters.Contains('wordsParsedBefore')) { [double] $counters['wordsParsedBefore'] } else { 0.0 }
            $a = if ($counters.Contains('wordsParsedAfter')) { [double] $counters['wordsParsedAfter'] } else { 0.0 }
            $counters['wordsParsed'] = $b + $a
        }
    }

    # Parse ADR 0050 / CommandCost lines from stdout when present.
    if (-not [string]::IsNullOrEmpty($StdOut)) {
        foreach ($match in [regex]::Matches($StdOut, '(?m)^cost: \w+ projectLoads=(\d+) grammarExports=(\d+) keptBytes=(\d+)(?: parserProcesses=(\d+))?')) {
            if (-not $counters.Contains('projectLoads')) { $counters['projectLoads'] = [double] $match.Groups[1].Value }
            if (-not $counters.Contains('grammarExports')) { $counters['grammarExports'] = [double] $match.Groups[2].Value }
            if (-not $counters.Contains('keptBytes')) { $counters['keptBytes'] = [double] $match.Groups[3].Value }
            if ($match.Groups[4].Success -and -not $counters.Contains('parserProcesses')) { $counters['parserProcesses'] = [double] $match.Groups[4].Value }
        }
    }

    # Return in deterministic key order.
    $ordered = [ordered]@{}
    foreach ($name in $script:KnownWorkCounters) {
        if ($counters.Contains($name)) { $ordered[$name] = $counters[$name] }
    }
    foreach ($name in @($counters.Keys | Where-Object { $_ -notin $script:KnownWorkCounters } | Sort-Object)) {
        $ordered[$name] = $counters[$name]
    }
    return $ordered
}

function Get-MotifMedian {
    param([double[]] $Values)
    if (-not $Values -or $Values.Length -eq 0) { return $null }
    $sorted = [double[]] $Values.Clone()
    [Array]::Sort($sorted)
    return ($sorted[($sorted.Length - 1) -shr 1] + $sorted[$sorted.Length -shr 1]) / 2.0
}

function Get-MotifSampleStdDev {
    param([double[]] $Values)
    if (-not $Values -or $Values.Length -lt 2) { return 0.0 }
    $mean = 0.0
    foreach ($v in $Values) { $mean += $v }
    $mean /= $Values.Length
    $sumSq = 0.0
    foreach ($v in $Values) {
        $d = $v - $mean
        $sumSq += $d * $d
    }
    return [Math]::Sqrt($sumSq / ($Values.Length - 1))
}

function Compare-MotifWorkCounters {
    <#
      .SYNOPSIS
      Compares old and new work counters (fewer = better, equal = same, more = worse).
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][System.Collections.IDictionary] $OldCounters,
        [Parameter(Mandatory)][System.Collections.IDictionary] $NewCounters
    )
    $allKeys = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($k in $OldCounters.Keys) { [void] $allKeys.Add([string] $k) }
    foreach ($k in $NewCounters.Keys) { [void] $allKeys.Add([string] $k) }

    $items = [System.Collections.Generic.List[object]]::new()
    $notCompared = [System.Collections.Generic.List[string]]::new()
    $anyBetter = $false
    $anyWorse = $false
    $comparedCount = 0

    $orderedKeys = @($script:KnownWorkCounters | Where-Object { $allKeys.Contains($_) }) +
        @($allKeys | Where-Object { $_ -notin $script:KnownWorkCounters } | Sort-Object)

    foreach ($key in $orderedKeys) {
        $hasOld = $OldCounters.Contains($key)
        $hasNew = $NewCounters.Contains($key)
        if (-not ($hasOld -and $hasNew)) {
            $side = if ($hasOld) { 'old only' } else { 'new only' }
            $notCompared.Add("$key ($side)")
            continue
        }
        $oldVal = [double] $OldCounters[$key]
        $newVal = [double] $NewCounters[$key]
        $delta = $newVal - $oldVal
        $v = if ($delta -lt 0) { $anyBetter = $true; 'better' } elseif ($delta -gt 0) { $anyWorse = $true; 'worse' } else { 'same' }
        $comparedCount++
        $items.Add([ordered]@{
            counter = $key
            old = $oldVal
            new = $newVal
            delta = $delta
            verdict = $v
        })
    }

    $verdict = if ($comparedCount -eq 0) { 'cannot tell' }
        elseif ($anyWorse) { 'worse' }
        elseif ($anyBetter) { 'better' }
        else { 'same' }

    return [ordered]@{
        verdict = $verdict
        comparedCount = $comparedCount
        counters = $items.ToArray()
        notCompared = $notCompared.ToArray()
    }
}

function Get-MotifPairedTimingVerdict {
    <#
      .SYNOPSIS
      Compares interleaved paired measurements (old vs new across rounds) and returns
      better, same, worse, or cannot tell when run-to-run variation exceeds the delta.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][double[]] $OldValues,
        [Parameter(Mandatory)][double[]] $NewValues,
        [string] $Metric = 'seconds'
    )
    if ($OldValues.Length -ne $NewValues.Length -or $OldValues.Length -eq 0) {
        return [ordered]@{
            metric = $Metric
            rounds = 0
            oldMedian = $null
            newMedian = $null
            deltaMedian = $null
            noise = $null
            diffStdDev = $null
            diffRange = $null
            verdict = 'cannot tell'
            reason = 'paired measurements are missing or mismatched'
        }
    }

    $n = $OldValues.Length
    $oldMedian = Get-MotifMedian $OldValues
    $newMedian = Get-MotifMedian $NewValues
    $diffs = [double[]]::new($n)
    $minDiff = [double]::PositiveInfinity
    $maxDiff = [double]::NegativeInfinity
    for ($i = 0; $i -lt $n; $i++) {
        $d = $NewValues[$i] - $OldValues[$i]
        $diffs[$i] = $d
        if ($d -lt $minDiff) { $minDiff = $d }
        if ($d -gt $maxDiff) { $maxDiff = $d }
    }
    $deltaMedian = Get-MotifMedian $diffs
    $diffRange = $maxDiff - $minDiff
    $diffStdDev = Get-MotifSampleStdDev $diffs

    if ($n -lt 2) {
        return [ordered]@{
            metric = $Metric
            rounds = $n
            oldMedian = [Math]::Round($oldMedian, 4)
            newMedian = [Math]::Round($newMedian, 4)
            deltaMedian = [Math]::Round($deltaMedian, 4)
            noise = $null
            diffStdDev = $null
            diffRange = 0.0
            verdict = 'cannot tell'
            reason = 'only 1 round; need at least 2 interleaved rounds to measure variation'
        }
    }

    $noise = [Math]::Max($diffStdDev, $diffRange / 2.0)
    $absDelta = [Math]::Abs($deltaMedian)

    if ($absDelta -eq 0.0 -and $noise -eq 0.0) {
        $verdict = 'same'
        $reason = 'identical across all rounds'
    }
    elseif ($noise -ge $absDelta) {
        $verdict = 'cannot tell'
        $reason = [string]::Format($script:Invariant, 'variation ({0:G4}) >= difference ({1:G4})', $noise, $absDelta)
    }
    elseif ($deltaMedian -lt 0) {
        $verdict = 'better'
        $reason = [string]::Format($script:Invariant, 'difference ({0:G4}) exceeds variation ({1:G4})', $deltaMedian, $noise)
    }
    else {
        $verdict = 'worse'
        $reason = [string]::Format($script:Invariant, 'difference (+{0:G4}) exceeds variation ({1:G4})', $deltaMedian, $noise)
    }

    return [ordered]@{
        metric = $Metric
        rounds = $n
        oldMedian = [Math]::Round($oldMedian, 4)
        newMedian = [Math]::Round($newMedian, 4)
        deltaMedian = [Math]::Round($deltaMedian, 4)
        noise = [Math]::Round($noise, 4)
        diffStdDev = [Math]::Round($diffStdDev, 4)
        diffRange = [Math]::Round($diffRange, 4)
        verdict = $verdict
        reason = $reason
    }
}

function Get-MotifInterleavedSchedule {
    <#
      .SYNOPSIS
      Produces an alternating A/B, B/A, A/B... schedule so old and new builds take turns
      and order/warm-up bias is balanced across rounds.
    #>
    [CmdletBinding()]
    param([int] $Rounds = 3)
    if ($Rounds -lt 1) { throw 'Rounds must be at least 1.' }
    $schedule = [System.Collections.Generic.List[object]]::new()
    for ($r = 1; $r -le $Rounds; $r++) {
        if ($r % 2 -eq 1) {
            $schedule.Add([ordered]@{ Round = $r; Order = @('old', 'new') })
        }
        else {
            $schedule.Add([ordered]@{ Round = $r; Order = @('new', 'old') })
        }
    }
    return $schedule.ToArray()
}

function Get-MotifAggregateVerdict {
    param([string[]] $Verdicts)
    $list = @($Verdicts | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($list.Count -eq 0) { return 'cannot tell' }
    if ($list -contains 'worse') { return 'worse' }
    if ($list -contains 'better') { return 'better' }
    if ($list -contains 'cannot tell') { return 'cannot tell' }
    return 'same'
}

function Get-MotifOverallVerdict {
    <#
      .SYNOPSIS
      Combines per-job results, work, timing, and peak RSS verdicts in strict priority order:
      results first (faster wrong answer is worse), then counted work, then time and peak RSS.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object[]] $JobComparisons,
        [string] $AllowResultChange
    )
    $resultVerdict = Get-MotifAggregateVerdict @($JobComparisons | ForEach-Object { $_.results.verdict })
    $workVerdict = Get-MotifAggregateVerdict @($JobComparisons | ForEach-Object { $_.work.verdict })
    $timeVerdict = Get-MotifAggregateVerdict @($JobComparisons | ForEach-Object { $_.time.verdict })
    $rssVerdict = Get-MotifAggregateVerdict @($JobComparisons | ForEach-Object { $_.rss.verdict })

    $overall = if ($resultVerdict -eq 'worse') {
        'worse'
    }
    elseif ($workVerdict -eq 'worse') {
        'worse'
    }
    elseif ($workVerdict -eq 'better') {
        'better'
    }
    elseif ($timeVerdict -eq 'worse' -or $rssVerdict -eq 'worse') {
        'worse'
    }
    elseif ($timeVerdict -eq 'better' -or $rssVerdict -eq 'better') {
        'better'
    }
    elseif ($timeVerdict -eq 'cannot tell' -or $rssVerdict -eq 'cannot tell') {
        'cannot tell'
    }
    else {
        'same'
    }

    return [ordered]@{
        verdict = $overall
        results = $resultVerdict
        work = $workVerdict
        time = $timeVerdict
        rss = $rssVerdict
        resultChangeAllowed = -not [string]::IsNullOrWhiteSpace($AllowResultChange)
        allowReason = if (-not [string]::IsNullOrWhiteSpace($AllowResultChange)) { $AllowResultChange } else { $null }
    }
}

function Format-MotifTrendLine {
    <#
      .SYNOPSIS
      Formats a single tab-delimited summary line suitable for stdout and -HistoryFile.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] $Report,
        [switch] $Redact
    )
    $ts = if ($Report.timestampUtc) { [string] $Report.timestampUtc } else { [DateTimeOffset]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ', $script:Invariant) }
    $parts = @(
        $ts,
        "verdict=$($Report.verdict)",
        "results=$($Report.results)",
        "work=$($Report.work)",
        "time=$($Report.time)",
        "rss=$($Report.rss)",
        "jobs=$(@($Report.jobs).Count)",
        "rounds=$($Report.rounds)",
        "old=$($Report.oldLabel)",
        "new=$($Report.newLabel)"
    )
    if ($Redact -or $Report.privateProject) {
        $parts += 'project=private'
    }
    if ($Report.allowReason) {
        $cleanReason = ([string] $Report.allowReason) -replace '[\r\n\t]+', ' '
        $parts += "allowed=$cleanReason"
    }
    return ($parts -join "`t")
}

function Format-MotifNumber {
    param([AllowNull()] $Value, [int] $Decimals = 0)
    if ($null -eq $Value) { return 'n/a' }
    if ($Decimals -le 0) {
        return [string]::Format($script:Invariant, '{0:N0}', [double] $Value)
    }
    return [string]::Format($script:Invariant, "{0:N$Decimals}", [double] $Value)
}

function Format-MotifComparisonReport {
    <#
      .SYNOPSIS
      Renders the human-readable comparison report with results strictly before work and timing.
      When -Redact is set, emits only counts, times, RSS, and verdicts (no private project data).
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] $Report,
        [switch] $Redact
    )
    $lines = [System.Collections.Generic.List[string]]::new()
    $isPrivate = $Redact -or [bool] $Report.privateProject
    $lines.Add("Build comparison: $($Report.oldLabel) -> $($Report.newLabel)  [verdict: $($Report.verdict)]")
    $scope = if ($isPrivate) { 'private project (counts and times only)' } else { 'synthetic jobs' }
    $lines.Add("Scope: $scope | Jobs: $(@($Report.jobs).Count) | Interleaved rounds: $($Report.rounds)")
    if ($Report.allowReason) {
        $lines.Add("Allowed result change: $($Report.allowReason)")
    }
    $lines.Add('')

    # 1. Results FIRST (a faster wrong answer is worse).
    $lines.Add("1. Results: $($Report.results)")
    foreach ($job in @($Report.jobs)) {
        $lines.Add("   - $($job.name): $($job.results.verdict) ($($job.results.summary))")
    }
    $lines.Add('')

    # 2. Counted work SECOND.
    $lines.Add("2. Counted work: $($Report.work)")
    foreach ($job in @($Report.jobs)) {
        $lines.Add("   - $($job.name): $($job.work.verdict)")
        $unknownCounters = 0
        foreach ($c in @($job.work.counters)) {
            if ($isPrivate -and ($c.counter -notin $script:KnownWorkCounters)) {
                $unknownCounters++
                continue
            }
            $sign = if ($c.delta -gt 0) { '+' } else { '' }
            $lines.Add("       $($c.counter): $(Format-MotifNumber $c.old) -> $(Format-MotifNumber $c.new) ($sign$(Format-MotifNumber $c.delta), $($c.verdict))")
        }
        if ($unknownCounters -gt 0) {
            $lines.Add("       ($unknownCounters additional counter(s) redacted in private mode)")
        }
        if (@($job.work.notCompared).Count -gt 0) {
            if ($isPrivate) {
                $knownNc = @($job.work.notCompared | Where-Object { ($_ -split ' ')[0] -in $script:KnownWorkCounters })
                $redactedNcCount = @($job.work.notCompared).Count - $knownNc.Count
                $ncParts = @($knownNc)
                if ($redactedNcCount -gt 0) { $ncParts += "$redactedNcCount unknown counter(s)" }
                $lines.Add("       not compared: $($ncParts -join ', ')")
            }
            else {
                $lines.Add("       not compared: $((@($job.work.notCompared)) -join ', ')")
            }
        }
    }
    $lines.Add('')

    # 3. Time and peak memory (RSS) THIRD.
    $rssNote = if ($IsWindows) { 'top-level CLI PeakWorkingSet64' } else { 'largest terminated child ru_maxrss' }
    $lines.Add("3. Time and peak memory (RSS, $rssNote): time=$($Report.time), rss=$($Report.rss)")
    foreach ($job in @($Report.jobs)) {
        $t = $job.time
        $r = $job.rss
        $tOld = if ($null -ne $t.oldMedian) { "$(Format-MotifNumber $t.oldMedian 3) s" } else { 'n/a' }
        $tNew = if ($null -ne $t.newMedian) { "$(Format-MotifNumber $t.newMedian 3) s" } else { 'n/a' }
        $rOld = if ($null -ne $r.oldMedian) { "$(Format-MotifNumber ($r.oldMedian / 1MB) 1) MiB" } else { 'n/a' }
        $rNew = if ($null -ne $r.newMedian) { "$(Format-MotifNumber ($r.newMedian / 1MB) 1) MiB" } else { 'n/a' }
        $lines.Add("   - $($job.name): time $($t.verdict) ($tOld -> $tNew; $($t.reason)) | rss $($r.verdict) ($rOld -> $rNew; $($r.reason))")
    }
    $lines.Add('')

    $trend = if ($Report.trendLine) { [string] $Report.trendLine } else { Format-MotifTrendLine -Report $Report -Redact:$isPrivate }
    $lines.Add("Trend: $trend")
    return ($lines -join "`n")
}

Export-ModuleMember -Function @(
    'Get-MotifComparisonJobCatalog',
    'ConvertTo-MotifNormalizedResult',
    'Compare-MotifJobResults',
    'Get-MotifWorkCounters',
    'Compare-MotifWorkCounters',
    'Get-MotifPairedTimingVerdict',
    'Get-MotifInterleavedSchedule',
    'Get-MotifOverallVerdict',
    'Format-MotifTrendLine',
    'Format-MotifComparisonReport'
)
