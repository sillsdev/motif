Set-StrictMode -Version Latest

# The API surface of a git ref, read from files the repository already generates or checks in. Nothing is listed by hand:
#   verb, flag      tests/SIL.Motif.Tests.Cli/Golden/commands/*.txt (one line per released verb with its usage)
#   mcp tool, param tests/SIL.Motif.Tests.Mcp/Golden/tools/<profile>/ (_index.json and one golden per tool)
#   refusal code    src/SIL.Motif.Contract/Commands/**/Refusal*.cs (the const strings)
#   output field    JSON goldens under tests/SIL.Motif.Tests.Cli/Golden, tests/SIL.Motif.Tests.Contract/Golden and
#                   tests/SIL.Motif.Tests.Mcp/Golden (every key path, arrays collapsed to [])
# Each item is a string "<category>|<name>". Get-SurfaceDelta compares two sets; tools/Get-SurfaceDelta.ps1 prints it.

$script:SurfaceDirs = @(
    'src/SIL.Motif.Contract/Commands'
    'tests/SIL.Motif.Tests.Cli/Golden'
    'tests/SIL.Motif.Tests.Contract/Golden'
    'tests/SIL.Motif.Tests.Mcp/Golden'
)

$script:CommandListDir = 'tests/SIL.Motif.Tests.Cli/Golden/commands'
$script:LegacyCommandList = 'tests/SIL.Motif.Tests.Cli/Golden/commands.txt'

$script:Categories = [ordered]@{
    'verb'    = 'CLI verbs'
    'flag'    = 'CLI flags'
    'tool'    = 'MCP tools'
    'param'   = 'MCP tool parameters'
    'refusal' = 'Refusal codes'
    'field'   = 'JSON output fields'
}

function Invoke-SurfaceGit {
    param([string] $Repo, [string[]] $GitArgs)
    $out = & git -C $Repo @GitArgs 2>&1
    if ($LASTEXITCODE -ne 0) { throw "git $($GitArgs -join ' ') failed: $($out | Out-String)" }
    $out
}

# Key paths of a parsed JSON value: "a.b", "a.list[].c". Arrays collapse, so a longer list adds nothing.
function Get-JsonKeyPaths {
    param($Node, [string] $Prefix, [System.Collections.Generic.HashSet[string]] $Into, [int] $Depth = 0)
    if ($Depth -gt 12 -or $null -eq $Node) { return }
    if ($Node -is [System.Collections.IEnumerable] -and $Node -isnot [string]) {
        foreach ($item in $Node) { Get-JsonKeyPaths -Node $item -Prefix "$Prefix[]" -Into $Into -Depth ($Depth + 1) }
        return
    }
    if ($Node -is [pscustomobject]) {
        foreach ($p in $Node.PSObject.Properties) {
            $path = if ($Prefix) { "$Prefix.$($p.Name)" } else { $p.Name }
            [void] $Into.Add($path)
            Get-JsonKeyPaths -Node $p.Value -Prefix $path -Into $Into -Depth ($Depth + 1)
        }
    }
}

function Read-JsonFile([string] $Path) {
    try { Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json -Depth 100 } catch { $null }
}

