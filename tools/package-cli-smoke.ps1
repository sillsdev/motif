<#
  .SYNOPSIS
  Extracts a CLI-only Motif archive into an empty folder and proves it runs: motif --version, an MCP tools/list over
  stdio, and a Worker-backed command.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $Archive,
    [Parameter(Mandatory = $true)] [string] $ProductVersion,
    # A project file the Worker-backed step reads (the sample project builder's output).
    [Parameter(Mandatory = $true)] [string] $Project,
    [Parameter(Mandatory = $true)] [string] $WorkDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$isWindowsHost = [System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([System.Runtime.InteropServices.OSPlatform]::Windows)
$suffix = if ($isWindowsHost) { '.exe' } else { '' }
$extract = Join-Path $WorkDirectory 'extract'
if (Test-Path -LiteralPath $extract) { throw "Work directory is not fresh: $extract" }
New-Item -ItemType Directory -Path $extract | Out-Null
if ($Archive.EndsWith('.zip', [System.StringComparison]::Ordinal)) {
    Expand-Archive -LiteralPath $Archive -DestinationPath $extract
}
else {
    & tar -xzf $Archive -C $extract
    if ($LASTEXITCODE -ne 0) { throw "tar could not extract $Archive." }
}

# A short path (RUNNER~1), a link or another case must not hide a leftover runner, so both sides are real paths.
function Get-RealPath([string] $path) {
    if ($isWindowsHost) { return [System.IO.Path]::GetFullPath($path) }
    $real = & realpath -- $path
    if ($LASTEXITCODE -ne 0) { throw "realpath could not resolve $path." }
    return $real
}

function Get-PackagedRunners {
    $root = (Get-RealPath $extract).TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    $comparison = if ($isWindowsHost) { [System.StringComparison]::OrdinalIgnoreCase } else { [System.StringComparison]::Ordinal }
    @(Get-Process -Name 'SIL.Motif.Worker' -ErrorAction SilentlyContinue | Where-Object {
        $_.Path -and (Get-RealPath $_.Path).StartsWith($root, $comparison)
    })
}

$motif = Join-Path $extract "motif$suffix"
$worker = Join-Path $extract "SIL.Motif.Worker$suffix"
foreach ($required in @($motif, $worker, (Join-Path $extract "pangloss$suffix"), (Join-Path $extract 'release-manifest.json'), (Join-Path $extract 'motif-plugin.zip'))) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) { throw "The package is missing $required" }
}

$manifest = Get-Content -LiteralPath (Join-Path $extract 'release-manifest.json') -Raw | ConvertFrom-Json
$icu = @($manifest.dependencies | Where-Object { $_.name -eq 'SIL ICU' })
if ($icu.Count -ne 1 -or @($icu[0].files).Count -lt 5) { throw 'The manifest must list the five SIL ICU libraries.' }
foreach ($file in $icu[0].files) {
    if (-not (Test-Path -LiteralPath (Join-Path $extract $file.path) -PathType Leaf)) { throw "SIL ICU library is missing from the archive: $($file.path)" }
}

$env:MOTIF_WORKER_ROOT = Join-Path $WorkDirectory 'worker-root'
$env:MOTIF_RUNNER_IDLE_SECONDS = '1'

$version = (& $motif --version) -join ''
if ($LASTEXITCODE -ne 0) { throw 'motif --version failed.' }
$version = $version -replace ' \(source SHA [0-9a-fA-F]{40}([0-9a-fA-F]{24})?\)$', ''
if ($version -ne $ProductVersion) { throw "Expected Motif $ProductVersion, found $version." }
Write-Host "motif --version: $version"

$start = [System.Diagnostics.ProcessStartInfo]::new($motif)
$start.ArgumentList.Add('mcp')
$start.RedirectStandardInput = $true
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
$start.UseShellExecute = $false
$server = [System.Diagnostics.Process]::Start($start)
$stderrTask = $server.StandardError.ReadToEndAsync()
$server.StandardInput.WriteLine('{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"package-smoke","version":"1"}}}')
$server.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')
$server.StandardInput.WriteLine('{"jsonrpc":"2.0","id":2,"method":"tools/list"}')
$server.StandardInput.Flush()
$toolCount = 0
$deadline = [DateTime]::UtcNow.AddSeconds(90)
$read = $null
while ($toolCount -eq 0 -and [DateTime]::UtcNow -lt $deadline) {
    if ($null -eq $read) { $read = $server.StandardOutput.ReadLineAsync() }
    if (-not $read.Wait(10000)) { continue }
    $line = $read.Result
    $read = $null
    if ($null -eq $line) { break }
    if ([string]::IsNullOrWhiteSpace($line)) { continue }
    $message = $line | ConvertFrom-Json
    if ($message.id -eq 2) { $toolCount = @($message.result.tools).Count }
}
$server.StandardInput.Close()
if (-not $server.WaitForExit(60000)) { $server.Kill($true); throw 'motif mcp did not exit after standard input closed.' }
if ($toolCount -lt 1) { throw "motif mcp answered tools/list with no tools. stderr: $($stderrTask.GetAwaiter().GetResult())" }
Write-Host "motif mcp tools/list: $toolCount tools"

& $motif baseline capture --project $Project --json | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'motif baseline capture failed.' }
$queued = (& $motif jobs list --json) -join "`n" | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or @($queued.jobs).Count -lt 1) { throw 'motif baseline capture did not queue a Worker job.' }
$jobId = @($queued.jobs)[0].jobId
# Looked for once right after the capture, to show the check can see a runner; it may already have ended, so nothing fails here.
$seen = @(Get-PackagedRunners)
Write-Host "Packaged runners seen right after the capture: $($seen.Count)$(if ($seen.Count -gt 0) { ' (' + (($seen | ForEach-Object { $_.Path }) -join ', ') + ')' })"
# The capture started the shipped runner itself; it ends on its own after the idle time set above.
& $motif jobs wait $jobId --project $Project --json | Out-Null
$job = (& $motif jobs show $jobId --project $Project --json) -join "`n" | ConvertFrom-Json
if ($job.status -ne 'completed') { throw "Worker job $jobId ended as $($job.status)." }
Write-Host "Worker job $jobId completed"
& $motif texts list --project $Project --json | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'motif texts list could not read the captured Baseline from the extracted package.' }
Write-Host 'LibLCM-backed read of the project succeeded'

# The runner must be gone before the extracted folder is removed, or it holds that folder open.
$runnerDeadline = [DateTime]::UtcNow.AddSeconds(60)
do {
    $left = @(Get-PackagedRunners)
    if ($left.Count -eq 0) { break }
    Start-Sleep -Seconds 1
} while ([DateTime]::UtcNow -lt $runnerDeadline)
if ($left.Count -gt 0) { $left | ForEach-Object { $_.Kill($true) }; throw 'The packaged runner did not end within 60 s of its last job.' }

Write-Host "CLI-only package smoke passed for $Archive" -ForegroundColor Green
