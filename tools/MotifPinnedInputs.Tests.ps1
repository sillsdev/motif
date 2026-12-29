# Offline regression for the pinned test input cache (tools/MotifPinnedInputs.psm1).
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $repoRoot 'tools/MotifPinnedInputs.psm1') -Force

function Assert-True([bool] $Condition, [string] $Message) {
    if (-not $Condition) { throw "FAILED: $Message" }
}
function Assert-Throws([scriptblock] $Action, [string] $Pattern, [string] $Message) {
    try { & $Action }
    catch {
        Assert-True ($_.Exception.Message -match $Pattern) "$Message (got: $($_.Exception.Message))"
        return
    }
    throw "FAILED: $Message (nothing was thrown)"
}

$root = Join-Path ([IO.Path]::GetTempPath()) "motif-pinned-inputs-$([guid]::NewGuid().ToString('N'))"
$saved = @{}
foreach ($name in 'MOTIF_PINNED_INPUT_CACHE', 'MOTIF_TEST_CONFORMANCE', 'MOTIF_SYNTHETIC_SAMPLES', 'HTTPS_PROXY', 'HTTP_PROXY', 'NO_PROXY') {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name)
    [Environment]::SetEnvironmentVariable($name, $null)
}
try {
    $env:MOTIF_PINNED_INPUT_CACHE = Join-Path $root 'cache'
    $fills = Join-Path $root 'fills.log'
    $verify = { param($folder) if ((Get-Content -LiteralPath (Join-Path $folder 'a/data') -Raw) -ne 'pinned') { throw 'wrong checksum' } }
    $fill = {
        param($folder)
        Add-Content -LiteralPath $fills -Value 'fill'
        $null = New-Item -ItemType Directory -Path (Join-Path $folder 'a')
        Set-Content -LiteralPath (Join-Path $folder 'a/data') -Value 'pinned' -NoNewline
    }
    function Install([string] $Worktree, [scriptblock] $Fill = $fill, [string] $Key = 'pin') {
        Install-MotifPinnedInput -Set 'set' -Key $Key -Target (Join-Path $root "$Worktree/bin/set") -Verify $verify -Fill $Fill
    }
    function Count-Fills { @(Get-Content -LiteralPath $fills).Count }
    $entry = Join-Path $env:MOTIF_PINNED_INPUT_CACHE 'set/pin'

    # Miss, then hit.
    $first = Install 'one'
    Assert-True ((Count-Fills) -eq 1) 'a miss fills the cache once'
    $null = Install 'two'
    Assert-True ((Count-Fills) -eq 1) 'a hit does not fill again'
    $item = Get-Item -LiteralPath (Join-Path $root 'two/bin/set/a/data')
    Assert-True (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'the worktree holds a regular file'
    Set-Content -LiteralPath (Join-Path $first 'a/data') -Value 'edited' -NoNewline
    Assert-True ((Get-Content -LiteralPath (Join-Path $entry 'a/data') -Raw) -eq 'pinned') 'editing a worktree copy leaves the cache alone'
    $null = Install 'one' 3> $null
    Assert-True ((Get-Content -LiteralPath (Join-Path $first 'a/data') -Raw) -eq 'pinned') 'a damaged worktree copy is replaced from the cache'
    Assert-True ((Count-Fills) -eq 1) 'replacing it needs no fill'

    # Without a target the set is read from the cache itself.
    $read = { Install-MotifPinnedInput -Set 'set' -Key 'pin' -Verify $verify -Fill $fill }
    Assert-True ((& $read) -eq $entry -and (Count-Fills) -eq 1) 'a set read in place is the cache entry'

    # Wrong checksum in the cache.
    Set-Content -LiteralPath (Join-Path $entry 'a/data') -Value 'damaged' -NoNewline
    $null = Install 'three' 3> $null
    Assert-True ((Count-Fills) -eq 2) 'a damaged cache entry is discarded and filled again'
    $bad = { param($folder) $null = New-Item -ItemType Directory -Path (Join-Path $folder 'a'); Set-Content (Join-Path $folder 'a/data') 'other' }
    Assert-Throws { Install 'four' $bad 'bad' } 'wrong checksum' 'a fill that fails verification is refused'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $env:MOTIF_PINNED_INPUT_CACHE 'set/bad'))) 'a failed fill leaves no entry'

    # A fill that dies half way.
    $half = { param($folder) $null = New-Item -ItemType Directory -Path (Join-Path $folder 'a'); throw 'connection lost' }
    Assert-Throws { Install 'four' $half 'half' } 'connection lost' 'a failed fill reports its cause'
    Assert-True (@(Get-ChildItem -LiteralPath (Join-Path $env:MOTIF_PINNED_INPUT_CACHE 'set') -Directory).Count -eq 1) 'a failed fill leaves no partial folder'

    # Two processes at once: one fills, the other waits for it.
    $script = Join-Path $root 'race.ps1'
    Set-Content -LiteralPath $script -Value @'
