Set-StrictMode -Version Latest

<#
  .SYNOPSIS
  Stamps that let build.ps1 skip a gate, or the whole build, whose inputs are byte-identical to the inputs of its last pass.

  .DESCRIPTION
  A stamp is written only when its gate passes, and is deleted before the gate runs again, so a gate that failed
  or died never has one. A gate is skipped only when the hash of everything it reads equals the hash stored at
  its last pass, and the output files it was run against still have the size and time recorded then. Any doubt
  (git failing, a file that cannot be hashed, an output gone) runs the gate. Stamps live under bin/.cache and are
  never committed. They are on for a developer's build; CI turns them off unless MOTIF_GATE_STAMPS=1, and
  MOTIF_GATE_STAMPS=0 turns them off anywhere.
#>

function Test-MotifGateStampsEnabled {
    [CmdletBinding()]
    param()
    if ($env:MOTIF_GATE_STAMPS -eq '0') { return $false }
    if ($env:MOTIF_GATE_STAMPS -eq '1') { return $true }
    return $env:CI -notmatch '^(?i:true|1|yes)$'
}

$script:SdkVersions = @{}

# Where projects' globs and includes read from, and the folders in them that hold output.
$script:SourceFolders = '^(src|tests|tools|textediting|profiles|manifest|evals)/'
$script:OutputFolders = '(^|/)(bin|obj|node_modules|__pycache__|\.tmp)/|^evals/results/'

# The ignored files a build can read: under the source folders, and per-user or Directory.* MSBuild files anywhere.
# -Strict is every ignored file but build output, wherever it is (a docs link check reads outside the source folders);
# it follows links and throws on a folder it cannot read.
function Get-MotifIgnoredInputNames {
    param([Parameter(Mandatory)][string] $RepoRoot, [switch] $Strict)

    # --directory names an ignored folder once, so build output is never walked.
    $listed = (& git -C $RepoRoot ls-files -z -o -i --exclude-standard --directory 2>$null) -join ''
    $global:LASTEXITCODE = 0
    $names = foreach ($entry in $listed.Split([char] 0, [StringSplitOptions]::RemoveEmptyEntries)) {
        if (-not $entry.EndsWith('/')) { $entry; continue }
        if ($entry -match $script:OutputFolders -or (-not $Strict -and $entry -notmatch $script:SourceFolders)) { continue }
        $options = [IO.EnumerationOptions]@{ RecurseSubdirectories = $true; AttributesToSkip = [IO.FileAttributes]::ReparsePoint }
        if ($Strict) { $options.AttributesToSkip = 0; $options.IgnoreInaccessible = $false }
        foreach ($file in [IO.Directory]::EnumerateFiles([IO.Path]::Combine($RepoRoot, $entry), '*', $options)) {
            $file.Substring($RepoRoot.TrimEnd('/', '\').Length + 1).Replace('\', '/')
        }
    }
    $names | Where-Object {
        $_ -notmatch $script:OutputFolders -and
        ($Strict -or $_ -match $script:SourceFolders -or $_ -match '(?i)(\.user$|(^|/)Directory\.(Build|Packages)\.[^/]*$)')
    } | Sort-Object -Unique -CaseSensitive
}

<#
  .SYNOPSIS
  A hash of the build inputs git does not list: the SDK that global.json resolves to here, the intermediate-output
  root, ignored per-user MSBuild files, ignored files under the source folders (a project's globs compile and embed
  them), and Directory.Build files in the folders above the repository.
#>
function Get-MotifAmbientInputs {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot)

    if (-not $script:SdkVersions.ContainsKey($RepoRoot)) {
        Push-Location -LiteralPath $RepoRoot
        try { $script:SdkVersions[$RepoRoot] = ([string] (& dotnet --version 2>$null)).Trim() } finally { Pop-Location }
        $global:LASTEXITCODE = 0
    }
    $parts = [Collections.Generic.List[string]]::new()
    $parts.Add("sdk=$($script:SdkVersions[$RepoRoot])")
    $parts.Add("intermediate=$($env:MOTIF_PACKAGE_INTERMEDIATE_ROOT)")
    $named = @(Get-MotifIgnoredInputNames -RepoRoot $RepoRoot)
    $folder = Split-Path -Parent $RepoRoot
    while ($folder) {
        foreach ($leaf in 'Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props') {
            $candidate = Join-Path $folder $leaf
            if ([IO.File]::Exists($candidate)) { $named += $candidate }
        }
        $folder = Split-Path -Parent $folder
    }
    foreach ($name in $named) {
        $full = if ([IO.Path]::IsPathRooted($name)) { $name } else { Join-Path $RepoRoot $name }
        $parts.Add("$name=$((Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash)")
    }
    return ($parts -join "`n")
}

function Get-MotifSha256 {
    param([Parameter(Mandatory)][string] $Text)
    $bytes = [Text.Encoding]::UTF8.GetBytes($Text)
    $digest = [Security.Cryptography.SHA256]::HashData($bytes)
    return [Convert]::ToHexString($digest).ToLowerInvariant()
}

<#
  .SYNOPSIS
  The repository-relative names of the files git tracks or would add, sorted, or $null when git cannot answer.
#>
function Get-MotifTreeNames {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot)

    Push-Location -LiteralPath $RepoRoot
    try {
        $listed = (& git ls-files -z -c -o --exclude-standard 2>$null) -join ''
        if ($LASTEXITCODE -ne 0) { return $null }
        $deletedText = (& git ls-files -z -d 2>$null) -join ''
        if ($LASTEXITCODE -ne 0) { return $null }
        # .NET collections: a pipeline over thousands of names costs about a CPU second.
        $deleted = [Collections.Generic.HashSet[string]]::new($deletedText.Split([char] 0), [StringComparer]::Ordinal)
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $names = [Collections.Generic.List[string]]::new()
        foreach ($name in $listed.Split([char] 0, [StringSplitOptions]::RemoveEmptyEntries)) {
            if (-not $deleted.Contains($name) -and $seen.Add($name)) { $names.Add($name) }
        }
        $names.Sort([StringComparer]::Ordinal)
        return $names
    }
    finally { Pop-Location }
}

