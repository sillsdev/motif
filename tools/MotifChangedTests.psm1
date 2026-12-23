Set-StrictMode -Version Latest

<#
  .SYNOPSIS
  Changed-files test selection for test.ps1 -Changed, from a measured per-class coverage map.

  .DESCRIPTION
  test.ps1 -BuildMap runs the full suite once under coverlet with CoverageMapRecorder, which attributes executed
  source files to the test class that ran. Merge-MotifCoverageMap folds the per-process files into one JSON map
  keyed by the commit it was built at. Select-MotifChangedTests then reads `git diff` and returns the classes to
  run, with the reason for each, or Full when anything is unknown. See docs/testing-changed-files.md.
#>

# Files whose change can alter how every test builds or runs: the selection gives up and runs everything.
$script:FullRunPatterns = @(
    '^(build\.ps1|test\.ps1|Motif\.sln|nuget\.config|SilVersions\.props|global\.json|\.editorconfig)$'
    '^Directory\.(Build|Packages)\.[^/]+$'
    '(^|/)Directory\.(Build|Packages)\.[^/]+$'
    '\.(csproj|props|targets|slnx?|runsettings)$'
    '^\.config/'
    '^\.github/workflows/'
    '^tools/.*\.(ps1|psm1|psd1|json|py|sh|txt|toml|xml)$'
)
# Store schema and upgrade code: a change can break stores no single class exercises, so everything runs.
$script:FullRunSourcePatterns = @(
    '^src/SIL\.Motif\.Host/Store/(MachineSchema|MotifSchema|MotifStoreUpgrade|MotifStoreVersion|StoreUpgrade)[^/]*$'
    '^src/SIL\.Motif\.RecordStore/RecordSqlite[^/]*\.cs$'
)
# Changes no test reads, unless a test names the file in a string literal.
$script:InertPatterns = @('^docs/', '^site/', '^plugin/', '^licenses/', '\.md$', '^LICENSE$', '^\.github/', '^\.gitignore$', '^\.gitattributes$')

# What a developer machine may run in one go, in recorded test-seconds, and what a class nobody has timed counts for.
$script:LocalCapSeconds = 1000.0
$script:UnrecordedClassSeconds = 10.0

# GitHub Actions sets CI=true; the same test test.ps1 uses to exempt CI from its stale-binary refusal.
function Test-MotifCiRun { return [string] $env:CI -match '^(?i:true|1|yes)$' }

<#
  .SYNOPSIS
  Why test.ps1 must not start this run on a developer machine; empty when it may.

  .DESCRIPTION
  -All, -BuildMap, -Coverage, -RunShard and -Project are refused when what they select is recorded above the cap.
  CI, a stated -AllHere reason, a -Filter run, -Quarantined and -PlanShards (which runs nothing) are allowed.
#>
function Get-MotifFullRunRefusal {
    [CmdletBinding()]
    param(
        [switch] $All,
        [switch] $BuildMap,
        [switch] $Coverage,
        [string] $RunShard,
        [switch] $Quarantined,
        [int] $PlanShards,
        [string[]] $Project,
        [string] $Filter,
        [string] $AllHere,
        [Parameter(Mandatory)][bool] $CI,
        [string] $ProjectSecondsPath,
        [double] $CapSeconds = $script:LocalCapSeconds
    )
    if ($CI -or "$AllHere".Trim() -or $Quarantined -or $PlanShards -gt 0 -or $Filter) { return '' }
    if (-not ($All -or $BuildMap -or $Coverage -or $RunShard -or $Project)) { return '' }
    $switches = @(
        if ($BuildMap) { '-BuildMap' }
        if ($All) { '-All' }
        if ($Coverage) { '-Coverage' }
        if ($RunShard) { "-RunShard $RunShard" }
        if ($Project) { "-Project $($Project -join ',')" }
    ) -join ' '
    $measured = ''
    if ($Project -and -not $BuildMap) {
        # Project names match whatever their case, as test.ps1's own selection does.
        $recorded = @{}
        if ($ProjectSecondsPath -and (Test-Path -LiteralPath $ProjectSecondsPath)) {
            $file = Get-Content -LiteralPath $ProjectSecondsPath -Raw | ConvertFrom-Json -AsHashtable
            foreach ($key in $file.Keys) { $recorded[$key] = [double] $file[$key] }
        }
        $seconds = 0.0
        foreach ($name in $Project) { $seconds += if ($recorded.ContainsKey($name)) { $recorded[$name] } else { $script:UnrecordedClassSeconds } }
        if ($seconds -le $CapSeconds) { return '' }
        $measured = ' (about {0:F0} recorded test-seconds, limit {1:F0})' -f $seconds, $CapSeconds
    }
    return (@(
        "test.ps1 $switches$measured does not run on a developer machine: CI runs the full suite on every PR push, drafts included."
        'Instead: run the affected tests (./test.ps1, or -All -Project <name> -Filter <expression>), push a draft PR and read CI.'
        "To run it here anyway, say why: ./test.ps1 $switches -AllHere `"<reason>`""
    ) -join [Environment]::NewLine)
}

# Prints why a run is refused, or what let it through; false means stop. Takes Get-MotifFullRunRefusal's parameters.
function Confirm-MotifFullRun {
    [CmdletBinding()]
    param(
        [switch] $All,
        [switch] $BuildMap,
        [switch] $Coverage,
        [string] $RunShard,
        [switch] $Quarantined,
        [int] $PlanShards,
        [string[]] $Project,
        [string] $Filter,
        [string] $AllHere,
        [Parameter(Mandatory)][bool] $CI,
        [string] $ProjectSecondsPath
    )
    $run = @{} + $PSBoundParameters
    $refusal = Get-MotifFullRunRefusal @run
    if ($refusal) { Write-Host $refusal -ForegroundColor Red; return $false }
    if ($AllHere) { Write-Host "Full run on this machine (-AllHere): $AllHere" -ForegroundColor Yellow }
    $run.CI = $false
    if ($CI -and (Get-MotifFullRunRefusal @run)) { Write-Host 'CI is set, so the developer-machine limit on full runs does not apply.' }
    return $true
}

<#
  .SYNOPSIS
  Cuts a -Changed selection that is above the cap down to the changed test classes and the closest others.

  .DESCRIPTION
  Closest means the largest share of the files a class covers are files this diff changed; ties, including no share,
  go to the classes the selection rules named, then to the cheapest. Changed test classes always run, with their
  nested classes; a class with no test counts nothing. In that order
  each further class is taken if it still fits under the cap. A full-suite selection is cut from every mapped and
  unmapped test class. Returns the selection unchanged in CI or when nothing has to be left out; otherwise a copy
  with Full false and a Capped property that names what was left out.
#>
function Limit-MotifChangedSelection {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] $Selection,
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][string] $MapPath,
        [Parameter(Mandatory)][bool] $CI,
        [string] $WeightsPath,
        [string] $Head,
        [double] $CapSeconds = $script:LocalCapSeconds
    )
    if ($CI) {
        Write-Host '  CI is set, so the developer-machine cap on a -Changed selection does not apply.'
        return $Selection
    }
    $map = if ($Selection.PSObject.Properties['MapData']) { $Selection.MapData } else { Read-MotifCoverageMap -Path $MapPath }
    $weights = @{}
    if ($WeightsPath -and (Test-Path -LiteralPath $WeightsPath)) {
        $weights = Get-Content -LiteralPath $WeightsPath -Raw | ConvertFrom-Json -AsHashtable
    }
    $changedFiles = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($change in @($Selection.Changes)) { [void] $changedFiles.Add([string] $change.Path) }
    $declared = @(if ($Selection.PSObject.Properties['DeclaredEntries']) { $Selection.DeclaredEntries })

    $candidates = [System.Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
    function Add-Candidate([string] $name, [string] $project) {
        if ($candidates.ContainsKey($name)) { return $candidates[$name] }
        $info = if ($map.classes.ContainsKey($name)) { $map.classes[$name] } else { $null }
        $seconds = if ($weights.ContainsKey($name)) { [double] $weights[$name] }
            elseif ($info) { [double] $info.s } else { $script:UnrecordedClassSeconds }
        $share = 0.0
        if ($info -and @($info.f).Count -gt 0) {
            $hits = @($info.f | Where-Object { $changedFiles.Contains([string] $map.files[[int] $_]) }).Count
            $share = $hits / @($info.f).Count
        }
        $candidates[$name] = [pscustomobject]@{
            Name = $name; Project = $project; Seconds = $seconds; Share = $share; Named = $false; Changed = $false
            Reasons = [System.Collections.Generic.List[string]]::new()
        }
        return $candidates[$name]
    }
    foreach ($name in $Selection.Classes.Keys) {
        $info = $Selection.Classes[$name]
        $candidate = Add-Candidate $name $info.Project
        $candidate.Named = $true
        foreach ($reason in $info.Reasons) { $candidate.Reasons.Add($reason) }
    }
    # Declared entries cover what the map has never seen: classes in changed test files, and unmapped classes. A
    # changed file's entries also name its helpers and fakes, which hold no test and so are not candidates.
    $testClasses = @(if ($Selection.PSObject.Properties['SourceTestClasses']) { $Selection.SourceTestClasses }
        else { Get-MotifSourceTestClasses -RepoRoot $RepoRoot -Head $Head })
    $testNames = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($sourceClass in $testClasses) { [void] $testNames.Add($sourceClass.Name) }
    $mapped = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($name in $map.classes.Keys) { [void] $mapped.Add(($name -split '\+')[0]) }
    $inTestProject = @($declared | Where-Object { $_.Project -match '^SIL\.Motif\.Tests\.(?!Support$)' })
    $changedEntries = @($inTestProject | Where-Object { -not $_.PSObject.Properties['Unmapped'] })
    $changedNames = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($entry in $changedEntries) { if (-not $entry.Entry.EndsWith('+*')) { [void] $changedNames.Add($entry.Entry) } }
    foreach ($entry in $inTestProject) {
        if ($entry.Entry.EndsWith('+*')) { continue }
        $unmapped = [bool] $entry.PSObject.Properties['Unmapped']
        if (-not $unmapped -and ($mapped.Contains($entry.Entry) -or -not $testNames.Contains($entry.Entry))) { continue }
        $candidate = Add-Candidate $entry.Entry $entry.Project
        $candidate.Named = $true
        if (-not $unmapped -and $candidate.Reasons.Count -eq 0) { $candidate.Reasons.Add('declared in a changed test file') }
    }
    foreach ($candidate in $candidates.Values) {
        if ($changedNames.Contains(($candidate.Name -split '\+')[0])) { $candidate.Changed = $true }
    }
    if ($Selection.Full) {
        foreach ($name in $map.classes.Keys) { [void] (Add-Candidate $name ([string] $map.classes[$name].p)) }
        foreach ($sourceClass in $testClasses) {
            if (-not $mapped.Contains($sourceClass.Name)) { [void] (Add-Candidate $sourceClass.Name $sourceClass.Project) }
        }
    }

    $total = 0.0
    foreach ($candidate in $candidates.Values) { $total += $candidate.Seconds }
    if ($total -le $CapSeconds) { return $Selection }

    $taken = [System.Collections.Generic.List[object]]::new()
    $left = [System.Collections.Generic.List[object]]::new()
    $seconds = 0.0
    foreach ($candidate in @($candidates.Values | Where-Object Changed | Sort-Object Name)) {
        $taken.Add($candidate); $seconds += $candidate.Seconds
    }
    $changedSeconds = $seconds
    $others = @($candidates.Values | Where-Object { -not $_.Changed } | Sort-Object `
        @{ Expression = 'Share'; Descending = $true }, @{ Expression = 'Named'; Descending = $true }, Seconds, Name)
    foreach ($candidate in $others) {
        if ($seconds + $candidate.Seconds -le $CapSeconds) { $taken.Add($candidate); $seconds += $candidate.Seconds }
        else { $left.Add($candidate) }
    }
    if ($left.Count -eq 0) { return $Selection }

    $classes = [ordered]@{}
    # Every entry of a changed test file stays: its +* runs nested classes the map has never seen.
    $entries = [System.Collections.Generic.List[object]]::new()
    foreach ($entry in $changedEntries) { $entries.Add($entry) }
    foreach ($candidate in $taken) {
        if ($candidate.Reasons.Count -eq 0) { $candidate.Reasons.Add('closest to the change') }
        $classes[$candidate.Name] = [pscustomobject]@{ Project = $candidate.Project; Seconds = $candidate.Seconds; Reasons = $candidate.Reasons }
        if (-not $candidate.Changed -and -not $map.classes.ContainsKey($candidate.Name)) {
            foreach ($entry in @($candidate.Name, "$($candidate.Name)+*")) {
                $entries.Add([pscustomobject]@{ Entry = $entry; Project = $candidate.Project; Unmapped = $true })
            }
        }
    }
    $leftSeconds = 0.0
    foreach ($candidate in $left) { $leftSeconds += $candidate.Seconds }
    $limited = $Selection.PSObject.Copy()
    $limited.Full = $false
    $limited.Classes = $classes
    $limited | Add-Member -NotePropertyName DeclaredEntries -NotePropertyValue @($entries) -Force
    $limited | Add-Member -NotePropertyName UnmappedCount -NotePropertyValue 0 -Force
    $limited | Add-Member -NotePropertyName Capped -NotePropertyValue ([pscustomobject]@{
        CapSeconds = $CapSeconds; WasFull = [bool] $Selection.Full
        RunClasses = $taken.Count; RunSeconds = [Math]::Round($seconds, 1); ChangedSeconds = [Math]::Round($changedSeconds, 1)
        LeftOutClasses = $left.Count; LeftOutSeconds = [Math]::Round($leftSeconds, 1)
        LeftOut = @($left | ForEach-Object Name | Sort-Object)
    })
    return $limited
}

# The lines that say a run was cut, printed with the selection and again with the result.
function Get-MotifCapNotice {
    param([Parameter(Mandatory)] $Capped)
    'NOT A FULL CHECK: capped at {0:F0} recorded test-seconds (a class with no record counts {1:F0}).' -f $Capped.CapSeconds, $script:UnrecordedClassSeconds
    '  runs {0} classes, {1:F0} test-seconds; LEFT OUT {2} classes, {3:F0} test-seconds.' -f $Capped.RunClasses, $Capped.RunSeconds, $Capped.LeftOutClasses, $Capped.LeftOutSeconds
    if ($Capped.ChangedSeconds -gt $Capped.CapSeconds) { '  the changed test classes alone are {0:F0} test-seconds; they all run.' -f $Capped.ChangedSeconds }
    '  Changed test classes run, then the classes with the largest share of covered files in the diff. CI runs the rest: push a draft PR and read CI.'
}

function Invoke-MotifGit {
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][string[]] $Arguments)
    $output = & git -C $RepoRoot @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw "git $($Arguments -join ' ') failed: $output" }
    return @($output | ForEach-Object { [string] $_ })
}

