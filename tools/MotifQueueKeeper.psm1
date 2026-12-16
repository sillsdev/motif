Set-StrictMode -Version Latest

# Pure decision logic for tools/queue-keeper.ps1: no network, no clock, so tools/MotifQueueKeeper.Tests.ps1 can pin it.

# A workflow run is dead when it belongs to a merge-queue group branch that GitHub no longer lists.
function Get-DeadQueueRuns {
    [CmdletBinding()]
    param([object[]] $Runs = @(), [string[]] $LiveRefs = @())

    $live = @{}
    foreach ($ref in $LiveRefs) { $live[($ref -replace '^refs/heads/', '')] = $true }
    foreach ($run in $Runs) {
        if ($run.status -eq 'completed') { continue }
        if (-not ([string]$run.head_branch).StartsWith('gh-readonly-queue/')) { continue }
        if ($live.ContainsKey([string]$run.head_branch)) { continue }
        $run
    }
}

# xUnit prints "[xUnit.net 00:00:01.2]     Ns.Class.Method [FAIL]" (and a theory's arguments after the name).
# Returns the distinct fully qualified test names, without arguments, in order of first appearance.
function Get-FailedTestNames {
    [CmdletBinding()]
    param([string] $LogText)

    $seen = [System.Collections.Generic.List[string]]::new()
    foreach ($line in ($LogText -split "`r?`n")) {
        $clean = $line -replace '^\d{4}-\d\d-\d\dT[\d:.]+Z\s*', '' -replace '\x1b\[[\d;]*m', ''
        if ($clean -match '^(?:\[xUnit\.net [\d:.]+\]\s+)?(\S+?)(?:\(.*\))? \[FAIL\]\s*$') {
            $name = $Matches[1]
            if ($name -match '^[A-Za-z_][\w.]*\.[A-Za-z_]\w*$' -and -not $seen.Contains($name)) { $seen.Add($name) }
        }
    }
    , $seen.ToArray()
}

# A test counts as named in an issue when its full name, or Class.Method, appears as a whole token: the characters
# either side may not continue an identifier, so Ns.C.Method never matches inside Ns.C.MethodTwo, and a bare method
# name never matches at all.
function Test-NamedInText {
    [CmdletBinding()]
    param([string] $TestName, [string] $Text)

    if (-not $Text) { return $false }
    $parts = $TestName -split '\.'
    $forms = @($TestName)
    if ($parts.Count -ge 3) { $forms += ($parts[-2] + '.' + $parts[-1]) }
    foreach ($form in $forms) {
        if ($Text -cmatch ('(?<![\w.])' + [regex]::Escape($form) + '(?![\w]|\.\w)')) { return $true }
    }
    return $false
}

