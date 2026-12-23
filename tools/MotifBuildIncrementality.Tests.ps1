# Builds stub projects with the repository's analyzer rule and field-doc staging; throws on failure.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$saved = @{}
foreach ($name in 'CI', 'MOTIF_ANALYZERS', 'RunAnalyzersDuringBuild', 'UseSharedCompilation', 'MSBUILDDISABLENODEREUSE') {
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
