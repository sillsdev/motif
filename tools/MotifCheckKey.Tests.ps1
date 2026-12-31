# Canary tests for Get-MotifCheckKey: each kind of input changes the key, and an unreadable one gives none.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsLinux) { Write-Host 'MotifCheckKey tests skipped: only Linux has keys.'; return }

Import-Module (Join-Path $PSScriptRoot 'MotifCheckKey.psm1') -Force

$work = Join-Path ([IO.Path]::GetTempPath()) ('motif-checkkey-test-' + [guid]::NewGuid().ToString('N'))
$root = Join-Path $work 'repo'
$second = Join-Path $work 'second'
$caller = [Environment]::GetEnvironmentVariables()

function Invoke-Git { & git -C $root -c user.name=t -c user.email=t@t @args | Out-Null; if ($LASTEXITCODE -ne 0) { throw "git $args failed" } }
function Set-File([string] $Name, [string] $Text, [string] $In = $root) {
    $path = Join-Path $In $Name
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $path) | Out-Null
    [IO.File]::WriteAllText($path, "$Text`n")
}
function Get-Key([string] $In = $root, [string[]] $Option = @('-Configuration', 'Debug'), [switch] $Force, $Snapshot) {
    $why = $null
    $key = Get-MotifCheckKey -RepoRoot $In -Check 'pre-push' -Option $Option -Force:$Force -Snapshot $Snapshot -Reason ([ref] $why)
    $script:why = $why
    return $key
}
function Assert-Key([string] $Key, [string] $Message) {
    if ($Key -cnotmatch '^motif:pre-push:[0-9a-f]{64}$') { throw "$Message Got '$Key' ($script:why)." }
}
# Applies a change to the fixture as it began, expects another key, and undoes it.
function Assert-Changes([string] $What, [scriptblock] $Change, [scriptblock] $Undo, [string] $Before = $script:first) {
    & $Change
    $after = Get-Key
    Assert-Key $after "$What must still give a key."
    & $Undo
    if ($after -ceq $Before) { throw "$What must change the key." }
}
function Assert-NoKey([string] $What, [scriptblock] $Change, [scriptblock] $Undo) {
    & $Change
    $key = Get-Key
    & $Undo
    if ($key) { throw "$What must give no key." }
}

