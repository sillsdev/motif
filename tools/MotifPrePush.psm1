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
        $branchDiff = @(Invoke-MotifPrePushGit -RepoRoot $RepoRoot -Arguments @('-c', 'core.quotePath=false', 'diff', '--name-only', "$mergeBase...HEAD") | Where-Object { $_ })
        foreach ($p in $branchDiff) { [void] $paths.Add($p.Replace('\', '/')) }
    }
    foreach ($argsSet in @(
        @('-c', 'core.quotePath=false', 'diff', '--cached', '--name-only'),
        @('-c', 'core.quotePath=false', 'diff', '--name-only'),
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

<#
  .SYNOPSIS
  The projects a compile check builds: the touched ones, and each test project that references one directly.

  .DESCRIPTION
  A change under tests/Shared compiles into every test project, so it selects them all.
#>
function Get-MotifCompileTargets {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][AllowEmptyCollection()][string[]] $ChangedPaths
    )

    $rootFull = [IO.Path]::GetFullPath($RepoRoot).TrimEnd('/', '\')
    $touched = @(Get-MotifTouchedProjects -RepoRoot $RepoRoot -ChangedPaths $ChangedPaths)
    $targets = [System.Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
    foreach ($project in $touched) { [void] $targets.Add($project) }
    $shared = @($ChangedPaths | Where-Object { $_ -match '^tests/Shared/' }).Count -gt 0
    $testsRoot = Join-Path $rootFull 'tests'
    if (($touched.Count -gt 0 -or $shared) -and (Test-Path -LiteralPath $testsRoot)) {
        foreach ($file in Get-ChildItem -LiteralPath $testsRoot -Filter '*.csproj' -File -Recurse) {
            $relative = [IO.Path]::GetRelativePath($rootFull, $file.FullName).Replace('\', '/')
            if ($shared -and $file.BaseName -like '*.Tests.*') { [void] $targets.Add($relative); continue }
            [xml] $document = [IO.File]::ReadAllText($file.FullName)
            foreach ($reference in $document.SelectNodes('//ProjectReference[@Include]')) {
                # A reference through an MSBuild property names no path this can resolve.
                if ($reference.Include.Contains('$(')) { continue }
                $full = [IO.Path]::GetFullPath((Join-Path $file.DirectoryName $reference.Include.Replace('\', '/')))
                if ($touched -ccontains [IO.Path]::GetRelativePath($rootFull, $full).Replace('\', '/')) {
                    [void] $targets.Add($relative)
                }
            }
        }
    }
    return @($targets)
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
        [string[]] $BuildArgument = @()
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
        New-Item -ItemType Directory -Force -Path $env:NUGET_PACKAGES | Out-Null
        $nodes = Get-MotifBuildNodeLimit -Filtered:$true
        $nodeArgs = @(if ($nodes -gt 0) { "-m:$nodes" }) + $BuildArgument
        $restoreInputsChanged = @($ChangedPaths | Where-Object {
            $_ -match '(?i)(\.(csproj|props|targets)|(^|/)(nuget\.config|global\.json|packages\.lock\.json))$'
        }).Count -gt 0
        foreach ($relProj in $Projects) {
            $projPath = Join-Path $RepoRoot $relProj
            $assetsPath = Join-Path (Split-Path -Parent $projPath) 'obj/project.assets.json'
            if ($restoreInputsChanged -or -not (Test-Path -LiteralPath $assetsPath -PathType Leaf)) {
                $restore = Invoke-MotifRestore -Target $projPath -MaxNodes $nodes
                $restore.Output | ForEach-Object { Write-Host $_ }
                if ($restore.ExitCode -ne 0) {
                    Write-Host "$Label restore failed for $relProj." -ForegroundColor Red
                    return 1
                }
            }
        }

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
  Compiles the touched projects and the test projects that reference them, printing errors only.
  Returns the process exit code (0 on success).
#>
function Invoke-MotifCompileTouched {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [string] $Configuration = 'Debug',
        [string] $Base
    )

    $changedPaths = @(Get-MotifChangedPaths -RepoRoot $RepoRoot -Base $Base)
    $targets = @(Get-MotifCompileTargets -RepoRoot $RepoRoot -ChangedPaths $changedPaths)
    if ($targets.Count -eq 0) {
        Write-Host 'CompileTouched: no project owns a changed file, so nothing was compiled.' -ForegroundColor Yellow
        return 0
    }
    Write-Host "==> compile check ($Configuration): $($targets -join ', ')" -ForegroundColor Cyan
    $code = Invoke-MotifTargetBuild -RepoRoot $RepoRoot -Configuration $Configuration -Projects $targets `
        -ChangedPaths $changedPaths -Label 'compile check' -BuildArgument '-clp:ErrorsOnly;NoSummary'
    if ($code -eq 0) { Write-Host "CompileTouched OK: $($targets.Count) project(s) compile. Nothing was tested." -ForegroundColor Green }
    return $code
}

<#
  .SYNOPSIS
  The pre-push guards: the classes below the `# pre-push guards` line of the smoke list, each with its test project.
#>
function Get-MotifGuardClasses {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot)

    $list = Join-Path $RepoRoot 'tests/test-smoke-classes.txt'
    if (-not (Test-Path -LiteralPath $list -PathType Leaf)) { return @() }
    $inGuards = $false
    foreach ($line in Get-Content -LiteralPath $list) {
        $text = $line.Trim()
        if ($text.StartsWith('# pre-push guards')) { $inGuards = $true; continue }
        if (-not $inGuards -or -not $text -or $text.StartsWith('#')) { continue }
        $name = ($text -split '\.')[-1]
        $files = @(Invoke-MotifPrePushGit -RepoRoot $RepoRoot -Arguments @('grep', '-l', '--untracked', '-E',
            "class[[:space:]]+$name\b", '--', 'tests/*.cs') | Where-Object { $_ })
        if ($files.Count -eq 0) { throw "Pre-push guard class $text is not a test class; fix $list." }
        $folder = ($files[0] -split '/')[1]
        [pscustomobject]@{ Class = $text; Project = "tests/$folder/$folder.csproj" }
    }
}

# The guards scan source, the plugin and profile files, and the build's own inputs; a docs-only change skips them.
function Test-MotifGuardsNeeded {
    param([Parameter(Mandatory)][AllowEmptyCollection()][string[]] $ChangedPaths)
    @($ChangedPaths | Where-Object {
        $_ -match '^(src|tests|plugins?|profiles|manifest|evals|textediting)/|^(Motif\.sln|global\.json|AGENTS\.md|Directory\.[^/]+)$'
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
    $steps = @(foreach ($group in $Guard | Group-Object Project) {
        $filter = @($group.Group | ForEach-Object { "FullyQualifiedName~$($_.Class)." }) -join '|'
        @{ Name = "guards in $([IO.Path]::GetFileNameWithoutExtension($group.Name))"; File = 'dotnet'; WorkingDirectory = $RepoRoot
            Arguments = @('test', (Join-Path $RepoRoot $group.Name), '--configuration', $Configuration, '--no-build', '--filter', $filter) }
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
    $hygieneArgs = @('-NoProfile', '-File', $buildScript, '-HygieneOnly')
    if ($FullGrammarScan) { $hygieneArgs += '-FullGrammarScan' }
    if ($NoProcessSweep) { $hygieneArgs += '-NoProcessSweep' }
    if ($Force) { $hygieneArgs += '-Force' }
    & pwsh @hygieneArgs | Out-Host
    if ($LASTEXITCODE -ne 0) { return [int] $LASTEXITCODE }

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
    $code = Invoke-MotifTargetBuild -RepoRoot $RepoRoot -Configuration $Configuration -Projects $buildProjects `
        -ChangedPaths $changedPaths -Label 'pre-push' -Analyzers '1'
    if ($code -eq 0 -and $guards.Count -gt 0) {
        $code = Invoke-MotifGuardTests -RepoRoot $RepoRoot -Configuration $Configuration -Guard $guards
    }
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

Export-ModuleMember -Function Get-MotifChangedPaths, Get-MotifTouchedProjects, Get-MotifCompileTargets, Invoke-MotifCompileTouched,
    Invoke-MotifPrePush, Get-MotifGuardClasses, Test-MotifGuardsNeeded, Set-MotifHooksPath
