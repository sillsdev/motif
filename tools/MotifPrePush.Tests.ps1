# Tests changed-path discovery and touched-.csproj mapping for build.ps1 -PrePush.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# A shell's background job ignores SIGINT, and so would the children the interrupt cases signal.
if ($IsLinux -and (@(Get-Content /proc/self/status) -match '^SigIgn:')[0] -match '[2367aAbBeEfF]$') {
    & env --default-signal=INT "$PSHOME/pwsh" -NoProfile -File $PSCommandPath
    exit $LASTEXITCODE
}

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
# The hook checks the working tree: when that is not what is pushed, it says so and asks for no reusable pass.
if (-not $IsWindows) {
    $hookRoot = Join-Path ([IO.Path]::GetTempPath()) ('motif-prepush-hook-' + [guid]::NewGuid().ToString('N'))
    try {
        New-Item -ItemType Directory -Force -Path $hookRoot | Out-Null
        Set-Content -LiteralPath (Join-Path $hookRoot 'build.ps1') -Value 'param([switch] $PrePush) "unkeyed=$env:MOTIF_PREPUSH_UNKEYED"'
        & git -C $hookRoot init -q
        & git -C $hookRoot add -A
        & git -C $hookRoot -c user.name=t -c user.email=t@t commit -q -m one
        & git -C $hookRoot -c user.name=t -c user.email=t@t commit -q --allow-empty -m two
        $head = "$(& git -C $hookRoot rev-parse HEAD)"
        $older = "$(& git -C $hookRoot rev-parse HEAD~1)"
        $hook = Join-Path $PSScriptRoot 'hooks/pre-push'
        function Invoke-Hook([string] $Oid) {
            Push-Location -LiteralPath $hookRoot
            try { return @("refs/heads/a $Oid refs/heads/a $('0' * 40)" | & sh $hook 2>&1) -join "`n" }
            finally { Pop-Location }
        }
        Assert-Equal 'unkeyed=' (Invoke-Hook $head) 'A clean push of HEAD may be keyed.'
        $said = Invoke-Hook $older
        if ($said -notmatch "pushing $($older.Substring(0, 12))" -or $said -notmatch 'unkeyed=1') { throw "Pushing another commit: $said" }
        Set-Content -LiteralPath (Join-Path $hookRoot 'edit.txt') -Value 'x'
        $said = Invoke-Hook $head
        if ($said -notmatch 'uncommitted edits' -or $said -notmatch 'unkeyed=1') { throw "Pushing with edits: $said" }
    }
    finally { Remove-Item -LiteralPath $hookRoot -Recurse -Force -ErrorAction SilentlyContinue }
}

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

    # A moved file is listed where it was and where it went.
    & git -C $root commit -q -am moving
    & git -C $root mv src/Alpha/Sub/One.cs tools/Helper/One.cs
    $moved = @(Get-MotifChangedPaths -RepoRoot $root)
    if ($moved -cnotcontains 'src/Alpha/Sub/One.cs' -or $moved -cnotcontains 'tools/Helper/One.cs') {
        throw "A move must list both paths: $($moved -join ',')"
    }
    & git -C $root mv tools/Helper/One.cs src/Alpha/Sub/One.cs
    & git -C $root reset -q --soft HEAD~1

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
    $compile = @((Get-MotifCompilePlan -RepoRoot $root -ChangedPaths @('src/Alpha/Sub/One.cs')).Targets)
    Assert-Equal 'src/Alpha/Alpha.csproj,tests/Alpha.Tests/Alpha.Tests.csproj' ($compile -join ',') 'A compile check covers referencing test projects.'
    $compile = @((Get-MotifCompilePlan -RepoRoot $root -ChangedPaths @('tests/Shared/Helper.cs')).Targets)
    Assert-Equal 'tests/SIL.Motif.Tests.Other/SIL.Motif.Tests.Other.csproj' ($compile -join ',') 'Shared test code selects the test projects.'
    Assert-Equal 0 @((Get-MotifCompilePlan -RepoRoot $root -ChangedPaths @('docs/readme.md')).Targets).Count 'Docs compile nothing.'

    # A source another project links selects that project, deleted or not.
    Set-Content -LiteralPath (Join-Path $root 'tools/Helper/Shared.cs') -Value 'class Shared {}'
    Set-Content -LiteralPath (Join-Path $root 'tests/SIL.Motif.Tests.Other/SIL.Motif.Tests.Other.csproj') -Value `
        '<Project><ItemGroup><Compile Include="..\..\tools\Helper\*.cs" /></ItemGroup></Project>'
    $compile = @((Get-MotifCompilePlan -RepoRoot $root -ChangedPaths @('tools/Helper/Shared.cs')).Targets)
    Assert-Equal 'tests/SIL.Motif.Tests.Other/SIL.Motif.Tests.Other.csproj,tools/Helper/Helper.csproj' ($compile -join ',') 'A linked source selects the linking project.'

    # A source nothing compiles is reported, never passed over.
    & git -C $root add -A
    & git -C $root -c user.name=t -c user.email=t@t commit -q -m linked
    New-Item -ItemType Directory -Force -Path (Join-Path $root 'tools/Loose') | Out-Null
    Set-Content -LiteralPath (Join-Path $root 'tools/Loose/script.cs') -Value 'class Loose {}'
    $plan = Get-MotifCompilePlan -RepoRoot $root -ChangedPaths @('tools/Loose/script.cs')
    Assert-Equal 'tools/Loose/script.cs' ($plan.Unchecked -join ',') 'A source no project compiles is unchecked.'
    Assert-Equal 1 (Invoke-MotifCompileTouched -RepoRoot $root -Base HEAD 6>$null) 'An unchecked source is not OK.'
    Remove-Item -LiteralPath (Join-Path $root 'tools/Loose') -Recurse -Force

    # Root configuration selects everything; one in a folder selects the projects under it.
    $plan = Get-MotifCompilePlan -RepoRoot $root -ChangedPaths @('global.json')
    Assert-Equal 'Motif.sln' $plan.Targets[0] 'A root configuration change compiles the solution.'
    if ($plan.Targets -cnotcontains 'textediting/src/Text.csproj') { throw 'Projects outside the solution are compiled too.' }
    $compile = @((Get-MotifCompilePlan -RepoRoot $root -ChangedPaths @('tests/Directory.Build.props')).Targets)
    Assert-Equal 'tests/Alpha.Tests/Alpha.Tests.csproj,tests/SIL.Motif.Tests.Other/SIL.Motif.Tests.Other.csproj' ($compile -join ',') 'A folder configuration selects the projects under it.'

    # The guards are the classes below the marker line, each found in the project that declares it.
    Set-Content -LiteralPath (Join-Path $root 'tests/test-smoke-classes.txt') -Value @('N.SmokeOnlyTests', '# pre-push guards', 'N.OneTests')
    $guards = @(Get-MotifGuardClasses -RepoRoot $root)
    Assert-Equal 'N.OneTests tests/Alpha.Tests/Alpha.Tests.csproj' "$($guards.Class) $($guards.Project)" 'Guards come from below the marker.'
    Set-Content -LiteralPath (Join-Path $root 'tests/test-smoke-classes.txt') -Value @('# pre-push guards', 'N.GoneTests')
    $gone = try { Get-MotifGuardClasses -RepoRoot $root; '' } catch { "$_" }
    if ($gone -notmatch 'N\.GoneTests') { throw "A missing guard class must fail: $gone" }
    foreach ($content in @(, @('N.OneTests')) + @(, @('# pre-push guards'))) {
        Set-Content -LiteralPath (Join-Path $root 'tests/test-smoke-classes.txt') -Value $content
        $failed = try { $null = Get-MotifGuardClasses -RepoRoot $root; $false } catch { $true }
        if (-not $failed) { throw "A list without guards must fail: $content" }
    }
    Remove-Item -LiteralPath (Join-Path $root 'tests/test-smoke-classes.txt')
    $failed = try { $null = Get-MotifGuardClasses -RepoRoot $root; $false } catch { $true }
    if (-not $failed) { throw 'A missing guard list must fail.' }

    $trx = Join-Path $root 'guards.trx'
    Set-Content -LiteralPath $trx -Value ('<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>' +
        '<UnitTestResult testId="a" outcome="Passed" /><UnitTestResult testId="b" outcome="NotExecuted" /></Results><TestDefinitions>' +
        '<UnitTest id="a"><TestMethod className="N.RanTests" /></UnitTest><UnitTest id="b"><TestMethod className="N.SkippedTests" /></UnitTest>' +
        '</TestDefinitions></TestRun>')
    $idle = Get-MotifIdleGuardClasses -ResultFile $trx -Class 'N.RanTests', 'N.SkippedTests', 'Wrong.RanTests'
    Assert-Equal 'N.SkippedTests,Wrong.RanTests' ($idle -join ',') 'A class that ran no test is named.'
    Assert-Equal $true (Test-MotifGuardsNeeded -ChangedPaths @('CONTEXT.md')) 'A glossary change runs the guards.'
    Assert-Equal $true (Test-MotifGuardsNeeded -ChangedPaths @('src/Alpha/Sub/One.cs')) 'A source change runs the guards.'
    Assert-Equal $false (Test-MotifGuardsNeeded -ChangedPaths @('docs/readme.md', 'tools/x.ps1')) 'A docs or tool change skips the guards.'

    # Hooks: set for this worktree only, and only when nobody chose a value.
    New-Item -ItemType Directory -Force -Path (Join-Path $root 'tools/hooks') | Out-Null
    $sibling = Join-Path $root 'sibling-worktree'
    & git -C $root worktree add -q --detach $sibling 2>$null
    $nested = Join-Path $root 'nested'
    New-Item -ItemType Directory -Force -Path (Join-Path $nested 'tools/hooks') | Out-Null
    Set-MotifHooksPath -RepoRoot $nested
    Assert-Equal '' "$(& git -C $root config --get core.hooksPath)" 'A nested folder leaves the parent repository alone.'
    Set-MotifHooksPath -RepoRoot $root
    Assert-Equal 'tools/hooks' "$(& git -C $root config --get core.hooksPath)" 'An unset hooks path is set.'
    Assert-Equal '' "$(& git -C $sibling config --get core.hooksPath)" 'A sibling worktree is left alone.'
    & git -C $root config --worktree core.hooksPath chosen
    Set-MotifHooksPath -RepoRoot $root
    Assert-Equal 'chosen' "$(& git -C $root config --get core.hooksPath)" 'A chosen hooks path is never overridden.'

    # Real project files: a NuGet cache include must not make a project read everything.
    $real = Split-Path -Parent $PSScriptRoot
    Assert-Equal 0 @((Get-MotifCompilePlan -RepoRoot $real -ChangedPaths @('docs/build-and-test.md')).Targets).Count 'Docs compile nothing here.'
    $plan = Get-MotifCompilePlan -RepoRoot $real -ChangedPaths @('tools/CommentHygiene/comment-hygiene.cs')
    Assert-Equal '' ($plan.Targets -join ',') 'No project compiles the comment hygiene script.'
    Assert-Equal 'tools/CommentHygiene/comment-hygiene.cs' ($plan.Unchecked -join ',') 'It is reported as unchecked.'
    $compile = @((Get-MotifCompilePlan -RepoRoot $real -ChangedPaths @('tools/TestHygiene/test-hygiene.cs')).Targets)
    Assert-Equal 'tests/SIL.Motif.Tests.Contract/SIL.Motif.Tests.Contract.csproj' ($compile -join ',') 'A linked hygiene source selects its consumer.'
    foreach ($path in '.editorconfig', 'Directory.Build.rsp') {
        Assert-Equal 'Motif.sln' (Get-MotifCompilePlan -RepoRoot $real -ChangedPaths @($path)).Targets[0] "$path is build configuration."
    }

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
    Set-Content -LiteralPath (Join-Path $rootCfgRepo '.editorconfig') -Value 'root = true'
    & git -C $rootCfgRepo init -q
    & git -C $rootCfgRepo add -A
    & git -C $rootCfgRepo -c user.name=t -c user.email=t@t commit -q -m init
    Set-Content -LiteralPath (Join-Path $rootCfgRepo '.editorconfig') -Value 'root = false'
    try {
        $exitCode = Invoke-MotifPrePush -RepoRoot $rootCfgRepo
        Assert-Equal 0 $exitCode 'Invoke-MotifPrePush should succeed with exit 0 when only root build config changed.'
        Assert-Equal 'caller-value' $env:MOTIF_ANALYZERS 'Invoke-MotifPrePush must preserve caller MOTIF_ANALYZERS.'
    }
    finally {
        $env:MOTIF_ANALYZERS = $origAnalyzers
        $env:NUGET_PACKAGES = $origNuget
    }

    # A stopped PowerShell exits 0, so the hygiene child must show that it reached its end.
    if ($IsLinux) {
        Set-Content -LiteralPath (Join-Path $rootCfgRepo 'build.ps1') -Value 'param([switch]$HygieneOnly) & /bin/kill -INT $PID; Start-Sleep -Seconds 5'
        if ((Invoke-MotifPrePush -RepoRoot $rootCfgRepo) -eq 0) { throw 'An interrupted hygiene run must fail the check.' }
    }

    # A package bump that came from main is in no change of the branch, so only a restore sees that obj is stale.
    if ($IsLinux) {
        $staleRepo = Join-Path $root 'stale-assets'
        $fake = Join-Path $root 'fake'
        New-Item -ItemType Directory -Force -Path "$staleRepo/tools/App/obj", "$fake/icu" | Out-Null
        Copy-Item -Path (Join-Path $PSScriptRoot '*.psm1'), (Join-Path $PSScriptRoot 'icu-payload.json') -Destination "$staleRepo/tools"
        Set-Content -LiteralPath "$staleRepo/build.ps1" -Value 'exit 0'
        Set-Content -LiteralPath "$staleRepo/.gitignore" -Value "bin/`nobj/"
        Set-Content -LiteralPath "$staleRepo/tools/App/App.csproj" -Value '<Project />'
        Set-Content -LiteralPath "$staleRepo/tools/App/One.cs" -Value 'class One {}'
        & git -C $staleRepo init -q -b main
        & git -C $staleRepo add -A
        & git -C $staleRepo -c user.name=t -c user.email=t@t commit -q -m init
        Set-Content -LiteralPath "$staleRepo/tools/App/One.cs" -Value 'class One { }'
        Set-Content -LiteralPath "$staleRepo/tools/App/obj/project.assets.json" -Value '{}'
        foreach ($library in (Get-Content -Raw "$staleRepo/tools/icu-payload.json" | ConvertFrom-Json).rids.'linux-x64'.libraries) {
            Set-Content -LiteralPath "$fake/icu/$library" -Value ''
        }
        Set-Content -LiteralPath "$fake/dotnet" -Value "#!/bin/sh`necho `"`$@`" >> `"$fake/dotnet.log`""
        & chmod +x "$fake/dotnet"
        $saved = @{ PATH = $env:PATH; MOTIF_SIL_ICU_STAGE = $env:MOTIF_SIL_ICU_STAGE; SharedCompilationId = $env:SharedCompilationId; NUGET_PACKAGES = $env:NUGET_PACKAGES }
        try {
            $env:PATH = "${fake}:$env:PATH"
            $env:MOTIF_SIL_ICU_STAGE = "$fake/icu"
            $env:SharedCompilationId = 'none'
            $env:NUGET_PACKAGES = Join-Path $root '.nuget-packages'
            Import-Module (Join-Path $PSScriptRoot 'MotifToolEnvironment.psm1') -Global
            Import-Module (Join-Path $PSScriptRoot 'MotifProcessHygiene.psm1') -Global
            Import-Module (Join-Path $PSScriptRoot 'MotifRestore.psm1') -Global
            Assert-Equal 0 (Invoke-MotifPrePush -RepoRoot $staleRepo) 'The stand-in build must pass.'
        }
        finally { foreach ($entry in $saved.GetEnumerator()) { [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value) } }
        $calls = @(Get-Content -LiteralPath "$fake/dotnet.log" | ForEach-Object { ($_ -split ' ')[0] })
        Assert-Equal 'restore build' ($calls -join ' ') 'The pre-push build must restore even when the branch changed no restore input.'
    }
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
$global:LASTEXITCODE = 0
Write-Host 'MotifPrePush tests passed.'
