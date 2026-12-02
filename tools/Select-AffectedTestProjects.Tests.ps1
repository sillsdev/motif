Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-True([bool] $Condition, [string] $Message) { if (-not $Condition) { throw $Message } }

# A small repository: Tests.A reaches Mid then Low, Tests.B reaches Other, none reaches Lonely.
# The repository sits under a folder named bin, as CI's test temp folder does (bin/t): that must not hide its projects.
$root = Join-Path ([IO.Path]::GetTempPath()) ("MotifAffected-" + [guid]::NewGuid().ToString('N') + '/bin/repo')
function New-Project([string] $Path, [string[]] $Reference = @(), [bool] $Test = $false, [string] $Items = '') {
    $directory = Join-Path $root (Split-Path -Parent $Path)
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
    $references = ($Reference | ForEach-Object { "<ProjectReference Include=""$_"" />" }) -join ''
    $flag = if ($Test) { '<IsTestProject>true</IsTestProject>' } else { '' }
    Set-Content -LiteralPath (Join-Path $root $Path) "<Project><PropertyGroup>$flag</PropertyGroup><ItemGroup>$references$Items</ItemGroup></Project>"
}
try {
    New-Project 'src/Low/Low.csproj'
    New-Project 'src/Mid/Mid.csproj' @('..\Low\Low.csproj')
    New-Project 'src/Other/Other.csproj'
    New-Project 'src/Lonely/Lonely.csproj'
    New-Project 'tests/Tests.Support/Tests.Support.csproj'
    New-Project 'tests/Tests.A/Tests.A.csproj' @('..\..\src\Mid\Mid.csproj', '..\Tests.Support\Tests.Support.csproj') $true
    $links = '<Compile Include="..\Tests.B\Fixtures\*.cs" Link="B\%(Filename)%(Extension)" />' +
        '<EmbeddedResource Include="..\Tests.B\Fixtures\Why\*.json" LogicalName="Why.%(Filename)%(Extension)" />' +
        '<None Include="$(MSBuildThisFileDirectory)..\..\src\Lonely\vectors.json" />' +
        '<Content Include="$(NuGetPackageRoot)/pkg/file.dll" />' + '<Compile Include="Own\*.cs" />'
    New-Project 'tests/Tests.B/Tests.B.csproj' @('..\..\src\Other\Other.csproj') $true
    New-Project 'tests/Tests.C/Tests.C.csproj' @() $true $links
    Set-Content -LiteralPath (Join-Path $root 'Motif.sln') 'tests\Tests.A\Tests.A.csproj tests\Tests.B\Tests.B.csproj tests\Tests.C\Tests.C.csproj'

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

    # Linked files select the linking project: a compiled glob, an embedded glob, a data file.
    $d = Select-For @('tests/Tests.B/Fixtures/Helper.cs')
    Assert-True (($d.Projects -join ',') -ceq 'Tests.B,Tests.C') "A linked Compile glob must select its consumer, got: $($d.Projects -join ',')"
    $d = Select-For @('tests/Tests.B/Fixtures/Why/one.json')
    Assert-True (($d.Projects -join ',') -ceq 'Tests.B,Tests.C') 'A linked EmbeddedResource glob must select its consumer.'
    $d = Select-For @('src/Lonely/vectors.json')
    Assert-True (($d.Projects -join ',') -ceq 'Tests.C') 'A linked None file must select its consumer.'
    Assert-True (($d = Select-For @('tests/Tests.C/Own/x.cs')).Projects -join ',' -ceq 'Tests.C') 'A file inside the project is not a link.'
    Set-Content -LiteralPath (Join-Path $root 'tests/Tests.C/Tests.C.csproj') '<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup><Compile Include="$(Mystery)\x.cs" /></ItemGroup></Project>'
    Assert-True ((Select-For @('src/Other/B.cs')).All) 'An Include that cannot be resolved must run everything.'
    Set-Content -LiteralPath (Join-Path $root 'tests/Tests.C/Tests.C.csproj') '<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>'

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