# Returns a HashSet of "<category>|<name>" for the repository at $Ref.
function Get-Surface {
    [CmdletBinding()]
    param([Parameter(Mandatory)] [string] $Repo, [Parameter(Mandatory)] [string] $Ref)

    $set = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
    $present = @($script:SurfaceDirs | Where-Object { @(Invoke-SurfaceGit $Repo @('ls-tree', '--name-only', $Ref, '--', "$_/")).Count -gt 0 })
    if ($present.Count -eq 0) { return , $set }

    $work = Join-Path ([System.IO.Path]::GetTempPath()) ("surface-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $work | Out-Null
    try {
        $tar = Join-Path $work 'tree.tar'
        Invoke-SurfaceGit $Repo (@('archive', '--format=tar', "--output=$tar", $Ref, '--') + $present) | Out-Null
        $root = Join-Path $work 'tree'
        New-Item -ItemType Directory -Path $root | Out-Null
        & tar -xf $tar -C $root
        if ($LASTEXITCODE -ne 0) { throw 'tar could not unpack the git archive.' }

        # Verbs and flags: each line is "<verb>: <usage> OR <usage>".
        # Read the per-family directory when present, falling back to the legacy single file so
        # base-vs-head diffs spanning the split compare cleanly.
        $commandLines = @()
        $commandListDir = Join-Path $root $script:CommandListDir
        $legacyCommandList = Join-Path $root $script:LegacyCommandList
        $familyFiles = @(if (Test-Path $commandListDir) { Get-ChildItem -LiteralPath $commandListDir -Filter '*.txt' | Sort-Object Name })
        if ($familyFiles.Count -gt 0) {
            $commandLines = @($familyFiles | ForEach-Object { Get-Content -LiteralPath $_.FullName -Encoding UTF8 })
        } elseif (Test-Path $legacyCommandList) {
            $commandLines = @(Get-Content -LiteralPath $legacyCommandList -Encoding UTF8)
        }
        foreach ($line in $commandLines) {
            if ([string]::IsNullOrWhiteSpace($line)) { continue }
            $verb, $usage = $line -split ': ', 2
            [void] $set.Add("verb|$verb")
            foreach ($m in [regex]::Matches([string] $usage, '(?<![\w-])--[a-z][a-z0-9-]*')) { [void] $set.Add("flag|$verb $($m.Value)") }
        }

        # MCP tools per profile, and their parameters.
        $toolsDir = Join-Path $root 'tests/SIL.Motif.Tests.Mcp/Golden/tools'
        if (Test-Path $toolsDir) {
            foreach ($profileDir in Get-ChildItem $toolsDir -Directory) {
                $profileName = $profileDir.Name
                $index = Join-Path $profileDir.FullName '_index.json'
                if (Test-Path $index) { foreach ($t in @(Read-JsonFile $index)) { [void] $set.Add("tool|$profileName/$t") } }
                foreach ($f in Get-ChildItem $profileDir.FullName -Filter '*.json' | Where-Object { $_.Name -ne '_index.json' }) {
                    $j = Read-JsonFile $f.FullName
                    if (-not $j -or -not $j.PSObject.Properties['inputSchema']) { continue }
                    $props = $j.inputSchema.PSObject.Properties['properties']
                    if (-not $props -or $null -eq $props.Value) { continue }
                    foreach ($p in $props.Value.PSObject.Properties) { [void] $set.Add("param|$profileName/$($f.BaseName).$($p.Name)") }
                }
            }
        }

        # Refusal codes.
        $cmdSrc = Join-Path $root 'src/SIL.Motif.Contract/Commands'
        if (Test-Path $cmdSrc) {
            foreach ($f in Get-ChildItem $cmdSrc -Recurse -Filter '*.cs' | Where-Object { $_.Name -like 'RefusalCodes*.cs' -or $_.Name -like 'Refusals.*.cs' }) {
                foreach ($m in [regex]::Matches((Get-Content -LiteralPath $f.FullName -Raw), 'const\s+string\s+\w+\s*=\s*"([^"]+)"')) {
                    [void] $set.Add("refusal|$($m.Groups[1].Value)")
                }
            }
        }

        # Output fields, from the JSON goldens. Tool descriptors are not output.
        foreach ($g in 'tests/SIL.Motif.Tests.Cli/Golden', 'tests/SIL.Motif.Tests.Contract/Golden', 'tests/SIL.Motif.Tests.Mcp/Golden') {
            $dir = Join-Path $root $g
            if (-not (Test-Path $dir)) { continue }
            $skip = [regex]::Escape((Join-Path $dir 'help')) + '|' + [regex]::Escape((Join-Path $dir 'tools'))
            foreach ($f in Get-ChildItem $dir -Recurse -Filter '*.json') {
                if ($f.FullName -match "^($skip)[\\/]") { continue }
                $j = Read-JsonFile $f.FullName
                if ($null -eq $j) { continue }
                $paths = [System.Collections.Generic.HashSet[string]]::new()
                Get-JsonKeyPaths -Node $j -Prefix '' -Into $paths
                $rel = $f.FullName.Substring($dir.Length + 1) -replace '\\', '/'
                $short = ($g -split '/')[1] -replace '^SIL\.Motif\.Tests\.', ''
                foreach ($p in $paths) { [void] $set.Add("field|$short/$rel $p") }
            }
        }
    } finally {
        Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
    }
    , $set
}

# Added and removed items between two refs, grouped by category.
function Get-SurfaceDelta {
    [CmdletBinding()]
    param([string] $Repo = '.', [Parameter(Mandatory)] [string] $Base, [Parameter(Mandatory)] [string] $Head)

    # A ref without either the per-family folder or the legacy command list has no readable verbs.
    foreach ($ref in $Base, $Head) {
        $hasDir = @(Invoke-SurfaceGit $Repo @('ls-tree', '--name-only', $ref, '--', "$($script:CommandListDir)/") | Where-Object { $_ -like '*.txt' }).Count -gt 0
        $hasLegacy = @(Invoke-SurfaceGit $Repo @('ls-tree', '--name-only', $ref, '--', $script:LegacyCommandList)).Count -gt 0
        if (-not $hasDir -and -not $hasLegacy) {
            return [pscustomobject]@{ Base = $Base; Head = $Head; Comparable = $false; Added = @(); Removed = @(); Net = 0 }
        }
    }
    $baseSet = Get-Surface -Repo $Repo -Ref $Base
    $headSet = Get-Surface -Repo $Repo -Ref $Head
    $added = @($headSet | Where-Object { -not $baseSet.Contains($_) } | Sort-Object)
    $removed = @($baseSet | Where-Object { -not $headSet.Contains($_) } | Sort-Object)
    [pscustomobject]@{
        Base    = $Base
        Head    = $Head
        Comparable = $true
        Added   = $added
        Removed = $removed
        Net     = $added.Count - $removed.Count
    }
}

# Markdown for a sticky PR comment. $Marker lets the workflow find and update its earlier comment.
function Format-SurfaceDelta {
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Delta, [int] $MaxPerList = 60, [string] $Marker = '<!-- surface-delta -->')

    $sb = [System.Text.StringBuilder]::new()
    [void] $sb.AppendLine($Marker)
    [void] $sb.AppendLine('## API surface delta')
    [void] $sb.AppendLine()
    if (-not $Delta.Comparable) {
        [void] $sb.AppendLine('The surface cannot be compared: one side has the old layout, without Golden/commands/ or Golden/commands.txt.')
        return $sb.ToString()
    }
    if ($Delta.Added.Count -eq 0 -and $Delta.Removed.Count -eq 0) {
        [void] $sb.AppendLine('No surface change.')
        return $sb.ToString()
    }
    $net = if ($Delta.Net -gt 0) { "+$($Delta.Net)" } else { "$($Delta.Net)" }
    [void] $sb.AppendLine("**Net $net** ($($Delta.Added.Count) added, $($Delta.Removed.Count) removed)")
    [void] $sb.AppendLine()
    [void] $sb.AppendLine('| Surface | Added | Removed | Net |')
    [void] $sb.AppendLine('|---|---:|---:|---:|')
    foreach ($c in $script:Categories.Keys) {
        $a = @($Delta.Added | Where-Object { $_.StartsWith("$c|") })
        $r = @($Delta.Removed | Where-Object { $_.StartsWith("$c|") })
        if ($a.Count + $r.Count -eq 0) { continue }
        $n = $a.Count - $r.Count
        [void] $sb.AppendLine("| $($script:Categories[$c]) | $($a.Count) | $($r.Count) | $(if ($n -gt 0) { "+$n" } else { $n }) |")
    }
    [void] $sb.AppendLine()
    foreach ($c in $script:Categories.Keys) {
        $a = @($Delta.Added | Where-Object { $_.StartsWith("$c|") } | ForEach-Object { $_.Substring($c.Length + 1) })
        $r = @($Delta.Removed | Where-Object { $_.StartsWith("$c|") } | ForEach-Object { $_.Substring($c.Length + 1) })
        if ($a.Count + $r.Count -eq 0) { continue }
        [void] $sb.AppendLine("<details><summary>$($script:Categories[$c]): +$($a.Count) -$($r.Count)</summary>")
        [void] $sb.AppendLine()
        foreach ($pair in @(@('+', $a), @('-', $r))) {
            $items = @($pair[1])
            foreach ($i in ($items | Select-Object -First $MaxPerList)) { [void] $sb.AppendLine("- ``$($pair[0])`` ``$i``") }
            if ($items.Count -gt $MaxPerList) { [void] $sb.AppendLine("- ``$($pair[0])`` ... and $($items.Count - $MaxPerList) more") }
        }
        [void] $sb.AppendLine()
        [void] $sb.AppendLine('</details>')
        [void] $sb.AppendLine()
    }
    [void] $sb.AppendLine('Growth needs a "Replaces or folds into" answer; see the agent-api-design skill. This report never fails the build.')
    $sb.ToString()
}

Export-ModuleMember -Function Get-Surface, Get-SurfaceDelta, Format-SurfaceDelta