param($Module, $Root, $Worktree)
Import-Module $Module
Install-MotifPinnedInput -Set 'set' -Key 'race' -Target (Join-Path $Root "$Worktree/bin/set") `
    -Verify { param($folder) if (-not (Test-Path (Join-Path $folder 'done'))) { throw 'half filled' } } `
    -Fill { param($folder) Start-Sleep -Seconds 3; Set-Content (Join-Path $folder 'done') 'x' }
'@
    $module = Join-Path $repoRoot 'tools/MotifPinnedInputs.psm1'
    $racers = @('five', 'six' | ForEach-Object {
        Start-Process pwsh -PassThru -NoNewWindow -ArgumentList '-NoProfile', '-File', "`"$script`"", "`"$module`"", "`"$root`"", $_ `
            -RedirectStandardOutput (Join-Path $root "$_.out")
    })
    $racers | Wait-Process -Timeout 120
    Assert-True (@($racers | Where-Object ExitCode -ne 0).Count -eq 0) 'both racing processes succeed'
    Assert-True (@(Get-ChildItem -LiteralPath (Join-Path $env:MOTIF_PINNED_INPUT_CACHE 'set') -Filter 'race*' -Directory).Count -eq 1) 'two processes at once publish one entry and leave no other'
    foreach ($worktree in 'five', 'six') {
        Assert-True (Test-Path -LiteralPath (Join-Path $root "$worktree/bin/set/done")) "$worktree got the whole set"
    }

    # The provisioning scripts run inside the module, where their blocks must still see their own variables.
    $inside = Join-Path $root 'inside.ps1'
    Set-Content -LiteralPath $inside -Value @'
param($Root)
$lock = $folder = $entry = $partial = $parent = $staged = 'mine'
$check = { if (@($lock, $folder, $entry, $partial, $parent, $staged) -ne 'mine') { throw 'a variable of the module hides one of the script' } }
Install-MotifPinnedInput -Set 'set' -Key 'scope' -Target (Join-Path $Root 'seven/bin/set') `
    -Verify { param($unused) & $check } -Fill { param($unused) & $check }
'@
    $null = & (Get-Module MotifPinnedInputs) { param($path, $at) & $path $at } $inside $root

    # A held lock is waited for, then reported; an error that is not "in use" is reported at once.
    $setFolder = Join-Path $env:MOTIF_PINNED_INPUT_CACHE 'set'
    $held = [IO.File]::Open((Join-Path $setFolder 'held.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
    try {
        Set-MotifPinnedInputBudget -Seconds 2
        Assert-Throws { Install 'eight' $fill 'held' } 'Another process has held' 'the lock wait ends'
    }
    finally { $held.Dispose(); Set-MotifPinnedInputBudget }
    if (-not $IsWindows) {
        & chmod 0555 $setFolder
        try {
            $clock = [Diagnostics.Stopwatch]::StartNew()
            Assert-Throws { Install 'eight' $fill 'readonly' } '(?i)denied|read-only' 'a read-only cache is reported as itself'
            Assert-True ($clock.Elapsed.TotalSeconds -lt 5) 'a read-only cache is not waited on'
            $null = Install 'nine' 3> $null
        }
        finally { & chmod 0755 $setFolder }
    }

    # Leftovers older than a day and pins unused for 30 days go; the pin in use and recent ones stay.
    foreach ($name in 'old.partial-1', 'new.partial-2', 'unused', 'recent') { $null = New-Item -ItemType Directory -Path (Join-Path $setFolder $name) }
    Set-Content -LiteralPath (Join-Path $setFolder 'unused.used') -Value ''
    (Get-Item -LiteralPath (Join-Path $setFolder 'old.partial-1')).LastWriteTimeUtc = [datetime]::UtcNow.AddDays(-2)
    (Get-Item -LiteralPath (Join-Path $setFolder 'unused.used')).LastWriteTimeUtc = [datetime]::UtcNow.AddDays(-31)
    (Get-Item -LiteralPath (Join-Path $setFolder 'pin.used')).LastWriteTimeUtc = [datetime]::UtcNow.AddDays(-31)
    $null = Install 'one'
    foreach ($name in 'old.partial-1', 'unused', 'unused.used') {
        Assert-True (-not (Test-Path -LiteralPath (Join-Path $setFolder $name))) "$name is removed"
    }
    foreach ($name in 'new.partial-2', 'recent', 'pin') { Assert-True (Test-Path -LiteralPath (Join-Path $setFolder $name)) "$name stays" }

    # A fresh checkout with its own small sample archive and asset address.
    $checkout = Join-Path $root 'checkout'
    foreach ($relative in 'evals/Get-ConformanceFixture.ps1', 'evals/conformance.lock.json', 'evals/Get-PinnedInputs.ps1',
            'evals/Get-SyntheticSamples.ps1', 'tools/SyntheticSamples.psm1', 'tools/MotifPinnedInputs.psm1', '.stile/on-worktree-new') {
        $destination = Join-Path $checkout $relative
        $null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination)
        Copy-Item -LiteralPath (Join-Path $repoRoot $relative) -Destination $destination
    }
    $content = Join-Path $root 'content'
    $files = @(foreach ($sample in 'synthetic-bantu', 'synthetic-turkic') {
        foreach ($file in 'sample.json', 'bugs.json', 'expected.json') {
            $path = Join-Path $content "samples/$sample/$file"
            $null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $path)
            Set-Content -LiteralPath $path -Value "$sample $file" -NoNewline
            @{ path = "samples/$sample/$file"; bytes = (Get-Item -LiteralPath $path).Length; sha256 = (Get-FileHash -LiteralPath $path).Hash.ToLowerInvariant() }
        }
    })
    $archive = Join-Path $root 'samples.zip'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($content, $archive)

    # The server answers each request with the next status in its list, then repeats the last one.
    $serverScript = @'
param($Listener, $Log, $Statuses, $RetryAfter, $State)
try {
    $list = $Statuses -split ','
    $count = 0
    while ($true) {
        $client = $Listener.AcceptTcpClient()
        try {
            $stream = $client.GetStream()
            $null = $stream.Read([byte[]]::new(4096), 0, 4096)
            $status = $list[[Math]::Min($count++, $list.Count - 1)]
            Add-Content -LiteralPath $Log -Value $status
            $body = if ($status -eq '200') { 'pinned' } else { '' }
            $after = if ($status -ne '200' -and $RetryAfter) { "Retry-After: $RetryAfter`r`n" } else { '' }
            $reply = [Text.Encoding]::ASCII.GetBytes("HTTP/1.1 $status x`r`nConnection: close`r`n${after}Content-Length: $($body.Length)`r`n`r`n$body")
            $stream.Write($reply, 0, $reply.Length)
        }
        finally { $client.Close() }
    }
}
catch {
    if (-not $State.Stopped) { $null = $State.Errors.Add("$_") }
}
'@
    $pinnedHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::ASCII.GetBytes('pinned')))
    function Test-Download([string] $Statuses, [string] $RetryAfter = '0', [int] $Attempts = 3, [string] $Pattern) {
        $id = [guid]::NewGuid().ToString('N')
        $log = Join-Path $root "$id.log"
        $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
        $listener.Start()
        $state = [hashtable]::Synchronized(@{ Stopped = $false; Errors = [Collections.ArrayList]::Synchronized([Collections.ArrayList]::new()) })
        $serverShell = [PowerShell]::Create()
        try {
            $null = $serverShell.AddScript($serverScript).AddParameters(@{ Listener = $listener; Log = $log; Statuses = $Statuses; RetryAfter = $RetryAfter; State = $state })
            $null = $serverShell.BeginInvoke()
            $url = "http://127.0.0.1:$($listener.LocalEndpoint.Port)/file"
            $get = { Receive-MotifPinnedDownload -Url $url -Path (Join-Path $root "$id.bin") -ExpectedBytes 6 `
                    -ExpectedHash $pinnedHash -Attempts $Attempts -RetrySeconds 0 3> $null }
            $clock = [Diagnostics.Stopwatch]::StartNew()
            if ($Pattern) { Assert-Throws $get "$Pattern.*$([regex]::Escape($url))" "statuses $Statuses fail naming the URL" }
            else {
                & $get
                Assert-True ((Get-Content -LiteralPath (Join-Path $root "$id.bin") -Raw) -eq 'pinned') "statuses $Statuses end with the file"
            }
            Assert-True ($state.Errors.Count -eq 0) "the test server failed: $($state.Errors -join '; ')"
            [pscustomobject]@{ Requests = @(Get-Content -LiteralPath $log).Count; Seconds = $clock.Elapsed.TotalSeconds }
        }
        finally {
            $state.Stopped = $true
            $listener.Stop()
            $serverShell.Stop()
            $serverShell.Dispose()
        }
    }
    $env:NO_PROXY = '127.0.0.1'
    $result = Test-Download '429,200' -RetryAfter '1'
    Assert-True ($result.Requests -eq 2) 'a 429 is tried again'
    Assert-True ($result.Seconds -ge 0.9) "Retry-After is honoured, waited $($result.Seconds) s"
    Assert-True ((Test-Download '503,502,200').Requests -eq 3) 'a 5xx is tried again'
    $result = Test-Download '429' -Pattern 'after 3 attempt\(s\): HTTP 429'
    Assert-True ($result.Requests -eq 3) '429 for ever stops after the last attempt'
    Assert-True ((Test-Download '404' -Pattern 'HTTP 404').Requests -eq 1) 'a 404 is not tried again'
    Assert-True ((Test-Download '429' -RetryAfter '3600' -Pattern 'after 1 attempt').Requests -eq 1) 'a very long Retry-After is not waited for'
    $unused = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $unused.Start()
    $closed = "http://127.0.0.1:$($unused.LocalEndpoint.Port)/file"
    $unused.Stop()
    Assert-Throws {
        Receive-MotifPinnedDownload -Url $closed -Path (Join-Path $root 'closed.bin') -ExpectedBytes 6 `
            -ExpectedHash $pinnedHash -Attempts 2 -RetrySeconds 0 3> $null
    } 'after 2 attempt' 'a refused connection is tried again'
    $env:NO_PROXY = $null

    # A server that sends the headers and a little of the body, then nothing.
    $server = Join-Path $root 'stall.ps1'
    Set-Content -LiteralPath $server -Value @'
param($PortFile)
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$listener.Start()
Set-Content -LiteralPath "$PortFile.new" -Value $listener.LocalEndpoint.Port
Move-Item -LiteralPath "$PortFile.new" -Destination $PortFile
$open = @()
while ($true) {
    $client = $listener.AcceptTcpClient()
    $open += $client
    $stream = $client.GetStream()
    $null = $stream.Read([byte[]]::new(4096), 0, 4096)
    $head = [Text.Encoding]::ASCII.GetBytes("HTTP/1.1 200 OK`r`nContent-Length: $env:STALL_LENGTH`r`n`r`npartial")
    $stream.Write($head, 0, $head.Length)
}
'@
    $portFile = Join-Path $root 'port'
    $env:STALL_LENGTH = (Get-Item -LiteralPath $archive).Length
    $stalled = Start-Process pwsh -PassThru -NoNewWindow -ArgumentList '-NoProfile', '-File', "`"$server`"", "`"$portFile`""
    try {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        while (-not (Test-Path -LiteralPath $portFile)) {
            Assert-True ($clock.Elapsed.TotalSeconds -lt 30) 'the stalling server starts'
            Start-Sleep -Milliseconds 100
        }
        $address = "http://127.0.0.1:$((Get-Content -LiteralPath $portFile -Raw).Trim())/samples.zip"
        $env:NO_PROXY = '127.0.0.1'
        $clock.Restart()
        Assert-Throws {
            Receive-MotifPinnedDownload -Url $address -Path (Join-Path $root 'stalled.bin') -ExpectedBytes $env:STALL_LENGTH `
                -ExpectedHash ('0' * 64) -TimeoutSeconds 3
        } 'did not finish within' 'a stalled body ends at the deadline'
        Assert-True ($clock.Elapsed.TotalSeconds -lt 15) 'the deadline covers the body'

        # The whole provisioning against the stalled asset, then the hook with a proxy that never answers.
        @{ release = 'test'; commit = 'abc'; asset = $address; bytes = [long] $env:STALL_LENGTH
            sha256 = (Get-FileHash -LiteralPath $archive).Hash.ToLowerInvariant(); files = $files } |
            ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $checkout 'evals/synthetic-samples.lock.json')
        $env:MOTIF_TEST_CONFORMANCE = Join-Path $root 'absent-conformance'
        $clock.Restart()
        $output = @(& pwsh -NoProfile -File (Join-Path $checkout 'evals/Get-PinnedInputs.ps1') -BudgetSeconds 8 2>&1) -join "`n"
        Assert-True ($LASTEXITCODE -eq 1 -and $output -match 'synthetic samples MISSING \(Download did not finish') "a stalled asset is reported: $output"
        Assert-True ($clock.Elapsed.TotalSeconds -lt 20) 'a stalled asset ends within the budget'

        if (-not $IsWindows) {
            $env:MOTIF_TEST_CONFORMANCE = $null
            $env:NO_PROXY = $null
            $env:HTTPS_PROXY = $env:HTTP_PROXY = $address
            $clock.Restart()
            Push-Location $checkout
            try { $output = @(& sh .stile/on-worktree-new 2>&1) -join "`n" }
            finally { Pop-Location }
            Assert-True ($LASTEXITCODE -eq 0) "the hook succeeds with no network: $output"
            Assert-True ($clock.Elapsed.TotalSeconds -lt 25) "the hook ends in about 20 s, took $($clock.Elapsed.TotalSeconds)"
            Assert-True ($output -match 'conformance fixture MISSING' -and $output -match 'synthetic samples MISSING' -and
                $output -match 'Get-PinnedInputs\.ps1') "the hook names what is missing and the command: $output"
            $env:HTTPS_PROXY = $env:HTTP_PROXY = $null
        }
    }
    finally { Stop-Process -Id $stalled.Id -Force -ErrorAction SilentlyContinue }
    foreach ($name in 'conformance', 'synthetic-samples') {
        $folder = Join-Path $env:MOTIF_PINNED_INPUT_CACHE $name
        # Only the hook above, which Windows skips, makes the conformance folder.
        $neverMade = $IsWindows -and $name -eq 'conformance' -and -not (Test-Path -LiteralPath $folder)
        Assert-True ($neverMade -or @(Get-ChildItem -LiteralPath $folder -Directory).Count -eq 0) "no half-filled $name cache is left"
    }

    # From a local archive, then with a linked cache entry: it is rebuilt and the link's target stays.
    $env:MOTIF_TEST_CONFORMANCE = $null
    $provision = { @(& pwsh -NoProfile -File (Join-Path $checkout 'evals/Get-SyntheticSamples.ps1') -ArchivePath $archive 2>&1) -join "`n" }
    $output = & $provision
    Assert-True ($LASTEXITCODE -eq 0) "-ArchivePath fills the cache: $output"
    if (-not $IsWindows) {
        $entry = (Get-ChildItem -LiteralPath (Join-Path $env:MOTIF_PINNED_INPUT_CACHE 'synthetic-samples') -Directory).FullName
        $elsewhere = Join-Path $root 'elsewhere'
        Move-Item -LiteralPath $entry -Destination $elsewhere
        $null = New-Item -ItemType SymbolicLink -Path $entry -Target $elsewhere
        Remove-Item -LiteralPath (Join-Path $checkout 'bin') -Recurse -Force
        $output = & $provision
        Assert-True ($LASTEXITCODE -eq 0) "a linked entry is rebuilt: $output"
        Assert-True ($null -eq (Get-Item -LiteralPath $entry -Force).LinkType) 'the rebuilt entry is not a link'
        Assert-True (@(Get-ChildItem -LiteralPath $elsewhere -Recurse -File).Count -eq 6) 'the link target is left alone'
    }

    # A run that reads a missing set stops; one that does not goes on.
    $env:MOTIF_TEST_CONFORMANCE = Join-Path $root 'absent-conformance'
    Assert-Throws { Assert-MotifPinnedInputs -RepoRoot $repoRoot -Project 'SIL.Motif.Tests.Commands' 3> $null } 'Get-PinnedInputs\.ps1' `
        'a run that reads a missing set stops and names the fix'
    Assert-MotifPinnedInputs -RepoRoot $repoRoot -Project 'SIL.Motif.Tests.Contract' 3> $null

    # Which sets a selection reads.
    function Needs([hashtable] $Selection, [string] $At = $repoRoot) { @(Get-MotifPinnedInputNeeds -RepoRoot $At @Selection | Sort-Object) -join ',' }
    $both = 'conformance fixture,synthetic samples'
    Assert-True ((Needs @{}) -eq $both) 'a full run reads both sets'
    Assert-True ((Needs @{ Project = 'SIL.Motif.Tests.LibLcm' }) -eq 'synthetic samples') 'LibLcm reads the samples'
    Assert-True ((Needs @{ Project = 'SIL.Motif.Tests.Commands' }) -eq $both) 'Commands reads the fixture, and the samples through its motif check tests'
    Assert-True ((Needs @{ Filter = 'FullyQualifiedName~SyntheticBantuSampleTests' }) -eq 'synthetic samples') 'a class filter'
    Assert-True ((Needs @{ Filter = 'FullyQualifiedName~ConformanceProjectFixtureTests|Name=SyntheticSampleWordsParseThroughMotifAssess' }) -eq $both) 'a filter of two names'
    Assert-True ((Needs @{ Filter = 'FullyQualifiedName~NoSuchThing' }) -eq '') 'an unrelated filter reads neither'
    Assert-True ((Needs @{ Filter = 'Category=Anything' }) -eq $both) 'a filter that cannot be read counts as selecting'
    Assert-True ((Needs @{ SelectedOnly = $true; ClassSelection = @('SIL.Motif.Tests.Commands.ConformanceGrammarAssessTests+*') }) -eq 'conformance fixture') 'a changed selection'
    Assert-True ((Needs @{ SelectedOnly = $true; ClassSelection = @() }) -eq '') 'an empty changed selection reads neither'
    Assert-True ((Needs @{ Filter = 'FullyQualifiedName~ConformanceProjectInputTests' }) -eq 'conformance fixture') 'a class that passes the fixture its own folder'

    # A class reached only through a helper of a helper is still found.
    $planted = Join-Path $root 'planted'
    $sources = @{
        'Support/Fixture.cs' = 'public sealed class Fixture { const string Name = "conformance.lock.json"; }'
        'P/Helper.cs' = 'internal static class Helper { static object Make() => new Fixture(); }'
        'P/UseTests.cs' = "namespace N;`npublic sealed class UseTests`n{`n    [Fact]`n    public void Reads() => Helper.Make();`n}"
        'P/OtherTests.cs' = "namespace N;`npublic sealed class OtherTests`n{`n    [Fact]`n    public void Reads() { } // Helper`n}"
    }
    foreach ($source in $sources.GetEnumerator()) {
        $path = Join-Path $planted "tests/$($source.Key)"
        $null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $path)
        Set-Content -LiteralPath $path -Value $source.Value
    }
    Assert-True ((Needs @{ Filter = 'FullyQualifiedName~N.UseTests' } $planted) -eq 'conformance fixture') 'a helper chain is followed'
    Assert-True ((Needs @{ Filter = 'FullyQualifiedName~N.OtherTests' } $planted) -eq '') 'a comment does not count'

    # Every test class in a source that names the inputs in any way must be detected, however it reaches them.
    $mention = 'ConformanceProject\b|SyntheticSampleInputs|conformance-oracle|synthetic-samples|MOTIF_TEST_CONFORMANCE|MOTIF_SYNTHETIC'
    $users = 0
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $repoRoot 'tests') -Filter '*.cs' -File -Recurse) {
        if ($file.FullName -match '[\\/](obj|bin|SIL\.Motif\.Tests\.Support)[\\/]') { continue }
        $text = [IO.File]::ReadAllText($file.FullName) -replace '//.*', ''
        if ($text -notmatch $mention -or $text -notmatch '\[\w*(Fact|Theory)\b') { continue }
        $namespace = [regex]::Match($text, '(?m)^namespace\s+([\w.]+)').Groups[1].Value
        foreach ($class in [regex]::Matches($text, '(?m)^public\s[^(\r\n]*?\bclass\s+(\w+Tests)\b')) {
            $name = "$namespace.$($class.Groups[1].Value)"
            $users++
            Assert-True ((Needs @{ Filter = "FullyQualifiedName~$name" }) -ne '') "$name uses the pinned inputs but is not detected"
        }
    }
    Assert-True ($users -gt 5) "the scan found the classes that use the inputs ($users)"
}
finally {
    foreach ($entry in $saved.GetEnumerator()) { [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value) }
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
Write-Host 'Pinned test input regression OK.'