try {
    # The fixture's environment is this run's, without what a developer's shell adds.
    foreach ($name in @($caller.Keys)) {
        if ($name -cnotmatch '^(HOME|PATH|USER|LANG|DOTNET_ROOT)$') { Remove-Item -LiteralPath "Env:$name" }
    }
    $env:HOME = Join-Path $work 'home'
    New-Item -ItemType Directory -Force -Path $env:HOME | Out-Null
    Set-File '.gitignore' "bin/`nobj/`nlocal/`n*.user`n*.local.txt"
    Set-File '.gitattributes' '* text=auto eol=lf'
    # A stand-in python3 on PATH, so the toolchain can change while the environment does not.
    Set-File 'tools/python3' "#!/bin/sh`ncat `"`$0.version`"" $work
    Set-File 'tools/python3.version' 'Python 3.0.0' $work
    & chmod +x "$work/tools/python3"
    $env:PATH = "$work/tools:$env:PATH"
    Set-File 'src/Alpha/One.cs' 'class One {}'
    Set-File 'src/Alpha/Alpha.csproj' '<Project><PropertyGroup><X>$(FixtureProperty)</X></PropertyGroup></Project>'
    Set-File 'tests/fixtures/words.txt' 'one'
    Set-File 'pangloss-release.json' '{ "version": "1.0.0" }'
    & git -C $work init -q repo
    Invoke-Git add -A
    Invoke-Git commit -q -m first
    Invoke-Git branch -M work
    Invoke-Git commit -q --allow-empty -m second
    Invoke-Git update-ref refs/remotes/origin/main HEAD~1

    $first = Get-Key
    Assert-Key $first 'A clean tree has a key.'
    if ((Get-Key) -cne $first) { throw 'The same inputs must give the same key.' }

    Assert-Changes 'a source file' { Set-File 'src/Alpha/One.cs' 'class One { int x; }' } { Set-File 'src/Alpha/One.cs' 'class One {}' }
    Assert-Changes 'a line ending git would not store' { [IO.File]::WriteAllText("$root/src/Alpha/One.cs", "class One {}`r`n") } {
        Set-File 'src/Alpha/One.cs' 'class One {}' }
    Assert-Changes 'a new file' { Set-File 'src/Alpha/Two.cs' 'class Two {}' } { Remove-Item "$root/src/Alpha/Two.cs" }
    Assert-Changes 'a file mode' { & chmod +x "$root/src/Alpha/One.cs" } { & chmod -x "$root/src/Alpha/One.cs" }
    Assert-Changes 'a fixture' { Set-File 'tests/fixtures/words.txt' 'two' } { Set-File 'tests/fixtures/words.txt' 'one' }
    Assert-Changes 'an ignored file outside the source folders' { Set-File 'docs/notes.local.txt' 'x' } { Remove-Item -Recurse "$root/docs" }
    Set-File 'docs/notes.local.txt' 'x'
    Assert-Changes 'a changed ignored file outside the source folders' { Set-File 'docs/notes.local.txt' 'y' } {
        Set-File 'docs/notes.local.txt' 'x' } (Get-Key)
    Remove-Item -Recurse "$root/docs"
    $full = Get-Key -Option @()
    $filtered = Get-Key -Option '-Filter', 'Name~One'
    Assert-Key $full 'A full run has a key.'
    Assert-Key $filtered 'A filtered run has a key.'
    if ($filtered -ceq $full) { throw 'Neither a filtered run nor a full one may stand for the other.' }
    Assert-Changes 'the toolchain' { Set-File 'tools/python3.version' 'Python 3.0.1' $work } { Set-File 'tools/python3.version' 'Python 3.0.0' $work }
    Assert-Changes 'a staged edit the working file no longer holds' {
        Set-File 'src/Alpha/One.cs' 'class One { int y; }'
        Invoke-Git add src/Alpha/One.cs
        Set-File 'src/Alpha/One.cs' 'class One {}' } { Invoke-Git reset -q }

    # An agent's session folder for its rm wrapper is one key; anything else on PATH is itself.
    $path = $env:PATH
    function Add-Guard([string] $Name, [string[]] $File = 'rm') {
        foreach ($leaf in $File) { Set-File "claude/rm-guard/$Name/$leaf" 'x' $work }
        $env:PATH = "$work/claude/rm-guard/${Name}:$path"
        Get-Key
    }
    $guard = Add-Guard ('a' * 32)
    Assert-Key $guard 'A key with a session guard.'
    if ((Add-Guard ('b' * 32)) -cne $guard) { throw 'Two session guards must give one key.' }
    if ((Add-Guard ('c' * 32) 'rm', 'git') -ceq $guard) { throw 'A guard folder with a second file must give another key.' }
    if ((Add-Guard 'not-a-session') -ceq $guard) { throw 'Another folder shape must give another key.' }
    $env:PATH = $path

    # The key names package versions, not their content, which is enough only while a version names one package.
    function Get-FloatingPackage([string] $Root) {
        foreach ($name in & git -C $Root ls-files -- '*.csproj' '*.props' '*.targets' '*nuget.config' '*NuGet.Config') {
            # A version taken from a property is judged where the property is set.
            $text = [IO.File]::ReadAllText((Join-Path $Root $name)) -replace '\$\([\w.]+\)', 'property'
            if ($name -match '(?i)nuget\.config$') {
                [regex]::Matches($text, '<add\s[^>]*value="(?!https://)[^"]*(/|\\)[^"]*"') | ForEach-Object { "${name}: $($_.Value)" }
            }
            else {
                [regex]::Matches($text, '<Package(Reference|Version)\s[^>]*Version(Override)?="[^"]*[*\[(,][^"]*"|<\w+Version>[^<]*\*') |
                    ForEach-Object { "${name}: $($_.Value)" }
            }
        }
    }
    Set-File 'floating/A.csproj' '<Project><ItemGroup><PackageReference Include="X" Version="1.*" /></ItemGroup></Project>'
    Set-File 'floating/nuget.config' '<configuration><packageSources><add key="local" value="../feed" /></packageSources></configuration>'
    Invoke-Git add floating
    if (@(Get-FloatingPackage $root).Count -ne 2) { throw 'A floating version and a local feed must be found.' }
    Invoke-Git rm -q -r -f floating
    $floating = @(Get-FloatingPackage (Split-Path -Parent $PSScriptRoot))
    if ($floating.Count -gt 0) { throw "The check key needs package content hashes before this: $($floating -join '; ')" }

    Assert-Changes 'the parser pin' { Set-File 'pangloss-release.json' '{ "version": "1.0.1" }' } {
        Set-File 'pangloss-release.json' '{ "version": "1.0.0" }' }
    Assert-Changes 'an ignored file under a source folder' { Set-File 'src/local/notes.txt' 'x' } { Remove-Item -Recurse "$root/src/local" }
    Assert-Changes 'a variable the check is given' { $env:TZ = 'UTC' } { $env:TZ = $null }
    Assert-Changes 'a file above the repository' { Set-File '.editorconfig' 'root = true' $work } { Remove-Item -Force "$work/.editorconfig" }
    Assert-Changes "the user's NuGet configuration" { Set-File '.nuget/NuGet/NuGet.Config' '<configuration />' $env:HOME } {
        Remove-Item -Force -Recurse "$env:HOME/.nuget" }
    Set-File 'libicu.so' 'one' "$work/icu"
    $env:MOTIF_SIL_ICU_STAGE = "$work/icu"
    Assert-Changes 'the staged ICU' { Set-File 'libicu.so' 'two' "$work/icu" } { Set-File 'libicu.so' 'one' "$work/icu" } (Get-Key)
    $env:MOTIF_SIL_ICU_STAGE = $null

    if ((Get-Key -Option '-Configuration', 'Release') -ceq $first) { throw 'An option must change the key.' }
    Assert-Changes 'the merge base' { Invoke-Git update-ref refs/remotes/origin/main HEAD } {
        Invoke-Git update-ref refs/remotes/origin/main HEAD~1 }
    Assert-Changes 'HEAD' { Invoke-Git commit -q --allow-empty -m third } { Invoke-Git reset -q --soft HEAD~1 }

    # What a script leaves in its caller's shell is not the caller's choice.
    $env:DOTNET_CLI_HOME = "$root/bin/.cache/dotnet-cli-home"
    $env:UseSharedCompilation = 'false'
    $env:HERDR_PANE_ID = 'unrelated'
    $env:MOTIF_GATE_COMPILED_DIR = "$work/compiled"
    if ((Get-Key) -cne $first) { throw "The scripts' own defaults and unrelated variables must not change the key." }
    $env:DOTNET_CLI_HOME = $env:UseSharedCompilation = $env:HERDR_PANE_ID = $env:MOTIF_GATE_COMPILED_DIR = $null

    Invoke-Git worktree add -q --detach $second
    $other = Get-Key -In $second
    Assert-Key $other 'A second worktree has a key.'
    if ($other -ceq $first) { throw 'Another worktree must give another key.' }

    if (Get-Key -Force) { throw '-Force must give no key.' }
    Import-Module (Join-Path $PSScriptRoot 'MotifGateStamp.psm1')
    $snapshot = Get-MotifTreeSnapshot -RepoRoot $root
    foreach ($name in 'CI', 'MOTIF_UPDATE_GOLDEN', 'MOTIF_SAMPLES_UPDATE_EXPECTED', 'MOTIF_NOBODY_KNOWS', 'MOTIF_PANGLOSS_EXE',
        'MOTIF_PREPUSH_UNKEYED', 'VSTEST_HOST_PATH', 'VSTestConsolePath', 'DOTNET_HOST_PATH', 'WarningsAsErrors', 'LOCAL_NUGET_REPO', 'FixtureProperty') {
        [Environment]::SetEnvironmentVariable($name, '1')
        $key = Get-Key -Snapshot $snapshot
        Remove-Item -LiteralPath "Env:$name"
        if ($key) { throw "$name must give no key." }
    }
    Assert-NoKey 'a missing merge base' { Invoke-Git update-ref -d refs/remotes/origin/main } {
        Invoke-Git update-ref refs/remotes/origin/main HEAD~1 }
    Assert-NoKey 'an ignored source' { Set-File 'src/local/Extra.cs' 'class Extra {}' } { Remove-Item -Recurse "$root/src/local" }
    Assert-NoKey 'an unreadable source' { & chmod 000 "$root/src/Alpha/One.cs" } { & chmod 644 "$root/src/Alpha/One.cs" }
    Set-File 'src/local/notes.txt' 'x'
    Assert-NoKey 'an unreadable ignored folder' { & chmod 000 "$root/src/local" } { & chmod 755 "$root/src/local" }
    Remove-Item -Recurse "$root/src/local"
    if ((Get-Key) -cne $first) { throw "The fixture must end where it began ($script:why)." }

    $source = Get-MotifReceiptSource -RepoRoot $root
    if ($source.tree -cnotmatch '^[0-9a-f]{64}$' -or -not $source.mergeBase) { throw 'A receipt records the tree and the merge base.' }
    Write-Host 'MotifCheckKey tests passed.'
}
finally {
    foreach ($name in @([Environment]::GetEnvironmentVariables().Keys)) {
        if (-not $caller.Contains($name)) { Remove-Item -LiteralPath "Env:$name" }
    }
    foreach ($entry in $caller.GetEnumerator()) { [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value) }
    & chmod -R u+rwX $work 2>$null
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
