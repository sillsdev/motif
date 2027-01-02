# Canary tests for Get-MotifCheckKey: each kind of input changes the key, and an unreadable one gives none.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsLinux) { Write-Host 'MotifCheckKey tests skipped: only Linux has keys.'; return }
# A shell's background job ignores SIGINT, and so would the children the interrupt cases signal.
if ((@(Get-Content /proc/self/status) -match '^SigIgn:')[0] -match '[2367aAbBeEfF]$') {
    & env --default-signal=INT "$PSHOME/pwsh" -NoProfile -File $PSCommandPath
    exit $LASTEXITCODE
}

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
function Get-Key([string] $In = $root, [string[]] $Option = @('-Configuration', 'Debug'), $Snapshot) {
    $why = $null
    $key = Get-MotifCheckKey -RepoRoot $In -Check 'pre-push' -Option $Option -Snapshot $Snapshot -Reason ([ref] $why)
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
    $parts = $null
    $null = Get-MotifCheckKey -RepoRoot $root -Check 'pre-push' -PartList ([ref] $parts)
    foreach ($whole in "head=$(& git -C $root rev-parse HEAD)", "base=$(& git -C $root merge-base HEAD origin/main)") {
        if ($parts -cnotcontains $whole) { throw "The key must hold $whole; it holds: $(@($parts -cmatch '^(head|base)=') -join ' ')" }
    }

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
    function Add-Guard([string] $Name, [string[]] $File = 'rm', [string] $Text = 'x') {
        foreach ($leaf in $File) { Set-File "claude/rm-guard/$Name/$leaf" $Text $work }
        $env:PATH = "$work/claude/rm-guard/${Name}:$path"
        Get-Key
    }
    $guard = Add-Guard ('a' * 32)
    Assert-Key $guard 'A key with a session guard.'
    if ((Add-Guard ('b' * 32)) -cne $guard) { throw 'Two session guards must give one key.' }
    $extra = Add-Guard ('c' * 32) 'rm', 'other'
    Assert-Key $extra 'A key with a second file in the guard folder.'
    if ($extra -ceq $guard) { throw 'A guard folder with a second file must give another key.' }
    $otherProgram = Add-Guard ('d' * 32) -Text 'y'
    Assert-Key $otherProgram 'A key with another program named rm.'
    if ($otherProgram -ceq $guard) { throw 'Another program named rm must give another key.' }
    New-Item -ItemType Directory -Force -Path "$work/claude/rm-guard/$('e' * 32)" | Out-Null
    New-Item -ItemType SymbolicLink -Path "$work/claude/rm-guard/$('e' * 32)/rm" -Target "$work/claude/rm-guard/$('a' * 32)/rm" | Out-Null
    $linked = Add-Guard ('e' * 32) -File @()
    Assert-Key $linked 'A key with a linked rm.'
    if ($linked -ceq $guard) { throw 'A link named rm must give another key.' }
    if ((Add-Guard 'not-a-session') -ceq $guard) { throw 'Another folder shape must give another key.' }
    $env:PATH = $path

    # The key names package versions, not their content, which is enough only while a version names one package.
    function Get-FloatingPackage([string] $Root) {
        $documents = foreach ($name in & git -C $Root ls-files -- '*.csproj' '*.props' '*.targets' '*nuget.config' '*NuGet.Config') {
            [pscustomobject]@{ Name = $name; Xml = [xml] [IO.File]::ReadAllText((Join-Path $Root $name)) }
        }
        $versions = foreach ($document in $documents) {
            foreach ($package in $document.Xml.SelectNodes("//*[local-name()='PackageReference' or local-name()='PackageVersion']")) {
                foreach ($node in $package.SelectNodes("@Version | @VersionOverride | *[local-name()='Version' or local-name()='VersionOverride']")) {
                    [pscustomobject]@{ Name = $document.Name; Value = $node.get_InnerText() }
                }
            }
        }
        $properties = @(foreach ($document in $documents) {
                foreach ($node in $document.Xml.SelectNodes("//*[local-name()='PropertyGroup']/*")) {
                    [pscustomobject]@{ Name = $document.Name; Property = $node.LocalName; Value = $node.get_InnerText() }
                }
            })
        # A version taken from a property is judged where that property is set.
        $used = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $values = @($versions | ForEach-Object Value)
        while ($values.Count -gt 0) {
            $names = @($values | ForEach-Object { [regex]::Matches($_, '\$\(([\w.]+)\)') } | ForEach-Object { $_.Groups[1].Value } | Where-Object { $used.Add($_) })
            $values = @($properties | Where-Object { $_.Property -in $names } | ForEach-Object Value)
        }
        foreach ($entry in @($versions) + @($properties | Where-Object { $used.Contains($_.Property) })) {
            if (($entry.Value -replace '\$\([\w.]+\)') -match '[*\[(,]') { "$($entry.Name): $($entry.Value)" }
        }
        foreach ($property in $properties) {
            if ($property.Property -like '*Version' -and $property.Value.Contains('*')) { "$($property.Name): $($property.Value)" }
        }
        foreach ($document in $documents) {
            foreach ($source in $document.Xml.SelectNodes("//*[local-name()='packageSources']/*[local-name()='add']")) {
                if ($source.value -notmatch '^https://') { "$($document.Name): $($source.value)" }
            }
            foreach ($node in $document.Xml.SelectNodes("//*[local-name()='RestoreSources' or local-name()='RestoreAdditionalProjectSources']")) {
                # There is no key while LOCAL_NUGET_REPO is set, so its source never reaches one.
                if ("$($node.GetAttribute('Condition')) $($node.ParentNode.GetAttribute('Condition')) $($node.get_InnerText())" -match 'LOCAL_NUGET_REPO') { continue }
                foreach ($value in $node.get_InnerText().Split(';').Trim()) {
                    if ($value -and $value -notmatch '^(https://|\$\(Restore\w*Sources\)$)') { "$($document.Name): $value" }
                }
            }
        }
    }
    # Each file holds one way of floating, so a way the guard misses is named.
    $floats = [ordered]@{
        'attribute.csproj' = '<Project><ItemGroup><PackageReference Include="X" Version="1.*" /></ItemGroup></Project>'
        'quoted.csproj' = "<Project><ItemGroup><PackageReference Include='X' Version='1.*' /></ItemGroup></Project>"
        'element.csproj' = '<Project><ItemGroup><PackageReference Include="X"><Version>1.*</Version></PackageReference></ItemGroup></Project>'
        'range.props' = '<Project><ItemGroup><PackageVersion Include="X"><Version>[1.0,2.0)</Version></PackageVersion></ItemGroup></Project>'
        'property.props' = '<Project><PropertyGroup><XPin>[1.0,)</XPin><XUse>$(XPin)</XUse></PropertyGroup><ItemGroup><PackageReference Include="X" Version="$(XUse)" /></ItemGroup></Project>'
        'sources.targets' = '<Project><PropertyGroup><RestoreAdditionalProjectSources>$(RestoreAdditionalProjectSources);feed</RestoreAdditionalProjectSources></PropertyGroup></Project>'
        'nuget.config' = '<configuration><packageSources><add key="local" value="feed" /></packageSources></configuration>'
    }
    foreach ($entry in $floats.GetEnumerator()) { Set-File "floating/$($entry.Key)" $entry.Value }
    Invoke-Git add floating
    $found = @(Get-FloatingPackage $root)
    foreach ($name in $floats.Keys) {
        if (-not ($found -like "floating/${name}: *")) { throw "The floating version or local feed in $name must be found: $($found -join '; ')" }
    }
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

    # Two commits whose ids start alike still have two keys.
    $seen = @{}
    $commits = 0
    do {
        $commits++
        Invoke-Git commit -q --allow-empty -m "alike $commits"
        $id = "$(& git -C $root rev-parse HEAD)"
        $key = Get-Key
        $twin = $seen[$id.Substring(0, 1)]
        $seen[$id.Substring(0, 1)] = $key
    } until ($twin)
    if ($key -ceq $twin) { throw 'Two commits must give two keys.' }
    Invoke-Git reset -q --soft "HEAD~$commits"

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

    Import-Module (Join-Path $PSScriptRoot 'MotifGateStamp.psm1')
    $snapshot = Get-MotifTreeSnapshot -RepoRoot $root
    foreach ($name in 'CI', 'GITHUB_ACTIONS', 'MOTIF_UPDATE_GOLDEN', 'MOTIF_SAMPLES_UPDATE_EXPECTED', 'MOTIF_NOBODY_KNOWS', 'MOTIF_PANGLOSS_EXE',
        'MOTIF_PREPUSH_UNKEYED', 'MOTIF_TEST_UNKEYED', 'VSTEST_HOST_PATH', 'VSTestConsolePath', 'DOTNET_HOST_PATH', 'WarningsAsErrors', 'LOCAL_NUGET_REPO', 'FixtureProperty') {
        [Environment]::SetEnvironmentVariable($name, '1')
        $key = Get-Key -Snapshot $snapshot
        Remove-Item -LiteralPath "Env:$name"
        if ($key) { throw "$name must give no key." }
    }
    Assert-NoKey 'a tool that names no version' { Set-File 'tools/python3.version' '' $work } {
        Set-File 'tools/python3.version' 'Python 3.0.0' $work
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

    # The keyed run, with stand-ins; the stile one is Python, so it adds LC_CTYPE as stile does.
    Set-File 'bin-fake/stile' @'
#!/bin/sh
if [ "$2" = --help ]; then cat "$(dirname "$0")/help"; exit 0; fi
printf '%s\n' "$@" > "$(dirname "$0")/arguments"
while [ "$1" != -- ]; do shift; done; shift
STILE_RUN_VOID="$(dirname "$0")/void" exec /usr/bin/python3 -c 'import os, sys; os.execvp(sys.argv[1], sys.argv[1:])' "$@"
'@ $work
    & chmod +x "$work/bin-fake/stile"
    Set-File 'build.ps1' @'
param([string] $Configuration, [switch] $PrePush)
Import-Module $env:HOME/../module.psm1
$keyed = Invoke-MotifKeyedPrePush -RepoRoot $PSScriptRoot -Configuration $Configuration
if ($null -ne $keyed) { exit $keyed }
"$env:MOTIF_GATE_STAMPS$env:MOTIF_PREPUSH_REBUILD$env:STILE_RUN_VOID" | Set-Content $env:HOME/../saw
$ErrorActionPreference = 'Stop'
if (Test-Path $env:HOME/../during.ps1) { $global:LASTEXITCODE = 0; & $env:HOME/../during.ps1; if ($LASTEXITCODE) { exit $LASTEXITCODE } }
'@
    Set-File 'module.psm1' "Import-Module '$PSScriptRoot/MotifCheckKey.psm1'`nExport-ModuleMember -Function Invoke-MotifKeyedPrePush, Invoke-MotifKeyedTest" $work
    Set-File '.gitignore' "bin/`nobj/`n*.local.txt"
    $env:PATH = "$work/bin-fake:$env:PATH"
    Import-Module (Join-Path $PSScriptRoot 'MotifCheckKey.psm1')
    function Invoke-Keyed([string] $During) {
        Remove-Item -LiteralPath "$work/bin-fake/void", "$work/saw", "$work/during.ps1" -ErrorAction Ignore
        if ($During) { Set-File 'during.ps1' $During $work }
        $script:code = Invoke-MotifKeyedPrePush -RepoRoot $root -Configuration Debug
        return [IO.File]::Exists("$work/bin-fake/void")
    }
    Set-File 'help' 'stile run --class C -- cmd' "$work/bin-fake"
    if ($null -ne (Invoke-MotifKeyedPrePush -RepoRoot $root -Configuration Debug)) { throw 'A stile without keys must not be used.' }
    Set-File 'help' 'stile run --class C --key K --reuse-pass 24h -- cmd' "$work/bin-fake"
    if ((Invoke-Keyed) -or $code -ne 0) { throw "An undisturbed check keeps its pass (exit $code)." }
    $given = Get-Content -LiteralPath "$work/bin-fake/arguments" -Raw
    if ($given -notmatch "--key`nmotif:pre-push:[0-9a-f]{64}`n--reuse-pass`n24h`n") { throw "stile was asked: $given" }
    if ((Get-Content -LiteralPath "$work/saw") -cne '01') { throw 'The check must run with stamps off, built afresh, and see no STILE_RUN_VOID.' }
    if (-not (Invoke-Keyed "Add-Content '$root/src/Alpha/One.cs' '// more'")) { throw 'An edit during the check must void the pass.' }
    if (-not (Invoke-Keyed "`$text = Get-Content -Raw '$root/src/Alpha/One.cs'; Set-Content '$root/src/Alpha/One.cs' 'x'; Set-Content -LiteralPath '$root/src/Alpha/One.cs' -Value `$text -NoNewline")) {
        throw 'An edit undone during the check must void the pass.'
    }
    if ((Get-Content -LiteralPath "$root/src/Alpha/One.cs" -Raw) -notmatch 'class') { throw 'The edit was not undone.' }
    $trx = "$root/bin/.cache/guard-results"
    if (-not (Invoke-Keyed "`$null = New-Item -ItemType Directory -Force '$trx'; Set-Content '$trx/a.trx' '<r outcome=`"NotExecuted`"/>'")) {
        throw 'A skipped guard test must void the pass.'
    }
    # A stopped pwsh can exit 0, so only the check's own last act shows that it reached its end.
    $unfinished = '[Environment]::Exit(0)'
    $null = Invoke-Keyed $unfinished
    if ($code -eq 0) { throw 'A check that stopped half way is no pass.' }
    $interrupt = '& /bin/kill -INT (Get-Process -Id $PID).Parent.Id; Start-Sleep -Seconds 5'
    $null = Invoke-Keyed $interrupt
    if ($code -eq 0) { throw 'An interrupted keyed run is no pass.' }
    $lang = $env:LANG
    $env:LANG = $null
    if ((Invoke-Keyed) -or $code -ne 0) { throw "With no locale set, an undisturbed check keeps its pass (exit $code)." }
    $env:LANG = $lang
    # -Force runs under the same key, so that stile records a failure against the earlier pass.
    Remove-Item -LiteralPath "$work/saw", "$work/during.ps1" -ErrorAction Ignore
    $null = Invoke-MotifKeyedPrePush -RepoRoot $root -Configuration Debug -Force
    $given = Get-Content -LiteralPath "$work/bin-fake/arguments" -Raw
    if ($given -notmatch "--key`nmotif:pre-push:[0-9a-f]{64}`n" -or $given -match '--reuse-pass') { throw "-Force asked stile: $given" }
    if (-not (Test-Path "$work/saw")) { throw '-Force must run the check.' }
    # A first build makes obj folders beside the projects.
    Remove-Item -Recurse -Force "$root/src/Alpha/obj" -ErrorAction Ignore
    if (Invoke-Keyed "`$null = New-Item -ItemType Directory -Force '$root/src/Alpha/obj/Debug'") { throw 'Build output must not void the pass.' }
    if (-not (Invoke-Keyed "Set-Content '$root/src/Alpha/Gone.cs' 'x'; Remove-Item '$root/src/Alpha/Gone.cs'")) {
        throw 'A file made and removed during the check must void the pass.'
    }
    Set-File 'docs/notes.local.txt' 'x'
    if (-not (Invoke-Keyed "Set-Content '$root/docs/notes.local.txt' 'y'; Set-Content '$root/docs/notes.local.txt' 'x'")) {
        throw 'An ignored input changed and restored during the check must void the pass.'
    }
    Remove-Item -Recurse -Force "$root/docs" -ErrorAction Ignore

    # Filtered test.ps1 runs share the same keyed wrapper with check name test-filter.
    Set-File 'test.ps1' @'
param([string] $Configuration, [string[]] $Project, [string] $Filter, [switch] $SkipBuild,
    [switch] $All, [switch] $System, [switch] $AllowEmptyFilter, [switch] $NoProcessSweep, [switch] $Force)
Import-Module $env:HOME/../module.psm1
$keyed = Invoke-MotifKeyedTest -RepoRoot $PSScriptRoot -Configuration $Configuration -Project $Project -Filter $Filter `
    -SkipBuild:$SkipBuild -All:$All -System:$System -AllowEmptyFilter:$AllowEmptyFilter -NoProcessSweep:$NoProcessSweep -Force:$Force
if ($null -ne $keyed) { exit $keyed }
"$env:MOTIF_GATE_STAMPS|$env:MOTIF_TEST_UNKEYED|$env:STILE_RUN_VOID|$Configuration|$($Project -join ',')|$Filter|$All|$System|$AllowEmptyFilter|$NoProcessSweep" | Set-Content $env:HOME/../saw-test
$ErrorActionPreference = 'Stop'
if (Test-Path $env:HOME/../during.ps1) { $global:LASTEXITCODE = 0; & $env:HOME/../during.ps1; if ($LASTEXITCODE) { exit $LASTEXITCODE } }
'@
    function Invoke-KeyedTest([string] $TestConfiguration = 'Debug', [string[]] $TestProject = @('Beta', 'Alpha'),
        [string] $TestFilter = '(FullyQualifiedName~Alpha|Name~Beta)&Category!=Slow',
        [switch] $SkipBuild, [switch] $All, [switch] $System, [switch] $AllowEmptyFilter, [switch] $NoProcessSweep,
        [switch] $Force, [string] $During) {
        Remove-Item -LiteralPath "$work/bin-fake/void", "$work/bin-fake/arguments", "$work/saw-test", "$work/during.ps1" -ErrorAction Ignore
        if ($During) { Set-File 'during.ps1' $During $work }
        $script:code = Invoke-MotifKeyedTest -RepoRoot $root -Configuration $TestConfiguration -Project $TestProject `
            -Filter $TestFilter -SkipBuild:$SkipBuild -All:$All -System:$System `
            -AllowEmptyFilter:$AllowEmptyFilter -NoProcessSweep:$NoProcessSweep -Force:$Force
        return [IO.File]::Exists("$work/bin-fake/void")
    }
    Set-File 'help' 'stile run --class C -- cmd' "$work/bin-fake"
    if ($null -ne (Invoke-MotifKeyedTest -RepoRoot $root -Configuration Debug -Project 'Alpha' -Filter 'Name~One')) {
        throw 'A stile without keys must not be used for filtered tests.'
    }
    Set-File 'help' 'stile run --class C --key K --reuse-pass 24h -- cmd' "$work/bin-fake"
    if ((Invoke-KeyedTest) -or $code -ne 0) { throw "An undisturbed filtered test keeps its pass (exit $code)." }
    $testGiven = Get-Content -LiteralPath "$work/bin-fake/arguments" -Raw
    if ($testGiven -cnotmatch "--name`ntest-filter`n--key`n(motif:test-filter:[0-9a-f]{64})`n--reuse-pass`n24h`n") {
        throw "stile was asked for filtered test: $testGiven"
    }
    $testKey = $Matches[1]
    if ($testKey -cnotmatch '\A[A-Za-z0-9._:/=-]{1,200}\z') { throw "Filtered test key violates stile charset: $testKey" }
    $expectedSaw = '0|1||Debug|Alpha,Beta|(FullyQualifiedName~Alpha|Name~Beta)&Category!=Slow|False|False|False|False'
    if ((Get-Content -LiteralPath "$work/saw-test") -cne $expectedSaw) {
        throw "Filtered test saw '$(Get-Content -LiteralPath "$work/saw-test")', expected '$expectedSaw'."
    }
    if ((Invoke-KeyedTest -TestProject @('Beta, Alpha', 'Alpha  Beta')) -or $code -ne 0) {
        throw "Normalized duplicate project order must pass (exit $code)."
    }
    $sameOrderGiven = Get-Content -LiteralPath "$work/bin-fake/arguments" -Raw
    if ($sameOrderGiven -cnotmatch "--key`n$([regex]::Escape($testKey))`n--reuse-pass`n24h`n") {
        throw "Project order, commas, or duplicates must not change the key: $sameOrderGiven"
    }
    if ((Invoke-KeyedTest -TestFilter 'Name~Other') -or $code -ne 0) { throw "Different filter must pass (exit $code)." }
    if ((Get-Content -LiteralPath "$work/bin-fake/arguments" -Raw) -match [regex]::Escape($testKey)) {
        throw 'A different filter must give another key.'
    }
    foreach ($variant in @(
            @{ Name = 'Release'; Args = @{ TestConfiguration = 'Release' }; Saw = '0|1||Release|Alpha,Beta|(FullyQualifiedName~Alpha|Name~Beta)&Category!=Slow|False|False|False|False' }
            @{ Name = '-All'; Args = @{ All = $true }; Saw = '0|1||Debug|Alpha,Beta|(FullyQualifiedName~Alpha|Name~Beta)&Category!=Slow|True|False|False|False' }
            @{ Name = '-System'; Args = @{ System = $true }; Saw = '0|1||Debug|Alpha,Beta|(FullyQualifiedName~Alpha|Name~Beta)&Category!=Slow|False|True|False|False' }
            @{ Name = '-AllowEmptyFilter'; Args = @{ AllowEmptyFilter = $true }; Saw = '0|1||Debug|Alpha,Beta|(FullyQualifiedName~Alpha|Name~Beta)&Category!=Slow|False|False|True|False' }
            @{ Name = '-NoProcessSweep'; Args = @{ NoProcessSweep = $true }; Saw = '0|1||Debug|Alpha,Beta|(FullyQualifiedName~Alpha|Name~Beta)&Category!=Slow|False|False|False|True' }
        )) {
        $splat = $variant.Args
        if ((Invoke-KeyedTest @splat) -or $code -ne 0) { throw "$($variant.Name) must pass (exit $code)." }
        if ((Get-Content -LiteralPath "$work/bin-fake/arguments" -Raw) -match [regex]::Escape($testKey)) {
            throw "$($variant.Name) must give another key."
        }
        if ((Get-Content -LiteralPath "$work/saw-test") -cne $variant.Saw) {
            throw "$($variant.Name) saw '$(Get-Content -LiteralPath "$work/saw-test")', expected '$($variant.Saw)'."
        }
    }
    $allKey = if ((Invoke-KeyedTest -All) -or $code -ne 0) { throw '-All failed.' }
    else { [regex]::Match((Get-Content -LiteralPath "$work/bin-fake/arguments" -Raw), "--key`n(motif:test-filter:[0-9a-f]{64})`n").Groups[1].Value }
    $null = Invoke-KeyedTest -System
    if ((Get-Content -LiteralPath "$work/bin-fake/arguments" -Raw) -match [regex]::Escape($allKey)) {
        throw '-All and -System must give different keys.'
    }
    if ($null -ne (Invoke-MotifKeyedTest -RepoRoot $root -Configuration Debug -Project 'Alpha' -Filter 'Name~One' -SkipBuild)) {
        throw '-SkipBuild must run unkeyed.'
    }
    if ($null -ne (Invoke-MotifKeyedTest -RepoRoot $root -Configuration Debug -Project 'Alpha' -Filter 'Name~One' -All -System)) {
        throw '-All -System must run unkeyed.'
    }
    if ($null -ne (Invoke-MotifKeyedTest -RepoRoot $root -Configuration Debug -Project @(' , ') -Filter 'Name~One')) {
        throw 'Empty project list must run unkeyed.'
    }
    if ($null -ne (Invoke-MotifKeyedTest -RepoRoot $root -Configuration Debug -Project 'Alpha' -Filter '   ')) {
        throw 'Whitespace filter must run unkeyed.'
    }
    $null = Invoke-KeyedTest -Force
    $forceGiven = Get-Content -LiteralPath "$work/bin-fake/arguments" -Raw
    if ($forceGiven -cnotmatch "--key`n$([regex]::Escape($testKey))`n" -or $forceGiven -match '--reuse-pass') {
        throw "-Force filtered test asked stile: $forceGiven"
    }
    if (-not (Test-Path "$work/saw-test")) { throw '-Force filtered test must run the check.' }
    foreach ($name in 'CI', 'GITHUB_ACTIONS', 'MOTIF_TEST_UNKEYED') {
        [Environment]::SetEnvironmentVariable($name, '1')
        $skipped = Invoke-MotifKeyedTest -RepoRoot $root -Configuration Debug -Project 'Alpha' -Filter 'Name~One'
        Remove-Item -LiteralPath "Env:$name"
        if ($null -ne $skipped) { throw "$name must skip keyed filtered test." }
    }
    if (-not (Invoke-KeyedTest -During 'exit 7') -or $code -ne 7) {
        throw "A failing filtered test must propagate its exit code and keep void (exit $code)."
    }
    if (-not (Invoke-KeyedTest -During "Add-Content '$root/src/Alpha/One.cs' '// more'")) {
        throw 'An edit during a filtered test must void the pass.'
    }
    # Confirm test.ps1 excludes -SkipBuild and other unkeyable modes from keying.
    $realTest = Get-Content -LiteralPath (Join-Path (Split-Path -Parent $PSScriptRoot) 'test.ps1') -Raw
    $guardMatch = [regex]::Match($realTest, '(?s)if \(\$Filter -and \$Project[^\n]+\{\s*\$keyed = Invoke-MotifKeyedTest')
    if (-not $guardMatch.Success) { throw 'test.ps1 Invoke-MotifKeyedTest guard line not found.' }
    foreach ($excluded in '$ciRun', '$SkipBuild', '$Changed', '$PullRequestBase', '$PlanShards', '$RunShard',
        '$HangDump', '$Explain', '$Quarantined', '$ResultsSuffix', '$AllHere') {
        if ($guardMatch.Value -notmatch [regex]::Escape($excluded)) {
            throw "test.ps1 Invoke-MotifKeyedTest guard must exclude $excluded."
        }
    }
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