<#
  .SYNOPSIS
  One line per named file that any write to it changes, in the order given, or $null when one cannot be read.

  .DESCRIPTION
  Size and last-write time; on Linux also the status-change time, which a tool that restores the last-write
  time cannot set back.
#>
function Get-MotifWriteMarks {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][AllowEmptyCollection()][string[]] $Name)

    if ($Name.Count -eq 0) { return , @() }
    if ($IsLinux) {
        Push-Location -LiteralPath $RepoRoot
        try {
            $marks = @($Name | & xargs -d '\n' stat -L -c '%s|%.9Y|%.9Z' -- 2>$null)
            $failed = $LASTEXITCODE -ne 0
            $global:LASTEXITCODE = 0
        }
        finally { Pop-Location }
        if ($failed -or $marks.Count -ne $Name.Count) { return $null }
        return , $marks
    }
    $marks = [string[]]::new($Name.Count)
    for ($index = 0; $index -lt $Name.Count; $index++) {
        $info = [IO.FileInfo]::new([IO.Path]::Combine($RepoRoot, $Name[$index]))
        if (-not $info.Exists) { return $null }
        $marks[$index] = "$($info.Length)|$($info.LastWriteTimeUtc.Ticks)"
    }
    return , $marks
}

<#
  .SYNOPSIS
  The git blob hash of every file in the working tree that git tracks or would add (edits included), or $null.

  .DESCRIPTION
  Tracked files plus untracked files git does not ignore, minus tracked files deleted from disk. `git
  hash-object` reads each file's current content, so an uncommitted edit changes the hash exactly as a commit
  would. Each file's write mark is read before its content, so Test-MotifSnapshotCurrent sees any later write.
  Returns $null when git cannot answer, so the caller runs its gate.
#>
function Get-MotifTreeSnapshot {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot)

    $names = @(Get-MotifTreeNames -RepoRoot $RepoRoot)
    if ($names.Count -eq 0 -or $null -eq $names[0]) { return $null }
    $marks = Get-MotifWriteMarks -RepoRoot $RepoRoot -Name $names
    if ($null -eq $marks) { return $null }
    Push-Location -LiteralPath $RepoRoot
    try {
        $hashes = @($names | & git hash-object --stdin-paths 2>$null)
        if ($LASTEXITCODE -ne 0 -or $hashes.Count -ne $names.Count) { return $null }
    }
    finally { Pop-Location }
    $files = [ordered]@{}
    $written = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
    $builder = [Text.StringBuilder]::new()
    for ($index = 0; $index -lt $names.Count; $index++) {
        $files[$names[$index]] = $hashes[$index]
        $written[$names[$index]] = $marks[$index]
        [void] $builder.Append($names[$index]).Append("`0").Append($hashes[$index]).Append("`n")
    }
    $ambient = Get-MotifAmbientInputs -RepoRoot $RepoRoot
    return [pscustomobject]@{ Root = $RepoRoot; Files = $files; Marks = $written; Ambient = Get-MotifSha256 $ambient; Hash = Get-MotifSha256 ($builder.ToString() + "`nambient=$ambient") }
}

<#
  .SYNOPSIS
  Whether nothing a gate reads was written, added or removed since the snapshot, without hashing the files again.

  .DESCRIPTION
  -Inputs is Get-MotifHygieneInputs' patterns; without it every file is one of the gate's inputs. A write that is
  later reverted still counts, because the gate may have read the file in between.
#>
function Test-MotifSnapshotCurrent {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)] $Snapshot, $Inputs)

    $content = if ($Inputs) { $Inputs.Content } else { '' }
    $named = if ($Inputs -and $Inputs.Names) { $Inputs.Names } else { $content }
    $now = @(Get-MotifTreeNames -RepoRoot $RepoRoot)
    if ($now.Count -eq 0 -or $null -eq $now[0]) { return $false }
    $listed = foreach ($name in $now) { if ($name -cmatch $content -or $name -cmatch $named) { $name } }
    $then = foreach ($name in $Snapshot.Files.Keys) { if ($name -cmatch $content -or $name -cmatch $named) { $name } }
    if ((@($listed) -join "`0") -cne (@($then) -join "`0")) { return $false }
    $read = @(foreach ($name in $then) { if ($name -cmatch $content) { $name } })
    $marks = Get-MotifWriteMarks -RepoRoot $RepoRoot -Name $read
    if ($null -eq $marks) { return $false }
    for ($index = 0; $index -lt $read.Count; $index++) {
        if ($marks[$index] -cne $Snapshot.Marks[$read[$index]]) { return $false }
    }
    return (Get-MotifSha256 (Get-MotifAmbientInputs -RepoRoot $RepoRoot)) -ceq $Snapshot.Ambient
}

<#
  .SYNOPSIS
  The hash of the snapshot's files whose repository-relative path matches the pattern.

  .DESCRIPTION
  A path that matches only -NamePattern adds its name and not its content, for a reader that only asks whether
  the file is there.
