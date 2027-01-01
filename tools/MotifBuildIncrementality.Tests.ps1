# Builds stub projects with the repository's analyzer rule and field-doc staging; throws on failure.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$saved = @{}
foreach ($name in 'CI', 'MOTIF_ANALYZERS', 'RunAnalyzersDuringBuild', 'UseSharedCompilation', 'MSBUILDDISABLENODEREUSE', 'MOTIF_GATE_COMPILED_DIR',
        'MSBUILDENABLEALLPROPERTYFUNCTIONS', 'STUB_KILL', 'MOTIF_DEBUG_SOURCE_SHA') {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name)
}
$root = Join-Path ([IO.Path]::GetTempPath()) ('motif-incrementality-test-' + [guid]::NewGuid().ToString('N'))

function Set-StubFile {
    param([string] $Relative, [string] $Text)
    $path = Join-Path $root $Relative
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $path) | Out-Null
    [IO.File]::WriteAllText($path, $Text)
}

function Invoke-StubBuild {
    param([string] $Project, [string] $FailsWith)
    $output = (& dotnet build (Join-Path $root $Project) --nologo -v q 2>&1) -join "`n"
    if ($FailsWith) {
        if ($LASTEXITCODE -eq 0 -or $output -notmatch $FailsWith) { throw "Expected $Project to fail with ${FailsWith}:`n$output" }
    }
    elseif ($LASTEXITCODE -ne 0) { throw "Build of $Project failed:`n$output" }
    $global:LASTEXITCODE = 0
}

