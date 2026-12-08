Set-StrictMode -Version Latest

<#
  .SYNOPSIS
  A per-commit seed of the Debug build, so a new worktree starts from compiled outputs instead of from nothing.

  .DESCRIPTION
  A seed is bin/Debug and every project's obj folder, copied to <git common dir>/motif-build-seed/<sha>/ after a
  successful Debug build of a clean worktree whose HEAD is on origin/main (Save-MotifBuildSeed, called by build.ps1).
  A new worktree gets a copy (Restore-MotifBuildSeed, called by .stile/on-worktree-new). The seed is usable only when
  the key matches: the .NET SDK version plus the content of every props, targets, nuget.config and global.json file
  that steers a build. A miss (no seed, a stale key, a refused ancestor) leaves a cold worktree and is a normal outcome. A seed that is
  attempted and fails throws with the cause and the fix; MOTIF_BUILD_SEED=0 is the explicit opt-out.

  Four things are done to the copy so MSBuild treats it as built here and up to date:
    1. the old worktree root is rewritten to the new one in every text file that holds it (project.assets.json, the
       nuget props, FileListAbsolute.txt and so on); the *.AssemblyReference.cache files are binary and are deleted;
       the .dll and .pdb files also hold the old root (their pdb path) and are left alone, which only changes where a
       debugger looks for sources;
    2. every tracked source gets the seed's source stamp, an mtime no later than any output, so nothing looks newer;
    3. a build that skips the compiler (-p:SkipCompilerExecution=true) rewrites each project's CoreCompileInputs.cache,
       a hash that covers absolute reference paths and so cannot be edited; the files it touched get their old mtimes back;
    4. for an ancestor seed, every file that differs between the seed's commit and HEAD is touched, so MSBuild
       recompiles exactly the projects those files reach; the project of a deleted file is touched through its csproj;
    5. every seeded assembly is scanned for the old root as a UTF-16 or UTF-8 string (a [CallerFilePath] default is one);
       the csproj of each project holding it is touched, so it recompiles against the new root.
  A marker, bin/.seed-incomplete, is written before the copy and removed last; build.ps1 and the next restore clean up
  after a restore that was killed halfway.
  The seed is copied under a shared lock; the eviction that keeps the count at the cap takes the exclusive lock and so
  never deletes a seed being copied.
#>

$script:KeyFilePattern = '(?i)(^|/)(SilVersions\.props|Directory\.Build\.[^/]+|Directory\.Packages\.props|nuget\.config|global\.json)$'
# A diff touching any of these can change what builds or which packages resolve, so an ancestor seed is refused.
$script:StructuralDiffPattern = '(?i)(\.(csproj|props|targets|sln|slnx|fsproj|vbproj)|(^|/)(nuget\.config|global\.json|packages\.lock\.json|\.editorconfig|\.globalconfig)|\.ruleset)$'
$script:MaxAncestorCommits = 50

function Test-MotifBuildSeedDisabled {
    return $IsWindows -or $env:MOTIF_BUILD_SEED -eq '0'
}

function Get-MotifBuildSeedDirectory {
    param([Parameter(Mandatory)][string] $RepoRoot)
    # MOTIF_BUILD_SEED_DIR moves the folder; tools/Test-BuildSeed.ps1 uses it to leave the clone's seeds alone.
    if (-not [string]::IsNullOrWhiteSpace($env:MOTIF_BUILD_SEED_DIR)) { return $env:MOTIF_BUILD_SEED_DIR }
    $common = (& git -C $RepoRoot rev-parse --path-format=absolute --git-common-dir 2>$null)
    if ($LASTEXITCODE -ne 0 -or -not $common) { throw "$RepoRoot is not a git working tree." }
    return Join-Path ([string] $common).Trim() 'motif-build-seed'
}

function Get-MotifFreeGigabytes {
    param([Parameter(Mandatory)][string] $Path)
    $line = @(& df -Pk -- $Path 2>$null | Select-Object -Skip 1 -First 1)
    if ($line.Count -eq 0) { return [int]::MaxValue }
    return [int] ([long] (($line[0] -split '\s+')[3]) / 1MB)
}

function Get-MotifBuildSeedMinimumFreeGigabytes {
    $gigabytes = 0
    if ([int]::TryParse([string] $env:MOTIF_BUILD_SEED_MIN_FREE_GB, [ref] $gigabytes) -and $gigabytes -ge 0) { return $gigabytes }
    return 5
}

function Get-MotifBuildSeedCap {
    $cap = 0
    if ([int]::TryParse([string] $env:MOTIF_BUILD_SEED_CAP, [ref] $cap) -and $cap -gt 0) { return $cap }
    return 6
}