# Decides whether a PR evicted for failed checks may be requeued. Returns Requeue (bool) and Reason.
#   FailingTests    fully qualified names from the failed queue run
#   FlakeTexts      title plus body of each open issue labelled flake
#   QuarantineNames tests the caller treats as quarantined; the keeper passes none, since a quarantined test never gates a queue run
#   PrFiles         paths changed by the PR
#   TestFiles       hashtable of test name to the repo path that defines its class
#   RequeuesToday   requeues the keeper already made for this PR today
function Get-RequeueDecision {
    [CmdletBinding()]
    param(
        [string[]] $FailingTests = @(),
        [string[]] $FlakeTexts = @(),
        [string[]] $QuarantineNames = @(),
        [string[]] $PrFiles = @(),
        [hashtable] $TestFiles = @{},
        [int] $RequeuesToday = 0,
        [int] $MaxPerDay = 2,
        # One entry per non-success job of the failed run: Name, Conclusion, Tests (names parsed from its log).
        [object[]] $Jobs = $null
    )

    if ($null -ne $Jobs) {
        foreach ($job in $Jobs) {
            if ($job.Conclusion -ne 'failure') { return [pscustomobject]@{ Requeue = $false; Reason = "job '$($job.Name)' ended $($job.Conclusion), not a test failure" } }
            if (@($job.Tests).Count -eq 0) { return [pscustomobject]@{ Requeue = $false; Reason = "job '$($job.Name)' failed with no [FAIL] test names in its log" } }
        }
    }

    if ($FailingTests.Count -eq 0) { return [pscustomobject]@{ Requeue = $false; Reason = 'no [FAIL] test names found in the failed job logs' } }
    if ($RequeuesToday -ge $MaxPerDay) { return [pscustomobject]@{ Requeue = $false; Reason = "already requeued $RequeuesToday time(s) today" } }

    foreach ($test in $FailingTests) {
        if (-not ($TestFiles.ContainsKey($test) -and $TestFiles[$test])) {
            return [pscustomobject]@{ Requeue = $false; Reason = "no source file found for $test at the PR head, so the diff guard cannot clear it" }
        }
        if ($PrFiles -contains $TestFiles[$test]) {
            return [pscustomobject]@{ Requeue = $false; Reason = "$test is defined in $($TestFiles[$test]), which this PR changes" }
        }
    }
    foreach ($test in $FailingTests) {
        $quarantined = $QuarantineNames -contains $test
        $inFlake = $false
        foreach ($text in $FlakeTexts) { if (Test-NamedInText -TestName $test -Text $text) { $inFlake = $true; break } }
        if (-not ($quarantined -or $inFlake)) {
            return [pscustomobject]@{ Requeue = $false; Reason = "$test is not named in an open flake issue and is not quarantined" }
        }
    }
    [pscustomobject]@{ Requeue = $true; Reason = "all $($FailingTests.Count) failing test(s) are known flakes" }
}

# True when the PR's latest queue event is a failed_checks removal: it was evicted and nobody has requeued it since.
function Get-LatestEvictionReason {
    [CmdletBinding()]
    param([object[]] $Events = @())

    $last = $Events | Select-Object -Last 1
    if ($last -and $last.__typename -eq 'RemovedFromMergeQueueEvent') { return [string]$last.reason }
    return $null
}

# The latest queue event when it is a removal (the PR was evicted and nobody has requeued it since); else $null.
function Get-LatestEviction {
    [CmdletBinding()]
    param([object[]] $Events = @())

    $last = $Events | Select-Object -Last 1
    if ($last -and $last.__typename -eq 'RemovedFromMergeQueueEvent') { return $last }
    return $null
}

# Decides whether a PR evicted for merge_conflict or failed_checks may be requeued because it was pushed to since.
# Returns Action (Requeue, Wait, Skip or NeedChecks) and Reason. Requires: open, not a draft, base main, head committed after the
# eviction, mergeable MERGEABLE, and every required check on the head green (Buckets from `gh pr checks --required`).
function Get-PushedSinceEvictionDecision {
    [CmdletBinding()]
    param(
        [string] $State = 'OPEN',
        [bool] $IsDraft = $false,
        [string] $BaseRef = 'main',
        $EvictedAt,
        $HeadCommittedAt,
        [string] $Mergeable = 'UNKNOWN',
        # $null means the checks have not been fetched yet: the cheap tests run first and NeedChecks asks for them.
        $CheckBuckets = $null,
        # An eviction before any queue run existed (see Test-InstantEviction) needs no later push: nothing was ever built.
        [switch] $NothingBuilt
    )

    function Skip([string] $Why) { [pscustomobject]@{ Action = 'Skip'; Reason = $Why } }
    if ($State -ne 'OPEN') { return Skip "state is $State" }
    if ($IsDraft) { return Skip 'it is a draft' }
    if ($BaseRef -ne 'main') { return Skip "base is $BaseRef, not main" }
    if (-not $NothingBuilt -and ($null -eq $HeadCommittedAt -or $null -eq $EvictedAt -or ([datetime]$HeadCommittedAt) -le ([datetime]$EvictedAt))) { return Skip 'head is not newer than the eviction' }
    if ($Mergeable -ne 'MERGEABLE') { return Skip "mergeable is $Mergeable" }
    if ($null -eq $CheckBuckets) { return [pscustomobject]@{ Action = 'NeedChecks'; Reason = 'cheap tests passed; required checks not fetched' } }
    $buckets = @($CheckBuckets)
    $bad = @($buckets | Where-Object { $_ -notin 'pass', 'skipping', 'pending' })
    if ($bad.Count -gt 0) { return Skip "required checks not green ($($bad -join ', '))" }
    if (@($buckets | Where-Object { $_ -eq 'pending' }).Count -gt 0) { return [pscustomobject]@{ Action = 'Wait'; Reason = 'waiting for checks' } }
    if ($buckets.Count -eq 0) { return [pscustomobject]@{ Action = 'Wait'; Reason = 'waiting for checks (none reported yet)' } }
    [pscustomobject]@{ Action = 'Requeue'; Reason = $(if ($NothingBuilt) { 'evicted before a queue run existed, mergeable, required checks green' } else { 'pushed since the eviction, mergeable, required checks green' }) }
}

