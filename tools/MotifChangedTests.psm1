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

# A registration that finds types by scanning an assembly: with one in the product, a new file can change behaviour by itself.
$script:ScanRegistrationPattern = 'With(Tools|Prompts|Resources)FromAssembly|ApplyConfigurationsFromAssembly|FromAssembl(y|ies)(Of|Containing)?[<(]|RegisterAssemblyTypes'
$script:TypeDiscoveryPattern = '\.GetTypes\(|GetExportedTypes\(|DefinedTypes'

# What a developer machine may run in one go, in recorded test-seconds, and what a class nobody has timed counts for.
$script:LocalCapSeconds = 1000.0
# Both narrowings are switches so a replay can measure each one against the wide rule.
$script:NarrowNewFiles = $true
$script:NarrowContent = $true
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
    $map = Read-MotifCoverageMap -Path $MapPath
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
    $testClasses = @(Get-MotifSourceTestClasses -RepoRoot $RepoRoot -Head $Head)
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

# The concrete top-level test classes in the test projects' sources: [project, full name] pairs. A class counts when its
# own text, up to the next top-level class, carries a Fact or Theory attribute (or a derived one such as WindowsFact); a
# project whose csproj says IsTestProject false (the paused App) is skipped.
function Get-MotifSourceTestClasses {
    param([Parameter(Mandatory)][string] $RepoRoot, [string] $Head)
    $attribute = '\[\s*(?:\w+\.)*\w*(?:Fact|Theory)\w*\s*[\(\]]'
    $candidate = '\[[^]]*(Fact|Theory)'
    $grep = if ($Head) { @('grep', '-l', '-E', '-e', $candidate, $Head, '--', 'tests/*.cs') } else { @('grep', '-l', '-E', '--untracked', '-e', $candidate, '--', 'tests/*.cs') }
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
    $pattern = '"[^"\r\n]*' + [regex]::Escape($Name).Replace('\ ', ' ')
    $found = & git -C $RepoRoot grep -l -E -e $pattern -- '*.cs' 2>$null
    return @($found | ForEach-Object { [string] $_ })
}

function Find-MotifWordMentions {
    param([string] $RepoRoot, [string] $Name)
    $found = & git -C $RepoRoot grep -l -w -F -e $Name -- 'src/*.cs' 'tests/*.cs' 2>$null
    return @($found | ForEach-Object { [string] $_ })
}

# git grep over the tree being selected: the commit -Head names, else the working tree with untracked files. A scope
# is a folder and a path filter, not a wildcard pathspec: PowerShell would expand one against the current directory.
function Find-MotifSource {
    param([string] $RepoRoot, [string] $Head, [string] $Pattern, [ValidateSet('source', 'project', 'test')][string] $Scope, [hashtable] $Cache)
    $key = "$Scope|$Pattern"
    if ($Cache.ContainsKey($key)) { return $Cache[$key] }
    $folder, $filter = switch ($Scope) {
        'source' { 'src', '\.cs$' }
        'project' { 'src', '\.csproj$' }
        'test' { 'tests', '^tests/SIL\.Motif\.Tests\.[^/]+/.*\.cs$' }
    }
    $arguments = @('grep', '-l', '-E') + $(if ($Head) { @('-e', $Pattern, $Head) } else { @('--untracked', '-e', $Pattern) }) + @('--', $folder)
    $found = @(foreach ($line in @(& git -C $RepoRoot @arguments 2>$null)) {
        $path = if ($Head) { ([string] $line).Substring($Head.Length + 1) } else { [string] $line }
        if ($path -match $filter) { $path }
    })
    $Cache[$key] = $found
    return $found
}

function Read-MotifSource {
    param([string] $RepoRoot, [string] $Head, [string] $Path)
    if ($Head) { return (& git -C $RepoRoot show "${Head}:$Path" 2>$null) -join "`n" }
    return [string] (Get-Content -LiteralPath (Join-Path $RepoRoot $Path) -Raw -ErrorAction SilentlyContinue)
}

# Why a new source file can reach a test that no changed line leads to; empty when it cannot.
function Get-MotifNewFileReach {
    param([string] $RepoRoot, [string] $Head, [string] $Path, [string[]] $Added, [hashtable] $Cache)
    $text = Read-MotifSource $RepoRoot $Head $Path
    if ($text -match '\bModuleInitializer\b') { return 'holds a module initializer' }
    if ($text -match '(?m)^\s*global\s+using\b') { return 'holds a global using' }
    if ($text -match '\[\s*(assembly|module)\s*:') { return 'holds an assembly attribute' }
    foreach ($match in [regex]::Matches($text, '\bpartial\s+(?:class|record(?:\s+(?:class|struct))?|struct|interface)\s+(\w+)')) {
        $name = $match.Groups[1].Value
        $other = @(Find-MotifSource $RepoRoot $Head "(class|struct|interface|record)[[:space:]]+$name\b" 'source' $Cache | Where-Object { $_ -notin $Added })
        if ($other.Count -gt 0) { return "is part of the existing type $name" }
    }
    if (@(Find-MotifSource $RepoRoot $Head $script:ScanRegistrationPattern 'source' $Cache).Count -gt 0) { return 'may be registered by an assembly scan' }
    return ''
}

