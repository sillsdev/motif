Set-StrictMode -Version Latest

<#
  .SYNOPSIS
  Which test classes a diff runs, for test.ps1 -Changed on a developer machine and -PullRequestBase in CI.

  .DESCRIPTION
  Select-MotifTests picks the classes changed test files declare, FooTests and core-stem sibling *Core*Tests for a
  changed Foo.cs, all of SIL.Motif.Tests.Contract when src/SIL.Motif.Contract/ changes, and the smoke set.
  Get-MotifFullSuiteReason names high-blast-radius changes that escalate PR CI to the full suite; the merge queue
  always runs the full suite. See docs/testing-changed-files.md.
#>

# What a developer machine may run in one go, in recorded test-seconds, and what a class nobody has timed counts for.
$script:LocalCapSeconds = 1000.0
$script:UnrecordedClassSeconds = 10.0

# Role suffix stripped to match sibling *<Core>*Tests classes, and minimum core length.
$script:SiblingRoleSuffix = '(Store|Service|Handler|Command|Query|Runner|Applier|DryRunner|Builder|Composer|Renderer|Codec|Reader|Writer|Parser|Factory|Registry|Catalog|Helper|Validator|Planner|Projector|Filter|Selector|Loader|Provider|Manager|Tracker|Client|Server|Adapter|Policy|Gate|Check|Checks|Guard|Guards|Index|Map|Cache|State|Context|Options|Config|Configuration|Result|Results|Summary|Report|View|Dto|Record|Entry|Item|Info|Spec|Schema|Contract|Access)$'
$script:MinSiblingCoreLength = 8

function Get-MotifSiblingCore {
    param([string] $Stem)
    $core = $Stem -replace $script:SiblingRoleSuffix, ''
    if ($core.Length -ge $script:MinSiblingCoreLength -and $core -match '^\w+$') { return $core }
    return ''
}

<#
  .SYNOPSIS
  Why a pull request must run the full suite instead of the changed-files guard set; empty when the guard set suffices.
#>
function Get-MotifFullSuiteReason {
    [CmdletBinding()]
    param([AllowEmptyCollection()][string[]] $Paths = @())
    foreach ($raw in $Paths) {
        $path = ($raw -replace '\\', '/').Trim()
        if (-not $path) { continue }
        if ($path -match '^Directory\.Build\.' -or $path -eq 'tests/Directory.Build.props' -or $path -eq 'SilVersions.props') {
            return "build properties changed ($path)"
        }
        if ($path -eq 'pangloss-release.json') { return "PanGloss pin changed ($path)" }
        if ($path -match '^tests/(SIL\.Motif\.Tests\.Support|Shared)/') { return "shared test support changed ($path)" }
        if ($path -match '(?i)(SchemaVersion|StoreMigrations)') { return "schema or migration changed ($path)" }
        if ($path -match '^src/SIL\.Motif\.Host/Store/(MotifSchema|MachineSchema|StoreCarry|StoreCarryDeclarations|MotifStoreVersionException)\.cs$') {
            return "store schema changed ($path)"
        }
    }
    return ''
}

# GitHub Actions sets CI=true; the same test test.ps1 uses to exempt CI from its stale-binary refusal.
function Test-MotifCiRun { return [string] $env:CI -match '^(?i:true|1|yes)$' }