# The SDK version and the content (git blob ids) of every build-steering file at Ref.
function Get-MotifBuildSeedKey {
    param([Parameter(Mandatory)][string] $RepoRoot, [string] $Ref = 'HEAD')
    $sdk = ((& dotnet --version 2>$null) | Select-Object -First 1)
    if ($LASTEXITCODE -ne 0 -or -not $sdk) { throw 'dotnet --version failed.' }
    $tree = @(& git -C $RepoRoot ls-tree -r $Ref)
    if ($LASTEXITCODE -ne 0) { throw "git ls-tree $Ref failed." }
    $lines = foreach ($line in $tree) {
        $tab = $line.IndexOf("`t")
        if ($tab -gt 0 -and $line.Substring($tab + 1) -match $script:KeyFilePattern) { $line }
    }
    # A local package feed changes what restores: a seed built with a local package feed is not for a worktree without it.
    $environment = foreach ($name in 'LOCAL_NUGET_REPO') { "$name=$([Environment]::GetEnvironmentVariable($name))" }
    $text = "sdk=$sdk`n" + ($environment -join "`n") + "`n" + (($lines | Sort-Object) -join "`n")
    $hash = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($text))
    return [BitConverter]::ToString($hash).Replace('-', '').ToLowerInvariant()
}

# The folders of build output besides bin/Debug: every project's obj folder and textediting's bin and obj, as repo-relative paths.
function Get-MotifObjDirectories {
    param([Parameter(Mandatory)][string] $RepoRoot)
    $projects = @(& git -C $RepoRoot ls-files -- '*.csproj')
    $seen = [Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
    foreach ($project in $projects) {
        $directory = [IO.Path]::GetDirectoryName($project)
        $relative = if ($directory) { ($directory -replace '\\', '/') + '/obj' } else { 'obj' }
        if (Test-Path -LiteralPath (Join-Path $RepoRoot $relative) -PathType Container) { [void] $seen.Add($relative) }
    }
    # The textediting solution builds into folders of its own, beside no project.
    foreach ($extra in 'textediting/bin', 'textediting/obj') {
        if (Test-Path -LiteralPath (Join-Path $RepoRoot $extra) -PathType Container) { [void] $seen.Add($extra) }
    }
    return @($seen)
}

function Get-MotifSeedFiles {
    param([Parameter(Mandatory)][string[]] $Root)
    foreach ($directory in $Root) {
        if (Test-Path -LiteralPath $directory -PathType Container) {
            Get-ChildItem -LiteralPath $directory -Recurse -File -Force
        }
    }
}

# The message of a seed that was attempted and failed: what happened, then the fix. Reflink failures already carry their hint.
function Get-MotifSeedFailureMessage {
    param([Parameter(Mandatory)][string] $Verb, [Parameter(Mandatory)][string] $Cause)
    $hint = if ($Cause -match 'MOTIF_BUILD_SEED=0') { '' } else { '; set MOTIF_BUILD_SEED=0 to skip seeding' }
    return "build seed: $Verb FAILED ($Cause$hint)"
}

# cp's reflink flag: Linux --reflink=always, macOS -c (clonefile). Windows never gets here (Test-MotifBuildSeedDisabled).
function Get-MotifReflinkFlag { if ($IsMacOS) { return '-c' } else { return '--reflink=always' } }

function Get-MotifReflinkHint {
    return 'seed copy needs a reflink-capable filesystem (btrfs or XFS on Linux, APFS on macOS), with the seed store and the worktree on the same one; set MOTIF_BUILD_SEED=0 to skip seeding'
}

# Throws the hint when a file of From cannot be cloned into the folder at ToParent; used before a save evicts anything.
function Assert-MotifReflink {
    param([Parameter(Mandatory)][string] $From, [Parameter(Mandatory)][string] $ToParent)
    $file = Get-ChildItem -LiteralPath $From -Recurse -File -Force | Select-Object -First 1
    if ($null -eq $file) { return }
    $target = Join-Path $ToParent ".reflink-probe-$([guid]::NewGuid().ToString('N'))"
    try {
        $output = @(& cp (Get-MotifReflinkFlag) -- $file.FullName $target 2>&1)
        if ($LASTEXITCODE -ne 0) { throw "$(Get-MotifReflinkHint) ($($output | Select-Object -First 1))" }
    }
    finally { Remove-Item -LiteralPath $target -Force -ErrorAction SilentlyContinue }
}

function Copy-MotifTree {
    param([Parameter(Mandatory)][string] $From, [Parameter(Mandatory)][string] $To)
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $To) | Out-Null
    # Reflinks, so a worktree costs only what it rewrites; a full copy would be 500 MB per restore, so none is made.
    $output = @(& cp -a (Get-MotifReflinkFlag) -- $From $To 2>&1)
    if ($LASTEXITCODE -ne 0) { throw "$(Get-MotifReflinkHint) (${From} to ${To}: $($output | Select-Object -First 1))" }
}

function Open-MotifSeedLock {
    param([Parameter(Mandatory)][string] $Path, [Parameter(Mandatory)][bool] $Exclusive)
    try {
        if ($Exclusive) { return [IO.File]::Open($Path, 'OpenOrCreate', 'ReadWrite', 'None') }
        return [IO.File]::Open($Path, 'OpenOrCreate', 'Read', 'Read')
    }
    catch [IO.IOException] { return $null }
}

