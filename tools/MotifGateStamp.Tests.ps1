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
    $env:MOTIF_GATE_STAMPS = $null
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
    Assert-Equal $false (Test-MotifGateStampsEnabled) 'CI uses no stamps.'
    $env:MOTIF_GATE_STAMPS = '1'
    Assert-Equal $true (Test-MotifGateStampsEnabled) 'MOTIF_GATE_STAMPS=1 turns them on in CI.'
    $env:CI = $null
    $env:MOTIF_GATE_STAMPS = '0'
    Assert-Equal $false (Test-MotifGateStampsEnabled) 'MOTIF_GATE_STAMPS=0 turns them off.'
    $env:MOTIF_GATE_STAMPS = $null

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
}
finally {
    $env:MOTIF_GATE_STAMPS = $savedStamps
    $env:CI = $savedCi
    $env:MOTIF_IDLE_CLASS = $savedIdle
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host 'MotifGateStamp tests passed.'