#>
function Get-MotifSubsetHash {
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Snapshot, [Parameter(Mandatory)][string] $Pattern, [string] $NamePattern)

    $builder = [Text.StringBuilder]::new()
    foreach ($name in $Snapshot.Files.Keys) {
        if ($name -cmatch $Pattern) { [void] $builder.Append($name).Append("`0").Append($Snapshot.Files[$name]).Append("`n") }
        elseif ($NamePattern -and $name -cmatch $NamePattern) { [void] $builder.Append($name).Append("`n") }
    }
    return Get-MotifSha256 $builder.ToString()
}

# What every hygiene gate runs from, besides what it scans: its callers, their modules and the SDK's config files.
$script:HygieneRunner = '^build\.ps1$|^tools/[^/]*\.(ps1|psm1)$|^Motif\.sln$|(^|/)(global\.json|nuget\.config|\.editorconfig|Directory\.[^/]*|[^/]*\.(rsp|globalconfig))$'

# The files each hygiene gate reads. A tool that starts reading something else must add it here.
$script:HygieneInputs = @{
    'comment-hygiene' = @{
        Content = '^(src|tests|tools)/.*\.(cs|csproj|props|targets)$|^tools/.*\.ps1$|^[^/]*\.(ps1|csproj|props|targets)$'
        Names = '\.md$' # a comment's Markdown path is only checked to exist
    }
    'docs-hygiene' = @{
        Content = '\.(md|cs|ps1|psm1|json|mjs|ts|yml|yaml|props|targets|csproj|tsv|txt|sh|xml|axaml|astro|toml)$|^tools/DocsHygiene/'
        Names = '.' # a Markdown link may name any file
    }
    'test-hygiene' = @{
        Content = '^(src|tests|tools)/.*\.cs$|^tools/TestHygiene/'
        Names = $null
    }
}

# The content and name patterns of one hygiene gate's inputs, matched without regard to case.
function Get-MotifHygieneInputs {
    [CmdletBinding()]
    param([Parameter(Mandatory)][ValidateSet('comment-hygiene', 'docs-hygiene', 'test-hygiene')][string] $Gate)

    $entry = $script:HygieneInputs[$Gate]
    [pscustomobject]@{
        Content = "(?i)($($entry.Content)|$($script:HygieneRunner))"
        Names = if ($entry.Names) { "(?i)($($entry.Names))" } else { $null }
    }
}

# A hygiene gate's key: the files it reads and the ambient build inputs, so no other edit runs it again.
function Get-MotifHygieneGateKey {
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Snapshot, [Parameter(Mandatory)][string] $Gate)

    $inputs = Get-MotifHygieneInputs -Gate $Gate
    $hash = Get-MotifSubsetHash -Snapshot $Snapshot -Pattern $inputs.Content -NamePattern $inputs.Names
    return Get-MotifGateKey -Part @($Gate, $hash, $Snapshot.Ambient)
}

# One key from the parts that, with the tree hash, decide a gate's verdict.
function Get-MotifGateKey {
    [CmdletBinding()]
    param([Parameter(Mandatory)][AllowEmptyString()][AllowNull()][string[]] $Part)
    return Get-MotifSha256 ($Part -join "`n")
}

<#
  .SYNOPSIS
  The restore gate's key for one restore target: the hash of every csproj, props, targets and NuGet file, the target,
  the NuGet environment and the ambient build inputs. Source edits, and files no restore reads, are not in it.
#>
function Get-MotifRestoreGateKey {
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Snapshot, [Parameter(Mandatory)][string] $RelativeTarget, [string] $Switches)

    if (-not $PSBoundParameters.ContainsKey('Switches')) { $Switches = Get-MotifEnvironmentSwitches -Snapshot $Snapshot }
    $restoreInputsHash = Get-MotifSubsetHash -Snapshot $Snapshot -Pattern '(?i)(\.(csproj|props|targets)|(^|/)(nuget\.config|global\.json|packages\.lock\.json))$'
    $profileRoot = $env:USERPROFILE
    if ([string]::IsNullOrWhiteSpace($profileRoot)) { $profileRoot = $env:HOME }
    if ([string]::IsNullOrWhiteSpace($profileRoot)) { $profileRoot = [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile) }
    $userNuGetConfig = Join-Path $profileRoot '.nuget/NuGet/NuGet.Config'
    $userNuGetHash = if (Test-Path -LiteralPath $userNuGetConfig -PathType Leaf) { (Get-FileHash -LiteralPath $userNuGetConfig).Hash } else { '' }
    return Get-MotifGateKey -Part @('restore', $restoreInputsHash, $RelativeTarget, $env:NUGET_PACKAGES, $userNuGetHash, $Snapshot.Ambient, $Switches)
}

# Size and last-write ticks of the named files, as "relative|size|ticks" lines; a missing file has no line.
function Get-MotifFileState {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][AllowEmptyCollection()][string[]] $RelativePath)

    foreach ($relative in $RelativePath) {
        $info = [IO.FileInfo]::new([IO.Path]::Combine($RepoRoot, $relative))
        if ($info.Exists) { '{0}|{1}|{2}' -f $relative, $info.Length, $info.LastWriteTimeUtc.Ticks }
    }
}

# Every file a build leaves in bin/<Configuration>; test.ps1's results and plan are not the build's.
function Get-MotifOutputFiles {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][string] $Configuration)

    $full = [IO.Path]::Combine($RepoRoot, 'bin', $Configuration)
    if (-not [IO.Directory]::Exists($full)) { return }
    foreach ($file in [IO.Directory]::EnumerateFiles($full, '*', [IO.SearchOption]::AllDirectories)) {
        $relative = $file.Substring($full.Length + 1).Replace('\', '/')
        if ($relative -notmatch '^(test-results[^/]*/|test-run-plan\.json$)') { "bin/$Configuration/$relative" }
    }
}