# Class names declared in each test file that starts a process, and the shared helpers that start one.
function Get-MotifProcessStarters {
    param([Parameter(Mandatory)][string] $RepoRoot)
    $found = & git -C $RepoRoot grep -l -E 'Process\.Start|ProcessStartInfo' -- 'tests/*.cs' 2>$null
    $declared = @{}
    $helpers = [System.Collections.Generic.HashSet[string]]::new()
    foreach ($path in $found) {
        $text = Get-Content -LiteralPath (Join-Path $RepoRoot $path) -Raw
        $declared[$path] = @([regex]::Matches($text, '\bclass\s+(\w+)') | ForEach-Object { $_.Groups[1].Value })
        # Support's helpers are where child processes start; python detection only probes the interpreter.
        if ($path -like 'tests/SIL.Motif.Tests.Support/*' -and $path -notlike '*RequiresPython*') { [void] $helpers.Add($path) }
    }
    return [pscustomobject]@{ Declared = $declared; Helpers = $helpers }
}

# Classes with a test that failed in the run: their measured coverage stopped short.
function Get-MotifFailedClasses {
    param([Parameter(Mandatory)][string] $ResultsDirectory)
    $failed = [System.Collections.Generic.HashSet[string]]::new()
    foreach ($trx in Get-ChildItem -LiteralPath $ResultsDirectory -Filter '*.trx' -Recurse -File) {
        [xml] $document = Get-Content -LiteralPath $trx.FullName -Raw
        $classOf = @{}
        foreach ($test in $document.SelectNodes("//*[local-name()='UnitTest']")) {
            $method = $test.SelectSingleNode("*[local-name()='TestMethod']")
            if ($method) { $classOf[[string] $test.id] = [string] $method.className }
        }
        foreach ($result in $document.SelectNodes("//*[local-name()='UnitTestResult']")) {
            if ($result.outcome -in @('Passed', 'NotExecuted')) { continue }
            $name = $classOf[[string] $result.testId]
            if ($name) { [void] $failed.Add($name) }
        }
    }
    return $failed
}

<#
  .SYNOPSIS
  Folds the per-process JSON files CoverageMapRecorder wrote into one map file.