# Adds each test method of the top-level classes under one test project's folder: its class and its name, one entry in
# each list. One pattern a file and no object a method, because this runs before every large project's filtered run.
function Add-MotifSourceTestMethods {
    param([Parameter(Mandatory)][string] $Directory, [System.Collections.Generic.List[string]] $Classes,
        [System.Collections.Generic.List[string]] $Methods)
    $pattern = [regex]::new('(?m)^(?<indent>[ \t]*)(?<mods>(?:(?:public|internal|private|protected|sealed|static|abstract|partial)[ \t]+)*)class[ \t]+(?<class>\w+)' +
        '|\[[ \t]*(?:\w+\.)*\w*(?:Fact|Theory)\w*[ \t]*[\(\]][\s\S]*?\b(?:public|internal)\s+(?:(?:static|async|new|override|virtual|unsafe)\s+)*[\w.<>\[\]?,]+\s+(?<method>\w+)\s*(?:<[\w, ]*>)?\(')
    foreach ($path in [IO.Directory]::EnumerateFiles($Directory, '*.cs', [IO.SearchOption]::AllDirectories)) {
        if ([IO.Path]::GetRelativePath($Directory, $path) -match '(^|[\\/])(bin|obj)[\\/]') { continue }
        $text = [IO.File]::ReadAllText($path)
        if (-not ($text.Contains('Fact') -or $text.Contains('Theory'))) { continue }
        $namespace = if ($text -match '(?m)^\s*namespace\s+([\w.]+)') { "$($Matches[1])." } else { '' }
        $found = $pattern.Matches($text)
        $indent = [int]::MaxValue
        foreach ($match in $found) { if ($match.Groups['class'].Success) { $indent = [Math]::Min($indent, $match.Groups['indent'].Length) } }
        $class = ''
        foreach ($match in $found) {
            if ($match.Groups['method'].Success) {
                if ($class) { $Classes.Add($class); $Methods.Add($match.Groups['method'].Value) }
            }
            elseif ($match.Groups['indent'].Length -eq $indent) {
                $class = if ($match.Groups['mods'].Value -match '\babstract\b') { '' } else { $namespace + $match.Groups['class'].Value }
            }
        }
    }
}

# Which of the test methods a VSTest filter selects, as one flag each; $null for a filter this does not read: a property
# other than FullyQualifiedName, DisplayName or Name, an escaped character, or unbalanced parentheses.
function Select-MotifFilteredMethods {
    param([Parameter(Mandatory)][string] $Filter, [System.Collections.Generic.List[string]] $Classes,
        [System.Collections.Generic.List[string]] $Methods)
    if ($Filter.Contains('\')) { return $null }
    $tokens = [System.Collections.Generic.Queue[string]]::new()
    foreach ($match in [regex]::Matches($Filter, '[()&|]|[^()&|]+')) { if ($match.Value.Trim()) { $tokens.Enqueue($match.Value.Trim()) } }
    $names = $Methods.ToArray()
    $fullNames = [string[]]::new($names.Length)
    for ($i = 0; $i -lt $names.Length; $i++) { $fullNames[$i] = $Classes[$i] + '.' + $names[$i] }

    function Read-Term {
        if ($tokens.Count -eq 0) { throw 'unreadable' }
        $token = $tokens.Dequeue()
        if ($token -eq '(') {
            $inner = Read-Any
            if ($tokens.Count -eq 0 -or $tokens.Dequeue() -ne ')') { throw 'unreadable' }
            return , $inner
        }
        if ($token -notmatch '^(?:(FullyQualifiedName|DisplayName|Name)\s*(!=|!~|=|~)\s*)?([^=!~()&|]+)$') { throw 'unreadable' }
        $operator = if ($Matches.ContainsKey(2)) { $Matches[2] } else { '~' }
        $values = $fullNames
        if ($Matches.ContainsKey(1) -and $Matches[1] -eq 'Name') { $values = $names }
        $wanted = $Matches[3]
        $flags = [bool[]]::new($values.Length)
        $negated = $operator.StartsWith('!')
        $contains = $operator.EndsWith('~')
        for ($i = 0; $i -lt $values.Length; $i++) {
            $hit = if ($contains) { $values[$i].IndexOf($wanted, [StringComparison]::OrdinalIgnoreCase) -ge 0 }
                else { [string]::Equals($values[$i], $wanted, [StringComparison]::OrdinalIgnoreCase) }
            $flags[$i] = $hit -ne $negated
        }
        return , $flags
    }
    function Read-All {
        $flags = Read-Term
        while ($tokens.Count -gt 0 -and $tokens.Peek() -eq '&') {
            [void] $tokens.Dequeue()
            $next = Read-Term
            for ($i = 0; $i -lt $flags.Length; $i++) { $flags[$i] = $flags[$i] -and $next[$i] }
        }
        return , $flags
    }
    function Read-Any {
        $flags = Read-All
        while ($tokens.Count -gt 0 -and $tokens.Peek() -eq '|') {
            [void] $tokens.Dequeue()
            $next = Read-All
            for ($i = 0; $i -lt $flags.Length; $i++) { $flags[$i] = $flags[$i] -or $next[$i] }
        }
        return , $flags
    }

    try { $selected = Read-Any } catch { if ($_.Exception.Message -ne 'unreadable') { throw }; return $null }
    if ($tokens.Count -gt 0) { return $null }
    return , $selected
}

# The classes of the listed projects that hold a test the filter selects, with their recorded seconds (a nested class's
# count with its outer class); $null when the filter cannot be read.
function Get-MotifFilteredClasses {
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][string[]] $Project, [Parameter(Mandatory)][string] $Filter)
    $owners = [System.Collections.Generic.List[string]]::new()
    $methods = [System.Collections.Generic.List[string]]::new()
    foreach ($folder in Get-ChildItem -LiteralPath (Join-Path $RepoRoot 'tests') -Directory) {
        if ($Project -contains $folder.Name) { Add-MotifSourceTestMethods -Directory $folder.FullName -Classes $owners -Methods $methods }
    }
    $selected = Select-MotifFilteredMethods -Filter $Filter -Classes $owners -Methods $methods
    if ($null -eq $selected) { return $null }
    $recorded = @{}
    $weightsPath = Join-Path $RepoRoot 'tests/test-shard-weights.json'
    if (Test-Path -LiteralPath $weightsPath) {
        $weights = Get-Content -LiteralPath $weightsPath -Raw | ConvertFrom-Json -AsHashtable
        foreach ($key in $weights.Keys) {
            $outer = ($key -split '\+')[0]
            $recorded[$outer] = [double] $recorded[$outer] + [double] $weights[$key]
        }
    }
    $classes = @{}
    for ($i = 0; $i -lt $methods.Count; $i++) {
        if (-not $selected[$i]) { continue }
        $name = $owners[$i]
        $classes[$name] = if ($recorded.ContainsKey($name)) { $recorded[$name] } else { $script:UnrecordedClassSeconds }
    }
    return $classes
}