function Get-MotifSeedList {
    param([Parameter(Mandatory)][string] $SeedRoot)
    if (-not (Test-Path -LiteralPath $SeedRoot -PathType Container)) { return @() }
    @(Get-ChildItem -LiteralPath $SeedRoot -Directory | Where-Object {
        $_.Name -match '^[0-9a-f]{40}$' -and (Test-Path -LiteralPath (Join-Path $_.FullName 'MANIFEST.json'))
    } | ForEach-Object {
        $used = Join-Path $_.FullName 'USED'
        [pscustomobject]@{ Sha = $_.Name; Path = $_.FullName; Used = if (Test-Path -LiteralPath $used) { (Get-Item -LiteralPath $used).LastWriteTimeUtc } else { $_.LastWriteTimeUtc } }
    })
}

# Deletes the least recently used seeds beyond the cap, never one whose lock is held and never Keep.
function Remove-MotifSeedsOverCap {
    param([Parameter(Mandatory)][string] $SeedRoot, [string] $Keep, [int] $Cap = (Get-MotifBuildSeedCap))
    $seeds = @(Get-MotifSeedList -SeedRoot $SeedRoot | Sort-Object Used)
    $excess = $seeds.Count - $Cap
    foreach ($seed in $seeds) {
        if ($excess -le 0) { break }
        if ($seed.Sha -eq $Keep) { continue }
        $lock = Open-MotifSeedLock -Path (Join-Path $seed.Path 'LOCK') -Exclusive $true
        if ($null -eq $lock) { continue }
        try {
            $doomed = Join-Path $SeedRoot ".tmp-evict-$([guid]::NewGuid().ToString('N'))"
            [IO.Directory]::Move($seed.Path, $doomed)
        }
        finally { $lock.Dispose() }
        Remove-Item -LiteralPath $doomed -Recurse -Force -ErrorAction SilentlyContinue
        $excess--
    }
    # A temporary folder older than an hour is a save that died.
    if (Test-Path -LiteralPath $SeedRoot -PathType Container) {
        Get-ChildItem -LiteralPath $SeedRoot -Directory -Filter '.tmp-*' |
            Where-Object { $_.LastWriteTimeUtc -lt [DateTime]::UtcNow.AddHours(-1) } |
            ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

<#
  .SYNOPSIS
  Saves the Debug build in RepoRoot as the seed for HEAD. Returns one line for a normal outcome (saved, or a skip with its reason).
  Throws when a save was attempted and failed (no reflinks, a copy error, too little disk), after removing the partial copy.

  .PARAMETER AnyCommit
  Skip the check that HEAD is on origin/main. For tools/Test-BuildSeed.ps1 only.
#>
function Save-MotifBuildSeed {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot, [string] $Configuration = 'Debug', [switch] $AnyCommit)
    $lock = $null
    $temporary = $null
    try {
        if (Test-MotifBuildSeedDisabled) { return 'build seed: not saved (disabled here)' }
        if ($Configuration -ne 'Debug') { return 'build seed: not saved (Debug only)' }
        if ($env:CI -match '^(?i:true|1|yes)$') { return 'build seed: not saved (CI)' }
        $sha = ((& git -C $RepoRoot rev-parse HEAD) | Select-Object -First 1).Trim()
        if (-not $AnyCommit) {
            & git -C $RepoRoot merge-base --is-ancestor HEAD origin/main 2>$null
            if ($LASTEXITCODE -ne 0) { return 'build seed: not saved (HEAD is not on origin/main)' }
        }
        $dirty = @(& git -C $RepoRoot status --porcelain)
        if ($LASTEXITCODE -ne 0) { throw 'git status failed' }
        if ($dirty.Count -gt 0) { return 'build seed: not saved (the worktree has changes)' }
        $seedRoot = Get-MotifBuildSeedDirectory -RepoRoot $RepoRoot
        $final = Join-Path $seedRoot $sha
        if (Test-Path -LiteralPath (Join-Path $final 'MANIFEST.json')) { return "build seed: $($sha.Substring(0, 9)) already saved" }
        $binDebug = Join-Path $RepoRoot 'bin/Debug'
        if (-not (Test-Path -LiteralPath $binDebug -PathType Container)) { return 'build seed: not saved (no bin/Debug)' }

        New-Item -ItemType Directory -Force -Path $seedRoot | Out-Null
        $freeGb = Get-MotifFreeGigabytes -Path $seedRoot
        $minimumGb = Get-MotifBuildSeedMinimumFreeGigabytes
        if ($freeGb -lt $minimumGb) { throw "$freeGb GB free, $minimumGb GB needed" }
        $lock = Open-MotifSeedLock -Path (Join-Path $seedRoot '.save-lock') -Exclusive $true
        if ($null -eq $lock) { return 'build seed: not saved (another save is running)' }
        if (Test-Path -LiteralPath (Join-Path $final 'MANIFEST.json')) { return "build seed: $($sha.Substring(0, 9)) already saved" }
        # Fail before evicting: a save that cannot copy must not delete a seed.
        Assert-MotifReflink -From $binDebug -ToParent $seedRoot
        # Make room first, so the cap's worth of seeds plus this one never sit on disk together.
        Remove-MotifSeedsOverCap -SeedRoot $seedRoot -Keep $sha -Cap ((Get-MotifBuildSeedCap) - 1)

        $temporary = Join-Path $seedRoot ".tmp-$([guid]::NewGuid().ToString('N'))"
        $tree = Join-Path $temporary 'tree'
        New-Item -ItemType Directory -Force -Path $tree | Out-Null
        Copy-MotifTree -From $binDebug -To (Join-Path $tree 'bin/Debug')
        # build.ps1 stages the pinned PanGloss on every run; the seed does not carry it.
        foreach ($staged in 'pangloss', 'pangloss.exe') {
            Remove-Item -LiteralPath (Join-Path $tree "bin/Debug/$staged") -Force -ErrorAction SilentlyContinue
        }
        $objDirectories = @(Get-MotifObjDirectories -RepoRoot $RepoRoot)
        foreach ($objDirectory in $objDirectories) {
            Copy-MotifTree -From (Join-Path $RepoRoot $objDirectory) -To (Join-Path $tree $objDirectory)
        }
        $objFiles = @(Get-MotifSeedFiles -Root @($objDirectories | ForEach-Object { Join-Path $tree $_ }))
        if ($objFiles.Count -eq 0) { return 'build seed: not saved (no obj files)' }
        # No source may look newer than any output, so the sources of a restored worktree get this stamp.
        $stamp = ($objFiles | Measure-Object -Property LastWriteTimeUtc -Minimum).Minimum
        $manifest = [ordered]@{
            version = 1
            sha = $sha
            root = (Resolve-Path -LiteralPath $RepoRoot).ProviderPath
            key = Get-MotifBuildSeedKey -RepoRoot $RepoRoot
            sourceStampUtc = $stamp.ToString('o')
            objDirectories = $objDirectories
            createdUtc = [DateTime]::UtcNow.ToString('o')
        }
        [IO.File]::WriteAllText((Join-Path $temporary 'MANIFEST.json'), ($manifest | ConvertTo-Json -Depth 4))
        [IO.File]::WriteAllText((Join-Path $temporary 'USED'), "$sha`n")
        [IO.File]::WriteAllText((Join-Path $temporary 'LOCK'), '')
        [IO.Directory]::Move($temporary, $final)
        $temporary = $null
        Remove-MotifSeedsOverCap -SeedRoot $seedRoot -Keep $sha
        $megabytes = [Math]::Round((@(Get-MotifSeedFiles -Root @((Join-Path $final 'tree'))) | Measure-Object -Property Length -Sum).Sum / 1MB)
        return "build seed: saved $($sha.Substring(0, 9)) ($megabytes MB)"
    }
    catch { throw (Get-MotifSeedFailureMessage -Verb 'save' -Cause $_.Exception.Message) }
    finally {
        if ($temporary -and (Test-Path -LiteralPath $temporary)) { Remove-Item -LiteralPath $temporary -Recurse -Force -ErrorAction SilentlyContinue }
        if ($null -ne $lock) { $lock.Dispose() }
    }
}

# The newest seed for HEAD or for one of its last 50 ancestors whose key matches; $null when none. Throws on a corrupt manifest or a failed git call.
function Find-MotifBuildSeed {
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][string] $SeedRoot, [Parameter(Mandatory)][string] $Key)
    if (-not (Test-Path -LiteralPath $SeedRoot -PathType Container)) { return $null }
    $commits = @(& git -C $RepoRoot rev-list --max-count=$($script:MaxAncestorCommits + 1) HEAD)
    if ($LASTEXITCODE -ne 0) { throw 'git rev-list failed' }
    foreach ($sha in $commits) {
        $manifestPath = Join-Path $SeedRoot "$sha/MANIFEST.json"
        if (-not (Test-Path -LiteralPath $manifestPath)) { continue }
        try { $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json } catch { throw "the seed manifest $manifestPath is unreadable or corrupt ($($_.Exception.Message)); delete $($SeedRoot)/$sha" }
        if ($manifest.key -ne $Key) { continue }
        return [pscustomobject]@{ Sha = $sha; Path = (Join-Path $SeedRoot $sha); Manifest = $manifest; Exact = ($sha -eq $commits[0]) }
    }
    return $null
}