#>
function Merge-MotifCoverageMap {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $InputDirectory,
        [Parameter(Mandatory)][string] $OutputPath,
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][string] $Commit,
        [string] $ResultsDirectory,
        [string] $Shard,
        # What this run actually did, recorded so a merge can refuse a map built from runs that did not finish.
        [string[]] $Projects,
        [string[]] $IncompleteRuns = @(),
        [int] $FailedTests = 0
    )

    $merged = @{}
    foreach ($file in Get-ChildItem -LiteralPath $InputDirectory -Filter '*.json' -File) {
        $document = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json -AsHashtable
        $project = ([string] $document.assembly).Split(',')[0]
        foreach ($name in $document.classes.Keys) {
            $entry = $document.classes[$name]
            if (-not $merged.ContainsKey($name)) {
                $merged[$name] = @{ Project = $project; Seconds = 0.0; Tests = 0; Skipped = 0; Files = [System.Collections.Generic.HashSet[string]]::new() }
            }
            $target = $merged[$name]
            $target.Seconds += [double] $entry.seconds
            $target.Tests += [int] $entry.tests
            $target.Skipped += [int] $entry.skipped
            foreach ($path in $entry.files) {
                # Generated sources live under obj/ and change only when a real source does.
                $relative = $path
                if ($relative -notmatch '(^|/)obj/') { [void] $target.Files.Add($relative) }
            }
        }
    }
    if ($merged.Count -eq 0) { throw "No coverage map files were found in $InputDirectory." }

    $starters = Get-MotifProcessStarters -RepoRoot $RepoRoot
    $failedClasses = if ($ResultsDirectory) { Get-MotifFailedClasses -ResultsDirectory $ResultsDirectory } else { @() }
    $fileIndex = @{}
    $fileList = [System.Collections.Generic.List[string]]::new()
    $classes = [ordered]@{}
    foreach ($name in ($merged.Keys | Sort-Object)) {
        $entry = $merged[$name]
        $indices = foreach ($path in ($entry.Files | Sort-Object)) {
            if (-not $fileIndex.ContainsKey($path)) { $fileIndex[$path] = $fileList.Count; $fileList.Add($path) }
            $fileIndex[$path]
        }
        # A class starts a process when it runs a Support helper that does, or is declared in a file that does.
        $simple = ($name -split '[.+]')[-1]
        $outer = ($name -split '\+')[0] -split '\.' | Select-Object -Last 1
        $spawns = @($entry.Files | Where-Object {
            $starters.Helpers.Contains($_) -or ($starters.Declared.ContainsKey($_) -and ($starters.Declared[$_] -contains $simple -or $starters.Declared[$_] -contains $outer))
        }).Count -gt 0
        $classes[$name] = [ordered]@{
            p = $entry.Project; s = [Math]::Round($entry.Seconds, 2); t = $entry.Tests; k = $entry.Skipped
            x = [int] $spawns; u = [int] ($failedClasses -contains $name); f = @($indices)
        }
    }
    $map = [ordered]@{
        version = 1; commit = $Commit; builtUtc = [datetime]::UtcNow.ToString('o'); files = $fileList; classes = $classes
    }
    if ($Shard) { $map.shard = $Shard }
    if ($PSBoundParameters.ContainsKey('Projects')) {
        $map.projects = @($Projects | Sort-Object -Unique)
        $map.incompleteRuns = @($IncompleteRuns | Sort-Object -Unique)
        $map.failedTests = $FailedTests
    }
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $OutputPath) | Out-Null
    # Written beside the target and renamed over it, so a reader never sees half a map.
    $temporary = "$OutputPath.$([guid]::NewGuid().ToString('N')).tmp"
    $map | ConvertTo-Json -Depth 5 -Compress | Set-Content -LiteralPath $temporary -Encoding utf8
    Move-Item -LiteralPath $temporary -Destination $OutputPath -Force
    return [pscustomobject]@{ Classes = $classes.Count; Files = $fileList.Count; Path = $OutputPath }
}

<#
  .SYNOPSIS
  The names of the test projects (IsTestProject true) under tests/ at a commit; the set a complete map must have run.
#>
function Get-MotifTestProjectNames {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][string] $Commit)
    $paths = @(Invoke-MotifGit $RepoRoot @('ls-tree', '-r', '--name-only', $Commit, '--', 'tests') | Where-Object { $_ -match '\.csproj$' })
    $names = foreach ($path in $paths) {
        $text = (Invoke-MotifGit $RepoRoot @('show', "${Commit}:$path")) -join "`n"
        if ($text -match '<IsTestProject>\s*true\s*</IsTestProject>') { [IO.Path]::GetFileNameWithoutExtension($path) }
    }
    $result = @($names | Sort-Object -Unique)
    if ($result.Count -eq 0) { throw "No test projects found under tests/ at $Commit in $RepoRoot." }
    return $result
}

<#
  .SYNOPSIS
  Folds the partial maps the shards of a sharded map build wrote into one map.

  .DESCRIPTION
  Each partial is a finished map (Merge-MotifCoverageMap output) of the classes one test shard ran. Throws, so no incomplete map
  is published, unless exactly -ExpectedCount partials are present and every one measured -Commit, no partial reports an
  incomplete run (a run that crashed, reported no results or never started), and the projects the partials ran together are
  every one of -ExpectedProjects. Failing tests do not refuse the merge: their classes carry the u flag and are always selected. A class found in two partials
  (it should not be) sums its seconds and tests and keeps the union of its files and flags.
#>
function Merge-MotifCoverageMapFiles {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $InputDirectory,
        [Parameter(Mandatory)][string] $OutputPath,
        [Parameter(Mandatory)][string] $Commit,
        [Parameter(Mandatory)][int] $ExpectedCount,
        [Parameter(Mandatory)][string[]] $ExpectedProjects
    )

    $partials = @(Get-ChildItem -LiteralPath $InputDirectory -Filter '*.json' -File -Recurse | Sort-Object FullName)
    if ($partials.Count -ne $ExpectedCount) { throw "Expected $ExpectedCount partial coverage maps in $InputDirectory, found $($partials.Count): a shard is missing." }
    $merged = @{}
    $seenShards = [System.Collections.Generic.HashSet[int]]::new()
    $ranProjects = [System.Collections.Generic.HashSet[string]]::new()
    $failedTests = 0
    foreach ($file in $partials) {
        $document = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json -AsHashtable
        if ($document.version -ne 1) { throw "$($file.Name) is not a version 1 coverage map." }
        if ($document.commit -ne $Commit) { throw "$($file.Name) measured commit $($document.commit), not $Commit." }
        if ("$($document.shard)" -notmatch '^(\d+)/(\d+)$' -or [int] $Matches[2] -ne $ExpectedCount -or [int] $Matches[1] -ge $ExpectedCount) {
            throw "$($file.Name) is not stamped as a shard of $ExpectedCount (shard: '$($document.shard)')."
        }
        if (-not $seenShards.Add([int] $Matches[1])) { throw "Shard $($document.shard) appears twice in $InputDirectory." }
        if (-not $document.classes -or $document.classes.Count -eq 0) { throw "$($file.Name) (shard $($document.shard)) holds no classes." }
        if (-not $document.ContainsKey('projects') -or -not $document.ContainsKey('incompleteRuns')) {
            throw "$($file.Name) (shard $($document.shard)) does not record which projects ran, so it cannot be shown complete."
        }
        $incomplete = @($document.incompleteRuns)
        if ($incomplete.Count -gt 0) { throw "Shard $($document.shard) reports runs that failed or never ran: $($incomplete -join ', '). A map missing their classes is refused." }
        foreach ($ran in @($document.projects)) { [void] $ranProjects.Add([string] $ran) }
        if ($document.ContainsKey('failedTests')) { $failedTests += [int] $document.failedTests }
        foreach ($name in $document.classes.Keys) {
            $entry = $document.classes[$name]
            if (-not $merged.ContainsKey($name)) {
                $merged[$name] = @{ p = $entry.p; s = 0.0; t = 0; k = 0; x = 0; u = 0; Files = [System.Collections.Generic.HashSet[string]]::new() }
            }
            $target = $merged[$name]
            $target.s += [double] $entry.s
            $target.t += [int] $entry.t
            $target.k += [int] $entry.k
            $target.x = [Math]::Max($target.x, [int] $entry.x)
            $target.u = [Math]::Max($target.u, [int] $entry.u)
            foreach ($index in $entry.f) { [void] $target.Files.Add([string] $document.files[[int] $index]) }
        }
    }
    if ($merged.Count -eq 0) { throw "The partial coverage maps in $InputDirectory hold no classes." }
    $absent = @($ExpectedProjects | Where-Object { -not $ranProjects.Contains($_) } | Sort-Object)
    if ($absent.Count -gt 0) { throw "No shard ran test project(s) $($absent -join ', '); a map without them is refused." }
    $fileIndex = @{}
    $fileList = [System.Collections.Generic.List[string]]::new()
    $classes = [ordered]@{}
    foreach ($name in ($merged.Keys | Sort-Object)) {
        $entry = $merged[$name]
        $indices = foreach ($path in ($entry.Files | Sort-Object)) {
            if (-not $fileIndex.ContainsKey($path)) { $fileIndex[$path] = $fileList.Count; $fileList.Add($path) }
            $fileIndex[$path]
        }
        $classes[$name] = [ordered]@{ p = $entry.p; s = [Math]::Round($entry.s, 2); t = $entry.t; k = $entry.k; x = $entry.x; u = $entry.u; f = @($indices) }
    }
    $map = [ordered]@{
        version = 1; commit = $Commit; builtUtc = [datetime]::UtcNow.ToString('o'); projects = @($ranProjects | Sort-Object)
        incompleteRuns = @(); failedTests = $failedTests; files = $fileList; classes = $classes
    }
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $OutputPath) | Out-Null
    $temporary = "$OutputPath.$([guid]::NewGuid().ToString('N')).tmp"
    $map | ConvertTo-Json -Depth 5 -Compress | Set-Content -LiteralPath $temporary -Encoding utf8
    Move-Item -LiteralPath $temporary -Destination $OutputPath -Force
    return [pscustomobject]@{ Classes = $classes.Count; Files = $fileList.Count; Path = $OutputPath }
}