<#
  .SYNOPSIS
  Why test.ps1 must not start this run on a developer machine; empty when it may.

  .DESCRIPTION
  -All, -RunShard and -Project are refused when what they select is recorded above the cap. With -Filter, what counts is
  the classes it matches in the listed projects; a filter that cannot be read runs, and says so.
  CI, a stated -AllHere reason, -Quarantined and -PlanShards (which runs nothing) are allowed.
#>
function Get-MotifFullRunRefusal {
    [CmdletBinding()]
    param(
        [switch] $All,
        [string] $RunShard,
        [switch] $Quarantined,
        [int] $PlanShards,
        [string[]] $Project,
        [string] $Filter,
        [string] $AllHere,
        [Parameter(Mandatory)][bool] $CI,
        [string] $ProjectSecondsPath,
        [string] $RepoRoot,
        [double] $CapSeconds = $script:LocalCapSeconds
    )
    if ($CI -or "$AllHere".Trim() -or $Quarantined -or $PlanShards -gt 0) { return '' }
    if ($Filter -and -not ($Project -and $RepoRoot)) { return '' }
    if (-not ($All -or $RunShard -or $Project)) { return '' }
    $switches = @(
        if ($All) { '-All' }
        if ($RunShard) { "-RunShard $RunShard" }
        if ($Project) { "-Project $($Project -join ',')" }
    ) -join ' '
    $measured = ''
    $largest = @()
    if ($Project) {
        # Project names match whatever their case, as test.ps1's own selection does.
        $recorded = @{}
        if ($ProjectSecondsPath -and (Test-Path -LiteralPath $ProjectSecondsPath)) {
            $file = Get-Content -LiteralPath $ProjectSecondsPath -Raw | ConvertFrom-Json -AsHashtable
            foreach ($key in $file.Keys) { $recorded[$key] = [double] $file[$key] }
        }
        $seconds = 0.0
        foreach ($name in $Project) { $seconds += if ($recorded.ContainsKey($name)) { $recorded[$name] } else { $script:UnrecordedClassSeconds } }
        if ($seconds -le $CapSeconds) { return '' }
        if ($Filter) {
            $classes = Get-MotifFilteredClasses -RepoRoot $RepoRoot -Project $Project -Filter $Filter
            if ($null -eq $classes) {
                Write-Host "The local limit is not applied: the classes -Filter '$Filter' selects cannot be worked out." -ForegroundColor Yellow
                return ''
            }
            $seconds = [double] ($classes.Values | Measure-Object -Sum).Sum
            if ($seconds -le $CapSeconds) { return '' }
            $switches += " -Filter `"$Filter`""
            $largest = @("It matches $($classes.Count) classes; the largest:") + @($classes.GetEnumerator() |
                    Sort-Object @{ Expression = 'Value'; Descending = $true }, Name | Select-Object -First 5 |
                    ForEach-Object { '  {0,6:F0} s  {1}' -f $_.Value, $_.Name })
        }
        $measured = ' (about {0:F0} recorded test-seconds, limit {1:F0})' -f $seconds, $CapSeconds
    }
    return (@(
        "test.ps1 $switches$measured does not run on a developer machine: pull-request CI runs the changed-files guard set and the merge queue runs the full suite."
        $largest
        'Instead: run the selected tests (./test.ps1, or -All -Project <name> -Filter <expression>), push a draft PR and read CI.'
        "To run it here anyway, say why: ./test.ps1 $switches -AllHere `"<reason>`""
    ) -join [Environment]::NewLine)
}

