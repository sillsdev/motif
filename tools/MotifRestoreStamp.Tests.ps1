# Restore stamps written by the build seed (Write-MotifRestoreStamps); no dotnet build, throws on failure.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'MotifGateStamp.psm1') -Force

function Assert-Equal {
    param($Expected, $Actual, [string] $Message)
    if ($Expected -ne $Actual) { throw "$Message Expected '$Expected', got '$Actual'." }
}

# What build.ps1's Invoke-StampedRestore asks: does a restore of this target get skipped?
function Test-RestoreSkipped {
    param([string] $Root, [string] $Target)
    $snapshot = Get-MotifTreeSnapshot -RepoRoot $Root
    $key = Get-MotifRestoreGateKey -Snapshot $snapshot -RelativeTarget $Target
    return (Start-MotifGate -RepoRoot $Root -Name "restore-$($Target -replace '[/\\]', '_')" -Key $key -TreeHash $snapshot.Hash -Peek).Skip
}

$savedStamps = $env:MOTIF_GATE_STAMPS
$savedCi = $env:CI
$root = Join-Path ([IO.Path]::GetTempPath()) ("motif-restore-stamp-test-" + [guid]::NewGuid().ToString('N'))
try {
    New-Item -ItemType Directory -Path $root | Out-Null
    $env:MOTIF_GATE_STAMPS = $null
    $env:CI = $null
    & git -C $root init -q
    $project = Join-Path $root 'tests/T'
    New-Item -ItemType Directory -Path (Join-Path $project 'obj') | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $root 'tests/NoAssets') | Out-Null
    Set-Content -LiteralPath (Join-Path $root 'Motif.sln') -Value 'sln'
    Set-Content -LiteralPath (Join-Path $project 'T.csproj') -Value '<Project><ItemGroup><PackageReference Include="A" Version="1.0.0" /></ItemGroup></Project>'
    Set-Content -LiteralPath (Join-Path $project 'T.cs') -Value 'class T {}'
    Set-Content -LiteralPath (Join-Path $root 'tests/NoAssets/NoAssets.csproj') -Value '<Project />'
    Set-Content -LiteralPath (Join-Path $project 'obj/project.assets.json') -Value '{}'
    Set-Content -LiteralPath (Join-Path $root '.gitignore') -Value "obj/`nbin/"
    & git -C $root add -A
    & git -C $root -c user.name=t -c user.email=t@t commit -q -m init

    Assert-Equal $false (Test-MotifGateStampsEnabled -RepoRoot $root) 'A fresh worktree has gate stamps off.'
    $targets = @('Motif.sln', 'tests/T/T.csproj', 'tests/NoAssets/NoAssets.csproj')
    Assert-Equal 2 (Write-MotifRestoreStamps -RepoRoot $root -RelativeTarget $targets) 'The solution and the project with assets are stamped; the one without is not.'
    Assert-Equal $true (Test-MotifGateStampsEnabled -RepoRoot $root) 'Writing the stamps turns gate stamps on.'

    Assert-Equal $true (Test-RestoreSkipped $root 'Motif.sln') 'Matching inputs skip the solution restore.'
    Assert-Equal $true (Test-RestoreSkipped $root 'tests/T/T.csproj') 'Matching inputs skip the project restore.'
    Assert-Equal $false (Test-RestoreSkipped $root 'tests/NoAssets/NoAssets.csproj') 'A target without assets restores.'

    Add-Content -LiteralPath (Join-Path $project 'T.cs') -Value '// edit'
    Assert-Equal $true (Test-RestoreSkipped $root 'tests/T/T.csproj') 'A source edit is not a restore input.'

    Set-Content -LiteralPath (Join-Path $project 'T.csproj') -Value '<Project><ItemGroup><PackageReference Include="A" Version="2.0.0" /></ItemGroup></Project>'
    Assert-Equal $false (Test-RestoreSkipped $root 'tests/T/T.csproj') 'A changed csproj restores.'
    Assert-Equal $false (Test-RestoreSkipped $root 'Motif.sln') 'A changed csproj restores the solution too.'
    & git -C $root checkout -q -- tests/T/T.csproj
    Assert-Equal $true (Test-RestoreSkipped $root 'tests/T/T.csproj') 'Reverting the csproj skips again.'

    Set-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Value '<Project />'
    Assert-Equal $false (Test-RestoreSkipped $root 'tests/T/T.csproj') 'A new props file restores.'
    Remove-Item -LiteralPath (Join-Path $root 'Directory.Build.props')

    Set-Content -LiteralPath (Join-Path $project 'obj/project.assets.json') -Value '{"changed":1}'
    Assert-Equal $false (Test-RestoreSkipped $root 'tests/T/T.csproj') 'A rewritten assets file restores.'

    $buildText = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '../build.ps1')
    if ($buildText -notmatch 'Get-MotifRestoreGateKey') { throw 'build.ps1 must compute its restore key with Get-MotifRestoreGateKey, the key the seed stamps.' }
}
finally {
    $env:MOTIF_GATE_STAMPS = $savedStamps
    $env:CI = $savedCi
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host 'MotifRestoreStamp tests passed.'