# The restore result of every project: its obj/project.assets.json and the NuGet imports beside it.
function Get-MotifAssetsFiles {
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Snapshot)
    foreach ($name in $Snapshot.Files.Keys) {
        if ($name -cmatch '\.csproj$') {
            $directory = [IO.Path]::GetDirectoryName($name)
            $obj = if ($directory) { "$directory/obj" -replace '\\', '/' } else { 'obj' }
            $project = [IO.Path]::GetFileName($name)
            "$obj/project.assets.json", "$obj/$project.nuget.g.props", "$obj/$project.nuget.g.targets"
        }
    }
}

<#
  .SYNOPSIS
  Opens a gate: returns Skip=$true when its stamp is current, otherwise removes the stamp so only a pass can write one.
#>
function Start-MotifGate {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][string] $Name,
        [string] $Key,
        [switch] $Force,
        [switch] $Peek,
        $Snapshot,
        $Inputs
    )

    $enabled = Test-MotifGateStampsEnabled
    $directory = Join-Path $RepoRoot 'bin/.cache/gate-stamps'
    $path = Join-Path $directory ($Name -replace '[^A-Za-z0-9._-]', '_')
    $gate = [pscustomobject]@{ Name = $Name; Key = $Key; Path = $path; Enabled = $enabled; Skip = $false; RepoRoot = $RepoRoot; Snapshot = $Snapshot; Inputs = $Inputs }
    if (-not $enabled) { return $gate }

    if (-not $Force -and $Key -and [IO.File]::Exists($path)) {
        try {
            $stamp = [IO.File]::ReadAllText($path) | ConvertFrom-Json
            if ($stamp.key -ceq $Key) {
                $current = @(Get-MotifFileState -RepoRoot $RepoRoot -RelativePath @($stamp.state | ForEach-Object { ($_ -split '\|')[0] }))
                $recorded = @($stamp.state)
                $same = ($current -join "`n") -ceq ($recorded -join "`n")
                if ($same) {
                    $gate.Skip = $true
                    return $gate
                }
            }
        }
        catch { }
    }
    if (-not $Peek) { Remove-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue }
    return $gate
}

# MSBuild reads any environment variable as a property. These are the ones that can change what it makes, beside
# those the repository's own project files name and every MOTIF_ one that is not about running tests or sizing.
$script:MSBuildSwitches = @('CI', 'Configuration', 'Platform', 'Version', 'VersionPrefix', 'VersionSuffix', 'AssemblyVersion',
    'FileVersion', 'InformationalVersion', 'SourceRevisionId', 'DefineConstants', 'TreatWarningsAsErrors', 'WarningLevel',
    'LangVersion', 'Nullable', 'Optimize', 'DebugType', 'Deterministic', 'ContinuousIntegrationBuild', 'RuntimeIdentifier',
    'SelfContained', 'RunAnalyzers', 'RunAnalyzersDuringBuild', 'DirectoryBuildPropsPath', 'DirectoryBuildTargetsPath',
    'CustomBeforeMicrosoftCommonTargets', 'CustomAfterMicrosoftCommonTargets', 'DOTNET_ROOT', 'LOCAL_NUGET_REPO',
    'EnforceCodeStyleInBuild', 'RestoreSources', 'MSBuildSDKsPath')
$script:RunOnlySwitches = '^MOTIF_(TEST_|WORKTREE_|GATE_|DEVELOPER_|PREPUSH_UNKEYED$|BUILD_NODES$|IDLE_CLASS$)'

# The names MSBuild can take from the environment: the usual switches and every property a project file names.
function Get-MotifBuildPropertyNames {
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Snapshot)

    if (-not $Snapshot.PSObject.Properties['ReferencedNames']) {
        $referenced = [Collections.Generic.HashSet[string]]::new([string[]] $script:MSBuildSwitches, [StringComparer]::OrdinalIgnoreCase)
        foreach ($name in $Snapshot.Files.Keys) {
            if ($name -notmatch '\.(props|targets|csproj)$') { continue }
            foreach ($match in [regex]::Matches([IO.File]::ReadAllText([IO.Path]::Combine($Snapshot.Root, $name)), '\$\(([A-Za-z_]\w*)\)')) {
                [void] $referenced.Add($match.Groups[1].Value)
            }
        }
        $Snapshot | Add-Member -NotePropertyName ReferencedNames -NotePropertyValue $referenced
    }
    return , $Snapshot.ReferencedNames
}

# The environment a build reads, with the size and time of the files that three of those variables name.
function Get-MotifEnvironmentSwitches {
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Snapshot)

    $referenced = Get-MotifBuildPropertyNames -Snapshot $Snapshot
    $lines = foreach ($entry in Get-ChildItem Env:) {
        $name = $entry.Name
        if ($name -notmatch $script:RunOnlySwitches -and ($name -match '^MOTIF_' -or $referenced.Contains($name))) {
            "$name=$($entry.Value)"
        }
    }
    $named = foreach ($path in $env:MOTIF_PANGLOSS_EXE, $env:MOTIF_SIL_ICU_STAGE, $env:LOCAL_NUGET_REPO) {
        if ([string]::IsNullOrWhiteSpace($path)) { continue }
        $files = if ([IO.Directory]::Exists($path)) { [IO.Directory]::GetFiles($path, '*', [IO.SearchOption]::AllDirectories) } else { @($path) }
        foreach ($file in $files) {
            $info = [IO.FileInfo]::new($file)
            if ($info.Exists) { "$file|$($info.Length)|$($info.LastWriteTimeUtc.Ticks)" }
        }
    }
    return (@($lines | Sort-Object) + @($named | Sort-Object)) -join "`n"
}

