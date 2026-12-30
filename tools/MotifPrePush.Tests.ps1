# Tests changed-path discovery and touched-.csproj mapping for build.ps1 -PrePush.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'MotifGateStamp.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'MotifPrePush.psm1') -Force
if (-not (Get-Command Get-MotifSolutionBuildProblem -CommandType Function -ErrorAction SilentlyContinue)) {
    throw 'MotifGateStamp.psm1 must export Get-MotifSolutionBuildProblem for Invoke-MotifPrePush.'
}

function Assert-Equal {
    param($Expected, $Actual, [string] $Message)
    if ($Expected -cne $Actual) { throw "$Message Expected '$Expected', got '$Actual'." }
}

$root = Join-Path ([IO.Path]::GetTempPath()) ('motif-prepush-test-' + [guid]::NewGuid().ToString('N'))
try {
    New-Item -ItemType Directory -Force -Path `
        (Join-Path $root 'src/Alpha/Sub'),
        (Join-Path $root 'tests/Alpha.Tests'),
        (Join-Path $root 'tools/Helper'),
        (Join-Path $root 'docs'),
        (Join-Path $root 'textediting/src') | Out-Null
    Set-Content -LiteralPath (Join-Path $root 'src/Alpha/Alpha.csproj') -Value '<Project />'
    Set-Content -LiteralPath (Join-Path $root 'src/Alpha/Sub/One.cs') -Value 'class One {}'
    Set-Content -LiteralPath (Join-Path $root 'tests/Alpha.Tests/Alpha.Tests.csproj') -Value '<Project />'
    Set-Content -LiteralPath (Join-Path $root 'tests/Alpha.Tests/OneTests.cs') -Value 'class OneTests {}'
    Set-Content -LiteralPath (Join-Path $root 'tools/Helper/Helper.csproj') -Value '<Project />'
    Set-Content -LiteralPath (Join-Path $root 'tools/Helper/Program.cs') -Value 'class Program {}'
    Set-Content -LiteralPath (Join-Path $root 'textediting/src/Text.csproj') -Value '<Project />'
    Set-Content -LiteralPath (Join-Path $root 'textediting/src/Text.cs') -Value 'class Text {}'
    Set-Content -LiteralPath (Join-Path $root 'docs/readme.md') -Value '# hi'

    & git -C $root init -q
    & git -C $root add -A
    & git -C $root -c user.name=t -c user.email=t@t commit -q -m init

    # No origin/main or main ref: must fall back cleanly instead of throwing.
    $none = @(Get-MotifChangedPaths -RepoRoot $root)
    Assert-Equal 0 $none.Count 'Clean repo without origin/main should return no changed paths.'

    # Unstaged + untracked + staged changes are all detected.
    Set-Content -LiteralPath (Join-Path $root 'src/Alpha/Sub/One.cs') -Value 'class One { int x; }'
    Set-Content -LiteralPath (Join-Path $root 'docs/extra.md') -Value 'extra'
    Set-Content -LiteralPath (Join-Path $root 'tools/Helper/Program.cs') -Value 'class Program { static void Main() {} }'
    & git -C $root add tools/Helper/Program.cs
    $dirty = @(Get-MotifChangedPaths -RepoRoot $root)
    Assert-Equal 'docs/extra.md,src/Alpha/Sub/One.cs,tools/Helper/Program.cs' ($dirty -join ',') 'Changed paths must include staged, unstaged, and untracked files.'

    # Commit on a feature branch against origin/main.
    $baseSha = "$(& git -C $root rev-parse HEAD)".Trim()
    & git -C $root update-ref refs/remotes/origin/main $baseSha
    & git -C $root commit -q -m staged
    Set-Content -LiteralPath (Join-Path $root 'tests/Alpha.Tests/OneTests.cs') -Value 'class OneTests { int y; }'
    & git -C $root add tests/Alpha.Tests/OneTests.cs
    & git -C $root -c user.name=t -c user.email=t@t commit -q -m tests
    $branchChanges = @(Get-MotifChangedPaths -RepoRoot $root)
    Assert-Equal 'docs/extra.md,src/Alpha/Sub/One.cs,tests/Alpha.Tests/OneTests.cs,tools/Helper/Program.cs' ($branchChanges -join ',') 'Branch diff plus working tree should be returned.'

    # Map changed paths to owning .csproj files; skip docs and textediting.
    $projects = @(Get-MotifTouchedProjects -RepoRoot $root -ChangedPaths @(
        'src/Alpha/Sub/One.cs',
        'tests/Alpha.Tests/OneTests.cs',
        'tests/Alpha.Tests/DeletedFile.cs',
        'tools/Helper/Program.cs',
        'textediting/src/Text.cs',
        'docs/readme.md'
    ))
    Assert-Equal 'src/Alpha/Alpha.csproj,tests/Alpha.Tests/Alpha.Tests.csproj,tools/Helper/Helper.csproj' ($projects -join ',') 'Touched projects must resolve owning csproj files and skip docs/textediting.'

    # A compile check adds referencing test projects, or every one for shared test code.
    New-Item -ItemType Directory -Force -Path (Join-Path $root 'tests/SIL.Motif.Tests.Other'), (Join-Path $root 'tests/Shared') | Out-Null
    $reference = '<Project><ItemGroup><ProjectReference Include="..\..\src\Alpha\Alpha.csproj" /></ItemGroup></Project>'
    Set-Content -LiteralPath (Join-Path $root 'tests/Alpha.Tests/Alpha.Tests.csproj') -Value $reference
    Set-Content -LiteralPath (Join-Path $root 'tests/SIL.Motif.Tests.Other/SIL.Motif.Tests.Other.csproj') -Value '<Project />'
    $compile = @(Get-MotifCompileTargets -RepoRoot $root -ChangedPaths @('src/Alpha/Sub/One.cs'))
    Assert-Equal 'src/Alpha/Alpha.csproj,tests/Alpha.Tests/Alpha.Tests.csproj' ($compile -join ',') 'A compile check covers referencing test projects.'
    $compile = @(Get-MotifCompileTargets -RepoRoot $root -ChangedPaths @('tests/Shared/Helper.cs'))
    Assert-Equal 'tests/SIL.Motif.Tests.Other/SIL.Motif.Tests.Other.csproj' ($compile -join ',') 'Shared test code selects the test projects.'
    Assert-Equal 0 @(Get-MotifCompileTargets -RepoRoot $root -ChangedPaths @('docs/readme.md')).Count 'Docs compile nothing.'

    # The guards are the classes below the marker line, each found in the project that declares it.
    Set-Content -LiteralPath (Join-Path $root 'tests/test-smoke-classes.txt') -Value @('N.SmokeOnlyTests', '# pre-push guards', 'N.OneTests')
    $guards = @(Get-MotifGuardClasses -RepoRoot $root)
    Assert-Equal 'N.OneTests tests/Alpha.Tests/Alpha.Tests.csproj' "$($guards.Class) $($guards.Project)" 'Guards come from below the marker.'
    Set-Content -LiteralPath (Join-Path $root 'tests/test-smoke-classes.txt') -Value @('# pre-push guards', 'N.GoneTests')
    $gone = try { Get-MotifGuardClasses -RepoRoot $root; '' } catch { "$_" }
    if ($gone -notmatch 'N\.GoneTests') { throw "A missing guard class must fail: $gone" }
    Remove-Item -LiteralPath (Join-Path $root 'tests/test-smoke-classes.txt')
    Assert-Equal $true (Test-MotifGuardsNeeded -ChangedPaths @('src/Alpha/Sub/One.cs')) 'A source change runs the guards.'
    Assert-Equal $false (Test-MotifGuardsNeeded -ChangedPaths @('docs/readme.md', 'tools/x.ps1')) 'A docs or tool change skips the guards.'

    # Hooks: set for this worktree only, and only when nobody chose a value.
    New-Item -ItemType Directory -Force -Path (Join-Path $root 'tools/hooks') | Out-Null
    $sibling = Join-Path $root 'sibling-worktree'
    & git -C $root worktree add -q --detach $sibling 2>$null
    Set-MotifHooksPath -RepoRoot $root
    Assert-Equal 'tools/hooks' "$(& git -C $root config --get core.hooksPath)" 'An unset hooks path is set.'
    Assert-Equal '' "$(& git -C $sibling config --get core.hooksPath)" 'A sibling worktree is left alone.'
    & git -C $root config --worktree core.hooksPath chosen
    Set-MotifHooksPath -RepoRoot $root
    Assert-Equal 'chosen' "$(& git -C $root config --get core.hooksPath)" 'A chosen hooks path is never overridden.'

    # Only docs changed -> zero touched projects.
    $docsOnly = @(Get-MotifTouchedProjects -RepoRoot $root -ChangedPaths @('docs/readme.md'))
    Assert-Equal 0 $docsOnly.Count 'Docs-only changes must produce zero touched projects.'

    # Verify build.ps1 wires -PrePush and pre-push hook honors MOTIF_SKIP_PREPUSH.
    $buildText = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '../build.ps1')
    if ($buildText -notmatch '\[switch\]\s*\$PrePush' -or $buildText -notmatch 'Invoke-MotifPrePush') {
        throw 'build.ps1 must expose -PrePush and delegate to Invoke-MotifPrePush.'
    }
    $hookPath = Join-Path $PSScriptRoot 'hooks/pre-push'
    if (-not (Test-Path -LiteralPath $hookPath -PathType Leaf)) { throw 'tools/hooks/pre-push is missing.' }
    $hookText = Get-Content -Raw -LiteralPath $hookPath
    if ($hookText -notmatch 'MOTIF_SKIP_PREPUSH' -or $hookText -notmatch '-PrePush') {
        throw 'tools/hooks/pre-push must honor MOTIF_SKIP_PREPUSH and invoke build.ps1 -PrePush.'
    }
    if (-not $IsWindows) {
        $env:MOTIF_SKIP_PREPUSH = '1'
        try {
            & sh $hookPath
            if ($LASTEXITCODE -ne 0) { throw "pre-push hook did not exit 0 with MOTIF_SKIP_PREPUSH=1 (got $LASTEXITCODE)." }
        }
        finally { Remove-Item Env:MOTIF_SKIP_PREPUSH -ErrorAction SilentlyContinue }

        # Deletion-only pushes (all local OIDs zero) skip -PrePush cleanly.
        $deleteLine = 'refs/heads/old 0000000000000000000000000000000000000000 refs/heads/old aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'
        $deleteLine | & sh $hookPath
        if ($LASTEXITCODE -ne 0) { throw "pre-push hook did not skip deletion-only push (got $LASTEXITCODE)." }
    }

    # Verify Invoke-MotifPrePush restores MOTIF_ANALYZERS and exits cleanly on root build config changes.
    $origAnalyzers = $env:MOTIF_ANALYZERS
    $origNuget = $env:NUGET_PACKAGES
    $env:MOTIF_ANALYZERS = 'caller-value'
    $env:NUGET_PACKAGES = Join-Path $root '.nuget-packages'
    $rootCfgRepo = Join-Path $root 'root-cfg'
    New-Item -ItemType Directory -Force -Path $rootCfgRepo, (Join-Path $rootCfgRepo 'tools') | Out-Null
    Set-Content -LiteralPath (Join-Path $rootCfgRepo 'build.ps1') -Value 'param([switch]$HygieneOnly,[switch]$FullGrammarScan,[switch]$NoProcessSweep,[switch]$Force) Write-Host "stub hygiene"; exit 0'
    Set-Content -LiteralPath (Join-Path $rootCfgRepo 'Directory.Build.props') -Value '<Project />'
    & git -C $rootCfgRepo init -q
    & git -C $rootCfgRepo add -A
    & git -C $rootCfgRepo -c user.name=t -c user.email=t@t commit -q -m init
    Set-Content -LiteralPath (Join-Path $rootCfgRepo 'Directory.Build.props') -Value '<Project><PropertyGroup /></Project>'
    try {
        $exitCode = Invoke-MotifPrePush -RepoRoot $rootCfgRepo
        Assert-Equal 0 $exitCode 'Invoke-MotifPrePush should succeed with exit 0 when only root build config changed.'
        Assert-Equal 'caller-value' $env:MOTIF_ANALYZERS 'Invoke-MotifPrePush must preserve caller MOTIF_ANALYZERS.'
    }
    finally {
        $env:MOTIF_ANALYZERS = $origAnalyzers
        $env:NUGET_PACKAGES = $origNuget
    }
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
$global:LASTEXITCODE = 0
Write-Host 'MotifPrePush tests passed.'
