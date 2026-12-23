Set-StrictMode -Version Latest

# The pinned test inputs: one verified copy per user in a machine cache, and a copy of that in each worktree.

$script:Sets = @(
    [pscustomobject]@{
        Name = 'conformance fixture'; Script = 'evals/Get-ConformanceFixture.ps1'; Arguments = @{}
        Variable = 'MOTIF_TEST_CONFORMANCE'; Lock = 'conformance.lock.json'
    }
    [pscustomobject]@{
        Name = 'synthetic samples'; Script = 'evals/Get-SyntheticSamples.ps1'; Arguments = @{ Download = $true }
        Variable = 'MOTIF_SYNTHETIC_SAMPLES'; Lock = 'synthetic-samples.lock.json'
    }
)
$script:FixCommand = 'pwsh ./evals/Get-PinnedInputs.ps1'
# Set while provisioning runs under a time budget; a script run by hand has none. A table read without a scope
# prefix, because $script: in a function called from a script in this module's scope names that script's scope.
$MotifPinnedBudget = @{ Deadline = $null }

<#
  .SYNOPSIS
  The per-user folder that holds the pinned inputs; MOTIF_PINNED_INPUT_CACHE names another.

  .DESCRIPTION
  XDG_CACHE_HOME is not consulted: test.ps1 moves it to a folder per checkout.
#>
function Get-MotifPinnedInputCacheRoot {
    [CmdletBinding()]
    param()
    if ($env:MOTIF_PINNED_INPUT_CACHE) { return [IO.Path]::GetFullPath($env:MOTIF_PINNED_INPUT_CACHE) }
    if ($IsWindows) { return Join-Path $env:LOCALAPPDATA 'motif\pinned-inputs' }
    return Join-Path $env:HOME '.cache/motif/pinned-inputs'
}

# A reflink copy where the file system offers one, else a plain copy. Never a link: the verifiers refuse linked paths.
function Copy-MotifPinnedTree {
    param([Parameter(Mandatory)][string] $From, [Parameter(Mandatory)][string] $To)
    if (-not $IsWindows) {
        $flags = if ($IsMacOS) { @('-c', '-R') } else { @('-R', '--reflink=auto') }
        $null = & cp @flags -- $From $To 2>&1
        if ($LASTEXITCODE -eq 0) { return }
        if (Test-Path -LiteralPath $To) { Remove-Item -LiteralPath $To -Recurse -Force }
    }
    Copy-Item -LiteralPath $From -Destination $To -Recurse -Force
}

<#
  .SYNOPSIS
  Bound the downloads and lock waits that follow to this many seconds; no argument removes the bound.
#>
function Set-MotifPinnedInputBudget {
    [CmdletBinding()]
    param([double] $Seconds)
    $MotifPinnedBudget.Deadline = if ($PSBoundParameters.ContainsKey('Seconds')) { [datetime]::UtcNow.AddSeconds($Seconds) } else { $null }
}

function Get-MotifPinnedInputSecondsLeft {
    [CmdletBinding()]
    param()
    if ($null -eq $MotifPinnedBudget.Deadline) { return [double]::PositiveInfinity }
    return [Math]::Max(0.0, ($MotifPinnedBudget.Deadline - [datetime]::UtcNow).TotalSeconds)
}

<#
  .SYNOPSIS
  Download one pinned file and check its size and SHA-256, with one attempt unless Attempts says more.

  .DESCRIPTION
  Only HTTP 429, HTTP 5xx and a broken connection are tried again. The waits double from RetrySeconds and are never
  shorter than the server's Retry-After. It gives up after Attempts tries, when a wait would pass 120 seconds, or
  when the budget would end first.