# Every worktree of a clone shares one map folder, inside the common git directory, so no worktree needs setup.
function Get-MotifTestMapDirectory {
    param([Parameter(Mandatory)][string] $RepoRoot)
    $common = (& git -C $RepoRoot rev-parse --path-format=absolute --git-common-dir 2>$null)
    if ($LASTEXITCODE -ne 0 -or -not $common) { throw "$RepoRoot is not a git working tree." }
    return Join-Path ([string] $common).Trim() 'motif-test-map'
}

# The newest map in the folder (coverage-map-<sha>.json) whose commit is an ancestor of HEAD and within MaxMapAge commits; $null when none.
function Find-MotifTestMap {
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][string] $Directory, [int] $MaxMapAge = 200, [string] $Head = 'HEAD')
    if (-not (Test-Path -LiteralPath $Directory -PathType Container)) { return $null }
    $best = $null
    $bestAge = [int]::MaxValue
    foreach ($file in Get-ChildItem -LiteralPath $Directory -File -Filter 'coverage-map-*.json') {
        if ($file.Name -notmatch '^coverage-map-([0-9a-f]{40})\.json$') { continue }
        $sha = $Matches[1]
        & git -C $RepoRoot cat-file -e "$sha^{commit}" 2>$null
        if ($LASTEXITCODE -ne 0) { continue }
        & git -C $RepoRoot merge-base --is-ancestor $sha $Head 2>$null
        if ($LASTEXITCODE -ne 0) { continue }
        $age = [int] (@(Invoke-MotifGit $RepoRoot @('rev-list', '--count', "$sha..$Head"))[0])
        if ($age -le $MaxMapAge -and $age -lt $bestAge) { $best = $file.FullName; $bestAge = $age }
    }
    return $best
}

# Keeps the newest few maps; each is about 1 MB.
function Remove-MotifOldTestMaps {
    param([Parameter(Mandatory)][string] $Directory, [int] $Keep = 8)
    if (-not (Test-Path -LiteralPath $Directory -PathType Container)) { return }
    Get-ChildItem -LiteralPath $Directory -File -Filter 'coverage-map-*.json' | Sort-Object LastWriteTimeUtc -Descending |
        Select-Object -Skip $Keep | Remove-Item -Force -ErrorAction SilentlyContinue
}

function Read-MotifCoverageMap {
    param([Parameter(Mandatory)][string] $Path)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $null }
    return Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -AsHashtable
}

# Class full names declared in one C# file, as test-class selection entries (a class and its nested classes).
function Get-MotifDeclaredClassEntries {
    param([string] $Text)
    $namespace = if ($Text -match '(?m)^\s*namespace\s+([\w.]+)\s*[;{]') { $Matches[1] } else { '' }
    $entries = foreach ($match in [regex]::Matches($Text, '(?m)^\s*(?:(?:public|internal|private|protected|sealed|static|abstract|partial)\s+)*class\s+(\w+)')) {
        $full = if ($namespace) { "$namespace.$($match.Groups[1].Value)" } else { $match.Groups[1].Value }
        $full
        "$full+*"
    }
    return @($entries)
}

function Test-MotifAnyMarked {
    param($Indices, [bool[]] $Marked)
    foreach ($index in $Indices) { if ($Marked[$index]) { return $true } }
    return $false
}

# The concrete top-level test classes in the test projects' sources: [project, full name] pairs. A class counts when its
# own text, up to the next top-level class, carries a Fact or Theory attribute (or a derived one such as WindowsFact); a
# project whose csproj says IsTestProject false (the paused App) is skipped.
function Get-MotifSourceTestClasses {
    param([Parameter(Mandatory)][string] $RepoRoot, [string] $Head, [string[]] $Pathspec = @('tests/*.cs'))
    $attribute = '\[\s*(?:\w+\.)*\w*(?:Fact|Theory)\w*\s*[\(\]]'
    $candidate = '\[[^]]*(Fact|Theory)'
    $grep = if ($Head) { @('grep', '-l', '-E', '-e', $candidate, $Head, '--') + $Pathspec } else { @('grep', '-l', '-E', '--untracked', '-e', $candidate, '--') + $Pathspec }
    $result = [System.Collections.Generic.List[object]]::new()
    $inactive = @{}
    foreach ($line in @(& git -C $RepoRoot @grep 2>$null)) {
        $path = if ($Head -and $line.StartsWith("${Head}:")) { $line.Substring($Head.Length + 1) } else { [string] $line }
        if ($path -notmatch '^tests/(SIL\.Motif\.Tests\.(?!Support$)[^/]+)/') { continue }
        $project = $Matches[1]
        if (-not $inactive.ContainsKey($project)) {
            $projectFile = "tests/$project/$project.csproj"
            $projectText = if ($Head) { (& git -C $RepoRoot show "${Head}:$projectFile" 2>$null) -join "`n" }
                elseif (Test-Path -LiteralPath (Join-Path $RepoRoot $projectFile)) { [IO.File]::ReadAllText((Join-Path $RepoRoot $projectFile)) } else { '' }
            $inactive[$project] = $projectText -match '<IsTestProject>\s*false\s*</IsTestProject>'
        }
        if ($inactive[$project]) { continue }
        $text = if ($Head) { (& git -C $RepoRoot show "${Head}:$path") -join "`n" } else { [IO.File]::ReadAllText((Join-Path $RepoRoot $path)) }
        $namespace = if ($text -match '(?m)^\s*namespace\s+([\w.]+)\s*[;{]') { $Matches[1] } else { '' }
        $declarations = @([regex]::Matches($text, '(?m)^([ \t]*)((?:(?:public|internal|private|protected|sealed|static|abstract|partial)\s+)*)class\s+(\w+)\s*(?![<\w])'))
        if ($declarations.Count -eq 0) { continue }
        $indent = ($declarations | ForEach-Object { $_.Groups[1].Length } | Measure-Object -Minimum).Minimum
        $top = @($declarations | Where-Object { $_.Groups[1].Length -eq $indent })
        for ($i = 0; $i -lt $top.Count; $i++) {
            $end = if ($i + 1 -lt $top.Count) { $top[$i + 1].Index } else { $text.Length }
            $chunk = $text.Substring($top[$i].Index, $end - $top[$i].Index)
            if ($top[$i].Groups[2].Value -match '\b(abstract|static)\b' -or $chunk -notmatch $attribute) { continue }
            $name = $top[$i].Groups[3].Value
            $result.Add([pscustomobject]@{ Project = $project; Name = $(if ($namespace) { "$namespace.$name" } else { $name }) })
        }
    }
    return @($result)
}

function Find-MotifQuotedMentions {
    param([string] $RepoRoot, [string] $Name)
    $pattern = '"[^"]*' + [regex]::Escape($Name).Replace('\ ', ' ')
    # Finding the name as fixed text first costs a fraction of running the pattern over every file.
    # PowerShell expands a wildcard argument into file names, so no name or path holding one is passed on.
    $wildcard = '[\[*?]'
    $holding = @(if ($Name -notmatch $wildcard) { & git -C $RepoRoot -c core.quotePath=false grep -l -F -e $Name -- '*.cs' 2>$null })
    $found = if ($Name -match $wildcard -or @($holding -match $wildcard).Count -gt 0) {
        & git -C $RepoRoot grep -l -E -e $pattern -- '*.cs' 2>$null
    }
    else {
        for ($i = 0; $i -lt $holding.Count; $i += 100) {
            # In batches: a Windows command line holds about 32,000 characters.
            $batch = $holding[$i..([Math]::Min($i + 100, $holding.Count) - 1)]
            & git -C $RepoRoot --literal-pathspecs grep -l -E -e $pattern -- @batch 2>$null
        }
    }
    return @($found | ForEach-Object { [string] $_ })
}

function Find-MotifWordMentions {
    param([string] $RepoRoot, [string] $Name)
    $found = & git -C $RepoRoot grep -l -w -F -e $Name -- 'src/*.cs' 'tests/*.cs' 2>$null
    return @($found | ForEach-Object { [string] $_ })
}

<#
  .SYNOPSIS
  Chooses the test classes a diff needs, or says why the whole suite is needed.

  .OUTPUTS
  An object with Full (bool), FullReasons, Classes (name -> Project, Seconds, Reasons), Ignored, Changes, MapCommit,
  MapAge, Base and MapProblem (empty when the map is usable; otherwise why it is not).
