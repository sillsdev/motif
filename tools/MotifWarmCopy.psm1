Set-StrictMode -Version Latest

<#
  .SYNOPSIS
  Starts a new worktree from the build output of the closest built one, copied with reflinks.

  .DESCRIPTION
  bin/Debug and every project's obj folder are copied, then the copy is made to stand where the donor's stood: the
  donor's root is rewritten in the text files, and each source file whose bytes equal the donor's takes the
  donor file's time. MSBuild therefore decides what to compile exactly as it would in the donor after a switch to
  this commit: a file that differs, and a file the donor itself changed after building, is newer than the outputs.
  A project that lost a file is touched through its project file. Nothing is linked to the donor or written there.
#>

$script:IncompleteMarker = 'bin/.warm-copy-incomplete'
# Output is built here and renamed into place, so a killed copy leaves nothing a plain `dotnet build` reads.
$script:Stage = 'bin/.warm-copy-stage'
$script:BuildMarker = 'bin/.cache/build-incomplete'
$script:ExtraOutput = 'textediting/bin', 'textediting/obj'

function Invoke-WarmGit {
    param([Parameter(Mandatory)][string] $Root, [Parameter(Mandatory)][string[]] $Arguments)
    # --no-optional-locks keeps a status in another worktree from rewriting its index.
    $output = @(& git -C $Root --no-optional-locks -c core.quotePath=false @Arguments 2>$null)
    if ($LASTEXITCODE -ne 0) { throw "git $($Arguments -join ' ') failed in $Root" }
    $output
}

# The paths git ls-files lists. Without -z git quotes a name that holds a quote or a tab, which then matches no file.
function Get-WarmNames {
    param([Parameter(Mandatory)][string] $Root, [string[]] $Option = @())
    ((Invoke-WarmGit $Root (@('ls-files', '-z') + $Option)) -join "`n").Split([char] 0, [StringSplitOptions]::RemoveEmptyEntries)
}

<#
  .SYNOPSIS
  Marks a worktree's build output as being written, so no other worktree copies it; Stop removes the mark.
#>
function Start-MotifBuildMarker {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot)
    $marker = Join-Path $RepoRoot $script:BuildMarker
    $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $marker))
    [IO.File]::WriteAllText($marker, "$PID`n")
}

function Stop-MotifBuildMarker {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot)
    [IO.File]::Delete((Join-Path $RepoRoot $script:BuildMarker))
}

# True while a build.ps1 or test.ps1 holds the worktree's lock. Opens what exists and writes nothing.
function Test-WarmBuildRunning {
    param([Parameter(Mandatory)][string] $Root)
    $lock = Join-Path $Root 'bin/.cache/run.lock'
    if (-not [IO.File]::Exists($lock)) { return $false }
    try { [IO.File]::Open($lock, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None).Dispose(); return $false }
    catch [IO.IOException] { return $true }
}