function Set-MotifSourceStamps {
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][DateTime] $Stamp)
    # Plain .NET calls: the cmdlet version (Join-Path, Test-Path per file) took 4.7 s of a 30 s restore for 9000 files.
    $names = (& git -C $RepoRoot ls-files -z) -split "`0" | Where-Object { $_ }
    foreach ($name in $names) {
        $path = [IO.Path]::Combine($RepoRoot, $name)
        if ([IO.File]::Exists($path)) { [IO.File]::SetLastWriteTimeUtc($path, $Stamp) }
    }
}

# Replaces the old root with the new one where it is a whole path prefix, in the text files that hold it.
function Update-MotifSeedRoot {
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][string] $OldRoot, [Parameter(Mandatory)][string] $NewRoot, [Parameter(Mandatory)][string[]] $Folder)
    foreach ($cache in @(Get-MotifSeedFiles -Root $Folder | Where-Object { $_.Name -like '*.AssemblyReference.cache' })) {
        Remove-Item -LiteralPath $cache.FullName -Force
    }
    $existing = @($Folder | Where-Object { Test-Path -LiteralPath $_ -PathType Container })
    $all = @(& grep -rlF --binary-files=text -e $OldRoot -- @existing 2>$null)
    if ($LASTEXITCODE -gt 1) { throw "the search for the old root failed (grep exit $LASTEXITCODE)" }
    $text = @(& grep -rlIF -e $OldRoot -- @existing 2>$null)
    if ($LASTEXITCODE -gt 1) { throw "the search for the old root failed (grep exit $LASTEXITCODE)" }
    $textSet = [Collections.Generic.HashSet[string]]::new([string[]] $text)
    foreach ($file in $all) {
        if ($textSet.Contains($file)) { continue }
        if ($file -notmatch '\.(dll|pdb)$') { throw "a binary file holds the old root and cannot be rewritten: $file" }
    }
    $pattern = [Regex]::new([Regex]::Escape($OldRoot) + '(?![A-Za-z0-9._-])')
    $utf8 = [Text.UTF8Encoding]::new($false)
    foreach ($file in $text) {
        $item = Get-Item -LiteralPath $file
        $stamp = $item.LastWriteTimeUtc
        $content = $utf8.GetString([IO.File]::ReadAllBytes($file))
        $updated = $pattern.Replace($content, $NewRoot.Replace('$', '$$'))
        if ($updated -ne $content) {
            [IO.File]::WriteAllBytes($file, $utf8.GetBytes($updated))
            [IO.File]::SetLastWriteTimeUtc($file, $stamp)
        }
    }
}