#>
function Select-MotifChangedTests {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][string] $MapPath,
        [string] $Base,
        [string] $Head,
        [int] $MaxMapAge = 40,
        [switch] $IgnoreMapAge,
        [string] $SmokePath
    )

    $selection = [pscustomobject]@{
        Full = $false; FullReasons = [System.Collections.Generic.List[string]]::new()
        Classes = [ordered]@{}; Ignored = [System.Collections.Generic.List[string]]::new()
        Changes = @(); MapCommit = ''; MapAge = -1; Base = ''; MapProblem = ''
    }
    function Add-Full([string] $reason) { $selection.Full = $true; $selection.FullReasons.Add($reason) }

    $map = Read-MotifCoverageMap -Path $MapPath
    if ($null -eq $map) {
        $selection.MapProblem = "no coverage map at $MapPath"
        Add-Full "no coverage map at $MapPath (download the newest with ./tools/Get-TestMap.ps1, or build one with ./test.ps1 -BuildMap -AllHere '<reason>')"
        return $selection
    }
    $selection.MapCommit = [string] $map.commit
    $selection | Add-Member -NotePropertyName MapData -NotePropertyValue $map

    if (-not $Base) {
        foreach ($candidate in @('origin/main', 'main')) {
            $found = & git -C $RepoRoot merge-base ($(if ($Head) { $Head } else { 'HEAD' })) $candidate 2>$null
            if ($LASTEXITCODE -eq 0 -and $found) { $Base = [string] $found; break }
        }
    }
    if (-not $Base) { Add-Full 'no base: there is no origin/main or main to diff against'; return $selection }
    $selection.Base = $Base

    # The map must be an ancestor of what is being tested and not too many commits behind it.
    $target = if ($Head) { $Head } else { 'HEAD' }
    if (-not $IgnoreMapAge) {
        & git -C $RepoRoot merge-base --is-ancestor $map.commit $target 2>$null
        if ($LASTEXITCODE -ne 0) {
            $selection.MapProblem = "the map's commit $($map.commit.Substring(0, 9)) is not an ancestor of $target"
            Add-Full "the map's commit $($map.commit.Substring(0, 9)) is not an ancestor of $target"
        }
        else {
            $selection.MapAge = [int] (@(Invoke-MotifGit $RepoRoot @('rev-list', '--count', "$($map.commit)..$target"))[0])
            if ($selection.MapAge -gt $MaxMapAge) {
                $selection.MapProblem = "the map is $($selection.MapAge) commits old (limit $MaxMapAge)"
                Add-Full "the map is $($selection.MapAge) commits old (limit $MaxMapAge); download a newer one with ./tools/Get-TestMap.ps1 or rebuild it with ./test.ps1 -BuildMap -AllHere <reason>"
            }
        }
    }

    $diffArguments = if ($Head) { @('diff', '--name-status', '--no-renames', $Base, $Head) } else { @('diff', '--name-status', '--no-renames', $Base) }
    $changes = [System.Collections.Generic.List[object]]::new()
    foreach ($line in Invoke-MotifGit $RepoRoot $diffArguments) {
        if ($line -match '^(\w)\s+(.+)$') { $changes.Add([pscustomobject]@{ Status = $Matches[1]; Path = $Matches[2] }) }
    }
    if (-not $Head) {
        foreach ($path in Invoke-MotifGit $RepoRoot @('ls-files', '--others', '--exclude-standard')) {
            $changes.Add([pscustomobject]@{ Status = 'A'; Path = $path })
        }
    }
    $selection.Changes = @($changes)

    # Files that changed after the map was built have unreliable coverage, so they are treated as unmapped.
    $drifted = [System.Collections.Generic.HashSet[string]]::new()
    if (-not $IgnoreMapAge -and $selection.MapAge -ge 0 -and $selection.MapAge -le $MaxMapAge) {
        foreach ($path in Invoke-MotifGit $RepoRoot @('diff', '--name-only', '--no-renames', $map.commit, $Base)) { [void] $drifted.Add($path) }
    }

    $fileIndex = @{}
    for ($i = 0; $i -lt $map.files.Count; $i++) { $fileIndex[[string] $map.files[$i]] = $i }
    $classes = $map.classes
    $isSource = [bool[]]::new($map.files.Count)
    for ($i = 0; $i -lt $map.files.Count; $i++) { $isSource[$i] = ([string] $map.files[$i]).StartsWith('src/', [StringComparison]::Ordinal) }
    $coverers = @{}                    # file index -> class names, built on demand
    function Get-Coverers([int] $index) {
        if ($coverers.Count -eq 0) {
            # Locals only in the loop: a name from the enclosing scope costs a lookup on each of the map's entries.
            $byFile = $coverers
            $all = $classes
            foreach ($name in $all.Keys) {
                foreach ($f in $all[$name].f) {
                    $list = $byFile[[int] $f]
                    if ($null -eq $list) { $list = [System.Collections.Generic.List[string]]::new(); $byFile[[int] $f] = $list }
                    $list.Add($name)
                }
            }
        }
        if ($coverers.ContainsKey($index)) { return $coverers[$index] }
        return @()
    }
    function Add-Class([string] $name, [string] $reason) {
        if (-not $selection.Classes.Contains($name)) {
            $info = $classes[$name]
            $selection.Classes[$name] = [pscustomobject]@{
                Project = [string] $info.p; Seconds = [double] $info.s; Reasons = [System.Collections.Generic.List[string]]::new()
            }
        }
        $reasons = $selection.Classes[$name].Reasons
        if ($reasons.Count -lt 3 -and -not $reasons.Contains($reason)) { $reasons.Add($reason) }
    }
    # What Add-Class does for each coverer of one file, without a function call for a class already selected.
    function Add-Coverers([int] $index, [string] $reason) {
        $picked = $selection.Classes
        $any = $false
        foreach ($name in (Get-Coverers $index)) {
            $any = $true
            $entry = $picked[[string] $name]
            if ($null -eq $entry) { Add-Class $name $reason; continue }
            $reasons = $entry.Reasons
            if ($reasons.Count -lt 3 -and -not $reasons.Contains($reason)) { $reasons.Add($reason) }
        }
        return $any
    }
    function Add-ByPrefix([string] $prefix, [string] $reason) {
        $any = $false
        foreach ($f in $fileIndex.Keys) {
            if (-not $f.StartsWith($prefix, [StringComparison]::Ordinal)) { continue }
            if (Add-Coverers $fileIndex[$f] $reason) { $any = $true }
        }
        return $any
    }
    # Entries for classes that are new or edited in a changed test file; they may not be in the map at all.
    $declared = [System.Collections.Generic.List[object]]::new()
    $anyCodeChange = $false

    foreach ($change in $changes) {
        $path = $change.Path
        if ($script:FullRunSourcePatterns | Where-Object { $path -match $_ }) { Add-Full "$path is store schema or upgrade code"; continue }
        if ($script:FullRunPatterns | Where-Object { $path -match $_ }) {
            if ($path -notmatch '\.cs$') { Add-Full "$path changes how every test builds or runs"; continue }
        }
        if ($path -match '\.cs$') {
            $anyCodeChange = $true
            $known = $fileIndex.ContainsKey($path) -and -not $drifted.Contains($path)
            if ($known) {
                $null = Add-Coverers $fileIndex[$path] "covers $path"
            }
            if ($path -match '^tests/' -and $change.Status -ne 'D') {
                $text = $null
                $source = if ($Head) { & git -C $RepoRoot show "${Head}:$path" 2>$null } else { Get-Content -LiteralPath (Join-Path $RepoRoot $path) -Raw -ErrorAction SilentlyContinue }
                if ($source) { $text = $source -join "`n" }
                $entries = if ($text) { Get-MotifDeclaredClassEntries $text } else { @() }
                foreach ($entry in $entries) { $declared.Add([pscustomobject]@{ Entry = $entry; Project = $(if ($path -match '^tests/([^/]+)/') { $Matches[1] } else { '' }) }) }
            }
            if ($known) { continue }
            $why = if ($drifted.Contains($path)) { 'changed since the map was built' } else { 'not in the map' }
            if ($path -match '^tests/(SIL\.Motif\.Tests\.Support|Shared)/') {
                Add-Full "$path is shared test infrastructure and $why"
            }
            elseif ($path -match '^tests/(SIL\.Motif\.Tests\.[^/]+)/') {
                if (-not $declared.Count) { Add-Full "$path ($why) declares no test class" }
                else { $selection.Ignored.Add("$path ($why): selected by the classes it declares") }
            }
            elseif ($path -match '^((src|spikes)/[^/]+)/') {
                $project = $Matches[1] + '/'
                if (-not (Add-ByPrefix $project "$path ($why): every class that covers $project")) {
                    Add-Full "$path ($why) and no class covers anything in $project"
                }
            }
            else { Add-Full "$path ($why) is a source file outside src/ and tests/" }
            continue
        }

        # Non-code files: tests read them by name, or the project's code does.
        $name = [IO.Path]::GetFileName($path)
        $stem = $name -replace '\.[^.]+$', ''
        $readers = [System.Collections.Generic.HashSet[string]]::new()
        foreach ($reader in (Find-MotifQuotedMentions $RepoRoot $name)) { [void] $readers.Add($reader) }
        $parent = [IO.Path]::GetFileName([IO.Path]::GetDirectoryName($path))
        if ($parent -and $path.Contains('/') -and $path -notmatch '^(src|tests)/[^/]+/[^/]+$') {
            foreach ($reader in (Find-MotifQuotedMentions $RepoRoot ($parent + '/'))) { [void] $readers.Add($reader) }
            foreach ($reader in (Find-MotifQuotedMentions $RepoRoot ('"' + $parent + '"'))) { [void] $readers.Add($reader) }
        }
        if ($path -match '\.resx$') {
            $owner = "$path.cs"
            if ($fileIndex.ContainsKey($owner)) { [void] $readers.Add($owner) }
            foreach ($reader in (Find-MotifWordMentions $RepoRoot $stem)) { [void] $readers.Add($reader) }
        }
        $matched = $false
        foreach ($reader in $readers) {
            if (-not $fileIndex.ContainsKey($reader)) { continue }
            if (Add-Coverers $fileIndex[$reader] "$path is read by $reader") { $matched = $true }
        }
        if ($matched) { $anyCodeChange = $true; continue }
        # Embedded content and test data are read through code and tests the map's IL coverage cannot tie to the file, so a file
        # that no literal names selects its whole owner: the classes that cover the product project, or all of the test project's.
        $contentOwner = if ($path -match '^(src/[^/]+/)') { $Matches[1] } else { '' }
        if ($contentOwner -and ($path -match '^src/[^/]+/Content/' -or $path -notmatch '\.md$') -and $path -notmatch '(^|/)(obj|bin)/') {
            $owner = $contentOwner
            $found = Add-ByPrefix $owner "$path is embedded or shipped content of $owner"
            # Another project may embed it (Help embeds the App strings), so its classes are the consumers too.
            $ownerName = $owner.Split('/')[1]
            foreach ($project in @(& git -C $RepoRoot grep -l -F -e "\$ownerName\" -- 'src/*.csproj' 2>$null)) {
                $embedder = ([string] $project -replace '[^/]+$', '')
                if ($embedder -ne $owner -and (Add-ByPrefix $embedder "$path is embedded by $embedder")) { $found = $true }
            }
            if ($found) { $anyCodeChange = $true; continue }
            Add-Full "$path is content of $owner and no class covers anything in it"; continue
        }
        $dataOwner = if ($path -match '^tests/([^/]+)/') { $Matches[1] } else { '' }
        if ($dataOwner -and $change.Status -ne 'D') {
            $testProject = $dataOwner
            $owned = @($classes.Keys | Where-Object { [string] $classes[$_].p -eq $testProject })
            if ($owned.Count -gt 0) {
                foreach ($className in $owned) { Add-Class $className "$path is test data of $testProject" }
                $anyCodeChange = $true; continue
            }
            Add-Full "$path is test data of $testProject, which the map has no class for"; continue
        }
        if ($script:InertPatterns | Where-Object { $path -match $_ }) { $selection.Ignored.Add("$path is documentation or tooling metadata no test executes"); continue }
        $why = if ($readers.Count -gt 0) { 'is named only by code no mapped test class executes' } else { 'is a non-code input and no source names it' }
        Add-Full "$path $why"
    }

    if ($declared.Count -gt 0) {
        $entriesFile = @($declared)
        foreach ($name in $classes.Keys) {
            foreach ($entry in $entriesFile.Entry) {
                $hit = if ($entry.EndsWith('*')) { $name.StartsWith($entry.Substring(0, $entry.Length - 1), [StringComparison]::Ordinal) } else { $name -eq $entry }
                if ($hit) { Add-Class $name 'declared in a changed test file'; break }
            }
        }
        $selection | Add-Member -NotePropertyName DeclaredEntries -NotePropertyValue $entriesFile
    }
    else { $selection | Add-Member -NotePropertyName DeclaredEntries -NotePropertyValue @() }

    # A class that failed or was skipped when the map was measured has partial coverage, so any code change selects it.
    if ($anyCodeChange) {
        foreach ($name in $classes.Keys) {
            $info = $classes[$name]
            if ($info.ContainsKey('u') -and $info.u -eq 1) { Add-Class $name 'a test failed when its coverage was measured' }
            elseif ($info.t -gt 0 -and $info.k -eq $info.t) { Add-Class $name 'every test was skipped when its coverage was measured' }
            elseif ($info.ContainsKey('x') -and $info.x -eq 1 -and $info.t -gt $info.k -and -not (Test-MotifAnyMarked $info.f $isSource)) {
                Add-Class $name 'it starts a child process and no product source was recorded for it'
            }
        }
    }
    # A class the map cannot place is never skipped: a partial map or a new class would otherwise hide its tests. That is a
    # class missing from the map, and a mapped class with no src/ file recorded (nothing a code change names selects it;
    # run it always, as skipping it is unsound however cheap it is).
    $selection | Add-Member -NotePropertyName UnmappedCount -NotePropertyValue 0
    if ($anyCodeChange) {
        $mapped = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($key in $classes.Keys) { [void] $mapped.Add(($key -split '\+')[0]) }
        $already = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($declaredEntry in @($selection.DeclaredEntries)) { [void] $already.Add([string] $declaredEntry.Entry) }
        $extra = [System.Collections.Generic.List[object]]::new()
        $sourceClasses = @(Get-MotifSourceTestClasses -RepoRoot $RepoRoot -Head $Head)
        $selection | Add-Member -NotePropertyName SourceTestClasses -NotePropertyValue $sourceClasses
        foreach ($sourceClass in $sourceClasses) {
            if ($mapped.Contains($sourceClass.Name) -or $already.Contains($sourceClass.Name)) { continue }
            $extra.Add([pscustomobject]@{ Entry = $sourceClass.Name; Project = $sourceClass.Project; Unmapped = $true })
            $extra.Add([pscustomobject]@{ Entry = "$($sourceClass.Name)+*"; Project = $sourceClass.Project; Unmapped = $true })
            $selection.UnmappedCount++
        }
        foreach ($name in $classes.Keys) {
            $info = $classes[$name]
            if (-not (Test-MotifAnyMarked $info.f $isSource) -and -not ($info.ContainsKey('x') -and $info.x -eq 1) -and -not ($info.ContainsKey('u') -and $info.u -eq 1) -and -not $selection.Classes.Contains($name)) {
                Add-Class $name 'the map records no product source for it'
                $selection.UnmappedCount++
            }
        }
        $selection.DeclaredEntries = @(@($selection.DeclaredEntries) + $extra)
    }
    if ($SmokePath -and (Test-Path -LiteralPath $SmokePath)) {
        foreach ($line in Get-Content -LiteralPath $SmokePath) {
            $entry = $line.Trim()
            if (-not $entry -or $entry.StartsWith('#')) { continue }
            if ($classes.Contains($entry)) { Add-Class $entry 'smoke set' }
        }
    }
    if ($anyCodeChange -and $selection.Classes.Count -eq 0) { Add-Full 'a code change selected no test class' }
    return $selection
}