function Get-WarmOutputFolders {
    param([Parameter(Mandatory)][string] $Root)
    $folders = [Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
    [void] $folders.Add('bin/Debug')
    foreach ($project in Get-WarmNames $Root '--', '*.csproj') {
        $directory = [IO.Path]::GetDirectoryName($project)
        [void] $folders.Add($(if ($directory) { "$($directory.Replace('\', '/'))/obj" } else { 'obj' }))
    }
    foreach ($extra in $script:ExtraOutput) { [void] $folders.Add($extra) }
    @($folders | Where-Object { Test-Path -LiteralPath (Join-Path $Root $_) -PathType Container })
}

# The marker, held exclusively while a copy is made, so its lock ends with the process. 'copying' until the first rename.
function Set-WarmState {
    param([Parameter(Mandatory)][IO.FileStream] $Marker, [Parameter(Mandatory)][ValidateSet('copying', 'publishing')][string] $State)
    $bytes = [Text.Encoding]::ASCII.GetBytes($State)
    $Marker.SetLength(0)
    $Marker.Write($bytes, 0, $bytes.Length)
    $Marker.Flush($true)
}

<#
  .SYNOPSIS
  Removes what a copy that did not finish left behind. Returns a line when there was one; throws while it still runs.

  .DESCRIPTION
  Until the first rename nothing of the copy is in place, so any output there is a build's own and stays. After it, some
  folders are the donor's and others are not, so every output folder is removed.
#>
function Clear-MotifIncompleteWarmCopy {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot)
    $marker = Join-Path $RepoRoot $script:IncompleteMarker
    if (-not [IO.File]::Exists($marker)) { return $null }
    try { $held = [IO.File]::Open($marker, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None) }
    catch [IO.IOException] { throw "A warm copy is still being made in $RepoRoot; run again when it ends." }
    try { $state = [IO.StreamReader]::new($held).ReadToEnd() }
    finally { $held.Dispose() }
    $stage = Join-Path $RepoRoot $script:Stage
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
    $line = 'warm copy: removed an unfinished copy that never reached the build output'
    if ($state -cne 'copying') {
        foreach ($folder in Get-WarmOutputFolders $RepoRoot) { Remove-Item -LiteralPath (Join-Path $RepoRoot $folder) -Recurse -Force }
        $line = 'warm copy: removed a partly placed copy; this worktree builds cold'
    }
    [IO.File]::Delete($marker)
    return $line
}

<#
  .SYNOPSIS
  The usable donors among this repository's other worktrees, the closest first.

  .DESCRIPTION
  A donor has a built product, no unfinished build or copy, and no build running. Closest means the fewest files
  that differ between its checkout and RepoRoot's commit, after every donor with the same build configuration files:
  a changed one of those recompiles every project under it.
#>
function Find-MotifWarmDonor {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot)

    $head = "$(Invoke-WarmGit $RepoRoot @('rev-parse', 'HEAD'))"
    $self = [IO.Path]::GetFullPath("$(Invoke-WarmGit $RepoRoot @('rev-parse', '--show-toplevel'))")
    $donors = foreach ($line in Invoke-WarmGit $RepoRoot @('worktree', 'list', '--porcelain')) {
        if (-not $line.StartsWith('worktree ')) { continue }
        $root = [IO.Path]::GetFullPath($line.Substring(9))
        if ($root -ceq $self -or -not [IO.File]::Exists((Join-Path $root 'bin/Debug/motif.dll'))) { continue }
        if ([IO.File]::Exists((Join-Path $root $script:BuildMarker)) -or [IO.File]::Exists((Join-Path $root $script:IncompleteMarker))) { continue }
        if (Test-WarmBuildRunning $root) { continue }
        try {
            $differing = @(Invoke-WarmGit $root @('diff', '--name-only', '--no-renames', $head))
            $configured = @($differing -match '(^|/)(global\.json|nuget\.config)$|\.(props|targets)$').Count -gt 0
            [pscustomobject]@{ Root = $root; Distance = $differing.Count; Configured = $configured; Built = [IO.File]::GetLastWriteTimeUtc((Join-Path $root 'bin/Debug/motif.dll')) }
        }
        catch { continue }
    }
    @($donors | Sort-Object Configured, Distance, @{ Expression = 'Built'; Descending = $true })
}

# Path to blob id, for every file the checkout's index holds.
function Get-WarmIndex {
    param([Parameter(Mandatory)][string] $Root)
    $index = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
    foreach ($line in Get-WarmNames $Root '-s') {
        $tab = $line.IndexOf("`t")
        $index[$line.Substring($tab + 1)] = $line.Substring(0, $tab)
    }
    return , $index
}