# Prints why a run is refused, or what let it through; false means stop. Takes Get-MotifFullRunRefusal's parameters.
function Confirm-MotifFullRun {
    [CmdletBinding()]
    param(
        [switch] $All,
        [string] $RunShard,
        [switch] $Quarantined,
        [int] $PlanShards,
        [string[]] $Project,
        [string] $Filter,
        [string] $AllHere,
        [Parameter(Mandatory)][bool] $CI,
        [string] $ProjectSecondsPath,
        [string] $RepoRoot
    )
    $run = @{} + $PSBoundParameters
    $refusal = Get-MotifFullRunRefusal @run
    if ($refusal) { Write-Host $refusal -ForegroundColor Red; return $false }
    if ($AllHere) { Write-Host "Full run on this machine (-AllHere): $AllHere" -ForegroundColor Yellow }
    $run.CI = $false
    if ($CI -and -not $Filter -and (Get-MotifFullRunRefusal @run)) { Write-Host 'CI is set, so the developer-machine limit on full runs does not apply.' }
    return $true
}

function Invoke-MotifGit {
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][string[]] $Arguments)
    $output = & git -C $RepoRoot @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw "git $($Arguments -join ' ') failed: $output" }
    return @($output | ForEach-Object { [string] $_ })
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
    param([Parameter(Mandatory)][string] $RepoRoot, [string[]] $Pathspec = @('tests/*.cs'))
    $attribute = '\[\s*(?:\w+\.)*\w*(?:Fact|Theory)\w*\s*[\(\]]'
    $candidate = '\[[^]]*(Fact|Theory)'
    $grep = @('grep', '-l', '-E', '--untracked', '-e', $candidate, '--')
    $result = [System.Collections.Generic.List[object]]::new()
    $inactive = @{}
    $found = @(for ($i = 0; $i -lt $Pathspec.Count; $i += 100) { & git -C $RepoRoot @grep @($Pathspec | Select-Object -Skip $i -First 100) 2>$null })
    foreach ($line in $found) {
        $path = [string] $line
        if ($path -notmatch '^tests/(SIL\.Motif\.Tests\.(?!Support$)[^/]+)/') { continue }
        $project = $Matches[1]
        if (-not $inactive.ContainsKey($project)) {
            $projectFile = "tests/$project/$project.csproj"
            $projectText = if (Test-Path -LiteralPath (Join-Path $RepoRoot $projectFile)) { [IO.File]::ReadAllText((Join-Path $RepoRoot $projectFile)) } else { '' }
            $inactive[$project] = $projectText -match '<IsTestProject>\s*false\s*</IsTestProject>'
        }
        if ($inactive[$project]) { continue }
        $text = [IO.File]::ReadAllText((Join-Path $RepoRoot $path))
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

<#
  .SYNOPSIS
  What -Changed and a pull request run: the test classes the diff adds or changes, the classes named after a changed source
  file (Foo.cs selects FooTests, by name alone) and the smoke set.

  .DESCRIPTION
  The diff runs from the merge-base of Base and HEAD to the working tree, untracked files included; without Base, from the
  merge-base with origin/main, then main. A test class counts when a changed or added file under tests/ declares it.
  Tooling says whether a tool, script or workflow changed, so the tooling regressions run. Classes maps a name to its
  Project, Seconds, Reason and Rank (0 changed, 1 named, 2 smoke).
#>
function Select-MotifTests {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [string] $Base,
        [string] $SmokePath,
        [string] $WeightsPath
    )

    $from = $null
    foreach ($ref in @(if ($Base) { $Base } else { 'origin/main'; 'main' })) {
        $from = & git -C $RepoRoot merge-base HEAD $ref 2>$null
        if ($LASTEXITCODE -eq 0 -and $from) { break }
    }
    if (-not $from) { throw "No merge-base of HEAD with $(if ($Base) { $Base } else { 'origin/main or main' }); give -Base <ref>." }
    $from = ([string] $from).Trim()
    $changes = @(Invoke-MotifGit $RepoRoot @('-c', 'core.quotePath=false', 'diff', '--name-status', '--no-renames', $from) |
        ForEach-Object { if ($_ -match '^(\w)\t(.+)$') { [pscustomobject]@{ Status = $Matches[1]; Path = $Matches[2] } } }) +
        @(Invoke-MotifGit $RepoRoot @('-c', 'core.quotePath=false', 'ls-files', '--others', '--exclude-standard') |
            ForEach-Object { [pscustomobject]@{ Status = 'A'; Path = $_ } })
    $smoke = @(if ($SmokePath -and (Test-Path -LiteralPath $SmokePath)) {
            Get-Content -LiteralPath $SmokePath | ForEach-Object Trim | Where-Object { $_ -and -not $_.StartsWith('#') }
        })
    $present = @($changes | Where-Object { $_.Status -ne 'D' -and $_.Path -match '\.cs$' } | ForEach-Object Path)
    $declared = [ordered]@{}
    foreach ($path in @($present | Where-Object { $_ -match '^tests/' })) {
        $declared[$path] = @(Get-MotifDeclaredClassEntries ([IO.File]::ReadAllText((Join-Path $RepoRoot $path))))
    }
    $nonTestPresent = @($present | Where-Object { $_ -notmatch '^tests/' })
    $contractChanged = @($changes | Where-Object { $_.Path -match '^src/SIL\.Motif\.Contract/' }).Count -gt 0
    $coresByPath = [ordered]@{}
    foreach ($path in $nonTestPresent) {
        $stem = ([IO.Path]::GetFileName($path) -split '\.')[0]
        $core = Get-MotifSiblingCore $stem
        if ($core) { $coresByPath[$path] = $core }
    }
    # Candidate files: changed tests, smoke classes, <stem>Tests, sibling *<core>*Tests, and partial
    # test siblings; edits under src/SIL.Motif.Contract/ also include SIL.Motif.Tests.Contract.
    $wanted = @(@($declared.Values | ForEach-Object { $_ } | ForEach-Object { ($_ -replace '\+\*$' -split '\.')[-1] }) +
        @($smoke | ForEach-Object { ($_ -split '\.')[-1] }) +
        @($nonTestPresent | ForEach-Object { "$(([IO.Path]::GetFileName($_) -split '\.')[0])Tests" }) |
        Where-Object { $_ -match '^\w+$' } | Sort-Object -Unique)
    $cores = @($coresByPath.Values | Sort-Object -Unique)
    $declaring = @(if ($wanted) {
            # In batches: Windows limits a command line to 32,767 characters.
            for ($i = 0; $i -lt $wanted.Count; $i += 100) {
                & git -C $RepoRoot grep -l -w --untracked -E -e "class[[:space:]]+($(($wanted | Select-Object -Skip $i -First 100) -join '|'))" -- 'tests/*.cs' 2>$null |
                    ForEach-Object { [string] $_ }
            }
        })
    $siblingFiles = @(if ($cores) {
            for ($i = 0; $i -lt $cores.Count; $i += 50) {
                & git -C $RepoRoot grep -l --untracked -E -e "class[[:space:]]+[A-Za-z0-9_]*($(($cores | Select-Object -Skip $i -First 50) -join '|'))[A-Za-z0-9_]*Tests([^A-Za-z0-9_]|$)" -- 'tests/*.cs' 2>$null |
                    ForEach-Object { [string] $_ }
            }
        })
    $contractFiles = @(if ($contractChanged) {
            & git -C $RepoRoot grep -l -E --untracked -e '\[[^]]*(Fact|Theory)' -- 'tests/SIL.Motif.Tests.Contract/*.cs' 2>$null |
                ForEach-Object { [string] $_ }
        })
    $files = @(@($declared.Keys) + $declaring + $siblingFiles + $contractFiles | Sort-Object -Unique)
    $testClasses = @(if ($files) { Get-MotifSourceTestClasses -RepoRoot $RepoRoot -Pathspec @($files | ForEach-Object { ":(literal)$_" }) })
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
    function Add-Selected([string] $name, [int] $rank, [string] $reason) {
        if ($classes.Contains($name) -or -not $byName.ContainsKey($name)) { return }
        $seconds = if ($weights.ContainsKey($name)) { [double] $weights[$name] } else { $script:UnrecordedClassSeconds }
        $classes[$name] = [pscustomobject]@{ Project = $byName[$name]; Seconds = $seconds; Reason = $reason; Rank = $rank }
    }
    foreach ($path in $declared.Keys) {
        foreach ($entry in $declared[$path]) { Add-Selected $entry 0 "declared in changed $path" }
    }
    foreach ($path in $nonTestPresent) {
        $stem = ([IO.Path]::GetFileName($path) -split '\.')[0]
        foreach ($name in @($bySimpleName["${stem}Tests"])) { if ($name) { Add-Selected $name 1 "named after $path" } }
    }
    foreach ($path in $coresByPath.Keys) {
        $core = $coresByPath[$path]
        foreach ($simple in @($bySimpleName.Keys)) {
            if ($simple.EndsWith('Tests', [StringComparison]::Ordinal) -and $simple.Contains($core, [StringComparison]::Ordinal)) {
                foreach ($name in @($bySimpleName[$simple])) { if ($name) { Add-Selected $name 1 "sibling of $path" } }
            }
        }
    }
    if ($contractChanged) {
        foreach ($class in $testClasses) {
            if ($class.Project -eq 'SIL.Motif.Tests.Contract') { Add-Selected $class.Name 1 'contract change' }
        }
    }
    foreach ($entry in $smoke) {
        if (-not $byName.ContainsKey($entry)) { throw "Smoke class $entry is not a test class; fix $SmokePath." }
        Add-Selected $entry 2 'smoke set'
    }
    $tooling = @($changes | Where-Object { $_.Path -match '^(tools|\.stile|\.github/workflows)/|\.(ps1|psm1|psd1|sh)$' }).Count -gt 0
    return New-MotifSelection -Base $from -Changes $changes -Classes $classes -Tooling $tooling
}