# What decides a compile, beside its target.
function Get-MotifCompileInputs {
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)] $Snapshot, [Parameter(Mandatory)][string] $Configuration,
        [string] $Switches)

    if (-not $PSBoundParameters.ContainsKey('Switches')) { $Switches = Get-MotifEnvironmentSwitches -Snapshot $Snapshot }
    $Snapshot.Hash
    $Configuration
    "newest=$(Get-MotifNewestSourceTicks -RepoRoot $RepoRoot -Snapshot $Snapshot)"
    # Only these builds write the commit into their version.
    if ($Configuration -eq 'Release' -or $env:MOTIF_DEBUG_SOURCE_SHA -or $env:CI) { "head=$(& git -C $RepoRoot rev-parse HEAD 2>$null)" }
    $Switches
}

<#
  .SYNOPSIS
  The gate of a whole build.ps1 run: skipped when nothing any of its gates or its compile reads has changed.

  .DESCRIPTION
  -Parameter holds the script's switches. The merge-base with origin/main is what the grammar-data guard compares against.
#>
function Get-MotifBuildGate {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][string] $Configuration,
        [Parameter(Mandatory)][string[]] $Target,
        [string[]] $Parameter = @(),
        $Snapshot,
        [switch] $Force
    )

    $targets = @($Target | ForEach-Object { [IO.Path]::GetRelativePath($RepoRoot, $_) -replace '\\', '/' }) -join ','
    $identity = (@($Configuration, $targets) + $Parameter) -join '|'
    $key = if ($Snapshot) {
        $mergeBase = "$(& git -C $RepoRoot merge-base HEAD origin/main 2>$null)".Trim()
        $global:LASTEXITCODE = 0
        $switches = Get-MotifEnvironmentSwitches -Snapshot $Snapshot
        Get-MotifGateKey -Part (@('build', $identity, "base=$mergeBase",
                (Get-MotifRestoreGateKey -Snapshot $Snapshot -RelativeTarget $targets -Switches $switches)) +
            @(Get-MotifCompileInputs -RepoRoot $RepoRoot -Snapshot $Snapshot -Configuration $Configuration -Switches $switches))
    }
    $name = "build-$Configuration-$((Get-MotifSha256 $identity).Substring(0, 12))"
    Start-MotifGate -RepoRoot $RepoRoot -Name $name -Key $key -Force:$Force -Snapshot $Snapshot
}

# The files a whole build leaves, whose size and time its stamp records.
function Get-MotifBuildState {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][string] $Configuration, [Parameter(Mandatory)] $Snapshot)

    Get-MotifFileState -RepoRoot $RepoRoot -RelativePath (@(Get-MotifOutputFiles -RepoRoot $RepoRoot -Configuration $Configuration) +
        @(Get-MotifAssetsFiles -Snapshot $Snapshot))
}

<#
  .SYNOPSIS
  The compile gate of one target (a repository-relative project path or Motif.sln), shared by build.ps1 and test.ps1.

  .DESCRIPTION
  The key holds the tree hash and the newest source time, so a touched source recompiles. -Peek reads the stamp
  without removing it, which is how test.ps1 -SkipBuild asks whether build.ps1 already vouched for the binaries.
#>
function Get-MotifCompileGate {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][string] $Configuration,
        [Parameter(Mandatory)][string] $Target,
        $Snapshot,
        [switch] $Force,
        [switch] $Peek
    )

    if ($null -eq $Snapshot) { $Snapshot = Get-MotifTreeSnapshot -RepoRoot $RepoRoot }
    $key = if ($Snapshot) {
        Get-MotifGateKey -Part (@('compile', $Target) + @(Get-MotifCompileInputs -RepoRoot $RepoRoot -Snapshot $Snapshot -Configuration $Configuration))
    }
    Start-MotifGate -RepoRoot $RepoRoot -Name "compile-$($Target -replace '[/\\]', '_')-$Configuration" -Key $key -Force:$Force -Peek:$Peek -Snapshot $Snapshot
}

<#
  .SYNOPSIS
  Why a Motif.sln build in this configuration would not compile the project, or $null when it would.

  .DESCRIPTION
  -Target is the repository-relative project path. MSBuild skips a project with no Build.0 line and still exits 0.
#>
function Get-MotifSolutionBuildProblem {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][string] $Configuration,
        [Parameter(Mandatory)][string] $Target
    )

    $solutionPath = Join-Path $RepoRoot 'Motif.sln'
    $solution = if ([IO.File]::Exists($solutionPath)) { [IO.File]::ReadAllText($solutionPath) } else { '' }
    $entry = '"' + [regex]::Escape($Target.Replace('/', '\')) + '", "(\{[^}]+\})"'
    if ($solution -notmatch $entry) { return "$Target is not in Motif.sln; add it to Motif.sln." }
    if (-not $solution.Contains("$($Matches[1]).$Configuration|Any CPU.Build.0 = $Configuration|")) {
        return "Motif.sln does not build $Target in $Configuration; add its '$Configuration|Any CPU.Build.0' line."
    }
}

<#
  .SYNOPSIS
  True when a current compile stamp covers one built project: its own, or that of a Motif.sln that builds it.

  .DESCRIPTION
  -Target is the repository-relative project path. A project whose assembly is missing is never covered.