<#
  .SYNOPSIS
  Fails before a long map build when this machine cannot create symbolic links, which New-MotifMapRunDirectory needs for the files it does not copy.
#>
function Assert-MotifSymlinkSupport {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $Directory)
    New-Item -ItemType Directory -Force -Path $Directory | Out-Null
    $target = Join-Path $Directory "symlink-probe-$([guid]::NewGuid().ToString('N'))"
    $link = $target + '.link'
    Set-Content -LiteralPath $target -Value 'probe'
    try {
        try { [void] (New-Item -ItemType SymbolicLink -Path $link -Target $target -ErrorAction Stop) }
        catch { throw "-BuildMap links test output into per-process folders and cannot create symbolic links here ($($_.Exception.Message)). On Windows turn on Developer Mode (Settings > System > For developers) or run elevated; see docs/testing-changed-files.md." }
    }
    finally {
        Remove-Item -LiteralPath $link, $target -Force -ErrorAction SilentlyContinue
    }
}

<#
  .SYNOPSIS
  Hard-links Path to Target so both names are one file; copies when the file system refuses.
#>
function New-MotifHardLink {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $Path, [Parameter(Mandatory)][string] $Target)
    try { [void] (New-Item -ItemType HardLink -Path $Path -Target $Target -ErrorAction Stop) }
    catch {
        Write-Warning "Could not hard-link $Path ($($_.Exception.Message)); copying, so a child process's hits in it are not attributed."
        Copy-Item -LiteralPath $Target -Destination $Path
    }
}

<#
  .SYNOPSIS
  Starts the Worker and the CLI from a map run folder so a broken layout fails in seconds with a clear message.

  .DESCRIPTION
  The Worker has no --help (an unknown argument would start a real runner), so it is started the way the tests start it,
  against a throwaway root and owner namespace with a one-second idle timeout; it must exit 0 having printed a line.
  The CLI runs `motif --version`. Throws naming the folder, the command and the child's stderr.
