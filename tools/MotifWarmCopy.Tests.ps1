# A copied worktree must build what a from-scratch one would, and leave its donor alone.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'MotifWarmCopy.psm1') -Force

function Assert-True {
    param([bool] $Condition, [string] $Message)
    if (-not $Condition) { throw $Message }
}
function Assert-Match {
    param([string] $Text, [string] $Pattern, [string] $Message)
    if ($Text -notmatch $Pattern) { throw "$Message Got '$Text'." }
}
function Invoke-Git {
    param([string] $Root, [string[]] $Arguments)
    & git -C $Root -c user.name=t -c user.email=t@example.invalid -c commit.gpgsign=false -c core.hooksPath=/dev/null @Arguments | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "git $($Arguments -join ' ') failed" }
}
function Invoke-FixtureBuild {
    param([string] $Root, [switch] $Rebuild, [string] $Analyzers = 'true')
    $output = & dotnet build (Join-Path $Root 'app/App.csproj') "-p:RunAnalyzersDuringBuild=$Analyzers" @(if ($Rebuild) { '--no-incremental' }) -nodeReuse:false -p:UseSharedCompilation=false -v:q -nologo 2>&1
    if ($LASTEXITCODE -ne 0) { throw "fixture build failed in $Root`n$($output -join "`n")" }
}
# What the built program prints, and the library's public types.
function Get-Behaviour {
    param([string] $Root)
    $printed = & dotnet (Join-Path $Root 'bin/Debug/motif.dll')
    $library = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Join-Path $Root 'bin/Debug/Lib.dll')))
    "$printed|$(($library.GetExportedTypes().FullName | Sort-Object) -join ',')"
}
function Get-TreeState {
    param([string] $Root)
    (Get-ChildItem -LiteralPath $Root -Recurse -File -Force | Sort-Object FullName |
        ForEach-Object { "$($_.FullName)|$($_.Length)|$($_.LastWriteTimeUtc.Ticks)" }) -join "`n"
}
function New-Worktree {
    param([string] $Name, [string] $Commit)
    $path = Join-Path $root $Name
    Invoke-Git $main @('worktree', 'add', '--detach', $path, $Commit)
    $path
}

if ($IsWindows) { Write-Host 'Warm copy is off on Windows; nothing to test.'; return }

# RAM where possible: no disk writes, and it cannot reflink, so behaviour cases copy plainly.
$base = if (Test-Path -LiteralPath '/dev/shm' -PathType Container) { '/dev/shm' } else { [IO.Path]::GetTempPath() }
$copy = if ($IsMacOS) { '-c' } else { '--reflink=auto' }
$root = Join-Path $base ('motif-warm-test-' + [guid]::NewGuid().ToString('N'))
$previousOff = $env:MOTIF_NO_WARM_COPY
try {
    $env:MOTIF_NO_WARM_COPY = $null
    $main = Join-Path $root 'main'
    New-Item -ItemType Directory -Force -Path (Join-Path $main 'lib'), (Join-Path $main 'app') | Out-Null
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '../Directory.Build.targets') -Destination $main
    Set-Content (Join-Path $main '.gitignore') "bin/`nobj/"
    # As in this repository: a commit's sha in the assembly info would recompile every project at every commit.
    Set-Content (Join-Path $main 'Directory.Build.props') '<Project><PropertyGroup><EnableSourceControlManagerQueries>false</EnableSourceControlManagerQueries></PropertyGroup></Project>'
    Set-Content (Join-Path $main 'lib/Lib.csproj') @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputPath>../bin/Debug/</OutputPath><AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath></PropertyGroup>
</Project>
'@
    Set-Content (Join-Path $main 'app/App.csproj') @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><AssemblyName>motif</AssemblyName><TargetFramework>net10.0</TargetFramework><OutputPath>../bin/Debug/</OutputPath><AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath></PropertyGroup>
  <ItemGroup><ProjectReference Include="../lib/Lib.csproj" /></ItemGroup>
</Project>
'@
    Set-Content (Join-Path $main 'lib/Value.cs') 'namespace Lib; public static class Value { public static string Get() => "old"; }'
    Set-Content (Join-Path $main 'lib/Gone.cs') 'namespace Lib; public sealed class Gone { }'
    Set-Content (Join-Path $main 'app/Program.cs') 'System.Console.WriteLine(Lib.Value.Get());'
    Set-Content (Join-Path $main '.gitattributes') '* text=auto eol=lf'
    [IO.File]::WriteAllText((Join-Path $main 'lib/rules.json'), "{`n}`n")
    $project = Join-Path $main 'lib/Lib.csproj'
    Set-Content $project ((Get-Content $project -Raw) -replace '</Project>', '<ItemGroup><EmbeddedResource Include="rules.json" LogicalName="rules.json" /></ItemGroup></Project>')
    Invoke-Git $main @('init', '--quiet')
    Invoke-Git $main @('add', '-A')
    Invoke-Git $main @('commit', '--quiet', '-m', 'old')
    $old = "$(& git -C $main rev-parse HEAD)"
    Set-Content (Join-Path $main 'lib/Value.cs') 'namespace Lib; public static class Value { public static string Get() => "new"; }'
    Invoke-Git $main @('commit', '--quiet', '-a', '-m', 'changed')
    $changed = "$(& git -C $main rev-parse HEAD)"
    Remove-Item (Join-Path $main 'lib/Gone.cs')
    Invoke-Git $main @('commit', '--quiet', '-a', '-m', 'removed')
    $removed = "$(& git -C $main rev-parse HEAD)"

    $donor = New-Worktree 'donor' $old
    Invoke-FixtureBuild $donor
    $donorState = Get-TreeState $donor

    # A donor whose build configuration differs comes after one that only has more files to compile.
    $configured = New-Worktree 'configured' $removed
    Set-Content (Join-Path $configured 'Directory.Build.props') '<Project />'
    New-Item -ItemType Directory -Force -Path (Join-Path $configured 'bin/Debug') | Out-Null
    Set-Content (Join-Path $configured 'bin/Debug/motif.dll') 'stand-in'
    $ranked = @(Find-MotifWarmDonor -RepoRoot (New-Worktree 'target' $removed))
    Assert-True ((Split-Path -Leaf $ranked[0].Root) -eq 'donor') "The donor with the same configuration comes first: $($ranked.Root -join ', ')"
    Remove-Item -LiteralPath (Join-Path $configured 'bin') -Recurse -Force

    # A filesystem that cannot clone, and the off switch, leave the worktree cold.
    $cold = New-Worktree 'cold' $old
    if ($base -eq '/dev/shm') {
        Assert-Match (Copy-MotifWarmBuild -RepoRoot $cold) 'skipped \(no reflink' 'A filesystem without reflinks must be skipped.'
        Assert-True (-not (Test-Path (Join-Path $cold 'bin/Debug'))) 'A skipped copy must leave no output.'
    }
    $env:MOTIF_NO_WARM_COPY = '1'
    Assert-Match (Copy-MotifWarmBuild -RepoRoot $cold -Reflink $copy) 'off' 'MOTIF_NO_WARM_COPY=1 must turn the copy off.'
    $env:MOTIF_NO_WARM_COPY = $null

    # A donor with a build running or unfinished is not used.
    New-Item -ItemType Directory -Force -Path (Join-Path $donor 'bin/.cache') | Out-Null
    $lock = [IO.File]::Open((Join-Path $donor 'bin/.cache/run.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
    try { Assert-Match (Copy-MotifWarmBuild -RepoRoot $cold -Reflink $copy) 'no other worktree' 'A donor mid-build must not be used.' }
    finally { $lock.Dispose() }
    Start-MotifBuildMarker -RepoRoot $donor
    Assert-Match (Copy-MotifWarmBuild -RepoRoot $cold -Reflink $copy) 'no other worktree' 'A donor with an unfinished build must not be used.'
    Stop-MotifBuildMarker -RepoRoot $donor
    Remove-Item (Join-Path $donor 'bin/.cache') -Recurse -Force

    # At the donor's commit nothing is compiled again, and the copy is independent of the donor.
    $same = New-Worktree 'same' $old
    $rebuilt = Join-Path $same 'bin/.cache/pre-push-rebuilt'
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $rebuilt) | Out-Null
    Set-Content -LiteralPath $rebuilt 'lib/Lib.csproj'
    $unpublished = {
        param($index)
        if ($index -ne 0) { return }
        $script:early = @('bin/Debug', 'lib/obj', 'app/obj' | Where-Object { Test-Path (Join-Path $same $_) })
        $script:refused = try { $null = Clear-MotifIncompleteWarmCopy -RepoRoot $same; '' } catch { "$_" }
    }
    Assert-Match (Copy-MotifWarmBuild -RepoRoot $same -Reflink $copy -BeforeRename $unpublished) 'from donor \(0 files differ' 'The copy must come from the donor.'
    Assert-True ($early.Count -eq 0) "Nothing may be in place before the copy is ready: $($early -join ', ')"
    Assert-Match $refused 'still being made' 'A copy that is running must not be cleared.'
    $text = @(& grep -rlIF --exclude=*.warm-donor -e $donor -- $same)
    Assert-True ($text.Count -eq 0) "No donor path may be left in copied text files: $($text -join ', ')"
    $global:LASTEXITCODE = 0
    Assert-True (-not (Test-Path -LiteralPath $rebuilt)) 'Copied binaries must be rebuilt again by the pre-push check.'
    $compiled = 'bin/Debug/Lib.dll', 'bin/Debug/motif.dll'
    $before = $compiled | ForEach-Object { [IO.File]::GetLastWriteTimeUtc((Join-Path $same $_)).Ticks }
    Invoke-FixtureBuild $same
    $after = $compiled | ForEach-Object { [IO.File]::GetLastWriteTimeUtc((Join-Path $same $_)).Ticks }
    Assert-True (("$before") -eq ("$after")) 'A copy at the donor''s own commit must compile nothing.'
    Assert-True ((Get-TreeState $donor) -ceq $donorState) 'Copying and building must leave the donor unchanged.'

    # At another commit, changed source is recompiled and a deleted file's type is gone, as from scratch.
    foreach ($case in @(
            @{ Name = 'changed'; Commit = $changed; Seen = '1 files differ, 0 project'; Behaviour = 'new|Lib.Gone,Lib.Value' },
            @{ Name = 'removed'; Commit = $removed; Seen = '2 files differ, 1 project'; Behaviour = 'new|Lib.Value' })) {
        $moved = New-Worktree $case.Name $case.Commit
        # The copies above are usable donors too; this case must come from the one built at the old commit.
        foreach ($other in 'same', 'changed') { if ($other -ne $case.Name -and (Test-Path (Join-Path $root "$other/bin"))) { Remove-Item (Join-Path $root "$other/bin") -Recurse -Force } }
        Assert-Match (Copy-MotifWarmBuild -RepoRoot $moved -Reflink $copy) "from donor \($($case.Seen)" "The copy for '$($case.Name)' must see the change."
        Invoke-FixtureBuild $moved
        $scratch = New-Worktree "$($case.Name)-scratch" $case.Commit
        Invoke-FixtureBuild $scratch
        $expected = Get-Behaviour $scratch
        Assert-True ($expected -ceq $case.Behaviour) "Unexpected from-scratch behaviour '$expected'."
        Assert-True ((Get-Behaviour $moved) -ceq $expected) "A copied build must behave as a from-scratch one: '$(Get-Behaviour $moved)'."
        Add-Content -LiteralPath (Join-Path $moved 'bin/Debug/Lib.dll') -Value 'x'
        Assert-True ((Get-TreeState $donor) -ceq $donorState) 'Writing in the copy must leave the donor unchanged.'
        Remove-Item (Join-Path $moved 'bin'), (Join-Path $scratch 'bin') -Recurse -Force
    }

    # A source the donor edited after building is compiled again in the copy.
    Set-Content (Join-Path $donor 'lib/Value.cs') 'namespace Lib; public static class Value { public static string Get() => "unbuilt"; }'
    $edited = New-Worktree 'edited' $old
    $null = Copy-MotifWarmBuild -RepoRoot $edited -Reflink $copy
    Invoke-FixtureBuild $edited
    Assert-True ((Get-Behaviour $edited) -ceq 'old|Lib.Gone,Lib.Value') "A donor's edit must not reach the copy: '$(Get-Behaviour $edited)'."

    # Git calls a CRLF copy of an LF file unchanged, yet the donor's build embeds its bytes.
    $crlfDonor = New-Worktree 'crlf-donor' $changed
    [IO.File]::WriteAllText((Join-Path $crlfDonor 'lib/rules.json'), "{`r`n}`r`n")
    Invoke-FixtureBuild $crlfDonor
    Assert-True (-not (& git -C $crlfDonor diff --name-only)) 'Git must see no change in the CRLF donor.'
    foreach ($other in Get-ChildItem -LiteralPath $root -Directory) {
        if ($other.Name -ne 'crlf-donor') { Remove-Item (Join-Path $other.FullName 'bin') -Recurse -Force -ErrorAction SilentlyContinue }
    }
    $lf = New-Worktree 'lf' $changed
    Assert-Match (Copy-MotifWarmBuild -RepoRoot $lf -Reflink $copy) 'from crlf-donor' 'The CRLF donor must be the one used.'
    Invoke-FixtureBuild $lf
    $library = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Join-Path $lf 'bin/Debug/Lib.dll')))
    $embedded = [IO.StreamReader]::new($library.GetManifestResourceStream('rules.json')).ReadToEnd()
    Assert-True ($embedded -ceq "{`n}`n") "The copy must embed this worktree's bytes, not the donor's."

    # Nothing is left in the staging folder once the copy is in place.
    Assert-True (-not (Test-Path (Join-Path $lf 'bin/.warm-copy-stage'))) 'A finished copy leaves no staging folder.'

    # Checked out before the donor's build, so a changed file looks older than its outputs.
    Set-Content (Join-Path $main '.editorconfig') "root = true`n[*.cs]`n"
    Set-Content (Join-Path $main 'lib/Unused.cs') 'namespace Lib; internal static class Unused { internal static void Run() { int never = 1; } }'
    Invoke-Git $main @('add', '-A')
    Invoke-Git $main @('commit', '--quiet', '-m', 'configuration')
    $configurationBase = "$(& git -C $main rev-parse HEAD)"
    Set-Content (Join-Path $main 'lib/Value.cs') 'namespace Lib; public static class Value { public static string Get() => "committed"; }'
    Invoke-Git $main @('commit', '--quiet', '-a', '-m', 'committed edit')
    $committed = "$(& git -C $main rev-parse HEAD)"
    $lateDonor = New-Worktree 'late-donor' $configurationBase
    $newValue = { param($at, $value) Set-Content (Join-Path $at 'lib/Value.cs') "namespace Lib; public static class Value { public static string Get() => `"$value`"; }" }
    foreach ($case in @(
            @{ Name = 'uncommitted'; Edit = { param($at) & $newValue $at 'uncommitted' }; Behaviour = 'uncommitted|Lib.Value' },
            @{ Name = 'committed'; Commit = $committed; Behaviour = 'committed|Lib.Value' },
            @{ Name = 'untracked'; Edit = { param($at) Set-Content (Join-Path $at 'lib/.editorconfig') "[*.cs]`ndotnet_diagnostic.CS0219.severity = error" }; Fails = 'CS0219' },
            @{ Name = 'props'; Edit = { param($at) Set-Content (Join-Path $at 'Directory.Build.props') '<Project><PropertyGroup><EnableSourceControlManagerQueries>false</EnableSourceControlManagerQueries><TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup></Project>' }
                Fails = 'CS0219' },
            @{ Name = 'editorconfig'; Edit = { param($at) Add-Content (Join-Path $at '.editorconfig') 'dotnet_diagnostic.CS0219.severity = error' }; Fails = 'CS0219' },
            @{ Name = 'globalconfig'; Edit = { param($at) Set-Content (Join-Path $at '.globalconfig') "is_global = true`ndotnet_diagnostic.CS0219.severity = error" }; Fails = 'CS0219' })) {
        foreach ($other in Get-ChildItem -LiteralPath $root -Directory) {
            Remove-Item (Join-Path $other.FullName 'bin') -Recurse -Force -ErrorAction SilentlyContinue
        }
        $late = New-Worktree "late-$($case.Name)" $(if ($case.ContainsKey('Commit')) { $case.Commit } else { $configurationBase })
        if ($case.ContainsKey('Edit')) { & $case.Edit $late }
        Invoke-FixtureBuild $lateDonor -Rebuild
        Assert-Match (Copy-MotifWarmBuild -RepoRoot $late -Reflink $copy) 'from late-donor' "The '$($case.Name)' copy must come from the late donor."
        if ($case.ContainsKey('Fails')) {
            $failure = try { Invoke-FixtureBuild $late; '' } catch { "$_" }
            Assert-Match $failure $case.Fails "A changed $($case.Name) must be applied by the first build of the copy."
        }
        else {
            Invoke-FixtureBuild $late
            Assert-True ((Get-Behaviour $late) -ceq $case.Behaviour) "The '$($case.Name)' change was not built: '$(Get-Behaviour $late)'."
        }
    }

    # A copy keeps each marker: only outputs built without analyzers are compiled with them again.
    foreach ($other in Get-ChildItem -LiteralPath $root -Directory) {
        Remove-Item (Join-Path $other.FullName 'bin') -Recurse -Force -ErrorAction SilentlyContinue
    }
    foreach ($analyzed in $false, $true) {
        Invoke-FixtureBuild $lateDonor -Rebuild -Analyzers 'false'
        if ($analyzed) {
            Invoke-FixtureBuild $lateDonor
            Invoke-FixtureBuild $lateDonor -Analyzers 'false'
        }
        $marked = New-Worktree "marked-$analyzed" $configurationBase
        Assert-Match (Copy-MotifWarmBuild -RepoRoot $marked -Reflink $copy) 'from late-donor' 'The copy must come from the late donor.'
        $copiedApp = (Get-ChildItem (Join-Path $marked 'app/obj') -Recurse -Filter motif.dll | Where-Object FullName -notmatch '[\\/]ref(int)?[\\/]').FullName
        $before = [IO.File]::GetLastWriteTimeUtc($copiedApp)
        Invoke-FixtureBuild $marked
        Assert-True (([IO.File]::GetLastWriteTimeUtc($copiedApp) -eq $before) -eq $analyzed) `
            "A copy of a build $(if ($analyzed) { 'with' } else { 'without' }) analyzers was compiled wrongly."
        Remove-Item (Join-Path $marked 'bin') -Recurse -Force
    }

    # A configuration file that only the donor has leaves nothing newer behind, and no project owns the root.
    foreach ($other in Get-ChildItem -LiteralPath $root -Directory) {
        Remove-Item (Join-Path $other.FullName 'bin') -Recurse -Force -ErrorAction SilentlyContinue
    }
    $lacking = New-Worktree 'late-lacking' $configurationBase
    Set-Content (Join-Path $lateDonor '.globalconfig') 'is_global = true'
    Invoke-FixtureBuild $lateDonor -Rebuild
    Assert-Match (Copy-MotifWarmBuild -RepoRoot $lacking -Reflink $copy) '2 project\(s\) lost a file' `
        'A configuration file the copy lacks must touch every project below it.'
    Remove-Item -LiteralPath (Join-Path $lateDonor '.globalconfig') -Force

    # A file whose name git would quote must be seen like any other.
    foreach ($other in Get-ChildItem -LiteralPath $root -Directory) {
        Remove-Item (Join-Path $other.FullName 'bin') -Recurse -Force -ErrorAction SilentlyContinue
    }
    $quoted = 'lib/say "hi".txt'
    $tabbed = "lib/tab`there.txt"
    Set-Content -LiteralPath (Join-Path $main $quoted) 'same'
    Set-Content -LiteralPath (Join-Path $main $tabbed) 'same'
    Invoke-Git $main @('add', '-A')
    Invoke-Git $main @('commit', '--quiet', '-m', 'odd names')
    $oddNames = "$(& git -C $main rev-parse HEAD)"
    $oddDonor = New-Worktree 'odd-donor' $oddNames
    $oddTarget = New-Worktree 'odd-target' $oddNames
    Set-Content -LiteralPath (Join-Path $oddTarget $tabbed) 'edited'
    Set-Content -LiteralPath (Join-Path $oddDonor 'lib/only "here".txt') 'donor only'
    $untracked = 'lib/new "one".txt'
    Set-Content -LiteralPath (Join-Path $oddDonor $untracked) 'same'
    Set-Content -LiteralPath (Join-Path $oddTarget $untracked) 'same'
    $past = [DateTime]::UtcNow.AddHours(-1)
    foreach ($name in $quoted, $tabbed, $untracked) { [IO.File]::SetLastWriteTimeUtc((Join-Path $oddDonor $name), $past) }
    Invoke-FixtureBuild $oddDonor
    $started = [DateTime]::UtcNow
    Assert-Match (Copy-MotifWarmBuild -RepoRoot $oddTarget -Reflink $copy) 'from odd-donor .*1 project\(s\) lost a file' `
        'A file the copy lacks must touch its project, whatever its name.'
    foreach ($name in $quoted, $untracked) {
        Assert-True ([IO.File]::GetLastWriteTimeUtc((Join-Path $oddTarget $name)) -eq $past) "An unchanged '$name' takes the donor's time."
    }
    Assert-True ([IO.File]::GetLastWriteTimeUtc((Join-Path $oddTarget $tabbed)) -ge $started) "A changed '$tabbed' must be newer than the outputs."

    # Killed before the first rename, a plain build stays; killed between renames, none of it does.
    foreach ($case in @(@{ At = 0; Kept = $true; Seen = 'never reached' }, @{ At = 1; Kept = $false; Seen = 'partly placed' })) {
        $killed = New-Worktree "killed-$($case.At)" $old
        $script = "Import-Module '$PSScriptRoot/MotifWarmCopy.psm1'; " +
            "Copy-MotifWarmBuild -RepoRoot '$killed' -Reflink '$copy' -BeforeRename { param(`$i) if (`$i -eq $($case.At)) { [Environment]::Exit(9) } }"
        & pwsh -NoProfile -Command $script
        Assert-True ($LASTEXITCODE -eq 9) "The copy must have been stopped at rename $($case.At), not exit $LASTEXITCODE."
        $global:LASTEXITCODE = 0
        Assert-True (Test-Path (Join-Path $killed 'bin/.warm-copy-incomplete')) 'A killed copy leaves its marker.'
        Invoke-FixtureBuild $killed
        Assert-True ((Get-Behaviour $killed) -ceq 'old|Lib.Gone,Lib.Value') "A plain build after a kill must be right: '$(Get-Behaviour $killed)'."
        Assert-Match (Clear-MotifIncompleteWarmCopy -RepoRoot $killed) $case.Seen "Clearing after a kill at rename $($case.At)."
        Assert-True ((Test-Path (Join-Path $killed 'bin/Debug/motif.dll')) -eq $case.Kept) "Output kept must be $($case.Kept) at rename $($case.At)."
        Assert-True (-not (Test-Path (Join-Path $killed 'bin/.warm-copy-stage')) -and
            -not (Test-Path (Join-Path $killed 'bin/.warm-copy-incomplete'))) 'Clearing removes the staged copy and the marker.'
    }
    Write-Host 'Warm copy tests passed.'
}
finally {
    $env:MOTIF_NO_WARM_COPY = $previousOff
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