#>
function Test-MotifCompileVouched {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][string] $Configuration,
        [Parameter(Mandatory)][string] $Target,
        $Snapshot
    )

    $folder = if ($Target -like 'tests/*') { "bin/$Configuration/tests" } else { "bin/$Configuration" }
    $assembly = "$folder/$([IO.Path]::GetFileNameWithoutExtension($Target)).dll"
    if (-not [IO.File]::Exists((Join-Path $RepoRoot $assembly))) { return $false }
    if ($null -eq $Snapshot) { $Snapshot = Get-MotifTreeSnapshot -RepoRoot $RepoRoot }
    $arguments = @{ RepoRoot = $RepoRoot; Configuration = $Configuration; Snapshot = $Snapshot; Peek = $true }
    if ((Get-MotifCompileGate @arguments -Target $Target).Skip) { return $true }

    if (Get-MotifSolutionBuildProblem -RepoRoot $RepoRoot -Configuration $Configuration -Target $Target) { return $false }
    return (Get-MotifCompileGate @arguments -Target 'Motif.sln').Skip
}

<#
  .SYNOPSIS
  Compiles the targets that no compile stamp covers with one `dotnet build`, and stamps them only when it passes.

  .DESCRIPTION
  Several targets build through a solution filter over Motif.sln, written to bin/.cache/build-targets.slnf: a
  build per target walks the project graph they share again each time. The caller holds the worktree lock, so
  nothing else writes that file. LASTEXITCODE is the build's, or 0 when nothing needed building, or 1 when
  Motif.sln would not compile one of the targets.

  .PARAMETER OnSkip
  Called with the name of each target a stamp covers.

  .PARAMETER OnStart
  Called once before the build, with the names of the targets it builds.
#>
function Invoke-MotifStampedCompile {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][string] $Configuration,
        [Parameter(Mandatory)][string[]] $Target,
        $Snapshot,
        [switch] $Force,
        [string[]] $BuildArgument = @(),
        [scriptblock] $OnSkip = {},
        [scriptblock] $OnStart = {}
    )

    $gates = [ordered]@{}
    $names = @()
    foreach ($path in $Target) {
        $relative = [IO.Path]::GetRelativePath($RepoRoot, $path) -replace '\\', '/'
        $name = if ($relative -eq 'Motif.sln') { $relative } else { [IO.Path]::GetFileNameWithoutExtension($relative) }
        # A current Motif.sln stamp covers its projects; ask first, as opening a gate drops its stamp.
        if (-not $Force -and $relative -ne 'Motif.sln' -and
            (Test-MotifCompileVouched -RepoRoot $RepoRoot -Configuration $Configuration -Target $relative -Snapshot $Snapshot)) {
            & $OnSkip $name; continue
        }
        $gate = Get-MotifCompileGate -RepoRoot $RepoRoot -Configuration $Configuration -Target $relative -Snapshot $Snapshot -Force:$Force
        if ($gate.Skip) { & $OnSkip $name; continue }
        $gates[$relative] = $gate
        $names += $name
    }
    $global:LASTEXITCODE = 0
    if ($gates.Count -eq 0) { return }
    $toBuild = Join-Path $RepoRoot @($gates.Keys)[0]
    if ($gates.Count -gt 1) {
        $problems = @($gates.Keys | ForEach-Object { Get-MotifSolutionBuildProblem -RepoRoot $RepoRoot -Configuration $Configuration -Target $_ })
        if ($problems.Count -gt 0) {
            Write-Host ''
            $problems | ForEach-Object { Write-Host "Build failed: $_" -ForegroundColor Red }
            $global:LASTEXITCODE = 1
            return
        }
        $toBuild = Join-Path $RepoRoot 'bin/.cache/build-targets.slnf'
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $toBuild) | Out-Null
        # MSBuild matches a filter's entry against the solution's own spelling of the path, which uses backslashes.
        $filter = @{ solution = @{ path = '../../Motif.sln'; projects = @($gates.Keys | ForEach-Object { $_.Replace('/', '\') }) } }
        [IO.File]::WriteAllText($toBuild, ($filter | ConvertTo-Json -Depth 4))
    }
    if ($toBuild.EndsWith('.sln', [StringComparison]::OrdinalIgnoreCase) -or
        $toBuild.EndsWith('.slnf', [StringComparison]::OrdinalIgnoreCase)) {
        # A solution build builds a reference the solution does not list (textediting) in its default
        # configuration, Debug, unless this is false.
        $BuildArgument += '-p:ShouldUnsetParentConfigurationAndPlatform=false'
    }
    & $OnStart ($names -join ', ')
    & dotnet build $toBuild --configuration $Configuration --nologo --no-restore @BuildArgument
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0) {
        Write-Host ''
        Write-Host "Build failed: dotnet build of $($names -join ', ')." -ForegroundColor Red
        return
    }
    if ($Configuration -eq 'Release') {
        $unoptimized = @(Get-MotifUnoptimizedReleaseAssemblies -RepoRoot $RepoRoot -Configuration $Configuration)
        if ($unoptimized.Count -gt 0) {
            Write-Host ''
            Write-Host "Build failed: Release output holds Debug-compiled (unoptimized) assemblies: $($unoptimized -join ', ')." -ForegroundColor Red
            $global:LASTEXITCODE = 1
            return
        }
    }
    Write-MotifSourceSet -RepoRoot $RepoRoot
    $state = @(Get-MotifFileState -RepoRoot $RepoRoot -RelativePath @(Get-MotifOutputFiles -RepoRoot $RepoRoot -Configuration $Configuration))
    foreach ($gate in $gates.Values) { Complete-MotifGate $gate -State $state }
    $global:LASTEXITCODE = 0
}

# Records a pass. State is the Get-MotifFileState lines of the files the gate ran against, read after it ran.
function Complete-MotifGate {
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Gate, [AllowEmptyCollection()][string[]] $State = @())

    if (-not $Gate.Enabled -or [string]::IsNullOrEmpty($Gate.Key)) { return }
    # A file written during the run was not what the gate checked, so no stamp.
    if ($Gate.Snapshot -and -not (Test-MotifSnapshotCurrent -RepoRoot $Gate.RepoRoot -Snapshot $Gate.Snapshot -Inputs $Gate.Inputs)) { return }
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Gate.Path) | Out-Null
    $temporary = "$($Gate.Path).tmp-$PID"
    [IO.File]::WriteAllText($temporary, ([ordered]@{ key = $Gate.Key; state = @($State) } | ConvertTo-Json -Compress))
    Move-Item -LiteralPath $temporary -Destination $Gate.Path -Force
}

