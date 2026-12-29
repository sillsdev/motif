Set-StrictMode -Version Latest

<#
  .SYNOPSIS
  Detects new untracked .fwdata files left in the working tree by tests outside bin/.cache/, build templates, and active results/temp directories.
#>

$script:FwdataFilePattern = '(?i)\.fwdata($|\.(lock|wal|shm|journal)$)'

function Get-MotifTrackedFwdata {
    param([Parameter(Mandatory)][string] $RepoRoot)
    $tracked = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $listed = (& git -C $RepoRoot ls-files -z 2>$null) -join ''
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrEmpty($listed)) { return ,$tracked }
    foreach ($entry in $listed.Split([char] 0, [StringSplitOptions]::RemoveEmptyEntries)) {
        if ([string]::IsNullOrEmpty($entry)) { continue }
        $normalized = $entry.Replace('\', '/')
        if ($normalized -match $script:FwdataFilePattern) { [void] $tracked.Add($normalized) }
    }
    return ,$tracked
}

function Get-MotifUntrackedFwdata {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [AllowEmptyCollection()][AllowNull()][string[]] $AllowedRoot = @()
    )

    $rootFull = [IO.Path]::GetFullPath($RepoRoot).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
    $allowedDirs = [System.Collections.Generic.List[string]]::new()
    if ($null -ne $AllowedRoot) {
        foreach ($allowed in $AllowedRoot) {
            if ([string]::IsNullOrWhiteSpace($allowed)) { continue }
            $full = [IO.Path]::GetFullPath($allowed).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
            if ([string]::IsNullOrEmpty($full)) { continue }
            if ($full.StartsWith($rootFull + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
                [string]::Equals($full, $rootFull, [StringComparison]::OrdinalIgnoreCase)) {
                $allowedDirs.Add($full)
            }
        }
    }

    $tracked = Get-MotifTrackedFwdata -RepoRoot $rootFull
    $found = [System.Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
    $stack = [System.Collections.Generic.Stack[string]]::new()
    $stack.Push($rootFull)

    while ($stack.Count -gt 0) {
        $dir = $stack.Pop()
        $relDir = if ($dir.Length -eq $rootFull.Length) { '' } else { $dir.Substring($rootFull.Length + 1).Replace('\', '/') }

        if ($relDir -and (
            $relDir -eq '.git' -or
            $relDir -eq 'bin/.cache' -or
            $relDir -match '(^|/)(obj|node_modules)$' -or
            $relDir -match '^bin/[^/]+/(?:[^/]+/|tests/prepared/[^/]+/)?Templates$'
        )) {
            continue
        }
        $skipAllowed = $false
        foreach ($allowed in $allowedDirs) {
            if ([string]::Equals($dir, $allowed, [StringComparison]::OrdinalIgnoreCase) -or
                $dir.StartsWith($allowed + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
                $skipAllowed = $true
                break
            }
        }
        if ($skipAllowed) { continue }

        try {
            $files = @([IO.Directory]::EnumerateFiles($dir))
        }
        catch [IO.DirectoryNotFoundException], [IO.FileNotFoundException] {
            continue
        }
        foreach ($file in $files) {
            if ([string]::IsNullOrEmpty($file)) { continue }
            $name = [IO.Path]::GetFileName($file)
            if ([string]::IsNullOrEmpty($name) -or $name -notmatch $script:FwdataFilePattern) { continue }
            $relative = if ($relDir) { "$relDir/$name" } else { $name }
            if (-not $tracked.Contains($relative)) { [void] $found.Add($relative) }
        }
        try {
            $subdirs = @([IO.Directory]::EnumerateDirectories($dir))
        }
        catch [IO.DirectoryNotFoundException], [IO.FileNotFoundException] {
            continue
        }
        foreach ($sub in $subdirs) {
            if ([string]::IsNullOrEmpty($sub)) { continue }
            try {
                $info = [IO.DirectoryInfo]::new($sub)
                if (-not $info.Exists -or ($info.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
                $stack.Push($sub)
            }
            catch [IO.DirectoryNotFoundException], [IO.FileNotFoundException] {
                continue
            }
        }
    }

    return @($found)
}

function Find-MotifLeakedFwdata {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][AllowEmptyCollection()][string[]] $Before,
        [Parameter(Mandatory)][AllowEmptyCollection()][string[]] $After
    )

    $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($item in $Before) { if ($item) { [void] $seen.Add($item.Replace('\', '/')) } }
    $leaked = [System.Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
    foreach ($item in $After) {
        if (-not $item) { continue }
        $normalized = $item.Replace('\', '/')
        if (-not $seen.Contains($normalized)) { [void] $leaked.Add($normalized) }
    }
    return @($leaked)
}

Export-ModuleMember -Function Get-MotifUntrackedFwdata, Find-MotifLeakedFwdata
