Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-True([bool] $Condition, [string] $Message) { if (-not $Condition) { throw $Message } }

# A small repository: Tests.A reaches Mid then Low, Tests.B reaches Other, none reaches Lonely.
$root = Join-Path ([IO.Path]::GetTempPath()) ("MotifAffected-" + [guid]::NewGuid().ToString('N'))
function New-Project([string] $Path, [string[]] $Reference = @(), [bool] $Test = $false) {
    $directory = Join-Path $root (Split-Path -Parent $Path)
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
    $references = ($Reference | ForEach-Object { "<ProjectReference Include=""$_"" />" }) -join ''
    $flag = if ($Test) { '<IsTestProject>true</IsTestProject>' } else { '' }
    Set-Content -LiteralPath (Join-Path $root $Path) "<Project><PropertyGroup>$flag</PropertyGroup><ItemGroup>$references</ItemGroup></Project>"
}
try {
    New-Project 'src/Low/Low.csproj'
    New-Project 'src/Mid/Mid.csproj' @('..\Low\Low.csproj')
    New-Project 'src/Other/Other.csproj'
    New-Project 'src/Lonely/Lonely.csproj'
    New-Project 'tests/Tests.Support/Tests.Support.csproj'
    New-Project 'tests/Tests.A/Tests.A.csproj' @('..\..\src\Mid\Mid.csproj', '..\Tests.Support\Tests.Support.csproj') $true
    New-Project 'tests/Tests.B/Tests.B.csproj' @('..\..\src\Other\Other.csproj') $true
    Set-Content -LiteralPath (Join-Path $root 'Motif.sln') 'tests\Tests.A\Tests.A.csproj tests\Tests.B\Tests.B.csproj'

    function Select-For([string[]] $Files) { & (Join-Path $PSScriptRoot 'Select-AffectedTestProjects.ps1') -RepoRoot $root -ChangedFile $Files 6>$null }

    $d = Select-For @('src/Low/A.cs')
    Assert-True (-not $d.All -and ($d.Projects -join ',') -ceq 'Tests.A') "A change two references down must reach Tests.A only, got: $($d.Projects -join ',')"
    $d = Select-For @('src/Other/B.cs', 'tests/Tests.A/T.cs')
    Assert-True (($d.Projects -join ',') -ceq 'Tests.A,Tests.B') 'A src change and a test-only change must each select their project.'
    $d = Select-For @('tests/Tests.B/Golden/x.json')
    Assert-True (($d.Projects -join ',') -ceq 'Tests.B') 'A test-only change must select that test project.'
    $d = Select-For @('src/Lonely/L.cs')
    Assert-True (-not $d.All -and $d.Projects.Count -eq 0) 'A project no test references selects nothing.'
    $d = Select-For @('docs/readme-notes.md', 'src/Other/B.cs')
    Assert-True (($d.Projects -join ',') -ceq 'Tests.B') 'Prose must be ignored beside code.'

    foreach ($all in 'tests/Tests.Support/Helper.cs', 'tests/Directory.Build.props', 'Directory.Build.props', 'build.ps1', 'tools/x.ps1',
        '.github/workflows/ci.yml', 'global.json', 'docs/adr/0001-x.md', 'profiles/data.json', 'src/Mid/Directory.Build.props', 'src/NoProject/loose.cs') {
        Assert-True ((Select-For @('src/Other/B.cs', $all)).All) "$all must run the whole suite."
    }
    Assert-True ((Select-For @('README.md')).Projects.Count -eq 0 -and -not (Select-For @('README.md')).All) 'Prose alone selects nothing.'

    # The mapping fails closed: no Motif.sln test projects, and a missing base.
    Set-Content -LiteralPath (Join-Path $root 'Motif.sln') ''
    Assert-True ((Select-For @('src/Low/A.cs')).All) 'No test project in the solution must run everything.'
    $d = & (Join-Path $PSScriptRoot 'Select-AffectedTestProjects.ps1') -RepoRoot $root -Base 'no-such-ref' 6>$null
    Assert-True $d.All 'A diff that cannot be read must run everything.'
    Write-Host 'Select-AffectedTestProjects tests passed.'
}
finally { Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue }
