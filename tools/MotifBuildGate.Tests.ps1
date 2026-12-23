# Tests that build.ps1 skips a whole run only when nothing it reads or left has changed.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-Skip {
    param([bool] $Expected, [string] $Message, [hashtable] $With = @{})
    $gate = Get-Gate @With
    if ($gate.Skip -ne $Expected) { throw "$Message Skip was $($gate.Skip)." }
}

$names = 'CI', 'MOTIF_GATE_STAMPS', 'MOTIF_ANALYZERS', 'MOTIF_TEST_SLOTS', 'RuntimeIdentifier', 'FIXTURE_SWITCH',
    'EnforceCodeStyleInBuild', 'RestoreSources', 'MSBuildSDKsPath', 'MOTIF_DEBUG_SOURCE_SHA', 'MOTIF_PANGLOSS_EXE', 'MOTIF_SIL_ICU_STAGE', 'LOCAL_NUGET_REPO'
$saved = @{}
foreach ($name in $names) { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }
$root = Join-Path ([IO.Path]::GetTempPath()) ("motif-build-gate-test-" + [guid]::NewGuid().ToString('N'))
try {
    foreach ($name in $names) { Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue }
    # The SDK version is the module's only call to dotnet; a new import forgets the version it read.
    $global:MotifBuildGateSdk = '1.0.100'
    function global:dotnet { $global:MotifBuildGateSdk }
    Import-Module (Join-Path $PSScriptRoot 'MotifGateStamp.psm1') -Force
    New-Item -ItemType Directory -Path (Join-Path $root 'src') | Out-Null
    & git -C $root init -q
    Set-Content -LiteralPath (Join-Path $root '.gitignore') -Value "bin/`nobj/"
    Set-Content -LiteralPath (Join-Path $root 'Motif.sln') -Value 'sln'
    Set-Content -LiteralPath (Join-Path $root 'src/a.cs') -Value 'class A {}'
    Set-Content -LiteralPath (Join-Path $root 'src/b.cs') -Value 'class B {}'
    Set-Content -LiteralPath (Join-Path $root 'src/s.csproj') -Value '<Project><P Condition="''$(FIXTURE_SWITCH)'' == ''1''"/></Project>'
    & git -C $root add -A
    & git -C $root -c user.name=t -c user.email=t@t commit -q -m init
    $outputs = 'bin/Debug/s.dll', 'bin/Debug/apphost', 'bin/Debug/runtimes/x/native.so', 'src/obj/project.assets.json', 'src/obj/s.csproj.nuget.g.props'
    function Set-Outputs {
        foreach ($output in $outputs) {
            New-Item -ItemType Directory -Force -Path (Split-Path (Join-Path $root $output)) | Out-Null
            Set-Content -LiteralPath (Join-Path $root $output) -Value 'built'
        }
    }
    function Get-Gate {
        param([string] $Configuration = 'Debug', [string] $Target = 'Motif.sln', [string] $Switch = 'False', [switch] $Force)
        Get-MotifBuildGate -RepoRoot $root -Configuration $Configuration -Target (Join-Path $root $Target) `
            -Parameter "SkipHygiene=$Switch" -Snapshot (Get-MotifTreeSnapshot -RepoRoot $root) -Force:$Force
    }
    function Complete-Build {
        Set-Outputs
        $gate = Get-Gate -Force
        Complete-MotifGate $gate -State @(Get-MotifBuildState -RepoRoot $root -Configuration Debug -Snapshot $gate.Snapshot)
    }

    Assert-Skip $false 'A checkout that never built was skipped.'
    Complete-Build
    Assert-Skip $true 'An unchanged checkout was built again.'
    Assert-Skip $true 'Asking used the stamp up.'
    New-Item -ItemType Directory -Force -Path (Join-Path $root 'bin/Debug/test-results') | Out-Null
    Set-Content -LiteralPath (Join-Path $root 'bin/Debug/test-results/run.trx') -Value 'x'
    $env:MOTIF_TEST_SLOTS = '3'
    Assert-Skip $true 'Test results or a test setting caused a build.'

    $source = Join-Path $root 'src/a.cs'
    Complete-Build; Set-Content -LiteralPath $source -Value 'class A { int x; }'
    Assert-Skip $false 'An edited source was skipped.'
    Set-Content -LiteralPath $source -Value 'class A {}'
    Complete-Build; (Get-Item -LiteralPath $source).LastWriteTimeUtc = [DateTime]::UtcNow.AddMinutes(1)
    Assert-Skip $false 'A touched source with the same content was skipped.'
    Complete-Build; Set-Content -LiteralPath (Join-Path $root 'src/new.cs') -Value 'class N {}'
    Assert-Skip $false 'A new file was skipped.'
    Remove-Item -LiteralPath (Join-Path $root 'src/new.cs')
    Complete-Build; Remove-Item -LiteralPath (Join-Path $root 'src/b.cs')
    Assert-Skip $false 'A deleted file was skipped.'
    Set-Content -LiteralPath (Join-Path $root 'src/b.cs') -Value 'class B {}'

    foreach ($output in $outputs) {
        Complete-Build; Remove-Item -LiteralPath (Join-Path $root $output)
        Assert-Skip $false "A deleted $output was skipped."
        Complete-Build; Set-Content -LiteralPath (Join-Path $root $output) -Value 'altered by hand'
        Assert-Skip $false "An altered $output was skipped."
    }

    Complete-Build
    Assert-Skip $false 'Another configuration was skipped.' @{ Configuration = 'Release' }
    Complete-Build
    Assert-Skip $false 'A changed switch was skipped.' @{ Switch = 'True' }
    Assert-Skip $false 'Another target was skipped.' @{ Target = 'src/s.csproj' }
    Assert-Skip $false '-Force was skipped.' @{ Force = $true }
    foreach ($name in 'MOTIF_ANALYZERS', 'RuntimeIdentifier', 'FIXTURE_SWITCH') {
        Complete-Build; [Environment]::SetEnvironmentVariable($name, '1')
        Assert-Skip $false "Setting $name was skipped."
        Remove-Item -LiteralPath "Env:$name"
    }
    foreach ($name in 'EnforceCodeStyleInBuild', 'RestoreSources', 'MSBuildSDKsPath') {
        Complete-Build; [Environment]::SetEnvironmentVariable($name, '1')
        Assert-Skip $false "Setting $name was skipped."
        Remove-Item -LiteralPath "Env:$name"
    }

    # Ignored by .gitignore or .git/info/exclude, and still read by a project's globs.
    Add-Content -LiteralPath (Join-Path $root '.gitignore') -Value "*.ldml`n*.user"
    Add-Content -LiteralPath (Join-Path $root '.git/info/exclude') -Value "Hidden.cs`nsrc/private/`n.tmp/"
    New-Item -ItemType Directory -Force -Path (Join-Path $root 'src/private/deep') | Out-Null
    foreach ($name in 'src/Hidden.cs', 'src/words.ldml', 'src/private/deep/content.txt') {
        $ignored = Join-Path $root $name
        Complete-Build; Set-Content -LiteralPath $ignored -Value 'one'
        Assert-Skip $false "A new ignored $name was skipped."
        Complete-Build; Set-Content -LiteralPath $ignored -Value 'two'
        Assert-Skip $false "An edited ignored $name was skipped."
        Complete-Build; Remove-Item -LiteralPath $ignored
        Assert-Skip $false "A deleted ignored $name was skipped."
    }
    Complete-Build
    New-Item -ItemType Directory -Force -Path (Join-Path $root '.tmp'), (Join-Path $root 'src/private/obj') | Out-Null
    Set-Content -LiteralPath (Join-Path $root '.tmp/scratch.cs') -Value 'x'
    Set-Content -LiteralPath (Join-Path $root 'src/private/obj/x.cs') -Value 'x'
    Assert-Skip $true 'Scratch or intermediate output caused a build.'

    # The grammar-data guard compares against the merge-base with origin/main.
    $first = "$(& git -C $root rev-parse HEAD)"
    & git -C $root update-ref refs/remotes/origin/main $first
    & git -C $root -c user.name=t -c user.email=t@t commit -q --allow-empty -m second
    Complete-Build
    & git -C $root update-ref refs/remotes/origin/main (& git -C $root rev-parse HEAD)
    Assert-Skip $false 'A moved merge-base was skipped.'

    # Builds that write the commit into their version rebuild for a new commit with the same tree.
    foreach ($case in @(@{ Configuration = 'Release' }, @{ Sha = '1' })) {
        $with = if ($case.ContainsKey('Configuration')) { @{ Configuration = $case.Configuration } } else { $env:MOTIF_DEBUG_SOURCE_SHA = $case.Sha; @{} }
        $gate = Get-Gate @with -Force
        Complete-MotifGate $gate -State @()
        Assert-Skip $true 'An unchanged build with a commit version was built again.' $with
        & git -C $root -c user.name=t -c user.email=t@t commit -q --allow-empty -m again
        Assert-Skip $false 'A new commit was skipped by a build that writes it into the version.' $with
        Remove-Item -LiteralPath Env:MOTIF_DEBUG_SOURCE_SHA -ErrorAction SilentlyContinue
    }

    # A file three variables name, outside the tree: its size and time count.
    $outside = "$root-named"
    New-Item -ItemType Directory -Path $outside | Out-Null
    $namedFile = Join-Path $outside 'tool'
    foreach ($name in 'MOTIF_PANGLOSS_EXE', 'MOTIF_SIL_ICU_STAGE', 'LOCAL_NUGET_REPO') {
        Set-Content -LiteralPath $namedFile -Value 'v1'
        [Environment]::SetEnvironmentVariable($name, $(if ($name -eq 'MOTIF_PANGLOSS_EXE') { $namedFile } else { $outside }))
        Complete-Build
        Assert-Skip $true "An unchanged $name was built again."
        $time = (Get-Item -LiteralPath $namedFile).LastWriteTimeUtc
        Set-Content -LiteralPath $namedFile -Value 'version 2'
        (Get-Item -LiteralPath $namedFile).LastWriteTimeUtc = $time
        Assert-Skip $false "A file of another size at $name was skipped."
        Complete-Build; (Get-Item -LiteralPath $namedFile).LastWriteTimeUtc = [DateTime]::UtcNow.AddMinutes(2)
        Assert-Skip $false "A rewritten file at $name was skipped."
        Remove-Item -LiteralPath "Env:$name"
    }

    Complete-Build
    $global:MotifBuildGateSdk = '1.0.200'
    Import-Module (Join-Path $PSScriptRoot 'MotifGateStamp.psm1') -Force
    Assert-Skip $false 'A changed SDK was skipped.'

    # A build that fails never completes its gate: going back to the last good inputs still builds.
    Complete-Build; $null = Get-Gate -Force
    Assert-Skip $false 'A build after a failed one, with nothing edited since, was skipped.'

    $buildText = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '../build.ps1')
    if ($buildText -notmatch 'if \(\$buildGate\.Skip\) \{[^}]*Exit-Run 0') { throw 'build.ps1 must end at once when the build gate says so.' }
    if ($buildText -notmatch '-not \$stagingFailed\) \{\s*Complete-MotifGate \$buildGate -State @\(Get-MotifBuildState ') {
        throw 'build.ps1 must not stamp a build that could not stage the parser, and must record what the build left.'
    }
    $stops = @([regex]::Matches($buildText, '(?m)^.*Stop-MotifCompilerServer -PipeName \$(script:)?compilerPipe.*$'))
    if ($stops.Count -ne 1 -or $stops[0].Value -notmatch '-not \(Test-MotifWarmCompilerPipe \$compilerPipe\)') {
        throw 'build.ps1 must leave the warm compiler server running.'
    }
    $starts = @([regex]::Matches($buildText, 'Start-MotifCompilerServer '))
    if ($starts.Count -ne 1 -or $buildText -notmatch '-OnStart \{[^}]*\. \$startCompilerServer') {
        throw 'build.ps1 must start a compiler server only when it compiles.'
    }
    if ((Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'package-release.ps1')) -notmatch "'build\.ps1'\) -Configuration Release -Force") {
        throw 'package-release.ps1 must run every gate.'
    }
}
finally {
    Remove-Item -LiteralPath Function:\dotnet -ErrorAction SilentlyContinue
    Remove-Variable -Name MotifBuildGateSdk -Scope Global -ErrorAction SilentlyContinue
    foreach ($name in $saved.Keys) {
        if ($null -eq $saved[$name]) { Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue }
        else { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    }
    Remove-Item -LiteralPath $root, "$root-named" -Recurse -Force -ErrorAction SilentlyContinue
}
$global:LASTEXITCODE = 0
Write-Host 'MotifBuildGate tests passed.'