try {
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $null) }
    $env:UseSharedCompilation = 'false'
    $env:MSBUILDDISABLENODEREUSE = '1'
    $library = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework>' +
        '<TreatWarningsAsErrors>true</TreatWarningsAsErrors><GenerateDocumentationFile>true</GenerateDocumentationFile>' +
        '<NoWarn>CS1591</NoWarn></PropertyGroup></Project>'

    # The temp folder may lie inside this repository, whose own build files must not reach the stubs.
    foreach ($name in 'Directory.Build.props', 'Directory.Build.targets') { Set-StubFile $name '<Project />' }

    # A generated regex puts its source path in a type name, so the path must be mapped away.
    $compiled = foreach ($name in 'first-linked', 'second-linked', 'first-clone', 'second-clone', 'odd,a=b-linked') {
        New-Item -ItemType Directory -Force -Path (Join-Path $root $name) | Out-Null
        Copy-Item -LiteralPath (Join-Path $repoRoot 'Directory.Build.Common.props') -Destination (Join-Path $root $name)
        if ($name -like '*-linked') { Set-StubFile "$name/.git" 'gitdir: elsewhere' }
        else { New-Item -ItemType Directory -Force -Path (Join-Path $root "$name/.git") | Out-Null }
        Set-StubFile "$name/Directory.Build.props" '<Project><Import Project="Directory.Build.Common.props" /></Project>'
        Set-StubFile "$name/Stub.csproj" '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>'
        Set-StubFile "$name/Stub.cs" 'using System.Text.RegularExpressions;
public static partial class Stub { [GeneratedRegex("a+")] public static partial Regex A(); }'
        Invoke-StubBuild "$name/Stub.csproj"
        (Get-FileHash -LiteralPath (Join-Path $root "$name/obj/Debug/net10.0/Stub.dll")).Hash
    }
    if ($compiled[0] -ne $compiled[1]) { throw 'Two linked worktrees must compile the same source to the same bytes.' }
    if ($compiled[0] -ne $compiled[4]) { throw 'A linked worktree whose path holds a comma or an equals sign must be mapped too.' }
    if ($compiled[2] -eq $compiled[3]) { throw 'A main clone keeps real paths, for its debugger.' }

    # CA2200 is an analyzer warning the SDK has on by default.
    Set-StubFile 'analyzers/Directory.Build.props' ('<Project><Import Project="' + (Join-Path $repoRoot 'Directory.Build.Analyzers.props') + '" /></Project>')
    Set-StubFile 'analyzers/Stub.csproj' $library
    Set-StubFile 'analyzers/Stub.cs' 'public static class Stub { public static void Run() { try { } catch (System.Exception e) { throw e; } } }'
    Invoke-StubBuild 'analyzers/Stub.csproj'
    # Nothing was edited: the switch alone must compile again, or unanalyzed output passes.
    $env:MOTIF_ANALYZERS = '1'
    Invoke-StubBuild 'analyzers/Stub.csproj' -FailsWith 'CA2200'
    $env:MOTIF_ANALYZERS = $null
    Invoke-StubBuild 'analyzers/Stub.csproj'
    $env:CI = 'true'
    Invoke-StubBuild 'analyzers/Stub.csproj' -FailsWith 'CA2200'
    $env:CI = $null

    # Only a compile without analyzers may send the next build with them back to the compiler.
    Set-StubFile 'marker/Directory.Build.props' ('<Project><Import Project="' + (Join-Path $repoRoot 'Directory.Build.Analyzers.props') + '" /></Project>')
    Set-StubFile 'marker/Directory.Build.targets' ('<Project><Import Project="' + (Join-Path $repoRoot 'Directory.Build.targets') + '" /></Project>')
    # STUB_KILL kills the build's own process after the compiler, before any target notes the compile.
    $env:MSBUILDENABLEALLPROPERTYFUNCTIONS = '1'
    Set-StubFile 'marker/Stub.csproj' ($library.Replace('</Project>', '<Target Name="StubKill" AfterTargets="CoreCompile" ' +
        'Condition="''$(STUB_KILL)'' == ''1''"><PropertyGroup><_Killed>$([System.Diagnostics.Process]::GetCurrentProcess().Kill())' +
        '</_Killed></PropertyGroup></Target></Project>'))
    $clean = 'public static class Stub { public static int Run() => 1; }'
    $rejected = 'public static class Stub { public static void Run() { try { } catch (System.Exception e) { throw e; } } }'
    $assembly = Join-Path $root 'marker/obj/Debug/net10.0/Stub.dll'
    $marker = Join-Path $root 'marker/obj/Debug/net10.0/Stub.csproj.BuildWithSkipAnalyzers'
    function Test-Compiled([switch] $Analyzers) {
        $before = if ([IO.File]::Exists($assembly)) { [IO.File]::GetLastWriteTimeUtc($assembly).Ticks } else { 0 }
        $env:MOTIF_ANALYZERS = if ($Analyzers) { '1' } else { $null }
        Invoke-StubBuild 'marker/Stub.csproj'
        $env:MOTIF_ANALYZERS = $null
        return [IO.File]::GetLastWriteTimeUtc($assembly).Ticks -ne $before
    }
    function Assert-Compiled([bool] $Expected, [bool] $Actual, [string] $Message) { if ($Expected -ne $Actual) { throw $Message } }
    function Assert-Rejected {
        $env:MOTIF_ANALYZERS = '1'
        Invoke-StubBuild 'marker/Stub.csproj' -FailsWith 'CA2200'
        $env:MOTIF_ANALYZERS = $null
    }

    $preprocessed = Join-Path $root 'preprocessed.xml'
    Set-StubFile 'marker/Stub.cs' $clean
    & dotnet msbuild (Join-Path $root 'marker/Stub.csproj') "-preprocess:$preprocessed" -nologo | Out-Null
    if (-not (Select-String -LiteralPath $preprocessed -SimpleMatch '<Target Name="_TouchLastBuildWithSkipAnalyzers"' -Quiet)) {
        throw 'The .NET SDK no longer has a target named _TouchLastBuildWithSkipAnalyzers, so Directory.Build.targets cannot keep a skipped compile from marking a project as unanalyzed. Point MotifRestoreSkippedCompileMarker at its new name.'
    }

    Assert-Compiled $true (Test-Compiled -Analyzers) 'A new project must compile.'
    Assert-Compiled $false (Test-Compiled) 'Turning analyzers off must compile nothing.'
    Assert-Compiled $false (Test-Compiled -Analyzers) 'After a skipped build without analyzers, a build with them must compile nothing.'
    Set-StubFile 'marker/Stub.cs' ($clean + ' // edited')
    Assert-Compiled $true (Test-Compiled) 'An edit must compile without analyzers.'
    Assert-Compiled $false (Test-Compiled) 'A second build without analyzers must compile nothing.'
    Assert-Compiled $true (Test-Compiled -Analyzers) 'A compile without analyzers must be followed by one with them.'
    Assert-Compiled $false (Test-Compiled) 'Turning analyzers off again must compile nothing.'
    Assert-Compiled $false (Test-Compiled -Analyzers) 'On, off, on must compile nothing the third time.'
    # Without the marker nothing says whether the outputs were analyzed.
    Remove-Item -LiteralPath $marker
    Assert-Compiled $false (Test-Compiled) 'A missing marker alone compiles nothing without analyzers.'
    Assert-Compiled $true (Test-Compiled -Analyzers) 'With the marker missing, the next build with analyzers must compile.'
    Set-StubFile 'marker/Stub.cs' $rejected
    Assert-Compiled $true (Test-Compiled) 'An analyzer error must pass a build without analyzers.'
    Assert-Compiled $false (Test-Compiled) 'A second build without analyzers must compile nothing.'
    Assert-Rejected
    Assert-Rejected

    # A killed build leaves an assembly that no mark describes, so the next build must compile it again.
    function Stop-CompileOfRejected {
        $before = [IO.File]::GetLastWriteTimeUtc($assembly).Ticks
        Set-StubFile 'marker/Stub.cs' $rejected
        $env:STUB_KILL = '1'
        & dotnet build (Join-Path $root 'marker/Stub.csproj') --nologo -v q 2>&1 | Out-Null
        $exit = $LASTEXITCODE
        $env:STUB_KILL = $null
        $global:LASTEXITCODE = 0
        if ($exit -eq 0 -or [IO.File]::GetLastWriteTimeUtc($assembly).Ticks -eq $before) { throw 'The build was not killed after the compiler.' }
    }
    Set-StubFile 'marker/Stub.cs' $clean
    $null = Test-Compiled -Analyzers
    Assert-Compiled $false (Test-Compiled) 'A build without analyzers after one with them must compile nothing.'
    Stop-CompileOfRejected
    $null = Test-Compiled
    Assert-Rejected

    Set-StubFile 'marker/Stub.cs' $clean
    $null = Test-Compiled -Analyzers
    Stop-CompileOfRejected
    Assert-Rejected

    # An editor's design-time build compiles nothing, so it must leave the killed compile noted.
    Set-StubFile 'marker/Stub.cs' $clean
    $null = Test-Compiled -Analyzers
    Stop-CompileOfRejected
    & dotnet msbuild (Join-Path $root 'marker/Stub.csproj') -t:Compile -p:DesignTimeBuild=true -p:SkipCompilerExecution=true -nologo -v:q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'The design-time build failed.' }
    Assert-Rejected

    # The receipts' count: nothing edited means nothing compiled, for a second build and a second pre-push alike.
    Import-Module (Join-Path $repoRoot 'tools/MotifCompileCount.psm1') -Force
    function Get-CompiledEntry([switch] $Analyzers, [bool] $Known = $true) {
        $count = Start-MotifCompileCount
        $null = Test-Compiled -Analyzers:$Analyzers
        return Stop-MotifCompileCount $count -Known $Known
    }
    function Assert-Count([int] $Expected, $Entry, [string] $Message) {
        if (-not $Entry.Contains('compiled') -or $Entry['compiled'] -ne $Expected) { throw "$Message Got '$($Entry['compiled'])'." }
    }
    Set-StubFile 'marker/Stub.cs' ($clean + ' // counted')
    Assert-Count 1 (Get-CompiledEntry) 'The build after a failed compile must count its project once.'
    Set-StubFile 'marker/Stub.cs' ($clean + ' // counted again')
    Assert-Count 1 (Get-CompiledEntry) 'A build that compiles must count its project.'
    Assert-Count 0 (Get-CompiledEntry) 'A second build with no edit must compile 0 projects.'
    Assert-Count 1 (Get-CompiledEntry -Analyzers) 'The first pre-push after a build analyzes what that build compiled.'
    Assert-Count 0 (Get-CompiledEntry) 'A build after a pre-push must compile 0 projects.'
    Assert-Count 0 (Get-CompiledEntry -Analyzers) 'A second pre-push must compile 0 projects.'
    if ((Get-CompiledEntry -Known $false).Contains('compiled')) { throw 'A count that cannot be known must be absent.' }
    $outer = Start-MotifCompileCount
    Set-StubFile 'marker/Stub.cs' ($clean + ' // nested')
    Assert-Count 1 (Get-CompiledEntry) 'A nested count must see its own compile.'
    Assert-Count 1 (Stop-MotifCompileCount $outer -Known $true) 'The script that ran a build counts its projects too.'

    foreach ($name in 'SIL.Motif.Contract', 'SIL.Motif.Commands') {
        Set-StubFile "docs/$name/$name.csproj" $library
    }
    Set-StubFile 'docs/SIL.Motif.Contract/C.cs' '/// <summary>contract text</summary>