# Gives each source whose bytes equal the donor's the donor's time, and touches the project of each file this checkout lacks.
function Set-WarmSourceTimes {
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][string] $Donor)

    $mine = Get-WarmIndex $RepoRoot
    $theirs = Get-WarmIndex $Donor
    # A worktree is checked out before the donor's last build ends, so a file that differs can look older than the
    # copied outputs. Only a file with the donor's own bytes may keep an old time; every other one is newer than all.
    $changed = [DateTime]::UtcNow
    $untracked = @(Get-WarmNames $RepoRoot '--others', '--exclude-standard')
    # Bytes, not blobs: Git calls a CRLF working copy of an LF file unchanged, and the donor's build embedded its bytes.
    foreach ($name in @($mine.Keys) + $untracked) {
        $source = [IO.FileInfo]::new([IO.Path]::Combine($Donor, $name))
        $target = [IO.FileInfo]::new([IO.Path]::Combine($RepoRoot, $name))
        if (-not $target.Exists) { continue }
        $same = $source.Exists -and $source.Length -eq $target.Length -and
            [Linq.Enumerable]::SequenceEqual[byte]([IO.File]::ReadAllBytes($source.FullName), [IO.File]::ReadAllBytes($target.FullName))
        $target.LastWriteTimeUtc = if ($same) { $source.LastWriteTimeUtc } else { $changed }
    }

    # A deleted file leaves nothing newer behind, so its project is made to look changed.
    $untracked = @(Get-WarmNames $Donor '--others', '--exclude-standard')
    $projects = @{}
    foreach ($name in $mine.Keys) { if ($name.EndsWith('.csproj')) { $projects[[IO.Path]::GetDirectoryName($name).Replace('\', '/')] = $name } }
    $touched = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($name in @($theirs.Keys) + $untracked) {
        if ([IO.File]::Exists([IO.Path]::Combine($RepoRoot, $name))) { continue }
        $directory = $name
        do {
            $directory = ([IO.Path]::GetDirectoryName($directory) ?? '').Replace('\', '/')
            if ($projects.ContainsKey($directory)) { [void] $touched.Add($projects[$directory]); break }
        } while ($directory)
        # A configuration file covers every project below it, whether or not one owns its folder.
        if ([IO.Path]::GetFileName($name) -match '^\.editorconfig$|\.(globalconfig|props|targets|rsp)$') {
            $covered = ([IO.Path]::GetDirectoryName($name) ?? '').Replace('\', '/')
            foreach ($entry in $projects.GetEnumerator()) {
                if (-not $covered -or $entry.Key -ceq $covered -or $entry.Key.StartsWith("$covered/", [StringComparison]::Ordinal)) {
                    [void] $touched.Add($entry.Value)
                }
            }
        }
    }
    foreach ($project in $touched) { [IO.File]::SetLastWriteTimeUtc([IO.Path]::Combine($RepoRoot, $project), [DateTime]::UtcNow) }
    return $touched.Count
}

# Rewrites the donor's root where it is a whole path prefix, in the text files that hold it, keeping their times.
function Update-WarmRoot {
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][string] $Donor, [Parameter(Mandatory)][string] $Stage,
        [Parameter(Mandatory)][string[]] $Folder)

    $paths = @($Folder | ForEach-Object { Join-Path $Stage $_ })
    foreach ($item in Get-ChildItem -LiteralPath $paths -Recurse -Force) {
        # A link into the donor would share its files, and a binary reference cache holds paths that cannot be edited.
        if (($item.LinkType -eq 'SymbolicLink' -and "$($item.LinkTarget)".StartsWith("$Donor/")) -or
            (-not $item.PSIsContainer -and $item.Name.EndsWith('.AssemblyReference.cache'))) { Remove-Item -LiteralPath $item.FullName -Force }
    }
    $pattern = [regex]::new([regex]::Escape($Donor) + '(?![A-Za-z0-9._-])')
    $utf8 = [Text.UTF8Encoding]::new($false)
    $text = @(& grep -rlIF -e $Donor -- @paths 2>$null)
    if ($LASTEXITCODE -gt 1) { throw "the search for the donor's path failed (grep exit $LASTEXITCODE)" }
    foreach ($file in $text) {
        $stamp = [IO.File]::GetLastWriteTimeUtc($file)
        $content = $utf8.GetString([IO.File]::ReadAllBytes($file))
        [IO.File]::WriteAllBytes($file, $utf8.GetBytes($pattern.Replace($content, $RepoRoot.Replace('$', '$$'))))
        [IO.File]::SetLastWriteTimeUtc($file, $stamp)
    }
    $global:LASTEXITCODE = 0
}

# Records what each compile input hash was under the donor's root, for Directory.Build.targets; an unused record is kept.
function Save-WarmCompileInputs {
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][string] $Donor, [Parameter(Mandatory)][string[]] $Folder)
    $options = [IO.EnumerationOptions]@{ RecurseSubdirectories = $true; AttributesToSkip = [IO.FileAttributes]::None }
    foreach ($name in $Folder) {
        foreach ($cache in [IO.DirectoryInfo]::new((Join-Path $RepoRoot $name)).EnumerateFiles('*.CoreCompileInputs.cache', $options)) {
            $record = "$($cache.FullName).warm-donor"
            if ([IO.File]::Exists($record)) { continue }
            [IO.File]::WriteAllText($record, "$Donor`n$([IO.File]::ReadAllText($cache.FullName).Trim())`n$($cache.LastWriteTime.ToString('o'))`n")
        }
    }
}

# A donor that built while it was being copied leaves a lock held, a marker, or an output newer than the copy's start.
function Test-WarmDonorMoved {
    param([Parameter(Mandatory)][string] $Donor, [Parameter(Mandatory)][string[]] $Folder, [Parameter(Mandatory)][DateTime] $Since)
    if ((Test-WarmBuildRunning $Donor) -or [IO.File]::Exists((Join-Path $Donor $script:BuildMarker))) { return $true }
    $options = [IO.EnumerationOptions]@{ RecurseSubdirectories = $true; AttributesToSkip = [IO.FileAttributes]::None }
    foreach ($name in $Folder) {
        foreach ($file in [IO.DirectoryInfo]::new((Join-Path $Donor $name)).EnumerateFiles('*', $options)) {
            if ($file.LastWriteTimeUtc -gt $Since -and $file.FullName -notmatch '[\\/]test-results') { return $true }
        }
    }
    return $false
}

# Runs cp, stopping it when the time left runs out. Returns its first error line, or nothing on success.
function Invoke-WarmCopyCommand {
    param([Parameter(Mandatory)][string[]] $Arguments, [Parameter(Mandatory)][Diagnostics.Stopwatch] $Clock, [int] $LimitSeconds = 45)
    $start = [Diagnostics.ProcessStartInfo]::new('cp')
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $start.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($start)
    try {
        $errorText = $process.StandardError.ReadToEndAsync()
        $left = [Math]::Max(0, $LimitSeconds * 1000 - $Clock.ElapsedMilliseconds)
        if (-not $process.WaitForExit([int] $left)) { $process.Kill($true); throw "the copy took over $LimitSeconds s" }
        if ($process.ExitCode -ne 0) { return @($errorText.Result -split "`n")[0] }
    }
    finally { $process.Dispose() }
}

<#
  .SYNOPSIS
  Copies the closest donor's build output into RepoRoot. Returns one line saying what happened; a failure removes
  what it copied and says so, since a cold worktree is a slower build and nothing worse.

  .PARAMETER Reflink
  The copy command's reflink switch. A donor it cannot clone from is passed over, and with none the worktree stays cold.

  .PARAMETER BeforeRename
  Runs with each folder's index before it is renamed into place; tests stop or inspect the copy there.
#>
function Copy-MotifWarmBuild {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot, [string] $Reflink = $(if ($IsMacOS) { '-c' } else { '--reflink=always' }),
        [scriptblock] $BeforeRename)

    if ($env:MOTIF_NO_WARM_COPY -eq '1') { return 'warm copy: off (MOTIF_NO_WARM_COPY=1)' }
    if ($IsWindows) { return 'warm copy: skipped (not on Windows)' }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $held = $null
    try {
        $RepoRoot = [IO.Path]::GetFullPath("$(Invoke-WarmGit $RepoRoot @('rev-parse', '--show-toplevel'))")
        $cleaned = Clear-MotifIncompleteWarmCopy -RepoRoot $RepoRoot
        if ($cleaned) { return $cleaned }
        if (Test-WarmBuildRunning $RepoRoot) { return 'warm copy: skipped (a build is running in this worktree)' }
        if (Test-Path -LiteralPath (Join-Path $RepoRoot 'bin/Debug')) { return 'warm copy: skipped (this worktree already has a build)' }
        $donors = @(Find-MotifWarmDonor -RepoRoot $RepoRoot)
        if ($donors.Count -eq 0) { return 'warm copy: skipped (no other worktree has a usable build)' }

        $marker = Join-Path $RepoRoot $script:IncompleteMarker
        $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $marker))
        $probe = Join-Path (Split-Path -Parent $marker) '.reflink-probe'
        $donor = $null
        foreach ($candidate in $donors) {
            $refused = Invoke-WarmCopyCommand -Arguments $Reflink, '--', (Join-Path $candidate.Root 'bin/Debug/motif.dll'), $probe -Clock $clock
            [IO.File]::Delete($probe)
            if (-not $refused) { $donor = $candidate; break }
        }
        if (-not $donor) { return "warm copy: skipped (no reflink from $($donors[0].Root); a full copy is never made)" }
        $donorRoot = $donor.Root
        $folders = @(Get-WarmOutputFolders $donorRoot)

        $held = [IO.File]::Open($marker, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::None)
        Set-WarmState -Marker $held -State copying
        $since = [DateTime]::UtcNow
        $stage = Join-Path $RepoRoot $script:Stage
        foreach ($folder in $folders) {
            $target = Join-Path $stage $folder
            $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $target))
            $refused = Invoke-WarmCopyCommand -Arguments '-a', $Reflink, '--', (Join-Path $donorRoot $folder), $target -Clock $clock
            if ($refused) { throw "copying $folder failed: $refused" }
        }
        Get-ChildItem -LiteralPath (Join-Path $stage 'bin/Debug') -Directory -Filter 'test-results*' |
            Remove-Item -Recurse -Force
        if (Test-WarmDonorMoved -Donor $donorRoot -Folder $folders -Since $since) { throw "$donorRoot built during the copy" }
        Update-WarmRoot -RepoRoot $RepoRoot -Donor $donorRoot -Stage $stage -Folder $folders
        Save-WarmCompileInputs -RepoRoot $stage -Donor $donorRoot -Folder $folders
        $deleted = Set-WarmSourceTimes -RepoRoot $RepoRoot -Donor $donorRoot
        # The list of projects the pre-push check built afresh here says nothing about copied output.
        $rebuilt = Join-Path $RepoRoot 'bin/.cache/pre-push-rebuilt'
        if ([IO.File]::Exists($rebuilt)) { [IO.File]::Delete($rebuilt) }
        for ($index = 0; $index -lt $folders.Count; $index++) {
            $folder = $folders[$index]
            if ($BeforeRename) { & $BeforeRename $index }
            if ($index -eq 0) { Set-WarmState -Marker $held -State publishing }
            $target = Join-Path $RepoRoot $folder
            $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $target))
            [IO.Directory]::Move((Join-Path $stage $folder), $target)
        }
        Remove-Item -LiteralPath $stage -Recurse -Force
        $held.Dispose()
        [IO.File]::Delete($marker)
        return ('warm copy: from {0} ({1} files differ, {2} project(s) lost a file) in {3:N0} s' -f
            (Split-Path -Leaf $donorRoot), $donor.Distance, $deleted, $clock.Elapsed.TotalSeconds)
    }
    catch {
        $reason = $_.Exception.Message
        if ($held) {
            $held.Dispose()
            $null = Clear-MotifIncompleteWarmCopy -RepoRoot $RepoRoot
        }
        return "warm copy: failed, this worktree builds cold ($reason)"
    }
}

Export-ModuleMember -Function Copy-MotifWarmBuild, Find-MotifWarmDonor, Clear-MotifIncompleteWarmCopy, Start-MotifBuildMarker,
    Stop-MotifBuildMarker