<#
  .SYNOPSIS
  The grammar-data worktree guard's gate. It reads what differs from the merge-base with origin/main, so that commit
  is one of its inputs next to the tree.
#>
function Get-MotifGrammarGuardGate {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot, $Snapshot, [switch] $FullScan, [switch] $Force)

    if ($null -eq $Snapshot) { $Snapshot = Get-MotifTreeSnapshot -RepoRoot $RepoRoot }
    $mergeBase = "$(& git -C $RepoRoot merge-base HEAD origin/main 2>$null)".Trim() # "$()" is never null; [string] of no output is, and .Trim() then throws (a shallow CI checkout has no origin/main)
    $global:LASTEXITCODE = 0
    $key = if ($Snapshot) { Get-MotifGateKey -Part @('grammar-guard', $Snapshot.Hash, "full=$FullScan", "base=$mergeBase", "ci=$($env:CI)") }
    Start-MotifGate -RepoRoot $RepoRoot -Name "grammar-guard-$(if ($FullScan) { 'full' } else { 'changed' })" -Key $key -Force:$Force -Snapshot $Snapshot
}

<#
  .SYNOPSIS
  Throws when a built test assembly is missing or older than a source that feeds the build.

  .DESCRIPTION
  test.ps1 -SkipBuild runs whatever is in bin/. A source edited after the compile means those binaries are not
  the tree's, and the run would pass or fail on old code. Sources are the files that feed MSBuild: src, tests,
  tools/SampleProjects and the root build files, never documentation.
#>
function Assert-MotifBuildOutputsCurrent {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][string[]] $AssemblyPath,
        [Parameter(Mandatory)][string] $Configuration
    )

    $oldest = $null
    foreach ($assembly in $AssemblyPath) {
        if (-not [IO.File]::Exists($assembly)) {
            throw "-SkipBuild: $assembly does not exist. Build it first: pwsh ./build.ps1 -Configuration $Configuration -Project <name>."
        }
        $written = [IO.File]::GetLastWriteTimeUtc($assembly)
        if ($null -eq $oldest -or $written -lt $oldest.Time) { $oldest = [pscustomobject]@{ Path = $assembly; Time = $written } }
    }

    $snapshotNames = Get-MotifSourceFiles -RepoRoot $RepoRoot
    if ($null -eq $snapshotNames) { return }
    $newest = $null
    foreach ($name in $snapshotNames) {
        $written = [IO.File]::GetLastWriteTimeUtc((Join-Path $RepoRoot $name))
        if ($null -eq $newest -or $written -gt $newest.Time) { $newest = [pscustomobject]@{ Path = $name; Time = $written } }
    }
    $recordPath = Join-Path $RepoRoot 'bin/.cache/gate-stamps/source-set'
    if ([IO.File]::Exists($recordPath) -and [IO.File]::ReadAllText($recordPath) -cne (Get-MotifSha256 (($snapshotNames | Sort-Object -CaseSensitive) -join "`n"))) {
        throw ('-SkipBuild refused: a source file was added, deleted or renamed since the last build, so the binaries are stale. ' +
            "Run pwsh ./build.ps1 -Configuration $Configuration -Project <name> and then test.ps1 -SkipBuild, or drop -SkipBuild.")
    }
    if ($newest -and $newest.Time -gt $oldest.Time) {
        throw ("-SkipBuild refused: $($newest.Path) changed at $($newest.Time.ToString('u')), after $($oldest.Path) was built at " +
            "$($oldest.Time.ToString('u')), so the binaries are stale. Run pwsh ./build.ps1 -Configuration $Configuration -Project <name> " +
            '(unchanged gates are skipped) and then test.ps1 -SkipBuild, or drop -SkipBuild.')
    }
}

# The newest last-write time among the compile's source files, so a touched source recompiles and stays newer than its outputs.
function Get-MotifNewestSourceTicks {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot, $Snapshot)

    # A snapshot answers once and remembers: every compile gate of a run asks.
    if ($Snapshot -and $Snapshot.PSObject.Properties['NewestSourceTicks']) { return $Snapshot.NewestSourceTicks }
    $names = if ($Snapshot) { foreach ($name in $Snapshot.Files.Keys) { if ($name -cmatch $script:SourceName) { $name } } }
        else { Get-MotifSourceFiles -RepoRoot $RepoRoot }
    $newest = 0L
    foreach ($name in @($names)) {
        $ticks = [IO.File]::GetLastWriteTimeUtc((Join-Path $RepoRoot $name)).Ticks
        if ($ticks -gt $newest) { $newest = $ticks }
    }
    if ($Snapshot) { $Snapshot | Add-Member -NotePropertyName NewestSourceTicks -NotePropertyValue $newest }
    return $newest
}

