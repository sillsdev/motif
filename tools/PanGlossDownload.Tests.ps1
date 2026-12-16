Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'PanGlossRelease.psm1') -Force

function Assert-True([bool] $Condition, [string] $Message) { if (-not $Condition) { throw $Message } }

$uri = [Uri] 'https://example.invalid/pangloss-win-x64.zip'
$out = Join-Path ([IO.Path]::GetTempPath()) "pangloss-download-test-$([guid]::NewGuid().ToString('N'))"
$script:calls = 0
$script:sleeps = [System.Collections.Generic.List[double]]::new()
$sleep = { param($Seconds) $script:sleeps.Add([double] $Seconds) }

function New-StatusError([int] $Status) {
    [System.Net.Http.HttpRequestException]::new("status $Status", $null, [System.Net.HttpStatusCode] $Status)
}

# A 504 on every attempt: four attempts, backoff 2/4/8 s, then a failure naming the URL and status.
$script:calls = 0
$message = ''
try {
    Invoke-PanGlossDownload -Uri $uri -OutFile $out -Sleep $sleep -Request { param($u, $o) $script:calls++; throw (New-StatusError 504) } 6>$null
}
catch { $message = $_.Exception.Message }
Assert-True ($script:calls -eq 4) "Expected 4 attempts, got $($script:calls)."
Assert-True ($message -match 'HTTP 504' -and $message.Contains($uri.AbsoluteUri)) "Failure must name the status and URL: $message"
Assert-True (($script:sleeps -join ',') -eq '2,4,8') "Backoff was $($script:sleeps -join ',')."

# A transient 503 then success: two attempts.
$script:calls = 0
Invoke-PanGlossDownload -Uri $uri -OutFile $out -Sleep $sleep -Request {
    param($u, $o)
    $script:calls++
    if ($script:calls -eq 1) { throw (New-StatusError 503) }
} 6>$null
Assert-True ($script:calls -eq 2) "Expected 2 attempts, got $($script:calls)."

# A connection failure without a status is retried; a 404 is not.
$script:calls = 0
Invoke-PanGlossDownload -Uri $uri -OutFile $out -Sleep $sleep -Request {
    param($u, $o)
    $script:calls++
    if ($script:calls -eq 1) { throw [System.IO.IOException]::new('connection reset') }
} 6>$null
Assert-True ($script:calls -eq 2) 'A connection reset must be retried.'

$script:calls = 0
$threw = $false
try { Invoke-PanGlossDownload -Uri $uri -OutFile $out -Sleep $sleep -Request { param($u, $o) $script:calls++; throw (New-StatusError 404) } 6>$null }
catch { $threw = $_.Exception.Message -match 'HTTP 404' }
Assert-True ($threw -and $script:calls -eq 1) 'A 404 must fail at once with its status.'

# 429 is retried.
$script:calls = 0
Invoke-PanGlossDownload -Uri $uri -OutFile $out -Sleep $sleep -Request {
    param($u, $o)
    $script:calls++
    if ($script:calls -lt 3) { throw (New-StatusError 429) }
} 6>$null
Assert-True ($script:calls -eq 3) 'A 429 must be retried.'

Write-Host 'PanGloss download retry checks passed.'