# Product files that discover types by reflection, each with the project folder it scans; empty when nothing names it.
function Get-MotifProductScans {
    param([string] $RepoRoot, [string] $Head, [hashtable] $Cache)
    foreach ($path in Find-MotifSource $RepoRoot $Head $script:TypeDiscoveryPattern 'source' $Cache) {
        $text = Read-MotifSource $RepoRoot $Head $path
        $named = @([regex]::Matches($text, "typeof\(\s*(?:\w+\.)*(\w+)\s*\)\s*\.\s*Assembly\s*(?:$($script:TypeDiscoveryPattern))"))
        if ($named.Count -lt [regex]::Matches($text, $script:TypeDiscoveryPattern).Count) { [pscustomobject]@{ Path = $path; Project = '' } }
        foreach ($match in $named) {
            $type = $match.Groups[1].Value
            $declared = @(Find-MotifSource $RepoRoot $Head "(class|struct|interface|record|enum)[[:space:]]+$type\b" 'source' $Cache)
            $project = if ($declared.Count -gt 0 -and $declared[0] -match '^(src/[^/]+/)') { $Matches[1] } else { '' }
            [pscustomobject]@{ Path = $path; Project = $project }
        }
    }
}

# Test files that look at the product as a whole: they reflect over an assembly or walk its source files.
function Get-MotifProductWideTestFiles {
    param([string] $RepoRoot, [string] $Head, [hashtable] $Cache)
    $reflecting = @(Find-MotifSource $RepoRoot $Head $script:TypeDiscoveryPattern 'test' $Cache)
    $walking = @(Find-MotifSource $RepoRoot $Head 'EnumerateFiles|GetFiles' 'test' $Cache)
    $atSource = @(Find-MotifSource $RepoRoot $Head '"src["/]' 'test' $Cache)
    return @($reflecting + @($walking | Where-Object { $_ -in $atSource }) | Sort-Object -Unique)
}

<#
  .SYNOPSIS
  What reads a content file of a product project: the source files that load it and the test files that name it.

  .DESCRIPTION
  A loader reads embedded resources. Loaders that name the file come first, else those that name one of its folders,
  else every loader of the project and of the projects that embed it. Tests are those that name the file, a loader
  type, or the project's folder. $null when no source file loads it, so the caller keeps the wide rule.