#>
function Receive-MotifPinnedDownload {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $Url,
        [Parameter(Mandatory)][string] $Path,
        [Parameter(Mandatory)][long] $ExpectedBytes,
        [Parameter(Mandatory)][string] $ExpectedHash,
        [double] $TimeoutSeconds = 30,
        [switch] $FollowRedirects,
        [int] $Attempts = 1,
        [double] $RetrySeconds = 5
    )
    for ($attempt = 1; ; $attempt++) {
        try {
            Receive-MotifPinnedAttempt -Url $Url -Path $Path -ExpectedBytes $ExpectedBytes -ExpectedHash $ExpectedHash `
                -TimeoutSeconds $TimeoutSeconds -FollowRedirects:$FollowRedirects
            return
        }
        catch {
            $transient = $null
            for ($e = $_.Exception; $e; $e = $e.InnerException) {
                if ($e -is [Net.Http.HttpRequestException] -or $e -is [IO.IOException]) { $transient = $e; break }
            }
            if ($Attempts -le 1 -or -not $transient) { throw }
            $wait = $RetrySeconds * [Math]::Pow(2, $attempt - 1)
            if ($transient.Data.Contains('RetryAfter')) { $wait = [Math]::Max($wait, [double] $transient.Data['RetryAfter']) }
            if ($attempt -ge $Attempts -or $wait -gt 120 -or $wait -ge (Get-MotifPinnedInputSecondsLeft)) {
                throw "Download failed after $attempt attempt(s): $($transient.Message) ($Url)"
            }
            Write-Warning "Download attempt $attempt of $Attempts failed: $($transient.Message) ($Url). Retrying in $wait seconds."
            Start-Sleep -Seconds $wait
        }
    }
}

<#
  .SYNOPSIS
  One attempt of Receive-MotifPinnedDownload.

  .DESCRIPTION
  One deadline covers the connection, the headers and the whole body, so a transfer that stalls ends too. It is
  TimeoutSeconds, or what is left of the budget when that is less.
#>
function Receive-MotifPinnedAttempt {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $Url,
        [Parameter(Mandatory)][string] $Path,
        [Parameter(Mandatory)][long] $ExpectedBytes,
        [Parameter(Mandatory)][string] $ExpectedHash,
        [double] $TimeoutSeconds = 30,
        [switch] $FollowRedirects
    )
    $seconds = [Math]::Min($TimeoutSeconds, (Get-MotifPinnedInputSecondsLeft))
    if ($seconds -le 0) { throw "No time was left to download $Url" }
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = [bool] $FollowRedirects
    $client = [Net.Http.HttpClient]::new($handler)
    $client.Timeout = [Threading.Timeout]::InfiniteTimeSpan
    $cancellation = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds($seconds))
    $response = $null
    $source = $null
    $destination = $null
    try {
        $response = $client.GetAsync(
            $Url, [Net.Http.HttpCompletionOption]::ResponseHeadersRead, $cancellation.Token
        ).GetAwaiter().GetResult()
        if (-not $response.IsSuccessStatusCode) {
            $status = [int] $response.StatusCode
            if ($status -ne 429 -and $status -lt 500) { throw "HTTP $status from $Url" }
            $busy = [Net.Http.HttpRequestException]::new("HTTP $status from $Url")
            $after = $response.Headers.RetryAfter
            if ($after -and $null -ne $after.Delta) { $busy.Data['RetryAfter'] = $after.Delta.TotalSeconds }
            elseif ($after -and $null -ne $after.Date) {
                $busy.Data['RetryAfter'] = [Math]::Max(0.0, ($after.Date - [DateTimeOffset]::UtcNow).TotalSeconds)
            }
            throw $busy
        }
        if ($null -ne $response.Content.Headers.ContentLength -and
            $response.Content.Headers.ContentLength -ne $ExpectedBytes) {
            throw "Unexpected content length from $Url"
        }
        $source = $response.Content.ReadAsStreamAsync($cancellation.Token).GetAwaiter().GetResult()
        $destination = [IO.FileStream]::new($Path, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::None)
        $buffer = [byte[]]::new(8192)
        $total = 0
        while (($read = $source.ReadAsync($buffer, 0, $buffer.Length, $cancellation.Token).GetAwaiter().GetResult()) -gt 0) {
            $total += $read
            if ($total -gt $ExpectedBytes) { throw "Response exceeded its byte limit: $Url" }
            $destination.Write($buffer, 0, $read)
        }
        $destination.Flush($true)
        $destination.Dispose()
        $destination = $null
        if ($total -ne $ExpectedBytes) { throw "Response ended at $total bytes: $Url" }
        $actualHash = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
        if ($actualHash -ne $ExpectedHash) { throw "SHA-256 mismatch: $Url" }
    }
    catch {
        if ($cancellation.IsCancellationRequested) { throw "Download did not finish within $([Math]::Round($seconds)) s: $Url" }
        throw
    }
    finally {
        if ($destination) { $destination.Dispose() }
        if ($source) { $source.Dispose() }
        if ($response) { $response.Dispose() }
        $cancellation.Dispose()
        $client.Dispose()
        $handler.Dispose()
    }
}

# A reflink copy where the file system offers one, else a plain copy. Never a link: the verifiers refuse linked paths.
function Copy-MotifPinnedTree {
    param([Parameter(Mandatory)][string] $From, [Parameter(Mandatory)][string] $To)
    if (-not $IsWindows) {
        $flags = if ($IsMacOS) { @('-c', '-R') } else { @('-R', '--reflink=auto') }
        $null = & cp @flags -- $From $To 2>&1
        if ($LASTEXITCODE -eq 0) { return }
        if (Test-Path -LiteralPath $To) { Remove-Item -LiteralPath $To -Recurse -Force }
    }
    Copy-Item -LiteralPath $From -Destination $To -Recurse -Force
}

# Held only to publish a finished entry. Only "another process has it open" is waited for: EAGAIN on Linux and macOS,
# a sharing or lock violation on Windows. Any other error is reported at once.
function Enter-MotifPinnedInputLock {
    param([Parameter(Mandatory)][string] $Path)
    $limit = [Math]::Min(30.0, [Math]::Max(2.0, (Get-MotifPinnedInputSecondsLeft)))
    $inUse = if ($IsWindows) { -2147024864, -2147024863 } elseif ($IsMacOS) { 35 } else { 11 }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        try { return [IO.File]::Open($Path, 'OpenOrCreate', 'ReadWrite', 'None') }
        catch [IO.IOException] {
            if ($_.Exception.GetBaseException().HResult -notin $inUse) { throw }
            if ($clock.Elapsed.TotalSeconds -ge $limit) {
                throw "Another process has held $Path for $([Math]::Round($limit)) seconds."
            }
            Start-Sleep -Milliseconds 100
        }
    }
}

# Marks the entry as in use, then drops what interrupted fills and unused pins left. Never fails a run.
function Clear-MotifPinnedInputLeftover {
    param([Parameter(Mandatory)][string] $Folder, [Parameter(Mandatory)][string] $Key)
    if (-not (Test-Path -LiteralPath $Folder -PathType Container)) { return }
    try {
        Set-Content -LiteralPath (Join-Path $Folder "$Key.used") -Value ''
        $day = [datetime]::UtcNow.AddDays(-1)
        $month = [datetime]::UtcNow.AddDays(-30)
        foreach ($item in @(Get-ChildItem -LiteralPath $Folder -Force)) {
            if ($item.Name.Contains('.partial-')) {
                if ($item.LastWriteTimeUtc -lt $day) { Remove-Item -LiteralPath $item.FullName -Recurse -Force }
                continue
            }
            $name = $item.Name -replace '\.(lock|used)$', ''
            if ($name -eq $Key -or -not (Test-Path -LiteralPath $item.FullName)) { continue }
            $marker = Join-Path $Folder "$name.used"
            $used = if (Test-Path -LiteralPath $marker) { (Get-Item -LiteralPath $marker).LastWriteTimeUtc } else { $item.LastWriteTimeUtc }
            if ($used -ge $month) { continue }
            foreach ($path in (Join-Path $Folder $name), "$(Join-Path $Folder $name).lock", $marker) {
                if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
            }
        }
    }
    catch { Write-Verbose "Cache cleanup skipped: $($_.Exception.Message)" }
}

<#
  .SYNOPSIS
  Make Target a verified copy of one pinned input set, filling the machine cache first when it lacks the set.
  Without a Target the set is read where it is: the result is the verified cache entry.

  .DESCRIPTION
  A Target that passes Verify is left alone; one that fails is replaced from the cache. A cache entry <Set>/<Key>
  that is missing or fails Verify is built by Fill in a private folder and verified with no lock held, so a slow
  download blocks no other process. The lock covers only the rename into place; a process that finds a good entry
  there already discards its own. Verify and Fill are each given a folder.

  A script that Initialize-MotifPinnedInputs runs lives in this module's scope, so its Verify and Fill blocks see
  this function's variables; the pinned prefix keeps them from hiding the script's own.
#>
function Install-MotifPinnedInput {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $Set,
        [Parameter(Mandatory)][string] $Key,
        [string] $Target,
        [Parameter(Mandatory)][scriptblock] $Verify,
        [Parameter(Mandatory)][scriptblock] $Fill
    )
    $pinnedFolder = Join-Path (Get-MotifPinnedInputCacheRoot) $Set
    $pinnedParent = if ($Target) { Split-Path -Parent $Target }
    if ($Target -and (Test-Path -LiteralPath $pinnedParent)) {
        Get-ChildItem -LiteralPath $pinnedParent -Force -Filter '.partial-*' |
            Where-Object LastWriteTimeUtc -LT ([datetime]::UtcNow.AddDays(-1)) |
            Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    }
    if ($Target -and (Test-Path -LiteralPath $Target)) {
        try {
            $null = & $Verify $Target
            Clear-MotifPinnedInputLeftover -Folder $pinnedFolder -Key $Key
            return $Target
        }
        catch { Write-Warning "Replacing the damaged copy ${Target}: $($_.Exception.Message)" }
    }

    $null = New-Item -ItemType Directory -Force -Path $pinnedFolder
    $pinnedEntry = Join-Path $pinnedFolder $Key
    $pinnedGood = $false
    if (Test-Path -LiteralPath $pinnedEntry) {
        try { $null = & $Verify $pinnedEntry; $pinnedGood = $true }
        catch { Write-Warning "Damaged cache entry ${pinnedEntry}: $($_.Exception.Message)" }
    }
    if (-not $pinnedGood) {
        $pinnedPartial = "$pinnedEntry.partial-$([guid]::NewGuid().ToString('N'))"
        try {
            $null = New-Item -ItemType Directory -Path $pinnedPartial
            $null = & $Fill $pinnedPartial
            $null = & $Verify $pinnedPartial
            $pinnedLock = Enter-MotifPinnedInputLock -Path "$pinnedEntry.lock"
            try {
                if (Test-Path -LiteralPath $pinnedEntry) {
                    try { $null = & $Verify $pinnedEntry }
                    catch { Remove-Item -LiteralPath $pinnedEntry -Recurse -Force }
                }
                if (-not (Test-Path -LiteralPath $pinnedEntry)) { [IO.Directory]::Move($pinnedPartial, $pinnedEntry) }
            }
            finally { $pinnedLock.Dispose() }
        }
        finally {
            if (Test-Path -LiteralPath $pinnedPartial) { Remove-Item -LiteralPath $pinnedPartial -Recurse -Force }
        }
    }

    if (-not $Target) {
        Clear-MotifPinnedInputLeftover -Folder $pinnedFolder -Key $Key
        return $pinnedEntry
    }
    $null = New-Item -ItemType Directory -Force -Path $pinnedParent
    $pinnedStaged = Join-Path $pinnedParent ".partial-$([guid]::NewGuid().ToString('N'))"
    try {
        Copy-MotifPinnedTree -From $pinnedEntry -To $pinnedStaged
        $null = & $Verify $pinnedStaged
        if (Test-Path -LiteralPath $Target) {
            try { $null = & $Verify $Target }
            catch { Remove-Item -LiteralPath $Target -Recurse -Force }
        }
        if (-not (Test-Path -LiteralPath $Target)) {
            try { [IO.Directory]::Move($pinnedStaged, $Target) }
            catch {
                # Another process in this worktree got there first.
                if (-not (Test-Path -LiteralPath $Target)) { throw }
                $null = & $Verify $Target
            }
        }
    }
    finally {
        if (Test-Path -LiteralPath $pinnedStaged) { Remove-Item -LiteralPath $pinnedStaged -Recurse -Force }
    }
    Clear-MotifPinnedInputLeftover -Folder $pinnedFolder -Key $Key
    return $Target
}

<#
  .SYNOPSIS
  Try to provision every pinned input set into the checkout; return one record for each set still missing.

  .DESCRIPTION
  Downloads and lock waits end within BudgetSeconds. Each set gets an equal share of what is left, so a stalled
  first download leaves time for the second. Copies from a filled cache need no download and are not cut off.
#>
function Initialize-MotifPinnedInputs {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot, [double] $BudgetSeconds = 120)
    $end = [datetime]::UtcNow.AddSeconds($BudgetSeconds)
    $left = $script:Sets.Count
    foreach ($set in $script:Sets) {
        Set-MotifPinnedInputBudget -Seconds ([Math]::Max(0.0, ($end - [datetime]::UtcNow).TotalSeconds) / $left--)
        try {
            $configured = [Environment]::GetEnvironmentVariable($set.Variable)
            if ($set.Variable -eq 'MOTIF_SYNTHETIC_SAMPLES' -and -not [string]::IsNullOrWhiteSpace($configured)) {
                Import-Module (Join-Path $RepoRoot 'tools/SyntheticSamples.psm1')
                $null = Resolve-SyntheticSampleRoot $RepoRoot
            }
            else {
                $arguments = $set.Arguments
                $null = & (Join-Path $RepoRoot $set.Script) @arguments
            }
        }
        catch {
            [pscustomobject]@{ Name = $set.Name; Reason = $_.Exception.Message }
        }
        finally { Set-MotifPinnedInputBudget }
    }
}

# True unless the filter can be read as naming tests and names none of these.
function Test-MotifFilterMaySelect {
    param([string] $Filter, [string[]] $Name)
    if (-not $Filter) { return $true }
    $names = [Collections.Generic.List[object]]::new()
    $others = 0
    foreach ($term in @($Filter -split '[|&()]' | ForEach-Object { $_.Trim() } | Where-Object { $_ })) {
        if ($term -match '^(?:(?:FullyQualifiedName|Name|DisplayName)\s*(?<op>[=~])\s*)?(?<value>[^=~!]+)$') {
            $names.Add(@{ Exact = ($Matches.ContainsKey('op') -and $Matches['op'] -eq '='); Value = $Matches['value'] })
        }
        else { $others++ }
    }
    if ($names.Count -eq 0 -or ($others -gt 0 -and $Filter.Contains('|'))) { return $true }
    foreach ($term in $names) {
        foreach ($candidate in $Name) {
            if ($term.Exact) {
                if ($candidate -eq $term.Value -or $candidate.EndsWith(".$($term.Value)")) { return $true }
            }
            elseif ($candidate.Contains($term.Value, [StringComparison]::OrdinalIgnoreCase)) { return $true }
        }
    }
    return $false
}

# The test sources that reach a set's lock file, directly or through a type declared in a source that does. The
# fixtures that read the pins are found this way, so no list of fixtures or classes can fall behind the code.
function Get-MotifPinnedInputReaders {
    param([Parameter(Mandatory)][hashtable] $Source, [Parameter(Mandatory)][string] $LockName)
    $declaration = '(?m)^(?:(?:public|internal|file)\s+)?(?:(?:static|sealed|abstract|partial|readonly)\s+)*(?:class|record|struct|interface)\s+(?:(?:class|struct)\s+)?(\w+)'
    $readers = [Collections.Generic.HashSet[string]]::new()
    $found = @($Source.Keys | Where-Object { $Source[$_].Contains($LockName) })
    while ($found.Count -gt 0) {
        foreach ($path in $found) { $null = $readers.Add($path) }
        $types = @($found | ForEach-Object { [regex]::Matches($Source[$_], $declaration) } | ForEach-Object { $_.Groups[1].Value })
        if ($types.Count -eq 0) { break }
        $use = [regex]::new("\b($($types -join '|'))\b")
        $found = @($Source.Keys | Where-Object { -not $readers.Contains($_) -and $use.IsMatch($Source[$_]) })
    }
    return , $readers
}

<#
  .SYNOPSIS
  The names of the pinned input sets that the selected tests read.

  .DESCRIPTION
  Every class in a source that reads a set counts (see Get-MotifPinnedInputReaders). -ClassSelection, used with
  -SelectedOnly, holds the class entries of a -Changed run.
#>
function Get-MotifPinnedInputNeeds {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [string[]] $Project,
        [string] $Filter,
        [switch] $Quarantined,
        [switch] $SelectedOnly,
        [string[]] $ClassSelection
    )
    $testsRoot = Join-Path $RepoRoot 'tests'
    $selected = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($entry in @($ClassSelection)) { if ($entry) { $null = $selected.Add(($entry -split '\+')[0]) } }
    $source = @{}
    foreach ($file in Get-ChildItem -LiteralPath $testsRoot -Filter '*.cs' -File -Recurse) {
        if ([IO.Path]::GetRelativePath($testsRoot, $file.FullName) -match '(^|[\\/])(obj|bin)[\\/]') { continue }
        $source[$file.FullName] = [IO.File]::ReadAllText($file.FullName) -replace '//.*', ''
    }
    $needed = [Collections.Generic.List[string]]::new()
    foreach ($set in $script:Sets) {
        foreach ($path in (Get-MotifPinnedInputReaders -Source $source -LockName $set.Lock)) {
            $text = $source[$path]
            $projectName = [IO.Path]::GetRelativePath($testsRoot, $path).Split([char[]]@('\', '/'))[0]
            if ($Project -and $Project -notcontains $projectName) { continue }
            if ($Quarantined -and $text -notmatch 'Trait\("Quarantine') { continue }
            if ($text -notmatch '\[\w*(Fact|Theory)\b') { continue }
            $namespace = [regex]::Match($text, '(?m)^namespace\s+([\w.]+)').Groups[1].Value
            $classes = @([regex]::Matches($text, '(?m)^\s*(?:public|internal)\s[^(\r\n]*?\bclass\s+(\w+)') |
                ForEach-Object { "$namespace.$($_.Groups[1].Value)" })
            if ($SelectedOnly -and -not @($classes | Where-Object { $selected.Contains($_) })) { continue }
            $methods = @([regex]::Matches($text, '(?m)^\s*(?:public|internal)\s+(?:async\s+)?(?:void|Task|ValueTask)\s+(\w+)\s*\(') |
                ForEach-Object { $_.Groups[1].Value })
            $names = @(foreach ($class in $classes) { $class; foreach ($method in $methods) { "$class.$method" } })
            if (-not (Test-MotifFilterMaySelect -Filter $Filter -Name $names)) { continue }
            $needed.Add($set.Name)
            break
        }
    }
    return $needed.ToArray()
}

<#
  .SYNOPSIS
  Provision the pinned inputs, then throw if a set the selected tests read is still missing.
#>
function Assert-MotifPinnedInputs {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [string[]] $Project,
        [string] $Filter,
        [switch] $Quarantined,
        [switch] $SelectedOnly,
        [string[]] $ClassSelection,
        [double] $BudgetSeconds = 120
    )
    $missing = @(Initialize-MotifPinnedInputs -RepoRoot $RepoRoot -BudgetSeconds $BudgetSeconds)
    if ($missing.Count -eq 0) { return }
    $needed = @(Get-MotifPinnedInputNeeds -RepoRoot $RepoRoot -Project $Project -Filter $Filter -Quarantined:$Quarantined `
        -SelectedOnly:$SelectedOnly -ClassSelection $ClassSelection)
    $blocking = @($missing | Where-Object { $needed -contains $_.Name })
    foreach ($set in @($missing | Where-Object { $needed -notcontains $_.Name })) {
        Write-Warning "Pinned $($set.Name) missing; the selected tests do not read them. $($set.Reason)"
    }
    if ($blocking.Count -eq 0) { return }
    $detail = @($blocking | ForEach-Object { "  $($_.Name): $($_.Reason)" }) -join [Environment]::NewLine
    throw "The selected tests read pinned inputs that are missing:$([Environment]::NewLine)$detail$([Environment]::NewLine)Fix: $script:FixCommand"
}

Export-ModuleMember -Function Get-MotifPinnedInputCacheRoot, Set-MotifPinnedInputBudget, Get-MotifPinnedInputSecondsLeft,
    Receive-MotifPinnedDownload, Install-MotifPinnedInput, Initialize-MotifPinnedInputs, Get-MotifPinnedInputNeeds,
    Assert-MotifPinnedInputs