#>
function Test-MotifMapRunDirectory {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $Root, [int] $TimeoutSeconds = 60)
    $suffix = if ($IsWindows -or $env:OS -eq 'Windows_NT') { '.exe' } else { '' }
    $scratch = Join-Path ([IO.Path]::GetTempPath()) "motif-map-smoke-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Path $scratch | Out-Null
    try {
        $checks = @(
            @{ Exe = "SIL.Motif.Worker$suffix"; Arguments = @('--root', $scratch, '--namespace', "map-smoke-$([guid]::NewGuid().ToString('N'))", '--no-parser', '--idle-ms', '1000') },
            @{ Exe = "motif$suffix"; Arguments = @('--version') })
        foreach ($check in $checks) {
            $exe = Join-Path $Root $check.Exe
            if (-not (Test-Path -LiteralPath $exe)) { throw "Map run folder $Root is broken: $($check.Exe) is missing." }
            $info = [Diagnostics.ProcessStartInfo]::new($exe)
            foreach ($argument in $check.Arguments) { $info.ArgumentList.Add($argument) }
            $info.RedirectStandardOutput = $true; $info.RedirectStandardError = $true; $info.RedirectStandardInput = $true
            $info.UseShellExecute = $false
            $process = [Diagnostics.Process]::Start($info)
            try {
                $stdout = $process.StandardOutput.ReadToEndAsync(); $stderr = $process.StandardError.ReadToEndAsync()
                if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
                    $process.Kill($true)
                    throw "Map run folder $Root is broken: '$($check.Exe) $($check.Arguments -join ' ')' did not exit within $TimeoutSeconds s."
                }
                $process.WaitForExit()
                if ($process.ExitCode -ne 0 -or -not $stdout.Result.Trim()) {
                    throw "Map run folder $Root is broken: '$($check.Exe) $($check.Arguments -join ' ')' exited $($process.ExitCode) and printed [$($stdout.Result.Trim())] with stderr [$($stderr.Result.Trim())]. The tests start these as child processes, so every one would fail; see New-MotifMapRunDirectory."
                }
            }
            finally { $process.Dispose() }
        }
    }
    finally { Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue }
}

<#
  .SYNOPSIS
  A private copy of the test output for one map-build process, and the path of its test assembly.

  .DESCRIPTION
  The coverage collector rewrites the Motif assemblies it instruments in place, so processes that share one folder
  corrupt each other's images. Each process gets its own `tests` folder holding real copies of those assemblies and
  of the JSON files that name them (the host resolves dependencies beside a real copy of deps.json, not a link),
  and symlinks to everything else. Beside it sit the product files the tests start as child processes: the apphosts
  and JSON are real copies, so the host finds the dependencies beside them, and the Motif assemblies are hard links to
  the instrumented copies (never symbolic links: the host resolves a linked assembly to its real path and takes that
  folder, which has no runtimeconfig.json, for the application folder, so every child died at once), so a child loads
  the same bytes, and its hits reach the same hit file as the test process's. Where a hard link cannot be made (another
  volume) the file is copied, which keeps the child running but not its coverage; Test-MotifMapRunDirectory checks the
  result. The folder sits two levels under the repository root, as bin/<Configuration> does, because tests find the
  repository from it.
#>
function New-MotifMapRunDirectory {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $ProductDirectory,
        [Parameter(Mandatory)][string] $Destination,
        [Parameter(Mandatory)][string] $Label,
        [Parameter(Mandatory)][string] $Assembly
    )
    $instrumented = '^(SIL\.Motif\..*|motif)\.(dll|pdb)$'
    $root = Join-Path $Destination "map-run-$Label"
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
    $testsOut = Join-Path $root 'tests'
    New-Item -ItemType Directory -Force -Path $testsOut | Out-Null
    foreach ($item in Get-ChildItem -LiteralPath (Split-Path -Parent $Assembly) -Force) {
        $target = Join-Path $testsOut $item.Name
        if (-not $item.PSIsContainer -and ($item.Name -match $instrumented -or $item.Extension -eq '.json')) { Copy-Item -LiteralPath $item.FullName -Destination $target }
        else { [void] (New-Item -ItemType SymbolicLink -Path $target -Target $item.FullName) }
    }
    foreach ($item in Get-ChildItem -LiteralPath $ProductDirectory -Force) {
        if ($item.Name -in @('tests', 'test-results')) { continue }
        $target = Join-Path $root $item.Name
        if (-not $item.PSIsContainer -and $item.Name -match $instrumented) {
            $copy = Join-Path $testsOut $item.Name
            if (-not (Test-Path -LiteralPath $copy)) { Copy-Item -LiteralPath $item.FullName -Destination $copy }
            New-MotifHardLink -Path $target -Target $copy
        }
        elseif (-not $item.PSIsContainer -and ($item.Extension -in @('.json', '.exe') -or $item.Name -match '^(motif|SIL\.Motif\.\w+)$')) { Copy-Item -LiteralPath $item.FullName -Destination $target }
        else { [void] (New-Item -ItemType SymbolicLink -Path $target -Target $item.FullName) }
    }
    return (Join-Path $testsOut (Split-Path -Leaf $Assembly))
}

<#
  .SYNOPSIS
  Settings for one test project's map-build processes: the shared template, minus the other test assemblies.
#>
function New-MotifMapRunSettings {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $Template,
        [Parameter(Mandatory)][string] $Project,
        [Parameter(Mandatory)][string[]] $TestProjects,
        [Parameter(Mandatory)][string] $OutputPath
    )
    # A process loads only its own project and Support, so instrumenting the others is wasted start-up time.
    $others = @($TestProjects | Where-Object { $_ -ne $Project } | ForEach-Object { "[$_]*" })
    $text = Get-Content -LiteralPath $Template -Raw
    $text = $text -replace '<Exclude>([^<]*)</Exclude>', ('<Exclude>$1,' + ($others -join ',') + '</Exclude>')
    Set-Content -LiteralPath $OutputPath -Value $text -Encoding utf8
    return $OutputPath
}

<#
  .SYNOPSIS
  Turns a selection into per-project class lists, shard counts, the artifacts to prepare and a time estimate.

  .DESCRIPTION
  Seconds come from the shard-weights file (an ordinary run's class durations) and from the map where a class is
  not in it. The wall-clock estimate deals each project's classes into shards of about ShardTargetSeconds, runs the
  shards on Slots processes longest first, and adds ProcessOverheadSeconds per wave of process start-up.
#>
function Get-MotifChangedPlan {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] $Selection,
        [string] $WeightsPath,
        [int] $Slots = 12,
        [double] $ShardTargetSeconds = 20,
        [double] $ProcessOverheadSeconds = 8
    )

    $plan = [pscustomobject]@{
        Projects = @{}; SelectionEntries = @(); ClassCount = 0; Seconds = 0.0; EstimatedSeconds = 0.0
    }
    if ($Selection.Full) { return $plan }
    $weights = @{}
    if ($WeightsPath -and (Test-Path -LiteralPath $WeightsPath)) {
        $weights = Get-Content -LiteralPath $WeightsPath -Raw | ConvertFrom-Json -AsHashtable
    }
    $entries = [System.Collections.Generic.List[string]]::new()
    foreach ($name in $Selection.Classes.Keys) {
        $info = $Selection.Classes[$name]
        $seconds = if ($weights.ContainsKey($name)) { [double] $weights[$name] } else { [double] $info.Seconds }
        $project = $info.Project
        if (-not $plan.Projects.ContainsKey($project)) { $plan.Projects[$project] = [pscustomobject]@{ Classes = [System.Collections.Generic.List[double]]::new(); Seconds = 0.0; Shards = 1 } }
        $plan.Projects[$project].Classes.Add($seconds)
        $plan.Projects[$project].Seconds += $seconds
        $entries.Add($name)
    }
    foreach ($declared in @($Selection.DeclaredEntries)) {
        $entries.Add($declared.Entry)
        if ($declared.Project -and -not $plan.Projects.ContainsKey($declared.Project)) {
            $plan.Projects[$declared.Project] = [pscustomobject]@{ Classes = [System.Collections.Generic.List[double]]::new(); Seconds = 0.0; Shards = 1 }
            $plan.Projects[$declared.Project].Classes.Add(1.0)
            $plan.Projects[$declared.Project].Seconds += 1.0
        }
    }
    $plan.SelectionEntries = @($entries | Select-Object -Unique)
    $plan.ClassCount = $Selection.Classes.Count

    $loads = [System.Collections.Generic.List[double]]::new()
    foreach ($project in $plan.Projects.Values) {
        $project.Shards = [Math]::Max(1, [Math]::Min($project.Classes.Count, [int][Math]::Ceiling($project.Seconds / $ShardTargetSeconds)))
        $shardLoads = [double[]]::new($project.Shards)
        foreach ($seconds in ($project.Classes | Sort-Object -Descending)) {
            $lightest = 0
            for ($i = 1; $i -lt $shardLoads.Length; $i++) { if ($shardLoads[$i] -lt $shardLoads[$lightest]) { $lightest = $i } }
            $shardLoads[$lightest] += $seconds
        }
        foreach ($load in $shardLoads) { $loads.Add($load + $ProcessOverheadSeconds) }
        $plan.Seconds += $project.Seconds
    }
    $slotLoads = [double[]]::new([Math]::Max(1, $Slots))
    foreach ($load in ($loads | Sort-Object -Descending)) {
        $lightest = 0
        for ($i = 1; $i -lt $slotLoads.Length; $i++) { if ($slotLoads[$i] -lt $slotLoads[$lightest]) { $lightest = $i } }
        $slotLoads[$lightest] += $load
    }
    $plan.EstimatedSeconds = [Math]::Round(($slotLoads | Measure-Object -Maximum).Maximum, 0)
    return $plan
}

<#
  .SYNOPSIS
  What a pull request runs in CI: the test classes its diff adds or changes, the classes named after a changed source file
  (Foo.cs selects FooTests, by name alone) and the smoke set. No coverage map; the merge queue runs the full suite.

  .DESCRIPTION
  The diff is Base...Head. A test class counts when a changed or added file under tests/ declares it. Tooling says whether
  a tool, script or workflow changed, so the tooling regressions run. Returns the shape test.ps1 takes from
  Get-MotifChangedPlan (Projects, SelectionEntries, ClassCount, Seconds), with Classes (name -> Project, Seconds, Reason)
  and Tooling.