public static class C { }'
    function Set-Commands([string] $Doc, [int] $Value) {
        Set-StubFile 'docs/SIL.Motif.Commands/D.cs' "/// <summary>$Doc</summary>
public static class D { public static int Value() => $Value; }"
    }
    Set-StubFile 'docs/App/App.csproj' ('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup>' +
        '<ProjectReference Include="../SIL.Motif.Contract/SIL.Motif.Contract.csproj" />' +
        '<ProjectReference Include="../SIL.Motif.Commands/SIL.Motif.Commands.csproj" /></ItemGroup>' +
        '<Import Project="' + (Join-Path $repoRoot 'src/SIL.Motif.Mcp/RequestFieldDocs.targets') + '" /></Project>')
    Set-StubFile 'docs/App/A.cs' 'public static class A { }'
    $app = Join-Path $root 'docs/App/bin/Debug/net10.0/App.dll'
    function Get-AppText { [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($app)) }
    function Get-Written { [IO.File]::GetLastWriteTimeUtc($app).Ticks }

    Set-Commands 'first text' 1
    Invoke-StubBuild 'docs/App/App.csproj'
    if ((Get-AppText) -cnotmatch 'first text' -or (Get-AppText) -cnotmatch 'contract text') { throw 'The documentation files are not embedded.' }
    $first = Get-Written
    $library1 = [IO.File]::GetLastWriteTimeUtc((Join-Path $root 'docs/SIL.Motif.Commands/bin/Debug/net10.0/SIL.Motif.Commands.dll'))
    Set-Commands 'first text' 2
    Invoke-StubBuild 'docs/App/App.csproj'
    if ([IO.File]::GetLastWriteTimeUtc((Join-Path $root 'docs/SIL.Motif.Commands/bin/Debug/net10.0/SIL.Motif.Commands.dll')) -le $library1) {
        throw 'A body edit must compile the edited project.'
    }
    if ((Get-Written) -ne $first) { throw 'A body edit must not compile a project that sees only documentation and public surface.' }
    Set-Commands 'second text' 2
    Invoke-StubBuild 'docs/App/App.csproj'
    if ((Get-AppText) -cnotmatch 'second text') { throw 'Changed documentation text must reach the embedding assembly.' }
    Set-Commands 'Second text' 2
    Invoke-StubBuild 'docs/App/App.csproj'
    if ((Get-AppText) -cnotmatch 'Second text') { throw 'A change of letter case only is still a change.' }
}
finally {
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host 'MotifBuildIncrementality tests passed.'
