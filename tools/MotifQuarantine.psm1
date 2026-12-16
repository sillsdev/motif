Set-StrictMode -Version Latest

# The one reader of [Trait("Quarantine", "#N")] and [Trait("QuarantineOffLinux", "#N")]. Returns one entry per trait:
# Trait, Issue (the number), Test (Class.Method, or the class for a class-level trait) and File. A malformed value throws.
function Get-QuarantineTrait {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $Path, [string] $RelativeTo)

    $text = [IO.File]::ReadAllText($Path)
    foreach ($m in [regex]::Matches($text, 'Trait\(\s*"(Quarantine|QuarantineOffLinux)"\s*,\s*"([^"]*)"')) {
        $trait = $m.Groups[1].Value
        if ($m.Groups[2].Value -notmatch '\A#[0-9]+\z') {
            throw "$trait trait '$($m.Groups[2].Value)' in $Path must be the open issue, like [Trait(""$trait"", ""#123"")]."
        }
        $after = [regex]::Match($text.Substring($m.Index + $m.Length), 'public\s+(?:(?:static|async|sealed|partial|abstract)\s+)*(?:(?:class|record|struct)\s+(\w+)|[\w<>\[\],.?]+\s+(\w+)\s*\()')
        # The enclosing class is the last one declared less indented than the trait, so nested helper classes are skipped.
        $lineStart = $text.LastIndexOf("`n", [Math]::Max($m.Index - 1, 0)) + 1
        $indent = ([regex]::Match($text.Substring($lineStart), '\A[ \t]*')).Length
        $class = [regex]::Matches($text.Substring(0, $m.Index), '(?m)^([ \t]*)[^\r\n]*?\b(?:class|record|struct)\s+(\w+)') |
            Where-Object { $_.Groups[1].Length -lt $indent } | Select-Object -Last 1
        $test = if (-not $after.Success) { '(unknown test)' }
            elseif ($after.Groups[1].Success) { $after.Groups[1].Value }
            elseif ($class) { "$($class.Groups[2].Value).$($after.Groups[2].Value)" }
            else { $after.Groups[2].Value }
        [pscustomobject]@{ Trait = $trait; Issue = [int]$m.Groups[2].Value.Substring(1); Test = $test; File = $(if ($RelativeTo) { [IO.Path]::GetRelativePath($RelativeTo, $Path).Replace('\', '/') } else { $Path }) }
    }
}

# Checks each quarantine trait against its issue. Lookup is called with the issue number and returns an object whose State
# is 'open', 'closed' or 'missing'; it throws when GitHub cannot be reached. Anything else (no state, a throw) is
# "couldn't check", which is never clean. Returns Failed (bool), Closed, Missing, Unchecked and the report Lines.
function Test-QuarantineIssue {
    [CmdletBinding()]
    param([object[]] $Trait = @(), [Parameter(Mandatory)][scriptblock] $Lookup)

    $closed = [System.Collections.Generic.List[object]]::new()
    $missing = [System.Collections.Generic.List[object]]::new()
    $unchecked = [System.Collections.Generic.List[object]]::new()
    $states = @{}
    foreach ($issue in @($Trait | ForEach-Object { $_.Issue } | Sort-Object -Unique)) {
        try {
            $answer = & $Lookup $issue
            $state = if ($null -ne $answer -and $answer.PSObject.Properties['State']) { [string]$answer.State } else { '' }
            $states[$issue] = if ($state -in 'open', 'closed', 'missing') { $state } else { "unreadable:$state" }
        } catch { $states[$issue] = 'error:' + (($_.Exception.Message -replace '\s+', ' ').Trim()) }
    }
    foreach ($t in $Trait) {
        $state = $states[$t.Issue]
        if ($state -eq 'closed') { $closed.Add($t) }
        elseif ($state -eq 'missing') { $missing.Add($t) }
        elseif ($state -ne 'open') { $unchecked.Add([pscustomobject]@{ Trait = $t; Why = $state }) }
    }

    $lines = [System.Collections.Generic.List[string]]::new()
    foreach ($t in $closed) { $lines.Add("- $($t.Test) ($($t.File)) is quarantined on #$($t.Issue), which is closed: fix the test and drop the trait, or reopen the issue.") }
    foreach ($t in $missing) { $lines.Add("- $($t.Test) ($($t.File)) is quarantined on #$($t.Issue), which does not exist: name a real open issue.") }
    foreach ($u in $unchecked) {
        $lines.Add("- COULDN'T CHECK $($u.Trait.Test) ($($u.Trait.File)) on #$($u.Trait.Issue): $($u.Why -replace '^(error|unreadable):', '')")
    }
    [pscustomobject]@{
        Failed = ($closed.Count + $missing.Count + $unchecked.Count) -gt 0
        Closed = $closed.ToArray(); Missing = $missing.ToArray(); Unchecked = $unchecked.ToArray(); Lines = $lines.ToArray()
    }
}

Export-ModuleMember -Function Get-QuarantineTrait, Test-QuarantineIssue