function Get-MotifIncompleteMarker {
    param([Parameter(Mandatory)][string] $RepoRoot)
    return Join-Path $RepoRoot 'bin/.seed-incomplete'
}

function Remove-MotifRestoredFolders {
    param([Parameter(Mandatory)][string] $RepoRoot, [string[]] $ObjDirectory)
    Remove-Item -LiteralPath (Join-Path $RepoRoot 'bin/Debug') -Recurse -Force -ErrorAction SilentlyContinue
    foreach ($objDirectory in $ObjDirectory) {
        Remove-Item -LiteralPath (Join-Path $RepoRoot $objDirectory) -Recurse -Force -ErrorAction SilentlyContinue
    }
    Remove-Item -LiteralPath (Get-MotifIncompleteMarker -RepoRoot $RepoRoot) -Force -ErrorAction SilentlyContinue
}

# A restore killed halfway leaves its marker; whatever it copied is removed so the build starts cold.
function Clear-MotifIncompleteSeed {
    param([Parameter(Mandatory)][string] $RepoRoot)
    if (-not (Test-Path -LiteralPath (Get-MotifIncompleteMarker -RepoRoot $RepoRoot))) { return $null }
    Remove-MotifRestoredFolders -RepoRoot $RepoRoot -ObjDirectory @(Get-MotifObjDirectories -RepoRoot $RepoRoot)
    return 'build seed: an unfinished restore was cleaned; this worktree builds cold'
}