# Reads the result of `gh pr checks --required --json name,bucket`, which exits 0 (all pass), 1 (a failure, or none
# required) or 8 (pending) and still prints JSON on stdout. Pass stdout only: stderr warnings stay out of it, and any
# text before the JSON array is ignored. Returns Ok, Buckets and Error.
function ConvertFrom-RequiredChecksResult {
    [CmdletBinding()]
    param([int] $ExitCode, [string] $Stdout)

    if ($ExitCode -notin 0, 1, 8) { return [pscustomobject]@{ Ok = $false; Buckets = @(); Error = "gh pr checks exited $ExitCode" } }
    $start = ([string]$Stdout).IndexOf('[')
    if ($start -lt 0) { return [pscustomobject]@{ Ok = $false; Buckets = @(); Error = 'gh pr checks printed no JSON' } }
    try { $items = @(([string]$Stdout).Substring($start) | ConvertFrom-Json) }
    catch { return [pscustomobject]@{ Ok = $false; Buckets = @(); Error = "gh pr checks JSON did not parse: $($_.Exception.Message)" } }
    [pscustomobject]@{ Ok = $true; Buckets = @($items | ForEach-Object { [string]$_.bucket }); Error = $null }
}

# True for an invalid_merge_commit eviction under 60 s after the PR was added: the queue could not build its group commit
# (an enqueue in the same second as a push races GitHub computing the merge commit), so no merge_group run ever existed.
function Test-InstantEviction {
    [CmdletBinding()]
    param([string] $Reason, $AddedAt, $EvictedAt)
    if ($Reason -ne 'invalid_merge_commit' -or $null -eq $AddedAt -or $null -eq $EvictedAt) { return $false }
    $seconds = ([datetime]$EvictedAt - [datetime]$AddedAt).TotalSeconds
    $seconds -ge 0 -and $seconds -lt 60
}

# The latest AddedToMergeQueueEvent before the given eviction, or $null.
function Get-EnqueueBeforeEviction {
    [CmdletBinding()]
    param([object[]] $Events = @(), $Eviction)
    $added = @($Events | Where-Object { $_.__typename -eq 'AddedToMergeQueueEvent' -and ([datetime]$_.createdAt) -le ([datetime]$Eviction.createdAt) })
    if ($added.Count -eq 0) { return $null }
    $added[-1]
}

# Only these evictions are the keeper's to undo; a manual dequeue (or any other reason) is never requeued.
function Test-RequeueableEvictionReason {
    [CmdletBinding()]
    param([string] $Reason)
    $Reason -in 'failed_checks', 'merge_conflict', 'invalid_merge_commit'
}

# githubstatus.com components.json: the Actions component is anything but "operational" during an outage. Returns the
# status text ("degraded_performance", "partial_outage", "major_outage"), or $null when Actions is operational or the
# payload does not name an Actions component (an unreadable status page is not an outage).
function Get-ActionsOutage {
    [CmdletBinding()]
    param([string] $StatusJson)

    try { $doc = $StatusJson | ConvertFrom-Json } catch { return $null }
    if (-not $doc -or -not $doc.PSObject.Properties['components']) { return $null }
    $actions = @($doc.components | Where-Object { $_.name -eq 'Actions' } | Select-Object -First 1)
    if ($actions.Count -eq 0 -or -not $actions[0]) { return $null }
    $status = [string]$actions[0].status
    if ($status -and $status -ne 'operational') { return $status }
    $null
}
