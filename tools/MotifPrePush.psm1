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
  Runs `./build.ps1 -HygieneOnly` and then builds only git-touched .csproj projects with MOTIF_ANALYZERS=1.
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
    if ($touchedProjects.Count -eq 0) {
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

    if (-not $IsWindows) { $null = Assert-MotifStagedIcu -RepoRoot $RepoRoot }
    Import-Module (Join-Path $RepoRoot 'tools/MotifRestore.psm1') -Force
    Import-Module (Join-Path $RepoRoot 'tools/MotifGateStamp.psm1') -Force
    $processLock = Enter-MotifWorktreeLock -RepoRoot $RepoRoot -Context 'Motif pre-push analyzers'
    $callerAnalyzers = $env:MOTIF_ANALYZERS
    $callerSharedCompilation = $env:UseSharedCompilation
    $callerCompilationId = $env:SharedCompilationId
    $compilerPipe = $null
    try {
        New-Item -ItemType Directory -Force -Path $env:NUGET_PACKAGES | Out-Null
        Write-Host ''
        Write-Host "==> pre-push analyzers ($Configuration, MOTIF_ANALYZERS=1): $($touchedProjects -join ', ')" -ForegroundColor Cyan

        $nodes = Get-MotifBuildNodeLimit -Filtered:$true
        $nodeArgs = @(if ($nodes -gt 0) { "-m:$nodes" })
        $restoreInputsChanged = @($changedPaths | Where-Object {
            $_ -match '(?i)(\.(csproj|props|targets)|(^|/)(nuget\.config|global\.json|packages\.lock\.json))$'
        }).Count -gt 0
        foreach ($relProj in $touchedProjects) {
            $projPath = Join-Path $RepoRoot $relProj
            $assetsPath = Join-Path (Split-Path -Parent $projPath) 'obj/project.assets.json'
            if ($restoreInputsChanged -or -not (Test-Path -LiteralPath $assetsPath -PathType Leaf)) {
                $restore = Invoke-MotifRestore -Target $projPath -MaxNodes $nodes
                $restore.Output | ForEach-Object { Write-Host $_ }
                if ($restore.ExitCode -ne 0) {
                    Write-Host "PrePush restore failed for $relProj." -ForegroundColor Red
                    return 1
                }
            }
        }

        $env:MOTIF_ANALYZERS = '1'
        if (-not $callerSharedCompilation -and -not $callerCompilationId) {
            $env:UseSharedCompilation = $env:SharedCompilationId = $null
            $compilerPipe = Set-MotifCompilerServerPolicy -RepoRoot $RepoRoot -Configuration $Configuration
            if ($compilerPipe) { $null = Start-MotifCompilerServer -PipeName $compilerPipe }
        }

        $canUseFilter = $touchedProjects.Count -gt 1
        if ($canUseFilter) {
            foreach ($relProj in $touchedProjects) {
                if (Get-MotifSolutionBuildProblem -RepoRoot $RepoRoot -Configuration $Configuration -Target $relProj) {
                    $canUseFilter = $false
                    break
                }
            }
        }

        if ($canUseFilter) {
            $slnf = Join-Path $RepoRoot 'bin/.cache/prepush-targets.slnf'
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $slnf) | Out-Null
            $filter = @{ solution = @{ path = '../../Motif.sln'; projects = @($touchedProjects | ForEach-Object { $_.Replace('/', '\') }) } }
            [IO.File]::WriteAllText($slnf, ($filter | ConvertTo-Json -Depth 4))
            $buildArgs = @('build', $slnf, '--configuration', $Configuration, '--nologo', '--no-restore',
                '-p:ShouldUnsetParentConfigurationAndPlatform=false') + $nodeArgs
            & dotnet @buildArgs | Out-Host
            if ($LASTEXITCODE -ne 0) {
                Write-Host ''
                Write-Host "PrePush analyzer build failed for: $($touchedProjects -join ', ')." -ForegroundColor Red
                return 1
            }
        }
        else {
            foreach ($relProj in $touchedProjects) {
                $buildArgs = @('build', (Join-Path $RepoRoot $relProj), '--configuration', $Configuration, '--nologo', '--no-restore') + $nodeArgs
                & dotnet @buildArgs | Out-Host
                if ($LASTEXITCODE -ne 0) {
                    Write-Host ''
                    Write-Host "PrePush analyzer build failed for: $relProj." -ForegroundColor Red
                    return 1
                }
            }
        }

        Write-Host ''
        Write-Host "PrePush OK: hygiene and analyzers passed for $($touchedProjects.Count) project(s)." -ForegroundColor Green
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

Export-ModuleMember -Function Get-MotifChangedPaths, Get-MotifTouchedProjects, Invoke-MotifPrePush