# repo-relative csproj path by project directory ('' for the root) and by file name
function Get-MotifProjectIndex {
    param([Parameter(Mandatory)][string] $RepoRoot)
    $byDirectory = @{}
    $byName = @{}
    foreach ($project in @(& git -C $RepoRoot ls-files -- '*.csproj')) {
        $byDirectory[[IO.Path]::GetDirectoryName($project).Replace('\', '/')] = $project
        $byName[[IO.Path]::GetFileNameWithoutExtension($project)] = $project
    }
    return [pscustomobject]@{ ByDirectory = $byDirectory; ByName = $byName }
}

# The csproj of the nearest folder above Path that holds one; $null for a file no project owns.
function Get-MotifOwningProject {
    param([Parameter(Mandatory)] $Index, [Parameter(Mandatory)][string] $RelativePath)
    $directory = [IO.Path]::GetDirectoryName($RelativePath).Replace('\', '/')
    while ($true) {
        if ($Index.ByDirectory.ContainsKey($directory)) { return $Index.ByDirectory[$directory] }
        if (-not $directory) { return $null }
        $directory = [IO.Path]::GetDirectoryName($directory)
        if ($null -eq $directory) { $directory = '' }
        $directory = $directory.Replace('\', '/')
    }
}

if (-not ('MotifRootScan' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Linq;
using System.Collections.Concurrent;
using System.Threading.Tasks;
public static class MotifRootScan
{
    // True when the bytes hold the UTF-16 root, or the UTF-8 root inside a NUL-terminated string that does not end in ".pdb".
    public static bool Holds(byte[] data, byte[] utf16, byte[] utf8)
    {
        var span = new ReadOnlySpan<byte>(data);
        if (span.IndexOf(utf16) >= 0) return true;
        int from = 0;
        while (from <= data.Length - utf8.Length)
        {
            int at = span.Slice(from).IndexOf(utf8);
            if (at < 0) return false;
            int start = from + at;
            int end = start + utf8.Length;
            while (end < data.Length && data[end] != 0) end++;
            if (end < data.Length)
            {
                bool pdb = end - start >= 4 && data[end - 4] == (byte)'.' && data[end - 3] == (byte)'p' && data[end - 2] == (byte)'d' && data[end - 1] == (byte)'b';
                if (!pdb) return true;
            }
            from = start + 1;
        }
        return false;
    }

    public static string[] Scan(string[] files, byte[] utf16, byte[] utf8)
    {
        var found = new ConcurrentBag<string>();
        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, file =>
        {
            if (Holds(File.ReadAllBytes(file), utf16, utf8)) found.Add(file);
        });
        return found.ToArray();
    }
}
'@
}

<#
  .SYNOPSIS
  The csproj paths of the projects whose seeded assemblies still hold the old worktree root, as a path constant the compiler
  baked in (a [CallerFilePath] default is such a constant). Those assemblies would act on the saving worktree's files.
  The debug directory's pdb path always holds the root and is not counted.
#>
function Find-MotifProjectsHoldingRoot {
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][string] $OldRoot, [Parameter(Mandatory)][string[]] $ObjDirectory)
    $folders = @($ObjDirectory | ForEach-Object { Join-Path $RepoRoot $_ } | Where-Object { Test-Path -LiteralPath $_ -PathType Container })
    if ($folders.Count -eq 0) { return @() }
    $dlls = [string[]] @($folders | ForEach-Object { [IO.Directory]::EnumerateFiles($_, '*.dll', [IO.SearchOption]::AllDirectories) })
    $files = @([MotifRootScan]::Scan($dlls, [Text.Encoding]::Unicode.GetBytes($OldRoot), [Text.Encoding]::UTF8.GetBytes($OldRoot)))
    $index = Get-MotifProjectIndex -RepoRoot $RepoRoot
    $projects = [Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
    foreach ($file in $files) {
        $relative = [IO.Path]::GetRelativePath($RepoRoot, $file).Replace('\', '/')
        $name = $null
        if ($relative -match '^textediting/obj/([^/]+)/') {
            if ($index.ByName.ContainsKey($Matches[1])) { [void] $projects.Add($index.ByName[$Matches[1]]) }
        }
        elseif ($relative -match '^(.*?)/?obj/') {
            $directory = $Matches[1]
            if ($index.ByDirectory.ContainsKey($directory)) { [void] $projects.Add($index.ByDirectory[$directory]) }
        }
    }
    return @($projects)
}

<#
  .SYNOPSIS
  Seeds a fresh worktree from the exact commit's seed, else the nearest ancestor's. Returns one line for a normal outcome (restored, or a miss with its reason).
  Throws when a restore was attempted and failed, after removing what it copied; the worktree is then cold.

  .PARAMETER MSBuildArgument
  Extra arguments for the restore and the compiler-skipping build, which must equal the ones the worktree's later builds use.

  .PARAMETER SkipPrime
  Do the copy, the rewrite and the stamps but run no dotnet restore or build. For tests of the file handling.
#>
function Restore-MotifBuildSeedCore {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot, [string[]] $MSBuildArgument = @(), [switch] $SkipPrime)
    $objDirectories = @()
    $copied = $false
    try {
        if (Test-MotifBuildSeedDisabled) { return 'build seed: cold (disabled here)' }
        $RepoRoot = (Resolve-Path -LiteralPath $RepoRoot).ProviderPath
        $cleaned = Clear-MotifIncompleteSeed -RepoRoot $RepoRoot
        if ($cleaned) { return $cleaned }
        $fixHint = 'pwsh tools/Restore-BuildSeed.ps1 -CleanBuildOutput deletes the build output and re-seeds'
        if (Test-Path -LiteralPath (Join-Path $RepoRoot 'bin/Debug')) { return "build seed: cold (bin/Debug exists; $fixHint)" }
        $existingObj = @(Get-MotifObjDirectories -RepoRoot $RepoRoot)
        if ($existingObj.Count -gt 0) {
            $more = if ($existingObj.Count -gt 1) { " and $($existingObj.Count - 1) more" } else { '' }
            return "build seed: cold (an obj folder exists: $($existingObj[0])$more; $fixHint)"
        }
        $dirty = @(& git -C $RepoRoot status --porcelain)
        if ($LASTEXITCODE -ne 0) { throw 'git status failed' }
        if ($dirty.Count -gt 0) { return 'build seed: cold (the worktree has changes)' }
        Import-Module (Join-Path $PSScriptRoot 'MotifToolEnvironment.psm1') -Force -Global
        Initialize-MotifToolEnvironment -RepoRoot $RepoRoot
        $seedRoot = Get-MotifBuildSeedDirectory -RepoRoot $RepoRoot
        $seed = Find-MotifBuildSeed -RepoRoot $RepoRoot -SeedRoot $seedRoot -Key (Get-MotifBuildSeedKey -RepoRoot $RepoRoot)
        if ($null -eq $seed) { return 'build seed: cold (no seed for this commit or its last 50 ancestors)' }

        $changed = @()
        if (-not $seed.Exact) {
            $changed = @(& git -C $RepoRoot diff --name-only --no-renames $seed.Sha HEAD)
            if ($LASTEXITCODE -ne 0) { throw "git diff $($seed.Sha) HEAD failed" }
            $structural = @($changed | Where-Object { $_ -match $script:StructuralDiffPattern })
            if ($structural.Count -gt 0) { return "build seed: cold ($($structural[0]) changed since the nearest seed $($seed.Sha.Substring(0, 9)))" }
        }

        $objDirectories = @($seed.Manifest.objDirectories)
        $lock = Open-MotifSeedLock -Path (Join-Path $seed.Path 'LOCK') -Exclusive $false
        if ($null -eq $lock) { return 'build seed: cold (the seed is being evicted)' }
        try {
            $copied = $true
            New-Item -ItemType Directory -Force -Path (Join-Path $RepoRoot 'bin') | Out-Null
            [IO.File]::WriteAllText((Get-MotifIncompleteMarker -RepoRoot $RepoRoot), "$($seed.Sha)`n")
            Copy-MotifTree -From (Join-Path $seed.Path 'tree/bin/Debug') -To (Join-Path $RepoRoot 'bin/Debug')
            foreach ($objDirectory in $objDirectories) {
                Copy-MotifTree -From (Join-Path $seed.Path "tree/$objDirectory") -To (Join-Path $RepoRoot $objDirectory)
            }
            [IO.File]::WriteAllText((Join-Path $seed.Path 'USED'), "$([DateTime]::UtcNow.ToString('o'))`n")
        }
        finally { $lock.Dispose() }

        $folders = @((Join-Path $RepoRoot 'bin/Debug')) + @($objDirectories | ForEach-Object { Join-Path $RepoRoot $_ })
        Update-MotifSeedRoot -RepoRoot $RepoRoot -OldRoot ([string] $seed.Manifest.root) -NewRoot $RepoRoot -Folder $folders
        $stamp = [DateTime]::Parse([string] $seed.Manifest.sourceStampUtc, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind)
        Set-MotifSourceStamps -RepoRoot $RepoRoot -Stamp $stamp

        if (-not $SkipPrime) {
            $before = @{}
            foreach ($file in @(Get-MotifSeedFiles -Root $folders)) { $before[$file.FullName] = $file.LastWriteTimeUtc }
            Import-Module (Join-Path $PSScriptRoot 'MotifRestore.psm1') -Force -Global
            $solution = Join-Path $RepoRoot 'Motif.sln'
            $nodes = Get-MotifBuildNodeLimit
            $restore = Invoke-MotifRestore -Target $solution -MaxNodes $nodes
            if ($restore.ExitCode -ne 0) { throw 'restore failed' }
            $arguments = @('build', $solution, '--configuration', 'Debug', '--nologo', '--no-restore', '-v:q', '-nodeReuse:false', '-p:SkipCompilerExecution=true')
            if ($nodes -gt 0) { $arguments += "-m:$nodes" }
            $output = @(& dotnet @arguments @MSBuildArgument 2>&1)
            if ($LASTEXITCODE -ne 0) { $firstError = @($output | Where-Object { $_ -match ' error ' } | Select-Object -First 1)[0]
            throw "the compiler-skipping build failed: $firstError" }
            # What the two commands rewrote keeps its old mtime; what they created gets the stamp.
            foreach ($file in @(Get-MotifSeedFiles -Root $folders)) {
                if ($before.ContainsKey($file.FullName)) {
                    if ($file.LastWriteTimeUtc -ne $before[$file.FullName]) { [IO.File]::SetLastWriteTimeUtc($file.FullName, $before[$file.FullName]) }
                }
                else { [IO.File]::SetLastWriteTimeUtc($file.FullName, $stamp) }
            }
        }

        $now = [DateTime]::UtcNow
        $index = Get-MotifProjectIndex -RepoRoot $RepoRoot
        $recompile = [Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
        foreach ($name in $changed) {
            $path = Join-Path $RepoRoot $name
            if (Test-Path -LiteralPath $path -PathType Leaf) { [IO.File]::SetLastWriteTimeUtc($path, $now) }
            else {
                # A deleted file leaves nothing newer behind, so its project is made to look changed.
                $owner = Get-MotifOwningProject -Index $index -RelativePath $name
                if ($owner) { [void] $recompile.Add($owner) }
            }
        }
        $deletedProjects = $recompile.Count
        $stopwatch = [Diagnostics.Stopwatch]::StartNew()
        $holding = @(Find-MotifProjectsHoldingRoot -RepoRoot $RepoRoot -OldRoot ([string] $seed.Manifest.root) -ObjDirectory $objDirectories)
        foreach ($project in $holding) { [void] $recompile.Add($project) }
        foreach ($project in $recompile) { [IO.File]::SetLastWriteTimeUtc((Join-Path $RepoRoot $project), $now) }
        Remove-Item -LiteralPath (Get-MotifIncompleteMarker -RepoRoot $RepoRoot) -Force
        $script:RestoreDetail = @{ result = $(if ($seed.Exact) { 'exact' } else { 'ancestor' }); seedSha = $seed.Sha; changedFiles = $changed.Count; holdingRoot = $holding.Count; deletedProjects = $deletedProjects }
        $kind = if ($seed.Exact) { 'exact' } else { "ancestor, $($changed.Count) changed files" }
        return "build seed: restored $($seed.Sha.Substring(0, 9)) ($kind; $($holding.Count) projects hold the old root and $deletedProjects hold deleted files, marked for recompile; scan $([Math]::Round($stopwatch.Elapsed.TotalSeconds, 1)) s)"
    }
    catch {
        if ($copied) { Remove-MotifRestoredFolders -RepoRoot $RepoRoot -ObjDirectory $objDirectories }
        throw (Get-MotifSeedFailureMessage -Verb 'restore' -Cause $_.Exception.Message)
    }
}

# Every attempt appends one receipt line (tools/MotifBuildReceipts.psm1) and a restore leaves obj/.build-seed.json in the worktree.
# Neither can fail the restore.
function Restore-MotifBuildSeed {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot, [string[]] $MSBuildArgument = @(), [switch] $SkipPrime, [switch] $CleanBuildOutput)
    $script:RestoreDetail = @{}
    $deletedText = ''
    if ($CleanBuildOutput -and -not (Test-MotifBuildSeedDisabled)) {
        # Exactly what the restore treats as build output: bin/Debug and every folder Get-MotifObjDirectories lists; never source.
        $resolvedRoot = (Resolve-Path -LiteralPath $RepoRoot).ProviderPath
        $objFolders = @(Get-MotifObjDirectories -RepoRoot $resolvedRoot)
        $targets = @(@('bin/Debug') + $objFolders | Where-Object { Test-Path -LiteralPath (Join-Path $resolvedRoot $_) })
        Remove-MotifRestoredFolders -RepoRoot $resolvedRoot -ObjDirectory $objFolders
        $deletedText = "build seed: deleted $($targets.Count) build output folders: $($targets -join ', ')`n"
    }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $message = $null
    $failure = $null
    try { $message = Restore-MotifBuildSeedCore -RepoRoot $RepoRoot -MSBuildArgument $MSBuildArgument -SkipPrime:$SkipPrime }
    catch { $failure = $_ }
    try {
        $detail = $script:RestoreDetail
        $text = if ($failure) { $failure.Exception.Message } else { [string] $message }
        if (-not $detail.ContainsKey('result')) { $detail = @{ result = $(if ($failure) { 'failed' } else { 'miss' }); reason = $text; changedFiles = 0; seedSha = '' } }
        $resolved = (Resolve-Path -LiteralPath $RepoRoot).ProviderPath
        Import-Module (Join-Path $PSScriptRoot 'MotifBuildReceipts.psm1') -Force
        $receipt = [ordered]@{ worktree = $resolved; head = (Get-MotifHeadSha -RepoRoot $resolved); seconds = [Math]::Round($clock.Elapsed.TotalSeconds, 1) }
        foreach ($key in $detail.Keys) { $receipt[$key] = $detail[$key] }
        Add-MotifReceipt -RepoRoot $resolved -Log restore -Value $receipt
        if ($detail.result -in 'exact', 'ancestor') {
            $obj = Join-Path $resolved 'obj'
            New-Item -ItemType Directory -Force -Path $obj | Out-Null
            [IO.File]::WriteAllText((Join-Path $obj '.build-seed.json'), ((@{ seeded = $true; timeUtc = [DateTime]::UtcNow.ToString('o') } + $detail) | ConvertTo-Json -Compress))
        }
    }
    catch { }
    if ($failure) { throw $failure }
    return "$deletedText$message"
}

Export-ModuleMember -Function Clear-MotifIncompleteSeed, Find-MotifProjectsHoldingRoot, Save-MotifBuildSeed, Restore-MotifBuildSeed, Get-MotifBuildSeedKey, Get-MotifBuildSeedDirectory, Find-MotifBuildSeed, Remove-MotifSeedsOverCap, Get-MotifSeedList, Open-MotifSeedLock, Get-MotifObjDirectories
