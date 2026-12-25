# Tests Invoke-MotifStampedCompile with a stand-in dotnet; throws on failure.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'MotifGateStamp.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'MotifProcessHygiene.psm1') -Force

function Assert-Equal {
    param($Expected, $Actual, [string] $Message)
    if ($Expected -cne $Actual) { throw "$Message Expected '$Expected', got '$Actual'." }
}

$saved = @{}
foreach ($name in 'MOTIF_GATE_STAMPS', 'CI', 'DOTNET_TieredPGO') { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }
$root = Join-Path ([IO.Path]::GetTempPath()) ('motif-filtered-build-test-' + [guid]::NewGuid().ToString('N'))
$builds = [Collections.Generic.List[object]]::new()
$dotnetState = @{ ExitCode = 0; Builds = $builds; Root = $root }

# Stands in for the SDK: records each build and leaves an assembly for every project it was asked for.
function global:dotnet {
    if ($args[0] -eq '--version') { return '10.0.100' }
    $state = $global:MotifFilteredBuildDotnet
    $target = [string] $args[1]
    $projects = if ($target.EndsWith('.slnf')) { @((Get-Content -Raw -LiteralPath $target | ConvertFrom-Json).solution.projects) }
        else { @([IO.Path]::GetRelativePath($state.Root, $target)) }
    $state.Builds.Add([pscustomobject]@{ Verb = $args[0]; Target = $target; Projects = $projects; Arguments = @($args) })
    if ($state.ExitCode -eq 0) {
        foreach ($project in $projects) {
            $relative = $project.Replace('\', '/')
            $folder = Join-Path $state.Root $(if ($relative -like 'tests/*') { 'bin/Debug/tests' } else { 'bin/Debug' })
            New-Item -ItemType Directory -Force -Path $folder | Out-Null
            [IO.File]::WriteAllText((Join-Path $folder "$([IO.Path]::GetFileNameWithoutExtension($relative)).dll"), "build $($state.Builds.Count)")
        }
    }
    $global:LASTEXITCODE = $state.ExitCode
}

$targets = 'tests/A/A.csproj', 'tests/B/B.csproj', 'tools/SampleProjects/S.csproj'
function Get-Stamps {
    $directory = Join-Path $root 'bin/.cache/gate-stamps'
    if (Test-Path -LiteralPath $directory) { @(Get-ChildItem -LiteralPath $directory -Filter 'compile-*' | ForEach-Object Name | Sort-Object) -join ',' } else { '' }
}
function Invoke-Compile {
    param([string[]] $Target, [switch] $Force)
    $builds.Clear()
    $script:skipped = [Collections.Generic.List[string]]::new()
    $script:started = @()
    Invoke-MotifStampedCompile -RepoRoot $root -Configuration Debug -Target @($Target | ForEach-Object { Join-Path $root $_ }) `
        -Snapshot (Get-MotifTreeSnapshot -RepoRoot $root) -Force:$Force -BuildArgument '-m:2' `
        -OnSkip { param($name) $script:skipped.Add($name) } -OnStart { param($names) $script:started += $names } 6>&1
}

try {
    $global:MotifFilteredBuildDotnet = $dotnetState
    $env:MOTIF_GATE_STAMPS = '1'
    $env:CI = $null
    New-Item -ItemType Directory -Path $root | Out-Null
    & git -C $root init -q
    foreach ($target in $targets) {
        New-Item -ItemType Directory -Force -Path (Split-Path (Join-Path $root $target)) | Out-Null
        Set-Content -LiteralPath (Join-Path $root $target) -Value '<Project />'
    }
    function Set-Solution {
        param([string[]] $Project, [string[]] $NotBuilt = @())
        $lines = foreach ($target in $Project) {
            $id = "{$([Array]::IndexOf($targets, $target))}"
            "Project(`"{C}`") = `"p`", `"$($target.Replace('/', '\'))`", `"$id`""
            "$id.Debug|Any CPU.ActiveCfg = Debug|Any CPU"
            if ($NotBuilt -notcontains $target) { "$id.Debug|Any CPU.Build.0 = Debug|Any CPU" }
        }
        Set-Content -LiteralPath (Join-Path $root 'Motif.sln') -Value $lines
    }
    Set-Solution $targets
    Set-Content -LiteralPath (Join-Path $root '.gitignore') -Value 'bin/'
    $allStamps = 'compile-tests_A_A.csproj-Debug,compile-tests_B_B.csproj-Debug,compile-tools_SampleProjects_S.csproj-Debug'

    $null = Invoke-Compile $targets
    Assert-Equal 0 $LASTEXITCODE 'A passing build leaves exit code 0.'
    Assert-Equal 1 $builds.Count 'Several projects build with exactly one dotnet build.'
    Assert-Equal 'build' $builds[0].Verb 'The run is a build.'
    Assert-Equal (Join-Path $root 'bin/.cache/build-targets.slnf') $builds[0].Target 'Several projects build through the filter.'
    Assert-Equal ($targets.Replace('/', '\') -join ',') ($builds[0].Projects -join ',') 'The filter spells projects as Motif.sln does.'
    Assert-Equal '../../Motif.sln' (Get-Content -Raw -LiteralPath $builds[0].Target | ConvertFrom-Json).solution.path 'The filter names the solution from its own folder.'
    if ($builds[0].Arguments -cnotcontains '-m:2') { throw 'The node argument must reach the build.' }
    $keepConfiguration = '-p:ShouldUnsetParentConfigurationAndPlatform=false'
    if ($builds[0].Arguments -cnotcontains $keepConfiguration) { throw 'A filter build must pass its configuration to references outside the solution.' }
    Assert-Equal 'A, B, S' ($script:started -join '|') 'The start callback names the targets once.'
    Assert-Equal $allStamps (Get-Stamps) 'Each target has its own stamp.'
    $stamp = Get-Content -Raw -LiteralPath (Join-Path $root 'bin/.cache/gate-stamps/compile-tests_A_A.csproj-Debug') | ConvertFrom-Json
    Assert-Equal 3 @($stamp.state).Count 'A stamp records every output assembly, those of the other targets too.'

    $null = Invoke-Compile $targets
    Assert-Equal 0 $builds.Count 'Stamped targets build nothing.'
    Assert-Equal 'A,B,S' ($script:skipped -join ',') 'Each stamped target is reported as skipped.'

    Remove-Item -LiteralPath (Join-Path $root 'bin/.cache/gate-stamps/compile-tests_B_B.csproj-Debug'), (Join-Path $root 'bin/.cache/gate-stamps/compile-tools_SampleProjects_S.csproj-Debug')
    $null = Invoke-Compile $targets
    Assert-Equal 'tests\B\B.csproj,tools\SampleProjects\S.csproj' ($builds[0].Projects -join ',') 'A stamped target is left out of the filter.'
    Assert-Equal 'A' ($script:skipped -join ',') 'The stamped target is reported as skipped.'

    $null = Invoke-Compile $targets[1] -Force
    Assert-Equal (Join-Path $root $targets[1]) $builds[0].Target 'One project builds from its own project file.'
    if ($builds[0].Arguments -ccontains $keepConfiguration) { throw 'A project build needs no configuration override.' }

    Set-Solution $targets -NotBuilt $targets[1]
    $output = Invoke-Compile $targets -Force
    Assert-Equal 1 $LASTEXITCODE 'A target the solution does not build fails.'
    Assert-Equal 0 $builds.Count 'Nothing builds when a target would be skipped.'
    Assert-Equal '' (Get-Stamps) 'A skipped target is never stamped, nor are the others.'
    if (($output | Out-String) -notmatch 'does not build tests/B/B\.csproj in Debug') { throw "The failure must name the target: $output" }

    Set-Solution $targets[0, 2]
    $output = Invoke-Compile $targets -Force
    Assert-Equal 1 $LASTEXITCODE 'A target outside the solution fails.'
    if (($output | Out-String) -notmatch 'add it to Motif\.sln') { throw "The failure must say what to do: $output" }
    Set-Solution $targets

    $dotnetState.ExitCode = 1
    $output = Invoke-Compile $targets -Force
    Assert-Equal 1 $LASTEXITCODE 'A failed build leaves its exit code.'
    Assert-Equal '' (Get-Stamps) 'A failed build stamps none of its targets.'
    if (($output | Out-String) -notmatch 'Build failed: dotnet build of A, B, S\.') { throw "The failure must name the targets: $output" }
    $dotnetState.ExitCode = 0

    $env:DOTNET_TieredPGO = $null
    Set-MotifBuildProcessPolicy
    Assert-Equal '0' $env:DOTNET_TieredPGO 'Build processes run with tiered PGO off.'
    $env:DOTNET_TieredPGO = '1'
    Set-MotifBuildProcessPolicy
    Assert-Equal '1' $env:DOTNET_TieredPGO 'A caller-set DOTNET_TieredPGO wins.'

    $buildText = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '../build.ps1')
    if ($buildText -notmatch 'Invoke-MotifStampedCompile[\s\S]*?if \(\$LASTEXITCODE -ne 0\) \{ Exit-Run 1 \}') { throw 'build.ps1 must compile with Invoke-MotifStampedCompile and exit non-zero when it fails.' }

    $null = Invoke-Compile 'Motif.sln' -Force
    Assert-Equal (Join-Path $root 'Motif.sln') $builds[0].Target 'The full solution builds directly.'
    if ($builds[0].Arguments -cnotcontains $keepConfiguration) { throw 'A full solution build must pass its configuration to references outside the solution.' }

    $realDebugDll = Join-Path (Split-Path -Parent $PSScriptRoot) 'bin/Debug/SIL.TextEditing.dll'
    if (Test-Path -LiteralPath $realDebugDll -PathType Leaf) {
        Assert-Equal $false (Test-MotifAssemblyJitOptimized -Path $realDebugDll) 'A Debug-compiled textediting DLL must be detected as unoptimized.'
        $fakeReleaseRoot = Join-Path $root 'fake-release'
        $fakeReleaseDir = Join-Path $fakeReleaseRoot 'bin/Release'
        New-Item -ItemType Directory -Force -Path $fakeReleaseDir | Out-Null
        Copy-Item -LiteralPath $realDebugDll -Destination (Join-Path $fakeReleaseDir 'SIL.TextEditing.dll')
        $found = @(Get-MotifUnoptimizedReleaseAssemblies -RepoRoot $fakeReleaseRoot -Configuration 'Release')
        Assert-Equal 'SIL.TextEditing.dll' ($found -join ',') 'Release assembly check must flag a Debug-compiled textediting DLL.'
    }
}
finally {
    Remove-Item -LiteralPath Function:\dotnet -ErrorAction SilentlyContinue
    Remove-Variable -Name MotifFilteredBuildDotnet -Scope Global -ErrorAction SilentlyContinue
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
$global:LASTEXITCODE = 0
Write-Host 'Filtered build tests passed.'