# The shape test.ps1 reads: one process per project, and the class selection entries (a class and its nested classes).
function New-MotifSelection {
    param([string] $Base, [object[]] $Changes, $Classes, [bool] $Tooling)
    $projects = @{}
    $entries = [System.Collections.Generic.List[string]]::new()
    $total = 0.0
    foreach ($name in $Classes.Keys) {
        $info = $Classes[$name]
        if (-not $projects.ContainsKey($info.Project)) { $projects[$info.Project] = [pscustomobject]@{ Seconds = 0.0; Shards = 1 } }
        $projects[$info.Project].Seconds += $info.Seconds
        $total += $info.Seconds
        $entries.Add($name)
        $entries.Add("$name+*")
    }
    return [pscustomobject]@{
        Base = $Base; Changes = $Changes; Projects = $projects; SelectionEntries = @($entries); Classes = $Classes
        ClassCount = $Classes.Count; Seconds = $total; Tooling = $Tooling; Capped = $null
    }
}

<#
  .SYNOPSIS
  Cuts a developer machine's selection to the cap: every changed test class, then the named and smoke classes that still fit.

  .DESCRIPTION
  Returns the selection unchanged in CI or when nothing has to be left out; otherwise a new one whose Capped property names
  what was left out.
#>
function Limit-MotifSelection {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] $Selection,
        [Parameter(Mandatory)][bool] $CI,
        [double] $CapSeconds = $script:LocalCapSeconds
    )
    if ($CI -or $Selection.Seconds -le $CapSeconds) { return $Selection }
    $taken = [ordered]@{}
    $left = [ordered]@{}
    $seconds = 0.0
    foreach ($name in @($Selection.Classes.Keys | Sort-Object { $Selection.Classes[$_].Rank }, { $_ })) {
        $info = $Selection.Classes[$name]
        if ($info.Rank -eq 0 -or $seconds + $info.Seconds -le $CapSeconds) { $taken[$name] = $info; $seconds += $info.Seconds }
        else { $left[$name] = $info }
    }
    if ($left.Count -eq 0) { return $Selection }
    $limited = New-MotifSelection -Base $Selection.Base -Changes $Selection.Changes -Classes $taken -Tooling $Selection.Tooling
    $limited.Capped = [pscustomobject]@{
        CapSeconds = $CapSeconds; RunClasses = $taken.Count; RunSeconds = [Math]::Round($seconds, 1)
        ChangedSeconds = [Math]::Round([double] (@($taken.Values | Where-Object Rank -eq 0 | ForEach-Object Seconds) | Measure-Object -Sum).Sum, 1)
        LeftOutClasses = $left.Count; LeftOutSeconds = [Math]::Round($Selection.Seconds - $seconds, 1)
        LeftOut = @($left.Keys | Sort-Object)
    }
    return $limited
}

