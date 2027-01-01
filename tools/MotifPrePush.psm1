Set-StrictMode -Version Latest

<#
  .SYNOPSIS
  Git-touched project detection and analyzer build helpers for `build.ps1 -PrePush`.
#>

function Invoke-MotifPrePushGit {
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][string[]] $Arguments)
    $output = @(& git -C $RepoRoot @Arguments 2>$null)
    if ($LASTEXITCODE -ne 0) { return $null }
    return @($output | ForEach-Object { [string] $_ } | Where-Object { $_ })
}

<#
  .SYNOPSIS
  Returns unique repository-relative paths changed relative to Base (origin/main, then main) plus staged, unstaged, and untracked files.
  Falls back cleanly without error when no base ref is present.
#>
function Get-MotifChangedPaths {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [string] $Base
    )

    $paths = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $mergeBase = $null
    $candidates = @(if ($Base) { $Base } else { 'origin/main'; 'main' })
    foreach ($ref in $candidates) {
        $resolved = @(Invoke-MotifPrePushGit -RepoRoot $RepoRoot -Arguments @('merge-base', 'HEAD', $ref) | Where-Object { $_ })
        if ($resolved.Count -gt 0 -and -not [string]::IsNullOrWhiteSpace($resolved[0])) {
            $mergeBase = $resolved[0].Trim()
            break
        }
    }
    if ($mergeBase) {
        $branchDiff = @(Invoke-MotifPrePushGit -RepoRoot $RepoRoot -Arguments @('-c', 'core.quotePath=false', 'diff', '--name-only', '--no-renames', "$mergeBase...HEAD") | Where-Object { $_ })
        foreach ($p in $branchDiff) { [void] $paths.Add($p.Replace('\', '/')) }
    }
    foreach ($argsSet in @(
        @('-c', 'core.quotePath=false', 'diff', '--cached', '--name-only', '--no-renames'),
        @('-c', 'core.quotePath=false', 'diff', '--name-only', '--no-renames'),
        @('-c', 'core.quotePath=false', 'ls-files', '--others', '--exclude-standard')
    )) {
        $listed = @(Invoke-MotifPrePushGit -RepoRoot $RepoRoot -Arguments $argsSet | Where-Object { $_ })
        foreach ($p in $listed) { [void] $paths.Add($p.Replace('\', '/')) }
    }
    $result = [string[]]::new($paths.Count)
    $paths.CopyTo($result)
    [Array]::Sort($result, [StringComparer]::Ordinal)
    return $result
}

<#
  .SYNOPSIS
  Maps changed repository-relative paths to their nearest owning .csproj files under src/, tests/, or tools/.
#>
function Get-MotifTouchedProjects {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][AllowEmptyCollection()][string[]] $ChangedPaths
    )

    $rootFull = [IO.Path]::GetFullPath($RepoRoot).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
    $owners = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($rawPath in $ChangedPaths) {
        if ([string]::IsNullOrWhiteSpace($rawPath)) { continue }
        $normalized = $rawPath.Replace('\', '/')
        if ($normalized -notmatch '^(src|tests|tools)/') { continue }
        $candidateDir = Split-Path -Parent (Join-Path $rootFull $normalized)
        while ($candidateDir -and $candidateDir.Length -gt $rootFull.Length) {
            if ([IO.Directory]::Exists($candidateDir)) {
                $projFiles = @([IO.Directory]::GetFiles($candidateDir, '*.csproj', [IO.SearchOption]::TopDirectoryOnly))
                if ($projFiles.Count -gt 0) {
                    foreach ($proj in $projFiles) {
                        $relative = [IO.Path]::GetRelativePath($rootFull, $proj).Replace('\', '/')
                        [void] $owners.Add($relative)
                    }
                    break
                }
            }
            $parent = Split-Path -Parent $candidateDir
            if ($parent -eq $candidateDir) { break }
            $candidateDir = $parent
        }
    }
    $result = [string[]]::new($owners.Count)
    $owners.CopyTo($result)
    [Array]::Sort($result, [StringComparer]::Ordinal)
    return $result
}

# Repository-relative .csproj paths, tracked or new, that exist.
function Get-MotifProjectList {
    param([Parameter(Mandatory)][string] $RepoRoot)
    @(Invoke-MotifPrePushGit -RepoRoot $RepoRoot -Arguments @('-c', 'core.quotePath=false', 'ls-files', '--cached', '--others',
            '--exclude-standard', '--', '*.csproj') | Where-Object { $_ -and (Test-Path -LiteralPath (Join-Path $RepoRoot $_) -PathType Leaf) })
}

# The patterns of one project file's source and resource items, repository-relative, '.*' where a property hides the path.
function Get-MotifProjectInputPatterns {
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][string] $Project)
    $full = [IO.Path]::GetFullPath((Join-Path $RepoRoot $Project))
    $directory = [IO.Path]::GetDirectoryName($full)
    [xml] $document = [IO.File]::ReadAllText($full)
    foreach ($item in $document.SelectNodes("//*[local-name()='Compile' or local-name()='EmbeddedResource'][@Include]")) {
        foreach ($include in $item.Include.Split(';')) {
            $path = ($include.Trim() -replace '\$\(MSBuild(ThisFile|Project)Directory\)', "$directory/").Replace('\', '/')
            # The NuGet cache is outside the repository, so no changed path can be in it.
            if (-not $path -or $path -match '^\$\((NuGetPackageRoot|NuGetPackageFolders|Pkg\w+)\)') { continue }
            # An unresolvable property could name any file, so the project is taken to read every one.
            if ($path.Contains('$(')) { '.*'; continue }
            $relative = [IO.Path]::GetRelativePath($RepoRoot, [IO.Path]::GetFullPath($path, $directory)).Replace('\', '/')
            $pattern = [regex]::Escape($relative).Replace('\*\*/', '(.*/)?').Replace('\*\*', '.*').Replace('\*', '[^/]*').Replace('\?', '[^/]')
            "^$pattern`$"
        }
    }
}

# Root build configuration reaches projects no changed source names.
function Test-MotifBuildConfiguration {
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][string] $Path)
    if ($Path -match '(?i)(^|/)(global\.json|nuget\.config)$|^(Motif\.sln|\.editorconfig|\.globalconfig)$|\.(props|targets|rsp)$') { return $true }
    return $Path -match '\.csproj$' -and -not (Test-Path -LiteralPath (Join-Path $RepoRoot $Path))
}

<#
  .SYNOPSIS
  Which project files a compile check builds for the changed paths, and which changed sources no project compiles.

  .DESCRIPTION
  A project is selected when it owns a changed file or links it as a source or resource, and so is each test project
  that references one directly. A change under tests/Shared selects every test project. A build configuration file
  selects the projects under its folder, or Motif.sln and every project outside it for one at the root.
#>
function Get-MotifCompilePlan {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][AllowEmptyCollection()][string[]] $ChangedPaths
    )

    $rootFull = [IO.Path]::GetFullPath($RepoRoot).TrimEnd('/', '\')
    $projects = @(Get-MotifProjectList -RepoRoot $rootFull)
    $folders = @{}
    $patterns = @{}
    foreach ($project in $projects) {
        $folder = [string] [IO.Path]::GetDirectoryName($project).Replace('\', '/')
        $folders[$folder] = @($folders[$folder] | Where-Object { $_ }) + $project
        $patterns[$project] = @(Get-MotifProjectInputPatterns -RepoRoot $rootFull -Project $project)
    }
    # tests/Directory.Build.props links shared sources; the tests/Shared rule below covers them.
    $touched = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $targets = [System.Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
    $unchecked = [System.Collections.Generic.List[string]]::new()
    $everything = $false
    foreach ($raw in $ChangedPaths) {
        if ([string]::IsNullOrWhiteSpace($raw)) { continue }
        $path = $raw.Replace('\', '/')
        $covered = $false
        if (Test-MotifBuildConfiguration -RepoRoot $rootFull -Path $path) {
            $scope = ([string] [IO.Path]::GetDirectoryName($path)).Replace('\', '/')
            $under = @($projects | Where-Object { $scope -and $_.StartsWith("$scope/", [StringComparison]::Ordinal) })
            if ($under.Count -gt 0) { foreach ($project in $under) { [void] $targets.Add($project) } }
            else { $everything = $true }
            continue
        }
        $directory = $path
        while ($directory) {
            $directory = ([string] [IO.Path]::GetDirectoryName($directory)).Replace('\', '/')
            if ($directory -and $folders.ContainsKey($directory)) {
                foreach ($project in $folders[$directory]) { [void] $touched.Add($project) }
                $covered = $true
                break
            }
        }
        foreach ($project in $projects) {
            if (@($patterns[$project] | Where-Object { $path -cmatch $_ }).Count -gt 0) { [void] $touched.Add($project); $covered = $true }
        }
        if ($path -match '^tests/Shared/') { $covered = $true }
        if (-not $covered -and $path -match '\.cs$' -and (Test-Path -LiteralPath (Join-Path $rootFull $path))) { $unchecked.Add($path) }
    }
    foreach ($project in $touched) { [void] $targets.Add($project) }
    $shared = @($ChangedPaths | Where-Object { $_ -match '^tests/Shared/' }).Count -gt 0
    foreach ($project in $projects | Where-Object { $_.StartsWith('tests/') }) {
        if ($shared -and [IO.Path]::GetFileNameWithoutExtension($project) -like '*.Tests.*') { [void] $targets.Add($project); continue }
        $full = Join-Path $rootFull $project
        [xml] $document = [IO.File]::ReadAllText($full)
        foreach ($reference in $document.SelectNodes("//*[local-name()='ProjectReference'][@Include]")) {
            # A reference through an MSBuild property names no path this can resolve.
            if ($reference.Include.Contains('$(')) { continue }
            $referenced = [IO.Path]::GetFullPath($reference.Include.Replace('\', '/'), [IO.Path]::GetDirectoryName($full))
            if ($touched.Contains([IO.Path]::GetRelativePath($rootFull, $referenced).Replace('\', '/'))) { [void] $targets.Add($project) }
        }
    }
    $build = @($targets)
    if ($everything) {
        $solution = Join-Path $rootFull 'Motif.sln'
        $listed = if (Test-Path -LiteralPath $solution) { [IO.File]::ReadAllText($solution).Replace('\', '/') } else { '' }
        $build = @('Motif.sln') + @($projects | Where-Object { -not $listed.Contains("`"$_`"") })
    }
    return [pscustomobject]@{ Targets = $build; Unchecked = @($unchecked) }
}

# Restores what needs it and builds the projects through Motif's compiler server, under the worktree lock.
function Invoke-MotifTargetBuild {
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][string] $Configuration,
        [Parameter(Mandatory)][string[]] $Projects,
        [Parameter(Mandatory)][AllowEmptyCollection()][string[]] $ChangedPaths,
        [Parameter(Mandatory)][string] $Label,
        [string] $Analyzers,
        [string[]] $BuildArgument = @(),
        [switch] $AlwaysRestore,
        [scriptblock] $WhileLocked
    )

    if (-not $IsWindows) { $null = Assert-MotifStagedIcu -RepoRoot $RepoRoot }
    Import-Module (Join-Path $RepoRoot 'tools/MotifRestore.psm1') -Force
    Import-Module (Join-Path $RepoRoot 'tools/MotifGateStamp.psm1') -Force
    $processLock = Enter-MotifWorktreeLock -RepoRoot $RepoRoot -Context "Motif $Label"
    $callerAnalyzers = $env:MOTIF_ANALYZERS
    $callerSharedCompilation = $env:UseSharedCompilation
    $callerCompilationId = $env:SharedCompilationId
    $compilerPipe = $null
    try {
        Import-Module (Join-Path $RepoRoot 'tools/MotifWarmCopy.psm1') -Force
        $unfinishedCopy = Clear-MotifIncompleteWarmCopy -RepoRoot $RepoRoot
        if ($unfinishedCopy) { Write-Host $unfinishedCopy -ForegroundColor Yellow }
        New-Item -ItemType Directory -Force -Path $env:NUGET_PACKAGES | Out-Null
        $nodes = Get-MotifBuildNodeLimit -Filtered:$true
        $nodeArgs = @(if ($nodes -gt 0) { "-m:$nodes" }) + $BuildArgument
        $restoreInputsChanged = @($ChangedPaths | Where-Object {
            $_ -match '(?i)(\.(csproj|props|targets)|(^|/)(nuget\.config|global\.json|packages\.lock\.json))$'
        }).Count -gt 0
        foreach ($relProj in $Projects) {
            $projPath = Join-Path $RepoRoot $relProj
            $assetsPath = Join-Path (Split-Path -Parent $projPath) 'obj/project.assets.json'
            if ($AlwaysRestore -or $restoreInputsChanged -or -not (Test-Path -LiteralPath $assetsPath -PathType Leaf)) {
                $restore = Invoke-MotifRestore -Target $projPath -MaxNodes $nodes
                $restore.Output | ForEach-Object { Write-Host $_ }
                if ($restore.ExitCode -ne 0) {
                    Write-Host "$Label restore failed for $relProj." -ForegroundColor Red
                    return 1
                }
            }
        }

        # A pass that may be reused is built afresh once: output copied from another worktree can pass as up to date.
        $rebuilt = Join-Path $RepoRoot 'bin/.cache/pre-push-rebuilt'
        $fresh = @(if (Test-Path -LiteralPath $rebuilt) { Get-Content -LiteralPath $rebuilt })
        $stale = $env:MOTIF_PREPUSH_REBUILD -eq '1' -and @($Projects | Where-Object { $_ -cnotin $fresh }).Count -gt 0
        if ($stale) { $nodeArgs += '--no-incremental' }

        if ($Analyzers) { $env:MOTIF_ANALYZERS = $Analyzers }
        if (-not $callerCompilationId) {
            $env:UseSharedCompilation = $env:SharedCompilationId = $null
            $compilerPipe = Set-MotifCompilerServerPolicy -RepoRoot $RepoRoot -Configuration $Configuration
            if ($compilerPipe) { $null = Start-MotifCompilerServer -PipeName $compilerPipe }
        }

        $canUseFilter = $Projects.Count -gt 1
        if ($canUseFilter) {
            foreach ($relProj in $Projects) {
                if (Get-MotifSolutionBuildProblem -RepoRoot $RepoRoot -Configuration $Configuration -Target $relProj) {
                    $canUseFilter = $false
                    break
                }
            }
        }

        if ($canUseFilter) {
            $slnf = Join-Path $RepoRoot "bin/.cache/$($Label -replace ' ', '-')-targets.slnf"
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $slnf) | Out-Null
            $filter = @{ solution = @{ path = '../../Motif.sln'; projects = @($Projects | ForEach-Object { $_.Replace('/', '\') }) } }
            [IO.File]::WriteAllText($slnf, ($filter | ConvertTo-Json -Depth 4))
            $buildArgs = @('build', $slnf, '--configuration', $Configuration, '--nologo', '--no-restore',
                '-p:ShouldUnsetParentConfigurationAndPlatform=false') + $nodeArgs
            & dotnet @buildArgs | Out-Host
            if ($LASTEXITCODE -ne 0) {
                Write-Host ''
                Write-Host "$Label build failed for: $($Projects -join ', ')." -ForegroundColor Red
                return 1
            }
        }
        else {
            foreach ($relProj in $Projects) {
                $buildArgs = @('build', (Join-Path $RepoRoot $relProj), '--configuration', $Configuration, '--nologo', '--no-restore') + $nodeArgs
                & dotnet @buildArgs | Out-Host
                if ($LASTEXITCODE -ne 0) {
                    Write-Host ''
                    Write-Host "$Label build failed for: $relProj." -ForegroundColor Red
                    return 1
                }
            }
        }
        if ($stale) {
            $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $rebuilt))
            Set-Content -LiteralPath $rebuilt -Value @($fresh + $Projects | Sort-Object -Unique)
        }
        if ($WhileLocked) { return & $WhileLocked }
        return 0
    }
    finally {
        $env:MOTIF_ANALYZERS = $callerAnalyzers
        $env:UseSharedCompilation = $callerSharedCompilation
        $env:SharedCompilationId = $callerCompilationId
        if ($compilerPipe -and -not (Test-MotifWarmCompilerPipe $compilerPipe)) {
            $null = Stop-MotifCompilerServer -PipeName $compilerPipe
        }
        $null = Exit-MotifWorktreeLock -LockHandle $processLock
    }
}

<#
  .SYNOPSIS
  Compiles what Get-MotifCompilePlan selects, printing errors only. Returns 0 only when that compiled and no
  changed source was left unchecked.
#>
function Invoke-MotifCompileTouched {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [string] $Configuration = 'Debug',
        [string] $Base
    )

    $changedPaths = @(Get-MotifChangedPaths -RepoRoot $RepoRoot -Base $Base)
    $plan = Get-MotifCompilePlan -RepoRoot $RepoRoot -ChangedPaths $changedPaths
    $targets = @($plan.Targets)
    $note = if ($plan.Unchecked.Count -gt 0) {
        "CompileTouched: NOT CHECKED, no project compiles $($plan.Unchecked -join ', ')."
    }
    if ($targets.Count -eq 0) {
        if ($note) { Write-Host $note -ForegroundColor Red; return 1 }
        Write-Host 'CompileTouched: no project owns a changed file, so nothing was compiled.' -ForegroundColor Yellow
        return 0
    }
    Write-Host "==> compile check ($Configuration): $($targets -join ', ')" -ForegroundColor Cyan
    $code = Invoke-MotifTargetBuild -RepoRoot $RepoRoot -Configuration $Configuration -Projects $targets `
        -ChangedPaths $changedPaths -Label 'compile check' -BuildArgument '-clp:ErrorsOnly;NoSummary'
    if ($code -ne 0) { return $code }
    if ($note) { Write-Host $note -ForegroundColor Red; return 1 }
    Write-Host "CompileTouched OK: $($targets -join ', ') compile. Nothing was tested." -ForegroundColor Green
    return 0
}

<#
  .SYNOPSIS
  The pre-push guards: the classes below the `# pre-push guards` line of the smoke list, each with its test project.
#>
function Get-MotifGuardClasses {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot)

    $list = Join-Path $RepoRoot 'tests/test-smoke-classes.txt'
    if (-not (Test-Path -LiteralPath $list -PathType Leaf)) { throw "The pre-push guard list $list is missing." }
    $inGuards = $false
    $found = 0
    foreach ($line in Get-Content -LiteralPath $list) {
        $text = $line.Trim()
        if ($text.StartsWith('# pre-push guards')) { $inGuards = $true; continue }
        if (-not $inGuards -or -not $text -or $text.StartsWith('#')) { continue }
        $name = ($text -split '\.')[-1]
        $files = @(Invoke-MotifPrePushGit -RepoRoot $RepoRoot -Arguments @('grep', '-l', '--untracked', '-E',
            "class[[:space:]]+$name([^A-Za-z0-9_]|$)", '--', 'tests/*.cs') | Where-Object { $_ })
        if ($files.Count -eq 0) { throw "Pre-push guard class $text is not a test class; fix $list." }
        $folder = ($files[0] -split '/')[1]
        $found++
        [pscustomobject]@{ Class = $text; Project = "tests/$folder/$folder.csproj" }
    }
    if ($found -eq 0) { throw "No class follows a '# pre-push guards' line in $list." }
}

<#
  .SYNOPSIS
  The guard classes that have no test which ran in a TRX result file.
#>
function Get-MotifIdleGuardClasses {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $ResultFile, [Parameter(Mandatory)][string[]] $Class)
    $ran = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    if (Test-Path -LiteralPath $ResultFile -PathType Leaf) {
        [xml] $results = [IO.File]::ReadAllText($ResultFile)
        $classes = @{}
        foreach ($test in $results.SelectNodes("//*[local-name()='UnitTest']")) {
            $classes[$test.id] = $test.SelectSingleNode("*[local-name()='TestMethod']").className
        }
        foreach ($result in $results.SelectNodes("//*[local-name()='UnitTestResult'][@outcome!='NotExecuted']")) {
            [void] $ran.Add([string] $classes[$result.testId])
        }
    }
    @($Class | Where-Object { -not $ran.Contains($_) })
}

# The guards scan source, the plugin and profile files, and the build's own inputs; a docs-only change skips them.
function Test-MotifGuardsNeeded {
    param([Parameter(Mandatory)][AllowEmptyCollection()][string[]] $ChangedPaths)
    @($ChangedPaths | Where-Object {
        $_ -match '^(src|tests|plugins?|profiles|manifest|evals|textediting)/|^(Motif\.sln|global\.json|AGENTS\.md|CONTEXT\.md|Directory\.[^/]+)$'
    }).Count -gt 0
}

# One `dotnet test` per project over its guard classes, all at once.
function Invoke-MotifGuardTests {
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][string] $Configuration,
        [Parameter(Mandatory)][object[]] $Guard
    )

    Import-Module (Join-Path $RepoRoot 'tools/MotifParallelSteps.psm1') -Force
    $groups = @($Guard | Group-Object Project)
    $resultFiles = @{}
    $null = [IO.Directory]::CreateDirectory((Join-Path $RepoRoot 'bin/.cache/guard-results'))
    $steps = @(foreach ($group in $groups) {
        $filter = @($group.Group | ForEach-Object { "FullyQualifiedName~$($_.Class)." }) -join '|'
        $project = [IO.Path]::GetFileNameWithoutExtension($group.Name)
        $resultFiles[$group.Name] = Join-Path $RepoRoot "bin/.cache/guard-results/$project.trx"
        [IO.File]::Delete($resultFiles[$group.Name])
        @{ Name = "guards in $project"; File = 'dotnet'; WorkingDirectory = $RepoRoot
            Arguments = @('test', (Join-Path $RepoRoot $group.Name), '--configuration', $Configuration, '--no-build', '--filter', $filter,
                '--logger', "trx;LogFileName=$project.trx", '--results-directory', (Join-Path $RepoRoot 'bin/.cache/guard-results')) }
    })
    # A fresh worktree has no ICU beside its test hosts until something puts it there.
    if (-not $IsWindows -and -not (Copy-MotifStagedIcu -RepoRoot $RepoRoot -Configuration $Configuration)) { return 1 }
    Write-Host ''
    Write-Host "==> pre-push guards: $($Guard.Count) test classes" -ForegroundColor Cyan
    $results = @(Invoke-MotifParallelSteps -Step $steps)
    if (@($results | Where-Object ExitCode -ne 0).Count -gt 0) {
        Write-Host 'PrePush guard tests failed.' -ForegroundColor Red
        return 1
    }
    $idle = @(foreach ($group in $groups) {
        Get-MotifIdleGuardClasses -ResultFile $resultFiles[$group.Name] -Class @($group.Group | ForEach-Object Class)
    })
    if ($idle.Count -gt 0) {
        Write-Host "PrePush guard classes that ran no test: $($idle -join ', ')." -ForegroundColor Red
        return 1
    }
    return 0
}

<#
  .SYNOPSIS
  Runs `./build.ps1 -HygieneOnly`, builds the git-touched .csproj projects and the guards' with MOTIF_ANALYZERS=1,
  and runs the pre-push guard classes unless only files they cannot read changed.
  Returns the process exit code (0 on success).
#>
function Invoke-MotifPrePush {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [string] $Configuration = 'Debug',
        [string] $Base,
        [switch] $FullGrammarScan,
        [switch] $NoProcessSweep,
        [switch] $Force
    )

    $buildScript = Join-Path $RepoRoot 'build.ps1'
    $hygieneArgs = @('-HygieneOnly')
    if ($FullGrammarScan) { $hygieneArgs += '-FullGrammarScan' }
    if ($NoProcessSweep) { $hygieneArgs += '-NoProcessSweep' }
    if ($Force) { $hygieneArgs += '-Force' }
    Import-Module (Join-Path $PSScriptRoot 'MotifParallelSteps.psm1') -Global
    $hygiene = Invoke-MotifScript -Script $buildScript -Argument $hygieneArgs
    if ($hygiene -ne 0) { return $hygiene }

    $changedPaths = @(Get-MotifChangedPaths -RepoRoot $RepoRoot -Base $Base)
    $rootConfigChanged = @($changedPaths | Where-Object {
        $_ -match '(?i)(^|/)Directory\.(Build|Packages)\.[^/]*$|(^|/)\.editorconfig$|(^|/)[^/]*\.globalconfig$'
    })
    $touchedProjects = @(Get-MotifTouchedProjects -RepoRoot $RepoRoot -ChangedPaths $changedPaths)
    $guards = @(if (Test-MotifGuardsNeeded -ChangedPaths $changedPaths) { Get-MotifGuardClasses -RepoRoot $RepoRoot })
    $buildProjects = @(@($touchedProjects) + @($guards | ForEach-Object Project) | Sort-Object -Unique)
    if ($buildProjects.Count -eq 0) {
        Write-Host ''
        if ($rootConfigChanged.Count -gt 0) {
            Write-Host "PrePush OK: hygiene passed; root build/analyzer config changed ($($rootConfigChanged -join ', ')) with no single owning .csproj — run ./build.ps1 or let CI analyze affected projects." -ForegroundColor Yellow
        }
        else {
            Write-Host 'PrePush OK: hygiene passed; no touched .csproj projects to analyze.' -ForegroundColor Green
        }
        return 0
    }
    if ($rootConfigChanged.Count -gt 0) {
        Write-Host "Note: root build/analyzer config changed ($($rootConfigChanged -join ', ')); analyzing touched project(s) only locally (CI analyzes the full solution)." -ForegroundColor Yellow
    }

    Write-Host ''
    Write-Host "==> pre-push analyzers ($Configuration, MOTIF_ANALYZERS=1): $($buildProjects -join ', ')" -ForegroundColor Cyan
    # The guards run the outputs just built, so the worktree lock is still held for them.
    $runGuards = if ($guards.Count -gt 0) {
        { Invoke-MotifGuardTests -RepoRoot $RepoRoot -Configuration $Configuration -Guard $guards }
    }
    # obj/ can be older than a package change that came from main, which no change of the branch shows. NuGet compares
    # the content and leaves a current project alone.
    $code = Invoke-MotifTargetBuild -RepoRoot $RepoRoot -Configuration $Configuration -Projects $buildProjects `
        -ChangedPaths $changedPaths -Label 'pre-push' -Analyzers '1' -AlwaysRestore -WhileLocked $runGuards
    if ($code -eq 0) {
        Write-Host ''
        Write-Host "PrePush OK: hygiene, analyzers for $($buildProjects.Count) project(s) and $($guards.Count) guard class(es) passed." -ForegroundColor Green
    }
    return $code
}

<#
  .SYNOPSIS
  Points this worktree's git hooks at tools/hooks when no value is set, without touching sibling worktrees.
#>
function Set-MotifHooksPath {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot)

    if (-not (Test-Path -LiteralPath (Join-Path $RepoRoot 'tools/hooks') -PathType Container)) { return }
    # A folder inside another repository would set that repository's hooks.
    $up = "$(& git -C $RepoRoot rev-parse --show-cdup 2>$null)"
    if ($LASTEXITCODE -ne 0 -or $up) { $global:LASTEXITCODE = 0; return }
    $configured = @(& git -C $RepoRoot config --get core.hooksPath 2>$null)
    # 1 is git's "not set"; anything else is a value someone chose, or no repository.
    if ($LASTEXITCODE -eq 1 -and $configured.Count -eq 0) {
        if ((& git -C $RepoRoot config --local --bool --get extensions.worktreeConfig 2>$null) -ne 'true') {
            $bare = & git -C $RepoRoot config --local --bool --get core.bare 2>$null
            $elsewhere = & git -C $RepoRoot config --local --get core.worktree 2>$null
            if ($bare -eq 'true' -or $elsewhere) { $global:LASTEXITCODE = 0; return }
            & git -C $RepoRoot config --local extensions.worktreeConfig true 2>$null
        }
        & git -C $RepoRoot config --worktree core.hooksPath tools/hooks 2>$null
    }
    $global:LASTEXITCODE = 0
}

Export-ModuleMember -Function Get-MotifChangedPaths, Get-MotifTouchedProjects, Get-MotifCompilePlan, Invoke-MotifCompileTouched,
    Invoke-MotifPrePush, Get-MotifGuardClasses, Get-MotifIdleGuardClasses, Test-MotifGuardsNeeded, Set-MotifHooksPath
