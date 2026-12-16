Set-StrictMode -Version Latest

$script:literalTrait = 'Trait\(\s*"(Quarantine|QuarantineOffLinux)"\s*,\s*"([^"]*)"\s*\)'
$script:declaration = 'public\s+(?:(?:static|async|sealed|partial|abstract)\s+)*' +
    '(?:(?:class|record|struct)\s+(\w+)|[\w<>\[\],.?]+\s+(\w+)\s*\()'

# The one reader of the Quarantine and QuarantineOffLinux traits; it refuses any form it cannot read.
# Returns Trait, Issue (number), Test (Class.Method, or the class) and File per trait.
function Get-QuarantineTrait {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $Path, [string] $RelativeTo)

    $name = $Path
    if ($RelativeTo) { $name = [IO.Path]::GetRelativePath($RelativeTo, $Path).Replace('\', '/') }
    $text = [IO.File]::ReadAllText($Path)

    # A trait line that is not one literal trait (constant, concatenation, two on a line) is unreadable.
    $lineNumber = 0
    foreach ($line in $text -split "`n") {
        $lineNumber++
        if ($line -notmatch 'Trait' -or $line -cnotmatch 'Quarantine') { continue }
        $literals = [regex]::Matches($line, $script:literalTrait).Count
        # A call quoted inside a string (an escaped quote follows) is test data, not a trait.
        $calls = [regex]::Matches($line, '\bTrait\s*\((?!\s*\\")').Count
        if ($calls -eq 0) { continue }
        if ($literals -ne 1 -or $calls -ne 1) {
            throw "COULDN'T CHECK ${name}:$lineNumber looks like a Quarantine trait but is not one literal " +
                '[Trait("Quarantine", "#123")]: use a literal, one trait per line.'
        }
    }

    foreach ($m in [regex]::Matches($text, $script:literalTrait)) {
        $trait = $m.Groups[1].Value
        if ($m.Groups[2].Value -notmatch '\A#[0-9]+\z') {
            throw "$trait trait '$($m.Groups[2].Value)' in $Path must be the open issue, " +
                "like [Trait(""$trait"", ""#123"")]."
        }
        $after = [regex]::Match($text.Substring($m.Index + $m.Length), $script:declaration)
        # The enclosing class is the last one less indented than the trait, so helper classes are skipped.
        $lineStart = $text.LastIndexOf("`n", [Math]::Max($m.Index - 1, 0)) + 1
        $indent = ([regex]::Match($text.Substring($lineStart), '\A[ \t]*')).Length
        $class = [regex]::Matches($text.Substring(0, $m.Index),
                '(?m)^([ \t]*)[^\r\n]*?\b(?:class|record|struct)\s+(\w+)') |
            Where-Object { $_.Groups[1].Length -lt $indent } | Select-Object -Last 1
        $test = if (-not $after.Success) { '(unknown test)' }
            elseif ($after.Groups[1].Success) { $after.Groups[1].Value }
            elseif ($class) { "$($class.Groups[2].Value).$($after.Groups[2].Value)" }
            else { $after.Groups[2].Value }
        [pscustomobject]@{
            Trait = $trait; Issue = [int]$m.Groups[2].Value.Substring(1); Test = $test; File = $name
        }
    }
}

# Checks each trait against its issue. Lookup takes the number and returns State: open, closed, missing or
# pullrequest; a throw or any other answer is "couldn't check", never clean.
function Test-QuarantineIssue {
    [CmdletBinding()]
    param([object[]] $Trait = @(), [Parameter(Mandatory)][scriptblock] $Lookup)

    $states = @{}
    foreach ($issue in @($Trait | ForEach-Object { $_.Issue } | Sort-Object -Unique)) {
        try {
            $answer = & $Lookup $issue
            $hasState = $null -ne $answer -and $answer.PSObject.Properties['State']
            $state = if ($hasState) { [string]$answer.State } else { '' }
            $known = $state -in 'open', 'closed', 'missing', 'pullrequest'
            $states[$issue] = if ($known) { $state } else { "unreadable:$state" }
        } catch { $states[$issue] = 'error:' + (($_.Exception.Message -replace '\s+', ' ').Trim()) }
    }

    $closed = @(); $missing = @(); $pulls = @(); $unchecked = @(); $lines = @()
    foreach ($t in $Trait) {
        $state = $states[$t.Issue]
        $where = "$($t.Test) ($($t.File)) is quarantined on #$($t.Issue)"
        if ($state -eq 'open') { continue }
        elseif ($state -eq 'closed') {
            $closed += $t
            $lines += "- $where, which is closed: fix the test and drop the trait, or reopen the issue."
        } elseif ($state -eq 'missing') {
            $missing += $t
            $lines += "- $where, which does not exist: name a real open issue."
        } elseif ($state -eq 'pullrequest') {
            $pulls += $t
            $lines += "- $where, which is a pull request, not an issue: name a real open issue."
        } else {
            $unchecked += $t
            $why = $state -replace '^(error|unreadable):', ''
            $lines += "- COULDN'T CHECK $($t.Test) ($($t.File)) on #$($t.Issue): $why"
        }
    }
    [pscustomobject]@{
        Failed = ($closed.Count + $missing.Count + $pulls.Count + $unchecked.Count) -gt 0
        Closed = $closed; Missing = $missing; PullRequest = $pulls; Unchecked = $unchecked; Lines = $lines
    }
}

Export-ModuleMember -Function Get-QuarantineTrait, Test-QuarantineIssue
