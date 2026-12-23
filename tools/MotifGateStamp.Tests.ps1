# Tests for MotifGateStamp.psm1 and MotifIdleClass.psm1; throws on failure.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'MotifGateStamp.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'MotifIdleClass.psm1') -Force

function Assert-Equal {
    param($Expected, $Actual, [string] $Message)
    if ($Expected -ne $Actual) { throw "$Message Expected '$Expected', got '$Actual'." }
}

$savedStamps = $env:MOTIF_GATE_STAMPS
$savedCi = $env:CI
$savedIdle = $env:MOTIF_IDLE_CLASS
$root = Join-Path ([IO.Path]::GetTempPath()) ("motif-gate-stamp-test-" + [guid]::NewGuid().ToString('N'))
try {
    New-Item -ItemType Directory -Path $root | Out-Null
    $env:MOTIF_GATE_STAMPS = '1'
    $env:CI = $null
    & git -C $root init -q
    New-Item -ItemType Directory -Path (Join-Path $root 'src'), (Join-Path $root 'bin') | Out-Null
    Set-Content -LiteralPath (Join-Path $root 'src/a.cs') -Value 'class A {}'
    Set-Content -LiteralPath (Join-Path $root 'src/b.cs') -Value 'class B {}'
    Set-Content -LiteralPath (Join-Path $root '.gitignore') -Value 'bin/'
    & git -C $root add -A
    & git -C $root -c user.name=t -c user.email=t@t commit -q -m init

    $one = Get-MotifTreeSnapshot -RepoRoot $root
    Assert-Equal (Get-MotifTreeSnapshot -RepoRoot $root).Hash $one.Hash 'An unchanged tree hashes the same.'

    # A snapshot's newest source time is the listing's, and the analyzer switch is part of a compile's key.
    $held = Get-MotifTreeSnapshot -RepoRoot $root
    Assert-Equal (Get-MotifNewestSourceTicks -RepoRoot $root) (Get-MotifNewestSourceTicks -RepoRoot $root -Snapshot $held) 'One snapshot, the same newest time.'
    (Get-Item -LiteralPath (Join-Path $root 'src/a.cs')).LastWriteTimeUtc = [DateTime]::UtcNow.AddMinutes(1)
    Assert-Equal (Get-MotifNewestSourceTicks -RepoRoot $root) (Get-MotifNewestSourceTicks -RepoRoot $root -Snapshot (Get-MotifTreeSnapshot -RepoRoot $root)) 'A new snapshot sees a touched file.'
    function Get-CompileKey { (Get-MotifCompileGate -RepoRoot $root -Configuration Debug -Target 'Motif.sln' -Snapshot (Get-MotifTreeSnapshot -RepoRoot $root) -Peek).Key }
    $savedAnalyzers = $env:MOTIF_ANALYZERS
    try {
        $env:MOTIF_ANALYZERS = $null
        $without = Get-CompileKey
        $env:MOTIF_ANALYZERS = '1'
        if ((Get-CompileKey) -ceq $without) { throw 'Turning analyzers on must not be answered by a stamp from a build without them.' }
    }
    finally { $env:MOTIF_ANALYZERS = $savedAnalyzers }

    $noMain = Get-MotifGrammarGuardGate -RepoRoot $root -Snapshot $one
    Assert-Equal 'grammar-guard-changed' $noMain.Name 'The grammar-guard gate builds in a checkout with no origin/main (shallow CI clone).'

    # Red/green: a gate passes, is skipped, and runs again once any input changes.
    $key = Get-MotifGateKey -Part @('hygiene', $one.Hash)
    $gate = Start-MotifGate -RepoRoot $root -Name 'hygiene' -Key $key
    Assert-Equal $false $gate.Skip 'A gate with no stamp runs.'
    Complete-MotifGate $gate
    Assert-Equal $true (Start-MotifGate -RepoRoot $root -Name 'hygiene' -Key $key).Skip 'An unchanged tree skips a passed gate.'
    Assert-Equal $false (Start-MotifGate -RepoRoot $root -Name 'hygiene' -Key $key -Force).Skip '-Force runs the gate.'

    Complete-MotifGate (Start-MotifGate -RepoRoot $root -Name 'hygiene' -Key $key)
    Set-Content -LiteralPath (Join-Path $root 'src/a.cs') -Value 'class A { int x; }'
    $edited = Get-MotifTreeSnapshot -RepoRoot $root
    if ($edited.Hash -eq $one.Hash) { throw 'An edited tracked file must change the tree hash.' }
    $editedKey = Get-MotifGateKey -Part @('hygiene', $edited.Hash)
    Assert-Equal $false (Start-MotifGate -RepoRoot $root -Name 'hygiene' -Key $editedKey).Skip 'An edit runs the gate again.'

    Set-Content -LiteralPath (Join-Path $root 'src/a.cs') -Value 'class A {}'
    Assert-Equal $one.Hash (Get-MotifTreeSnapshot -RepoRoot $root).Hash 'Reverting an edit restores the hash.'
    Set-Content -LiteralPath (Join-Path $root 'src/new.cs') -Value 'class N {}'
    if ((Get-MotifTreeSnapshot -RepoRoot $root).Hash -eq $one.Hash) { throw 'An untracked file must change the tree hash.' }
    Remove-Item (Join-Path $root 'src/new.cs')
    Remove-Item (Join-Path $root 'src/b.cs')
    if ((Get-MotifTreeSnapshot -RepoRoot $root).Hash -eq $one.Hash) { throw 'A deleted tracked file must change the tree hash.' }
    Set-Content -LiteralPath (Join-Path $root 'src/b.cs') -Value 'class B {}'

    # A gate that fails has no stamp: Start removes the old one and nothing writes a new one.
    $failing = Start-MotifGate -RepoRoot $root -Name 'hygiene' -Key $editedKey
    Assert-Equal $false $failing.Skip 'The edited tree runs.'
    Assert-Equal $false (Test-Path -LiteralPath $failing.Path) 'A stamp is removed when the gate starts, so a failure leaves none.'
    Assert-Equal $false (Start-MotifGate -RepoRoot $root -Name 'hygiene' -Key $key).Skip 'The old key does not come back after a failed run.'

    # State: an output changed since the pass runs the gate.
    $output = Join-Path $root 'bin/Debug/x.dll'
    New-Item -ItemType Directory -Path (Split-Path $output) | Out-Null
    Set-Content -LiteralPath $output -Value 'v1'
    $state = @(Get-MotifFileState -RepoRoot $root -RelativePath @(Get-MotifOutputAssemblies -RepoRoot $root -Configuration Debug))
    Assert-Equal 1 $state.Count 'The output assembly is recorded.'
    Complete-MotifGate (Start-MotifGate -RepoRoot $root -Name 'compile' -Key 'k') -State $state
    Assert-Equal $true (Start-MotifGate -RepoRoot $root -Name 'compile' -Key 'k').Skip 'Untouched outputs keep the stamp.'
    Set-Content -LiteralPath $output -Value 'version two'
    Assert-Equal $false (Start-MotifGate -RepoRoot $root -Name 'compile' -Key 'k').Skip 'A rebuilt output runs the gate.'
    Complete-MotifGate (Start-MotifGate -RepoRoot $root -Name 'compile' -Key 'k') -State @(Get-MotifFileState -RepoRoot $root -RelativePath @('bin/Debug/x.dll'))
    Remove-Item $output
    Assert-Equal $false (Start-MotifGate -RepoRoot $root -Name 'compile' -Key 'k').Skip 'A missing output runs the gate.'

    # -Peek reads a stamp without consuming it; a stale one still runs the gate.
    $peekKey = Get-MotifGateKey -Part @('peek')
    Complete-MotifGate (Start-MotifGate -RepoRoot $root -Name 'peek' -Key $peekKey)
    Assert-Equal $true (Start-MotifGate -RepoRoot $root -Name 'peek' -Key $peekKey -Peek).Skip 'Peek sees a current stamp.'
    Assert-Equal $false (Start-MotifGate -RepoRoot $root -Name 'peek' -Key 'other' -Peek).Skip 'Peek with another key does not skip.'
    Assert-Equal $true (Start-MotifGate -RepoRoot $root -Name 'peek' -Key $peekKey).Skip 'Peek leaves the stamp in place.'

    # Stamps are off in CI unless asked for, and off when MOTIF_GATE_STAMPS=0.
    $env:CI = 'true'
    $env:MOTIF_GATE_STAMPS = $null
    Assert-Equal $false (Test-MotifGateStampsEnabled -RepoRoot $root) 'CI uses no stamps.'
    $env:MOTIF_GATE_STAMPS = '1'
    Assert-Equal $true (Test-MotifGateStampsEnabled -RepoRoot $root) 'MOTIF_GATE_STAMPS=1 turns them on in CI.'
    $env:CI = $null
    $env:MOTIF_GATE_STAMPS = '0'
    Assert-Equal $false (Test-MotifGateStampsEnabled -RepoRoot $root) 'MOTIF_GATE_STAMPS=0 turns them off.'

    # Unknown callers are strict: no variable and no marker means no stamps.
    $env:MOTIF_GATE_STAMPS = $null
    $markerRoot = Join-Path $root 'marker'
    New-Item -ItemType Directory -Path $markerRoot | Out-Null
    Assert-Equal $false (Test-MotifGateStampsEnabled -RepoRoot $markerRoot) 'No variable and no marker: strict.'
    Assert-Equal $false (Test-MotifGateStampsEnabled) 'No repository root: strict.'
    Enable-MotifGateStamps -RepoRoot $markerRoot
    Assert-Equal $true (Test-MotifGateStampsEnabled -RepoRoot $markerRoot) 'The marker opts the worktree in.'
    $env:MOTIF_GATE_STAMPS = '0'
    Assert-Equal $false (Test-MotifGateStampsEnabled -RepoRoot $markerRoot) 'MOTIF_GATE_STAMPS=0 beats the marker.'
    $env:CI = 'true'; $env:MOTIF_GATE_STAMPS = $null
    Assert-Equal $false (Test-MotifGateStampsEnabled -RepoRoot $markerRoot) 'CI beats the marker.'
    $env:CI = $null; $env:MOTIF_GATE_STAMPS = '1'

    # An edit during the run leaves no stamp, so edit-then-revert reruns the gate.
    $racing = Get-MotifTreeSnapshot -RepoRoot $root
    $racingKey = Get-MotifGateKey -Part @('racing', $racing.Hash)
    $racingGate = Start-MotifGate -RepoRoot $root -Name 'racing' -Key $racingKey -Snapshot $racing
    Set-Content -LiteralPath (Join-Path $root 'src/b.cs') -Value 'class B { int during; }'
    Complete-MotifGate $racingGate
    Set-Content -LiteralPath (Join-Path $root 'src/b.cs') -Value 'class B {}'
    Assert-Equal $false (Start-MotifGate -RepoRoot $root -Name 'racing' -Key $racingKey).Skip 'An edit during the run, then a revert, reruns the gate.'
    $steadyGate = Start-MotifGate -RepoRoot $root -Name 'racing' -Key $racingKey -Snapshot (Get-MotifTreeSnapshot -RepoRoot $root)
    Complete-MotifGate $steadyGate
    Assert-Equal $true (Start-MotifGate -RepoRoot $root -Name 'racing' -Key $racingKey).Skip 'An unchanged tree during the run is stamped.'

    # The snapshot hash moves with the SDK, the intermediate root and ignored .user files.
    $baseHash = (Get-MotifTreeSnapshot -RepoRoot $root).Hash
    $env:MOTIF_PACKAGE_INTERMEDIATE_ROOT = '/elsewhere'
    if ((Get-MotifTreeSnapshot -RepoRoot $root).Hash -eq $baseHash) { throw 'MOTIF_PACKAGE_INTERMEDIATE_ROOT must change the key.' }
    $env:MOTIF_PACKAGE_INTERMEDIATE_ROOT = $null
    Assert-Equal $baseHash (Get-MotifTreeSnapshot -RepoRoot $root).Hash 'Clearing it restores the key.'
    if ((Get-MotifAmbientInputs -RepoRoot $root) -notmatch 'sdk=\S') { throw 'The dotnet SDK version must be in the ambient inputs.' }
    Set-Content -LiteralPath (Join-Path $root '.gitignore') -Value "bin/`n*.user`n"
    & git -C $root add .gitignore
    $ignoredBase = (Get-MotifTreeSnapshot -RepoRoot $root).Hash
    Set-Content -LiteralPath (Join-Path $root 'src/x.csproj.user') -Value '<Project/>'
    if ((Get-MotifTreeSnapshot -RepoRoot $root).Hash -eq $ignoredBase) { throw 'An ignored .csproj.user that MSBuild imports must change the key.' }
    Remove-Item (Join-Path $root 'src/x.csproj.user')
    Assert-Equal $ignoredBase (Get-MotifTreeSnapshot -RepoRoot $root).Hash 'Removing it restores the key.'

    # -SkipBuild staleness: outputs older than a source are refused.
    $dll = Join-Path $root 'bin/Debug/tests/T.dll'
    New-Item -ItemType Directory -Path (Split-Path $dll) -Force | Out-Null
    Set-Content -LiteralPath $dll -Value 'built'
    (Get-Item $dll).LastWriteTimeUtc = [datetime]::UtcNow.AddMinutes(10)
    Assert-Equal 'ok' (& { Assert-MotifBuildOutputsCurrent -RepoRoot $root -Configuration Debug -AssemblyPath @($dll); 'ok' }) 'Outputs newer than the sources pass.'
    (Get-Item (Join-Path $root 'src/a.cs')).LastWriteTimeUtc = [datetime]::UtcNow.AddMinutes(20)
    $refused = ''
    try { Assert-MotifBuildOutputsCurrent -RepoRoot $root -Configuration Debug -AssemblyPath @($dll) } catch { $refused = $_.Exception.Message }
    if ($refused -notlike '*src/a.cs*stale*') { throw "A source newer than the output must be refused, naming it. Got: $refused" }
    $missing = ''
    try { Assert-MotifBuildOutputsCurrent -RepoRoot $root -Configuration Debug -AssemblyPath @((Join-Path $root 'bin/Debug/tests/Nope.dll')) } catch { $missing = $_.Exception.Message }
    if ($missing -notlike '*does not exist*') { throw "A missing assembly must be refused. Got: $missing" }

    # A deleted or renamed source keeps no mtime to compare, so the recorded source set catches it.
    (Get-Item (Join-Path $root 'src/a.cs')).LastWriteTimeUtc = [datetime]::UtcNow.AddMinutes(-30)
    Write-MotifSourceSet -RepoRoot $root
    Assert-Equal 'ok' (& { Assert-MotifBuildOutputsCurrent -RepoRoot $root -Configuration Debug -AssemblyPath @($dll); 'ok' }) 'An unchanged source set passes.'
    Move-Item (Join-Path $root 'src/b.cs') (Join-Path $root 'src/b2.cs')
    (Get-Item (Join-Path $root 'src/b2.cs')).LastWriteTimeUtc = [datetime]::UtcNow.AddMinutes(-30)
    $renamed = ''
    try { Assert-MotifBuildOutputsCurrent -RepoRoot $root -Configuration Debug -AssemblyPath @($dll) } catch { $renamed = $_.Exception.Message }
    if ($renamed -notlike '*added, deleted or renamed*') { throw "A renamed source must be refused. Got: $renamed" }
    Move-Item (Join-Path $root 'src/b2.cs') (Join-Path $root 'src/b.cs')
    Remove-Item (Join-Path $root 'src/a.cs')
    $deletedMessage = ''
    try { Assert-MotifBuildOutputsCurrent -RepoRoot $root -Configuration Debug -AssemblyPath @($dll) } catch { $deletedMessage = $_.Exception.Message }
    if ($deletedMessage -notlike '*added, deleted or renamed*') { throw "A deleted source must be refused. Got: $deletedMessage" }

    # A project is covered by its own compile stamp or by a Motif.sln stamp that builds it, and by nothing stale.
    $covered = Join-Path $root 'vouch'
    New-Item -ItemType Directory -Path (Join-Path $covered 'tests/T'), (Join-Path $covered 'tests/U'), (Join-Path $covered 'src'), (Join-Path $covered 'bin/Debug/tests') | Out-Null
    & git -C $covered init -q
    $solutionLines = @(
        'Project("{A}") = "T", "tests\T\T.csproj", "{1111}"'
        '{1111}.Debug|Any CPU.Build.0 = Debug|Any CPU'
        '{1111}.Release|Any CPU.Build.0 = Release|Any CPU')
    $inputs = @{
        '.gitignore' = 'bin/'; 'Motif.sln' = $solutionLines -join "`n"; 'src/a.cs' = 'class A {}'
        'tests/T/T.csproj' = '<Project/>'; 'tests/U/U.csproj' = '<Project/>'
        'Directory.Build.props' = '<Project/>'; 'Directory.Packages.props' = '<Project/>'
    }
    foreach ($name in $inputs.Keys) { Set-Content -LiteralPath (Join-Path $covered $name) -Value $inputs[$name] }
    function Set-Assembly {
        param([string] $Path, [string] $Text = 'built')
        $full = Join-Path $covered $Path
        New-Item -ItemType Directory -Path (Split-Path $full) -Force | Out-Null
        Set-Content -LiteralPath $full -Value $Text
    }
    function Complete-Build {
        param([string] $Target, [string] $Configuration = 'Debug')
        $gate = Get-MotifCompileGate -RepoRoot $covered -Configuration $Configuration -Target $Target
        Complete-MotifGate $gate -State @(Get-MotifFileState -RepoRoot $covered -RelativePath @(Get-MotifOutputAssemblies -RepoRoot $covered -Configuration $Configuration))
    }
    function Test-Covered {
        param([string] $Name = 'T', [string] $Configuration = 'Debug')
        Test-MotifCompileVouched -RepoRoot $covered -Configuration $Configuration -Target "tests/$Name/$Name.csproj"
    }
    Set-Assembly 'bin/Debug/tests/T.dll'
    Set-Assembly 'bin/Debug/tests/U.dll'
    Assert-Equal $false (Test-Covered) 'No stamp covers nothing.'
    Complete-Build 'Motif.sln'
    Assert-Equal $true (Test-Covered) 'A current Motif.sln stamp covers a project the solution builds.'
    Assert-Equal $true (Test-Covered) 'Asking leaves the stamp in place.'
    Assert-Equal $false (Test-Covered -Name 'U') 'A project the solution does not list is not covered by it.'
    Complete-Build 'tests/U/U.csproj'
    Assert-Equal $true (Test-Covered -Name 'U') 'Its own stamp covers it.'
    Assert-Equal $false (Test-Covered -Configuration Release) 'A Debug build does not cover Release.'
    Set-Assembly 'bin/Release/tests/T.dll'
    Assert-Equal $false (Test-Covered -Configuration Release) 'Release outputs without a Release stamp are not covered.'

    foreach ($changed in 'src/a.cs', 'tests/T/T.csproj', 'Directory.Build.props', 'Directory.Packages.props') {
        Complete-Build 'Motif.sln'
        Set-Content -LiteralPath (Join-Path $covered $changed) -Value "$($inputs[$changed]) "
        Assert-Equal $false (Test-Covered) "A change to $changed after the build is not covered."
        Set-Content -LiteralPath (Join-Path $covered $changed) -Value $inputs[$changed]
    }

    Complete-Build 'Motif.sln'
    Set-Assembly 'bin/Debug/tests/T.dll' 'rebuilt since'
    Assert-Equal $false (Test-Covered) 'An assembly rewritten since the build is not covered.'
    Complete-Build 'Motif.sln'
    Remove-Item (Join-Path $covered 'bin/Debug/tests/U.dll')
    Assert-Equal $false (Test-Covered) 'A missing recorded assembly drops the stamp.'
    Remove-Item (Join-Path $covered 'bin/Debug/tests/T.dll')
    Complete-Build 'Motif.sln'
    Assert-Equal $false (Test-Covered) 'A project whose assembly was never built is not covered.'
    Set-Assembly 'bin/Debug/tests/T.dll'
    Complete-Build 'Motif.sln'
    $null = Get-MotifCompileGate -RepoRoot $covered -Configuration Debug -Target 'Motif.sln' -Force
    Assert-Equal $false (Test-Covered) 'A full build that started and did not pass covers nothing.'
    Set-Content -LiteralPath (Join-Path $covered 'Motif.sln') -Value $solutionLines[0]
    Complete-Build 'Motif.sln'
    Assert-Equal $false (Test-Covered) 'A project the solution lists but does not build is not covered.'

    # Idle class: the environment decides, else /proc/<pid>/stat field 41 == 5.
    $env:MOTIF_IDLE_CLASS = '1'
    Assert-Equal $true (Test-MotifIdleClass) 'MOTIF_IDLE_CLASS=1 declares the idle class.'
    $env:MOTIF_IDLE_CLASS = '0'
    Assert-Equal $false (Test-MotifIdleClass) 'MOTIF_IDLE_CLASS=0 denies it.'
    $env:MOTIF_IDLE_CLASS = $null
    if ($IsLinux) {
        $fields = (1..52 | ForEach-Object { '0' })
        $fields[0] = '123'; $fields[1] = '(a b)'; $fields[2] = 'S'
        $idleStat = Join-Path $root 'stat-idle'
        $normalStat = Join-Path $root 'stat-normal'
        $fields[40] = '5'
        Set-Content -LiteralPath $idleStat -Value ($fields -join ' ')
        $fields[40] = '0'
        Set-Content -LiteralPath $normalStat -Value ($fields -join ' ')
        Assert-Equal $true (Test-MotifIdleClass -StatPath $idleStat) 'Policy 5 is SCHED_IDLE.'
        Assert-Equal $false (Test-MotifIdleClass -StatPath $normalStat) 'Policy 0 is normal.'
    }

    # Each hygiene gate runs again for an edit to a file it reads, and not for any other.
    $hygiene = Join-Path $root 'hygiene-fixture'
    $gates = 'comment-hygiene', 'docs-hygiene', 'test-hygiene'
    $fixture = @('src/a.cs', 'tests/t.cs', 'docs/note.md', 'data/table.json', 'data/picture.png', 'build.ps1', 'nuget.config',
        'tools/CommentHygiene/comment-hygiene.cs', 'tools/DocsHygiene/Check-Docs.ps1', 'tools/TestHygiene/test-hygiene.cs',
        'tools/MotifGateStamp.psm1', 'tools/TestHygiene/Directory.Build.props')
    foreach ($relative in $fixture) {
        $path = Join-Path $hygiene $relative
        New-Item -ItemType Directory -Force -Path (Split-Path $path) | Out-Null
        Set-Content -LiteralPath $path -Value 'one'
    }
    & git -C $hygiene init -q
    function Get-Keys {
        $snapshot = Get-MotifTreeSnapshot -RepoRoot $hygiene
        $keys = @{}
        foreach ($name in $gates) { $keys[$name] = Get-MotifHygieneGateKey -Snapshot $snapshot -Gate $name }
        $keys
    }
    function Assert-Reruns([string] $Relative, [string[]] $Expected, [string] $Value = 'two') {
        $path = Join-Path $hygiene $Relative
        $existed = Test-Path -LiteralPath $path
        $before = Get-Keys
        New-Item -ItemType Directory -Force -Path (Split-Path $path) | Out-Null
        Set-Content -LiteralPath $path -Value $Value
        $after = Get-Keys
        $changed = @($gates | Where-Object { $before[$_] -cne $after[$_] })
        Assert-Equal ($Expected -join ',') ($changed -join ',') "Gates rerun after writing $Relative."
        if ($existed) { Set-Content -LiteralPath $path -Value 'one' } else { Remove-Item -LiteralPath $path }
    }
    Assert-Reruns 'src/a.cs' $gates
    Assert-Reruns 'tests/t.cs' $gates
    Assert-Reruns 'docs/note.md' 'docs-hygiene'
    Assert-Reruns 'docs/new.md' 'comment-hygiene', 'docs-hygiene'
    Assert-Reruns 'data/table.json' 'docs-hygiene'
    Assert-Reruns 'data/picture.png' @()
    Assert-Reruns 'data/new.png' 'docs-hygiene'
    Assert-Reruns 'build.ps1' $gates
    Assert-Reruns 'nuget.config' $gates
    Assert-Reruns 'tools/MotifGateStamp.psm1' $gates
    Assert-Reruns 'tools/CommentHygiene/comment-hygiene.cs' $gates
    Assert-Reruns 'tools/DocsHygiene/Check-Docs.ps1' 'comment-hygiene', 'docs-hygiene'
    Assert-Reruns 'tools/TestHygiene/test-hygiene.cs' $gates
    Assert-Reruns 'tools/TestHygiene/Directory.Build.props' $gates

    # The keys name what each tool reads today. A new read in a tool fails here until its inputs are checked.
    $repository = Split-Path -Parent $PSScriptRoot
    $readCalls = '(File|Directory)(\.|\]::)(Read\w*|Open\w*|Exists|GetFiles|EnumerateFiles)\b|new (FileInfo|DirectoryInfo|StreamReader|FileStream)\b|GetEnvironmentVariable|Process\.Start|\bGet-(Content|ChildItem)\b|\bTest-Path\b|\bgit -C\b|\$env:'
    $expectedReads = @{
        'tools/CommentHygiene/comment-hygiene.cs' = 'Directory.Exists,Directory.Exists,Directory.GetFiles,File.Exists,File.Exists,File.ReadAllLines,File.ReadAllText,File.ReadLines,new DirectoryInfo'
        'tools/DocsHygiene/Check-Docs.ps1' = 'File]::ReadAllText,File]::ReadAllText,File]::ReadAllText,Get-ChildItem,git -C,Test-Path,Test-Path,Test-Path'
        'tools/TestHygiene/test-hygiene.cs' = 'Directory.EnumerateFiles,Directory.Exists,File.Exists,File.ReadAllText,new DirectoryInfo'
    }
    foreach ($tool in $expectedReads.Keys) {
        $source = [IO.File]::ReadAllText((Join-Path $repository $tool))
        # A token quoted in a rule or a comment is not a read.
        if ($tool.EndsWith('.cs')) { $source = $source -replace '"(\\.|[^"\\\r\n])*"|(?m)//.*$', '' }
        $found = @([regex]::Matches($source, $readCalls) | ForEach-Object Value | Sort-Object) -join ','
        $wanted = @($expectedReads[$tool] -split ',' | Sort-Object) -join ','
        Assert-Equal $wanted $found "$tool reads files another way; add any new input to its gate in MotifGateStamp.psm1, then update this list."
    }
    # Every extension the documentation gate reads is part of its key.
    $docsSource = [IO.File]::ReadAllText((Join-Path $repository 'tools/DocsHygiene/Check-Docs.ps1'))
    $listed = [regex]::Match($docsSource, '\$extension -notin @\(([^)]*)\)').Groups[1].Value
    $extensions = @([regex]::Matches($listed, "'(\.\w+)'") | ForEach-Object { $_.Groups[1].Value })
    if ($extensions.Count -eq 0) { throw 'Could not read the extension list of Check-Docs.ps1.' }
    $docsInputs = Get-MotifHygieneInputs -Gate 'docs-hygiene'
    foreach ($extension in $extensions) {
        if ("any/file$extension" -cnotmatch $docsInputs.Content) { throw "Check-Docs.ps1 reads $extension files, which its key lacks." }
    }

    # A write during a gate leaves no stamp, even when undone; a write to a file the gate does not read keeps it.
    Set-Content -LiteralPath (Join-Path $hygiene '.gitignore') -Value 'bin/'
    function Get-Stamped([scriptblock] $During) {
        $snapshot = Get-MotifTreeSnapshot -RepoRoot $hygiene
        $gate = Start-MotifGate -RepoRoot $hygiene -Name 'test-hygiene' -Force -Snapshot $snapshot `
            -Key (Get-MotifHygieneGateKey -Snapshot $snapshot -Gate 'test-hygiene') -Inputs (Get-MotifHygieneInputs -Gate 'test-hygiene')
        & $During
        Complete-MotifGate $gate
        Test-Path -LiteralPath $gate.Path
    }
    $read = Join-Path $hygiene 'src/a.cs'
    Assert-Equal $true (Get-Stamped {}) 'A gate over an untouched tree is stamped.'
    Assert-Equal $false (Get-Stamped { Set-Content -LiteralPath $read -Value 'six' }) 'An edit during the gate leaves no stamp.'
    Set-Content -LiteralPath $read -Value 'one'
    Assert-Equal $false (Get-Stamped {
            Set-Content -LiteralPath $read -Value 'six'
            Set-Content -LiteralPath $read -Value 'one'
        }) 'An edit undone during the gate leaves no stamp.'
    if ($IsLinux) {
        Assert-Equal $false (Get-Stamped {
                $before = (Get-Item -LiteralPath $read).LastWriteTimeUtc
                Set-Content -LiteralPath $read -Value 'six'
                (Get-Item -LiteralPath $read).LastWriteTimeUtc = $before
            }) 'A same-size edit that restores the write time leaves no stamp.'
        Set-Content -LiteralPath $read -Value 'one'
    }
    $added = Join-Path $hygiene 'src/added.cs'
    Assert-Equal $false (Get-Stamped { Set-Content -LiteralPath $added -Value 'new' }) 'A file added during the gate leaves no stamp.'
    Assert-Equal $false (Get-Stamped { Remove-Item -LiteralPath $added }) 'A file removed during the gate leaves no stamp.'
    Assert-Equal $true (Get-Stamped { Set-Content -LiteralPath (Join-Path $hygiene 'data/table.json') -Value 'six' }) 'An edit the gate does not read keeps its stamp.'

    # CI never uses stamps, even in a worktree that opted in.
    Enable-MotifGateStamps -RepoRoot $root
    $env:MOTIF_GATE_STAMPS = $null
    $env:CI = 'true'
    Assert-Equal $false (Test-MotifGateStampsEnabled -RepoRoot $root) 'CI turns stamps off.'
    $env:CI = $null
    Assert-Equal $true (Test-MotifGateStampsEnabled -RepoRoot $root) 'The marker turns stamps on outside CI.'
    $env:MOTIF_GATE_STAMPS = '1'
}
finally {
    $env:MOTIF_GATE_STAMPS = $savedStamps
    $env:CI = $savedCi
    $env:MOTIF_IDLE_CLASS = $savedIdle
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host 'MotifGateStamp tests passed.'