# Records the compile's source set so -SkipBuild sees a source deleted or renamed since.
function Write-MotifSourceSet {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot)
    $names = Get-MotifSourceFiles -RepoRoot $RepoRoot
    if ($null -eq $names) { return }
    $directory = Join-Path $RepoRoot 'bin/.cache/gate-stamps'
    New-Item -ItemType Directory -Force -Path $directory | Out-Null
    [IO.File]::WriteAllText((Join-Path $directory 'source-set'), (Get-MotifSha256 (($names | Sort-Object -CaseSensitive) -join "`n")))
}

# A repository-relative path that feeds a compile; one pattern, as a function call per name costs as much as the listing.
$script:SourceName = '(?!.*\.md$)(?:^(?:src|tests|tools/SampleProjects)/|^[^/]+\.(?:props|targets|csproj|sln|json|config)$|^Directory\.)'

# Repository-relative paths of the files that feed a compile, or $null when git cannot list them.
function Get-MotifSourceFiles {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot)

    Push-Location -LiteralPath $RepoRoot
    try {
        $listed = (& git ls-files -z -c -o --exclude-standard 2>$null) -join ''
        if ($LASTEXITCODE -ne 0) { return $null }
        $deleted = (& git ls-files -z -d 2>$null) -join ''
        $gone = [Collections.Generic.HashSet[string]]::new([string[]] @($deleted -split "`0" | Where-Object { $_ }), [StringComparer]::Ordinal)
        @($listed -split "`0" | Where-Object { $_ -and -not $gone.Contains($_) -and $_ -cmatch $script:SourceName })
    }
    finally { Pop-Location }
}

# True when an assembly carries no DebuggableAttribute DisableOptimizations flag (0x100).
function Test-MotifAssemblyJitOptimized {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $Path)
    $stream = [IO.File]::OpenRead($Path)
    try {
        $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            if (-not $pe.HasMetadata) { return $true }
            $reader = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
            foreach ($handle in $reader.GetAssemblyDefinition().GetCustomAttributes()) {
                $attr = $reader.GetCustomAttribute($handle)
                if ($attr.Constructor.Kind -ne [System.Reflection.Metadata.HandleKind]::MemberReference) { continue }
                $ctor = $reader.GetMemberReference([System.Reflection.Metadata.MemberReferenceHandle]$attr.Constructor)
                if ($ctor.Parent.Kind -ne [System.Reflection.Metadata.HandleKind]::TypeReference) { continue }
                $parent = $reader.GetTypeReference([System.Reflection.Metadata.TypeReferenceHandle]$ctor.Parent)
                if ($reader.GetString($parent.Namespace) -cne 'System.Diagnostics' -or
                    $reader.GetString($parent.Name) -cne 'DebuggableAttribute') { continue }
                $bytes = $reader.GetBlobBytes($attr.Value)
                if ($bytes.Length -eq 8 -and $bytes[0] -eq 1 -and $bytes[1] -eq 0) {
                    $modes = ([int]$bytes[2]) -bor ([int]$bytes[3] -shl 8) -bor ([int]$bytes[4] -shl 16) -bor ([int]$bytes[5] -shl 24)
                    if (($modes -band 0x100) -ne 0) { return $false }
                }
                elseif ($bytes.Length -eq 6 -and $bytes[0] -eq 1 -and $bytes[1] -eq 0 -and $bytes[3] -ne 0) {
                    return $false
                }
            }
            return $true
        }
        finally { $pe.Dispose() }
    }
    finally { $stream.Dispose() }
}

<#
  .SYNOPSIS
  Lists any unoptimized (Debug-compiled) Motif or textediting DLLs found in bin/<Configuration> for a Release build.
#>
function Get-MotifUnoptimizedReleaseAssemblies {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][string] $Configuration
    )
    if ($Configuration -ne 'Release') { return @() }
    $output = Join-Path $RepoRoot "bin/$Configuration"
    if (-not (Test-Path -LiteralPath $output -PathType Container)) { return @() }
    @(Get-ChildItem -LiteralPath $output -Filter '*.dll' -File |
        Where-Object { $_.Name -like 'SIL.TextEditing*.dll' -or $_.Name -like 'SIL.Motif*.dll' } |
        Where-Object { -not (Test-MotifAssemblyJitOptimized -Path $_.FullName) } |
        ForEach-Object { $_.Name } | Sort-Object)
}

Export-ModuleMember -Function Get-MotifRestoreGateKey, Test-MotifGateStampsEnabled, Get-MotifBuildGate, Get-MotifBuildState, Get-MotifSha256, Get-MotifTreeSnapshot, Get-MotifSubsetHash, Get-MotifHygieneInputs, Get-MotifHygieneGateKey, Test-MotifSnapshotCurrent,
    Get-MotifGateKey, Get-MotifFileState, Get-MotifOutputFiles, Get-MotifAssetsFiles, Start-MotifGate,
    Complete-MotifGate, Assert-MotifBuildOutputsCurrent, Get-MotifSourceFiles, Get-MotifGrammarGuardGate, Get-MotifNewestSourceTicks, Get-MotifCompileGate, Test-MotifCompileVouched, Get-MotifAmbientInputs, Write-MotifSourceSet, Invoke-MotifStampedCompile,
    Test-MotifAssemblyJitOptimized, Get-MotifUnoptimizedReleaseAssemblies, Get-MotifSolutionBuildProblem,
    Get-MotifBuildPropertyNames, Get-MotifIgnoredInputNames, Get-MotifWriteMarks