# The lines that say a run was cut, printed with the selection and again with the result.
function Get-MotifCapNotice {
    param([Parameter(Mandatory)] $Capped)
    'NOT A FULL CHECK: capped at {0:F0} recorded test-seconds (a class with no record counts {1:F0}).' -f $Capped.CapSeconds, $script:UnrecordedClassSeconds
    '  runs {0} classes, {1:F0} test-seconds; LEFT OUT {2} classes, {3:F0} test-seconds.' -f $Capped.RunClasses, $Capped.RunSeconds, $Capped.LeftOutClasses, $Capped.LeftOutSeconds
    if ($Capped.ChangedSeconds -gt $Capped.CapSeconds) { '  the changed test classes alone are {0:F0} test-seconds; they all run.' -f $Capped.ChangedSeconds }
    '  Changed test classes run, then the named and smoke classes that fit. CI runs the rest: push a draft PR and read CI.'
}

function Write-MotifSelection {
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Selection)

    Write-Host ''
    Write-Host "==> test selection (base $($Selection.Base.Substring(0, 9)), $(@($Selection.Changes).Count) changed files)" -ForegroundColor Cyan
    foreach ($name in $Selection.Classes.Keys) {
        Write-Host ('  {0,6:N1}s {1}  [{2}]' -f $Selection.Classes[$name].Seconds, $name, $Selection.Classes[$name].Reason)
    }
    Write-Host ('  {0} classes, {1:N0} recorded test-seconds; tooling regressions {2}.' -f
        $Selection.ClassCount, $Selection.Seconds, $(if ($Selection.Tooling) { 'run' } else { 'skipped' }))
    if ($Selection.Capped) { Get-MotifCapNotice -Capped $Selection.Capped | ForEach-Object { Write-Host "  $_" -ForegroundColor Yellow } }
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

Export-ModuleMember -Function Test-MotifCiRun, Get-MotifFullRunRefusal, Confirm-MotifFullRun, Get-MotifFullSuiteReason, Select-MotifTests, Limit-MotifSelection, Get-MotifCapNotice, Write-MotifSelection, Get-MotifMissedClasses
