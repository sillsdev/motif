<#
  .SYNOPSIS
  Choose the test projects a pull request's diff can affect, from the project reference graph.

  .DESCRIPTION
  A changed file belongs to the nearest project (the closest enclosing folder holding a .csproj). A changed project
  affects every test project that references it, directly or through other projects. Everything else runs the whole
  suite: a file outside a project, a build or tooling file, anything under tests/ that is not one test project's own
  folder (shared test helpers, Directory.Build.props), a project that is not in the graph, or any failure to map. The
  only files that select nothing are the prose files ci.yml's `changes` job also treats as prose.

  Prints the decision and, with -GitHubOutput, writes `projects=<comma list>` (empty means the whole suite) to
  $GITHUB_OUTPUT and the table to $GITHUB_STEP_SUMMARY. The list feeds `test.ps1 -Project`.

  .PARAMETER Base
  The commit the diff starts from (the pull request's base commit). With -Head, `git diff --name-only --no-renames`.

  .PARAMETER Head
  The commit the diff ends at. Defaults to HEAD.

  .PARAMETER ChangedFile
  Changed paths relative to the repository root, instead of asking git. For tests.

  .EXAMPLE
  pwsh tools/Select-AffectedTestProjects.ps1 -Base origin/main
#>
[CmdletBinding()]
param(
    [string] $Base,
    [string] $Head = 'HEAD',
    [string[]] $ChangedFile,
    [string] $RepoRoot = (Split-Path -Parent $PSScriptRoot),
    [switch] $GitHubOutput
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Select-Affected {
    param([string] $Root, [string[]] $Files)

    $everything = { param($reason) [pscustomobject]@{ All = $true; Projects = @(); Reasons = @($reason) } }
    $Root = [IO.Path]::GetFullPath($Root)
    $prefix = $Root.TrimEnd('/', '\') + [IO.Path]::DirectorySeparatorChar

    # Every project in the repository, with its direct references. Build output is excluded by its path below the root: a
    # checkout that itself sits under a folder named bin (the CI test temp folder) must not hide every project.
    $links = [System.Collections.Generic.List[object]]::new()
    $references = @{}
    $folders = @{}
    foreach ($file in Get-ChildItem -LiteralPath $Root -Filter '*.csproj' -File -Recurse |
        Where-Object { [IO.Path]::GetRelativePath($Root, $_.FullName) -notmatch '(^|[\\/])(obj|bin|node_modules)[\\/]' }) {
        $path = [IO.Path]::GetFullPath($file.FullName)
        [xml] $document = [IO.File]::ReadAllText($path)
        $targets = foreach ($node in $document.SelectNodes("//*[local-name()='ProjectReference']")) {
            [IO.Path]::GetFullPath((Join-Path $file.DirectoryName ([string] $node.Include).Replace('\', '/')))
        }
        $references[$path] = @($targets)
        $folders[$file.DirectoryName + [IO.Path]::DirectorySeparatorChar] = $path
        # Files linked in from outside the project folder (top-level items; items inside targets are build output).
        $own = $file.DirectoryName + [IO.Path]::DirectorySeparatorChar
        $itemNames = 'Compile', 'None', 'EmbeddedResource', 'Content', 'AdditionalFiles'
        foreach ($node in $document.SelectNodes("/Project/ItemGroup/*[@Include]") | Where-Object { $itemNames -contains $_.LocalName }) {
            foreach ($include in ([string] $node.Include) -split ';' | Where-Object { $_ }) {
                $text = $include.Replace('$(MSBuildThisFileDirectory)', $own).Replace('\', '/')
                # Package files live outside the repository.
                if ($text.StartsWith('$(NuGetPackageRoot)') -or $text.StartsWith('$(Pkg')) { continue }
                if ($text.Contains('$(') -or $text.Contains('@(')) { throw "cannot resolve the item Include '$include' in $path" }
                $resolved = [IO.Path]::GetFullPath($(if ([IO.Path]::IsPathRooted($text)) { $text } else { Join-Path $own $text })).Replace('\', '/')
                if ($resolved.StartsWith($own.Replace('\', '/'), [StringComparison]::Ordinal) -or
                    -not $resolved.StartsWith($prefix.Replace('\', '/'), [StringComparison]::Ordinal)) { continue }
                $pattern = '^' + ([regex]::Escape($resolved.Substring($prefix.Length)) -replace '\\\*\\\*', '.*' -replace '\\\*', '[^/]*' -replace '\\\?', '[^/]') + '$'
                $links.Add([pscustomobject]@{ Consumer = $path; Pattern = $pattern })
            }
        }
    }

    # The test projects test.ps1 runs: IsTestProject under tests/ and listed in Motif.sln.
    $solution = Get-Content -LiteralPath (Join-Path $Root 'Motif.sln') -Raw
    $testsRoot = (Join-Path $Root 'tests') + [IO.Path]::DirectorySeparatorChar
    $testProjects = @{}
    foreach ($path in $references.Keys) {
        if (-not $path.StartsWith($testsRoot, [StringComparison]::Ordinal)) { continue }
        [xml] $document = [IO.File]::ReadAllText($path)
        $flag = $document.SelectSingleNode("//*[local-name()='IsTestProject']")
        if ($flag -and $flag.InnerText.Trim() -eq 'true' -and
            $solution.Contains([IO.Path]::GetRelativePath($Root, $path).Replace('/', '\'))) {
            $testProjects[$path] = [IO.Path]::GetFileNameWithoutExtension($path)
        }
    }
    if ($testProjects.Count -eq 0) { return & $everything 'no test projects were found' }

    # The prose ci.yml's `changes` job skips. Docs that tests read (docs/adr, docs/testing-*.md) are code.
    $codeDocs = 'docs/adr/*', 'docs/handoff/*', 'docs/diagnostics/*', 'docs/formats/*', 'docs/divergences/*',
        'docs/references/*', 'docs/release-notes/*', 'docs/images/*', 'docs/applied-log.md', 'docs/proposal-contract.md', 'docs/testing-*.md'
    $prose = 'docs/*.md', 'docs/*.png', 'docs/*.jpg', 'docs/*.svg', 'docs/*.pdf', 'site/*.md', 'site/*.png', 'site/*.svg',
        'README.md', '.github/pull_request_template.md', '.github/CODEOWNERS', '.github/ISSUE_TEMPLATE/*', '.claude/*.md'

    $changedProjects = [System.Collections.Generic.HashSet[string]]::new()
    $ignored = 0
    foreach ($relative in $Files | Where-Object { $_ }) {
        $isCodeDoc = @($codeDocs | Where-Object { $relative -like $_ }).Count -gt 0
        $isProse = @($prose | Where-Object { $relative -like $_ }).Count -gt 0
        if ($isProse -and -not $isCodeDoc) { $ignored++; continue }
        $full = [IO.Path]::GetFullPath((Join-Path $Root $relative))
        $owner = $null
        for ($folder = [IO.Path]::GetDirectoryName($full); $folder -and ($folder + [IO.Path]::DirectorySeparatorChar).StartsWith($prefix, [StringComparison]::Ordinal); $folder = [IO.Path]::GetDirectoryName($folder)) {
            $key = $folder + [IO.Path]::DirectorySeparatorChar
            if ($folders.ContainsKey($key)) { $owner = $folders[$key]; break }
        }
        if (-not $owner) { return & $everything "$relative is outside every project (build, tooling or shared file)" }
        # Shared test code feeds every test project, so it is not one project's change.
        if ($owner.StartsWith($testsRoot, [StringComparison]::Ordinal) -and -not $testProjects.ContainsKey($owner)) {
            return & $everything "$relative is shared test code ($([IO.Path]::GetFileNameWithoutExtension($owner)))"
        }
        if ($relative -match '(^|/)(Directory\.[^/]+|global\.json|nuget\.config)$') { return & $everything "$relative changes the build" }
        [void] $changedProjects.Add($owner)
        foreach ($link in $links) { if ($relative -match $link.Pattern) { [void] $changedProjects.Add($link.Consumer) } }
    }

    # Reverse closure: the test projects that reach a changed project through references.
    $selected = [System.Collections.Generic.SortedDictionary[string, string]]::new()
    foreach ($test in $testProjects.Keys) {
        $seen = [System.Collections.Generic.HashSet[string]]::new()
        $queue = [System.Collections.Generic.Queue[string]]::new()
        $queue.Enqueue($test)
        while ($queue.Count -gt 0) {
            $current = $queue.Dequeue()
            if (-not $seen.Add($current)) { continue }
            if ($changedProjects.Contains($current) -and -not $selected.ContainsKey($testProjects[$test])) {
                $selected[$testProjects[$test]] = [IO.Path]::GetFileNameWithoutExtension($current)
            }
            foreach ($next in $references[$current]) { if ($references.ContainsKey($next)) { $queue.Enqueue($next) } }
        }
    }
    $reasons = @($selected.GetEnumerator() | ForEach-Object {
        if ($_.Key -eq $_.Value) { "$($_.Key): its own files changed" } else { "$($_.Key): references changed $($_.Value)" }
    })
    if ($ignored -gt 0) { $reasons += "$ignored prose file(s) ignored" }
    if ($changedProjects.Count -gt 0 -and $selected.Count -eq 0) {
        $reasons += 'changed project(s) ' + (($changedProjects | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) } | Sort-Object) -join ', ') + ' are referenced by no test project'
    }
    [pscustomobject]@{ All = $false; Projects = @($selected.Keys); Reasons = $reasons }
}

try {
    $files = $ChangedFile
    if (-not $files) {
        if (-not $Base) { throw 'Give -Base (or -ChangedFile).' }
        $files = @(& git -C $RepoRoot diff --name-only --no-renames "$Base" "$Head")
        if ($LASTEXITCODE -ne 0) { throw "git diff $Base $Head failed." }
        if ($files.Count -eq 0) { throw "git diff $Base $Head listed no files." }
    }
    $decision = Select-Affected -Root $RepoRoot -Files $files
}
catch {
    $decision = [pscustomobject]@{ All = $true; Projects = @(); Reasons = @("could not map the diff ($($_.Exception.Message)); running everything") }
}

$headline = if ($decision.All) { 'Test projects: ALL (full suite)' } elseif ($decision.Projects.Count -eq 0) { 'Test projects: none affected' } else { 'Test projects: ' + ($decision.Projects -join ', ') }
$lines = @($headline) + @($decision.Reasons | ForEach-Object { "  - $_" })
$lines | Write-Host
if ($GitHubOutput) {
    "projects=$($decision.Projects -join ',')" | Add-Content -LiteralPath $env:GITHUB_OUTPUT
    "all=$($decision.All.ToString().ToLowerInvariant())" | Add-Content -LiteralPath $env:GITHUB_OUTPUT
    @("### Affected test projects", '', "**$headline**", '') + @($decision.Reasons | ForEach-Object { "- $_" }) |
        Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
}
else { $decision }