#>
function Get-MotifContentReaders {
    param([string] $RepoRoot, [string] $Head, [string] $Path, [hashtable] $Cache)
    if ($Path -notmatch '^src/([^/]+)/(.+)$') { return $null }
    $project = $Matches[1]
    $folders = @($Matches[2].Split('/') | Select-Object -SkipLast 1 | Where-Object { $_ -ne 'Content' -and $_.Length -gt 2 })
    $name = [regex]::Escape([IO.Path]::GetFileName($Path))
    $owners = @("src/$project/")
    foreach ($file in Find-MotifSource $RepoRoot $Head "<(EmbeddedResource|Content)[[:space:]].*[\\/]$project[\\/]" 'project' $Cache) {
        $owners += ($file -replace '[^/]+$', '')
    }
    $readers = @(Find-MotifSource $RepoRoot $Head 'GetManifestResource|ManifestResourceLookup\.' 'source' $Cache)
    $naming = @(Find-MotifSource $RepoRoot $Head "`"([^`"]*[/.])?$name`"" 'source' $Cache)
    $loaders = @($readers | Where-Object { $_ -in $naming })
    if ($loaders.Count -eq 0) {
        $owned = @($readers | Where-Object { $reader = $_; @($owners | Where-Object { $reader.StartsWith($_, [StringComparison]::Ordinal) }).Count -gt 0 })
        foreach ($folder in $folders) {
            $inFolder = @(Find-MotifSource $RepoRoot $Head "[`"/]$([regex]::Escape($folder))[`"/]" 'source' $Cache)
            $loaders += @($owned | Where-Object { $_ -in $inFolder })
        }
        if ($loaders.Count -eq 0) { $loaders = $owned }
    }
    if ($loaders.Count -eq 0) { return $null }
    $loaders = @($loaders + $naming | Sort-Object -Unique)

    $types = @(foreach ($loader in $loaders) {
        [regex]::Matches((Read-MotifSource $RepoRoot $Head $loader), '(?m)^\s*(?:(?:public|internal|sealed|static|partial)\s+)*class\s+(\w+)') | ForEach-Object { $_.Groups[1].Value }
    }) | Sort-Object -Unique
    $patterns = @("[`"/.]$name`"", "[`"/\\]$([regex]::Escape($project))[`"/\\]")
    if ($types) { $patterns += "\b($($types -join '|'))\b" }
    $tests = @(foreach ($pattern in $patterns) { Find-MotifSource $RepoRoot $Head $pattern 'test' $Cache })
    return [pscustomobject]@{ Loaders = $loaders; Tests = @($tests | Sort-Object -Unique) }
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
    $coverers = @{}                    # file index -> class names, built on demand
    function Get-Coverers([int] $index) {
        if ($coverers.Count -eq 0) {
            foreach ($name in $classes.Keys) {
                foreach ($f in $classes[$name].f) {
                    if (-not $coverers.ContainsKey([int] $f)) { $coverers[[int] $f] = [System.Collections.Generic.List[string]]::new() }
                    $coverers[[int] $f].Add($name)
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
    function Add-ByPrefix([string] $prefix, [string] $reason) {
        $any = $false
        foreach ($f in $fileIndex.Keys) {
            if (-not $f.StartsWith($prefix, [StringComparison]::Ordinal)) { continue }
            foreach ($name in (Get-Coverers $fileIndex[$f])) { Add-Class $name $reason; $any = $true }
        }
        return $any
    }
    # The mapped classes these test files declare.
    function Add-ByTestFiles([string[]] $paths, [string] $reason) {
        foreach ($path in $paths) {
            if (-not $declaredIn.ContainsKey($path)) { $declaredIn[$path] = @(Get-MotifDeclaredClassEntries (Read-MotifSource $RepoRoot $Head $path)) }
            foreach ($entry in $declaredIn[$path]) {
                if ($entry.EndsWith('*')) { continue }
                if ($classes.ContainsKey($entry)) { Add-Class $entry $reason }
            }
        }
    }
    $declaredIn = @{}
    $grepCache = @{}
    $added = @($changes | Where-Object Status -eq 'A' | ForEach-Object Path)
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
            # A map cannot hold a file the diff adds; one it does hold under that name is an older file.
            $known = $change.Status -ne 'A' -and $fileIndex.ContainsKey($path) -and -not $drifted.Contains($path)
            if ($known) {
                foreach ($name in (Get-Coverers $fileIndex[$path])) { Add-Class $name "covers $path" }
            }
            if ($path -match '^tests/' -and $change.Status -ne 'D') {
                $text = $null
                $source = if ($Head) { & git -C $RepoRoot show "${Head}:$path" 2>$null } else { Get-Content -LiteralPath (Join-Path $RepoRoot $path) -Raw -ErrorAction SilentlyContinue }
                if ($source) { $text = $source -join "`n" }
                $entries = if ($text) { Get-MotifDeclaredClassEntries $text } else { @() }
                foreach ($entry in $entries) { $declared.Add([pscustomobject]@{ Entry = $entry; Project = $(if ($path -match '^tests/([^/]+)/') { $Matches[1] } else { '' }) }) }
            }
            if ($known) { continue }
            $why = if ($change.Status -eq 'A') { 'new' } elseif ($drifted.Contains($path)) { 'changed since the map was built' } else { 'not in the map' }
            if ($path -match '^tests/(SIL\.Motif\.Tests\.Support|Shared)/') {
                Add-Full "$path is shared test infrastructure and $why"
            }
            elseif ($path -match '^tests/(SIL\.Motif\.Tests\.[^/]+)/') {
                if (-not $declared.Count) { Add-Full "$path ($why) declares no test class" }
                else { $selection.Ignored.Add("$path ($why): selected by the classes it declares") }
            }
            elseif ($path -match '^((src|spikes)/[^/]+)/') {
                $project = $Matches[1] + '/'
                if ($script:NarrowNewFiles -and $change.Status -eq 'A' -and $path.StartsWith('src/', [StringComparison]::Ordinal) -and
                    @($map.files | Where-Object { ([string] $_).StartsWith($project, [StringComparison]::Ordinal) }).Count -gt 0) {
                    $reach = Get-MotifNewFileReach $RepoRoot $Head $path $added $grepCache
                    $scans = @(Get-MotifProductScans $RepoRoot $Head $grepCache)
                    if (-not $reach -and @($scans | Where-Object { -not $_.Project -or ($_.Project -eq $project -and -not $fileIndex.ContainsKey($_.Path)) }).Count -gt 0) {
                        $reach = 'may be found by a reflection scan the map cannot place'
                    }
                    if (-not $reach) {
                        foreach ($scan in @($scans | Where-Object { $_.Project -eq $project })) {
                            foreach ($name in (Get-Coverers $fileIndex[$scan.Path])) { Add-Class $name "$($scan.Path) may discover $path" }
                        }
                        Add-ByTestFiles (Get-MotifProductWideTestFiles $RepoRoot $Head $grepCache) "looks at the whole product, so at $path"
                        $selection.Ignored.Add("$path (new): tests reach it through the changed files")
                        continue
                    }
                    $why = "new, $reach"
                }
                if (-not (Add-ByPrefix $project "$path ($why): every class that covers $project")) {
                    Add-Full "$path ($why) and no class covers anything in $project"
                }
            }
            else { Add-Full "$path ($why) is a source file outside src/ and tests/" }
            continue
        }

        # Content of a product project runs what loads it and the tests that name it.
        if ($script:NarrowContent -and $path -match '^src/' -and $path -notmatch '\.resx$|(^|/)(obj|bin)/' -and ($path -match '/Content/' -or $path -notmatch '\.md$')) {
            $content = Get-MotifContentReaders $RepoRoot $Head $path $grepCache
            $loaded = @(if ($content) { $content.Loaders | Where-Object { $fileIndex.ContainsKey($_) } })
            if ($loaded.Count -gt 0) {
                foreach ($loader in $loaded) {
                    foreach ($className in (Get-Coverers $fileIndex[$loader])) { Add-Class $className "$path is loaded by $loader" }
                }
                Add-ByTestFiles $content.Tests "names $path or what loads it"
                $anyCodeChange = $true; continue
            }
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
            foreach ($className in (Get-Coverers $fileIndex[$reader])) { Add-Class $className "$path is read by $reader"; $matched = $true }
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
            elseif ($info.ContainsKey('x') -and $info.x -eq 1 -and $info.t -gt $info.k -and
                @($info.f | Where-Object { ([string] $map.files[[int] $_]).StartsWith('src/', [StringComparison]::Ordinal) }).Count -eq 0) {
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
        foreach ($sourceClass in (Get-MotifSourceTestClasses -RepoRoot $RepoRoot -Head $Head)) {
            if ($mapped.Contains($sourceClass.Name) -or $already.Contains($sourceClass.Name)) { continue }
            $extra.Add([pscustomobject]@{ Entry = $sourceClass.Name; Project = $sourceClass.Project; Unmapped = $true })
            $extra.Add([pscustomobject]@{ Entry = "$($sourceClass.Name)+*"; Project = $sourceClass.Project; Unmapped = $true })
            $selection.UnmappedCount++
        }
        foreach ($name in $classes.Keys) {
            $info = $classes[$name]
            $srcFiles = @($info.f | Where-Object { ([string] $map.files[[int] $_]).StartsWith('src/', [StringComparison]::Ordinal) })
            if ($srcFiles.Count -eq 0 -and -not ($info.ContainsKey('x') -and $info.x -eq 1) -and -not ($info.ContainsKey('u') -and $info.u -eq 1) -and -not $selection.Classes.Contains($name)) {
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
        NeedsPortable = $false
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
        if ($name -match 'PortableWorkerPackageTests') { $plan.NeedsPortable = $true }
    }
    foreach ($declared in @($Selection.DeclaredEntries)) {
        $entries.Add($declared.Entry)
        if ($declared.Project -and -not $plan.Projects.ContainsKey($declared.Project)) {
            $plan.Projects[$declared.Project] = [pscustomobject]@{ Classes = [System.Collections.Generic.List[double]]::new(); Seconds = 0.0; Shards = 1 }
            $plan.Projects[$declared.Project].Classes.Add(1.0)
            $plan.Projects[$declared.Project].Seconds += 1.0
        }
        if ($declared.Entry -match 'PortableWorkerPackageTests') { $plan.NeedsPortable = $true }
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

Export-ModuleMember -Function Get-MotifTestMapDirectory, Find-MotifTestMap, Remove-MotifOldTestMaps, Assert-MotifSymlinkSupport, Test-MotifMapRunDirectory, Merge-MotifCoverageMap, Merge-MotifCoverageMapFiles, Get-MotifTestProjectNames, Select-MotifChangedTests, Read-MotifCoverageMap, New-MotifMapRunSettings, Get-MotifChangedPlan, Write-MotifChangedSelection, New-MotifMapRunDirectory, Test-MotifCiRun, Get-MotifFullRunRefusal, Confirm-MotifFullRun, Limit-MotifChangedSelection, Get-MotifCapNotice