#>
function Select-MotifPullRequestTests {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][string] $Base,
        [string] $Head = 'HEAD',
        [string] $SmokePath,
        [string] $WeightsPath
    )

    $changes = @(Invoke-MotifGit $RepoRoot @('diff', '--name-status', '--no-renames', "$Base...$Head") |
        ForEach-Object { if ($_ -match '^(\w)\s+(.+)$') { [pscustomobject]@{ Status = $Matches[1]; Path = $Matches[2] } } })
    $smoke = @(if ($SmokePath -and (Test-Path -LiteralPath $SmokePath)) {
            Get-Content -LiteralPath $SmokePath | ForEach-Object Trim | Where-Object { $_ -and -not $_.StartsWith('#') }
        })
    $changedTests = @($changes | Where-Object { $_.Status -ne 'D' -and $_.Path -match '^tests/.*\.cs$' } | ForEach-Object Path)
    # The files that can hold a wanted class: the changed test files, and those declaring a smoke class, a <stem>Tests class or a
    # class a changed test file declares (a partial part with no test of its own has them in a sibling).
    $wanted = @(@($changedTests | ForEach-Object { Get-MotifDeclaredClassEntries ((Invoke-MotifGit $RepoRoot @('show', "${Head}:$_")) -join "`n") } |
            ForEach-Object { ($_ -replace '\+\*$' -split '\.')[-1] }) +
        @($smoke | ForEach-Object { ($_ -split '\.')[-1] }) +
        @($changes | Where-Object { $_.Status -ne 'D' -and $_.Path -notmatch '^tests/' -and $_.Path -match '\.cs$' } |
            ForEach-Object { "$(([IO.Path]::GetFileName($_.Path) -split '\.')[0])Tests" }) |
        Where-Object { $_ -match '^\w+$' } | Sort-Object -Unique)
    $declaring = @(if ($wanted) {
            & git -C $RepoRoot grep -l -w -E -e "class[[:space:]]+($($wanted -join '|'))" $Head -- 'tests/*.cs' 2>$null |
                ForEach-Object { $_.Substring($Head.Length + 1) }
        })
    $files = @($changedTests + $declaring | Sort-Object -Unique)
    $testClasses = @(if ($files) { Get-MotifSourceTestClasses -RepoRoot $RepoRoot -Head $Head -Pathspec @($files | ForEach-Object { ":(literal)$_" }) })
    $byName = @{}
    $bySimpleName = @{}
    foreach ($class in $testClasses) {
        $byName[$class.Name] = $class.Project
        $simple = ($class.Name -split '\.')[-1]
        $bySimpleName[$simple] = @(@($bySimpleName[$simple]) + $class.Name | Where-Object { $_ })
    }
    $weights = @{}
    if ($WeightsPath -and (Test-Path -LiteralPath $WeightsPath)) { $weights = Get-Content -LiteralPath $WeightsPath -Raw | ConvertFrom-Json -AsHashtable }

    $classes = [ordered]@{}
    function Add-Selected([string] $name, [string] $reason) {
        if ($classes.Contains($name) -or -not $byName.ContainsKey($name)) { return }
        $seconds = if ($weights.ContainsKey($name)) { [double] $weights[$name] } else { $script:UnrecordedClassSeconds }
        $classes[$name] = [pscustomobject]@{ Project = $byName[$name]; Seconds = $seconds; Reason = $reason }
    }

    $tooling = $false
    foreach ($change in $changes) {
        $path = $change.Path
        if ($path -match '^(tools|\.stile|\.github/workflows)/|\.(ps1|psm1|psd1|sh)$') { $tooling = $true }
        if ($path -notmatch '\.cs$' -or $change.Status -eq 'D') { continue }
        if ($path -match '^tests/') {
            $text = (Invoke-MotifGit $RepoRoot @('show', "${Head}:$path")) -join "`n"
            foreach ($entry in Get-MotifDeclaredClassEntries $text) { Add-Selected $entry "declared in changed $path" }
        }
        else {
            $stem = ([IO.Path]::GetFileName($path) -split '\.')[0]
            foreach ($name in @($bySimpleName["${stem}Tests"])) { if ($name) { Add-Selected $name "named after $path" } }
        }
    }
    foreach ($entry in $smoke) {
        if (-not $byName.ContainsKey($entry)) { throw "Smoke class $entry is not a test class; fix $SmokePath." }
        Add-Selected $entry 'smoke set'
    }

    $projects = @{}
    $entries = [System.Collections.Generic.List[string]]::new()
    $total = 0.0
    foreach ($name in $classes.Keys) {
        $info = $classes[$name]
        if (-not $projects.ContainsKey($info.Project)) { $projects[$info.Project] = [pscustomobject]@{ Seconds = 0.0; Shards = 1 } }
        $projects[$info.Project].Seconds += $info.Seconds
        $total += $info.Seconds
        $entries.Add($name)
        $entries.Add("$name+*")
    }
    return [pscustomobject]@{
        Projects = $projects; SelectionEntries = @($entries); Classes = $classes; ClassCount = $classes.Count; Seconds = $total; Tooling = $tooling
    }
}

<#
  .SYNOPSIS
  The failed test classes of a merge-queue run that the pull-request selection of the same diff leaves out.
#>
function Get-MotifMissedClasses {
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Selection, [Parameter(Mandatory)][AllowEmptyCollection()][string[]] $FailedTest)

    $missed = [System.Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
    foreach ($test in $FailedTest) {
        # A test's name is <class>.<method>; a nested class is <outer>+<nested>.
        $class = $test.Substring(0, [Math]::Max(0, $test.LastIndexOf('.')))
        if ($class -and -not $Selection.Classes.Contains(($class -split '\+')[0])) { [void] $missed.Add($class) }
    }
    return @($missed)
}

function Write-MotifChangedSelection {
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Selection, [Parameter(Mandatory)] $Plan)

    Write-Host ''
    Write-Host "==> changed-files selection (base $($Selection.Base), map $(if ($Selection.MapCommit) { $Selection.MapCommit.Substring(0, 9) } else { 'missing' }), map age $($Selection.MapAge) commits)" -ForegroundColor Cyan
    foreach ($change in $Selection.Changes | Select-Object -First 40) { Write-Host ("  {0} {1}" -f $change.Status, $change.Path) }
    if (@($Selection.Changes).Count -gt 40) { Write-Host "  ... and $(@($Selection.Changes).Count - 40) more changed files" }
    foreach ($note in $Selection.Ignored) { Write-Host "  ignored: $note" -ForegroundColor DarkGray }
    if ($Selection.Full) {
        foreach ($reason in $Selection.FullReasons) { Write-Host "  FULL SUITE: $reason" -ForegroundColor Yellow }
        return
    }
    $capped = if ($Selection.PSObject.Properties['Capped']) { $Selection.Capped } else { $null }
    if ($capped -and $capped.WasFull) {
        foreach ($reason in $Selection.FullReasons) { Write-Host "  full suite wanted: $reason" -ForegroundColor Yellow }
    }
    foreach ($name in ($Selection.Classes.Keys | Sort-Object)) {
        $info = $Selection.Classes[$name]
        Write-Host ('  {0,-8} {1}  [{2}]' -f ([string] [Math]::Round($info.Seconds, 1) + 's'), $name, ($info.Reasons -join '; '))
    }
    foreach ($declared in @($Selection.DeclaredEntries | Where-Object { $_.Entry -notmatch '\*$' -and -not $_.PSObject.Properties['Unmapped'] })) {
        Write-Host ("  declared in a changed test file: {0}" -f $declared.Entry)
    }
    if ($Selection.UnmappedCount -gt 0) { Write-Host ("  selected {0} classes the map doesn't cover" -f $Selection.UnmappedCount) -ForegroundColor Yellow }
    Write-Host ('  {0} classes, {1:N0} test-seconds, about {2:N0} s wall with {3} projects' -f
        $Selection.Classes.Count, $Plan.Seconds, $Plan.EstimatedSeconds, $Plan.Projects.Count)
    if ($capped) { Get-MotifCapNotice -Capped $capped | ForEach-Object { Write-Host "  $_" -ForegroundColor Yellow } }
}

Export-ModuleMember -Function Get-MotifTestMapDirectory, Find-MotifTestMap, Remove-MotifOldTestMaps, Assert-MotifSymlinkSupport, Test-MotifMapRunDirectory, Merge-MotifCoverageMap, Merge-MotifCoverageMapFiles, Get-MotifTestProjectNames, Select-MotifChangedTests, Read-MotifCoverageMap, New-MotifMapRunSettings, Get-MotifChangedPlan, Write-MotifChangedSelection, New-MotifMapRunDirectory, Test-MotifCiRun, Get-MotifFullRunRefusal, Confirm-MotifFullRun, Limit-MotifChangedSelection, Get-MotifCapNotice, Select-MotifPullRequestTests, Get-MotifMissedClasses
