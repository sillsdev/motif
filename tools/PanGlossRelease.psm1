Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-CurrentPanGlossRuntimeIdentifier {
    $architecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture
    if ([OperatingSystem]::IsWindows() -and $architecture -eq [System.Runtime.InteropServices.Architecture]::X64) {
        return 'win-x64'
    }
    if ([OperatingSystem]::IsLinux() -and $architecture -eq [System.Runtime.InteropServices.Architecture]::X64) {
        return 'linux-x64'
    }
    if ([OperatingSystem]::IsMacOS() -and $architecture -eq [System.Runtime.InteropServices.Architecture]::Arm64) {
        return 'osx-arm64'
    }
    if ([OperatingSystem]::IsMacOS() -and $architecture -eq [System.Runtime.InteropServices.Architecture]::X64) {
        return 'osx-x64'
    }
    throw "Cannot select a supported PanGloss RID for $([System.Runtime.InteropServices.RuntimeInformation]::OSDescription) $architecture."
}

function Test-PanGlossPinnedForRuntime {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string] $RepositoryRoot,

        [string] $RuntimeIdentifier
    )

    if ([string]::IsNullOrWhiteSpace($RuntimeIdentifier)) {
        $RuntimeIdentifier = Get-CurrentPanGlossRuntimeIdentifier
    }
    $pin = Get-Content -LiteralPath (Join-Path $RepositoryRoot 'pangloss-release.json') -Raw | ConvertFrom-Json
    return $null -ne $pin.assets.PSObject.Properties[$RuntimeIdentifier]
}

function Get-PanGlossDownloadErrorStatus {
    [CmdletBinding()]
    param([Parameter(Mandatory = $true)] $ErrorRecord)

    $exception = $ErrorRecord.Exception
    while ($null -ne $exception) {
        $response = $exception.PSObject.Properties['Response']
        if ($null -ne $response -and $null -ne $response.Value -and $null -ne $response.Value.StatusCode) {
            return [int] $response.Value.StatusCode
        }
        $status = $exception.PSObject.Properties['StatusCode']
        if ($null -ne $status -and $null -ne $status.Value) { return [int] $status.Value }
        $exception = $exception.InnerException
    }
    return $null
}

# Retries a transient failure (5xx, 429, no HTTP status such as a reset connection) with exponential backoff.
function Invoke-PanGlossDownload {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)] [Uri] $Uri,
        [Parameter(Mandatory = $true)] [string] $OutFile,
        [int] $MaxAttempts = 4,
        [double] $BaseDelaySeconds = 2,
        [scriptblock] $Request = { param($RequestUri, $RequestOutFile) Invoke-WebRequest -Uri $RequestUri -OutFile $RequestOutFile },
        [scriptblock] $Sleep = { param($Seconds) Start-Sleep -Seconds $Seconds }
    )

    for ($attempt = 1; $attempt -le $MaxAttempts; $attempt++) {
        try {
            & $Request $Uri $OutFile
            Write-Host "PanGloss download attempt $attempt/${MaxAttempts}: OK ($Uri)"
            return
        }
        catch {
            $status = Get-PanGlossDownloadErrorStatus -ErrorRecord $_
            $statusText = if ($null -eq $status) { 'no HTTP status' } else { "HTTP $status" }
            $transient = ($null -eq $status) -or $status -ge 500 -or $status -eq 429 -or $status -eq 408
            Write-Host "PanGloss download attempt $attempt/${MaxAttempts}: $statusText ($($_.Exception.Message)) $Uri"
            if (Test-Path -LiteralPath $OutFile) { Remove-Item -LiteralPath $OutFile -Force }
            if (-not $transient -or $attempt -eq $MaxAttempts) {
                throw "PanGloss download failed after $attempt attempt(s): $statusText for $Uri"
            }
            & $Sleep ($BaseDelaySeconds * [Math]::Pow(2, $attempt - 1))
        }
    }
}

function Get-PinnedPanGlossArtifact {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string] $RepositoryRoot,

        [string] $RuntimeIdentifier,

        [string] $ArtifactPath,

        [string] $CacheDirectory
    )

    if ([string]::IsNullOrWhiteSpace($RuntimeIdentifier)) {
        $RuntimeIdentifier = Get-CurrentPanGlossRuntimeIdentifier
    }
    if ($RuntimeIdentifier -notin @('win-x64', 'linux-x64', 'osx-arm64', 'osx-x64')) {
        throw "Unsupported runtime identifier '$RuntimeIdentifier'."
    }

    $pinPath = Join-Path $RepositoryRoot 'pangloss-release.json'
    $pin = Get-Content -LiteralPath $pinPath -Raw | ConvertFrom-Json
    if ([string]::IsNullOrWhiteSpace([string] $pin.version) -or
        [string]::IsNullOrWhiteSpace([string] $pin.tag)) {
        throw 'pangloss-release.json must declare a version and tag.'
    }
    $assetProperty = $pin.assets.PSObject.Properties[$RuntimeIdentifier]
    if ($null -eq $assetProperty) {
        throw "No PanGloss build is pinned for $RuntimeIdentifier."
    }
    $asset = $assetProperty.Value
    if ([string] $asset.sha256 -cnotmatch '^[0-9a-f]{64}$') {
        throw 'pangloss-release.json does not carry a lowercase SHA-256.'
    }
    $assetUri = [Uri] [string] $asset.url
    if ($assetUri.Scheme -ne 'https' -or
        [string]::IsNullOrWhiteSpace([System.IO.Path]::GetFileName($assetUri.AbsolutePath))) {
        throw "PanGloss pin for $RuntimeIdentifier has an invalid HTTPS asset URL."
    }

    if ([string]::IsNullOrWhiteSpace($ArtifactPath)) {
        if ([string]::IsNullOrWhiteSpace($CacheDirectory)) {
            $CacheDirectory = Join-Path $RepositoryRoot '.tmp/pangloss'
        }
        $downloadDirectory = Join-Path $CacheDirectory "$($pin.tag)/$RuntimeIdentifier"
        $ArtifactPath = Join-Path $downloadDirectory ([System.IO.Path]::GetFileName($assetUri.AbsolutePath))
        if (-not (Test-Path -LiteralPath $ArtifactPath -PathType Leaf)) {
            New-Item -ItemType Directory -Path $downloadDirectory -Force | Out-Null
            $temporaryPath = $ArtifactPath + '.download-' + [Guid]::NewGuid().ToString('N')
            try {
                Invoke-PanGlossDownload -Uri $assetUri -OutFile $temporaryPath
                Move-Item -LiteralPath $temporaryPath -Destination $ArtifactPath
            }
            finally {
                if (Test-Path -LiteralPath $temporaryPath) {
                    Remove-Item -LiteralPath $temporaryPath -Force
                }
            }
        }
    }

    $artifact = Get-Item -LiteralPath $ArtifactPath -ErrorAction Stop
    if ($artifact.PSIsContainer) {
        throw "PanGloss artifact is not a file: $($artifact.FullName)"
    }
    if ($artifact.Length -eq 0) {
        throw "PanGloss artifact is empty: $($artifact.FullName)"
    }
    $actualHash = (Get-FileHash -LiteralPath $artifact.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualHash -cne [string] $asset.sha256) {
        throw "PanGloss artifact is not the pinned $($pin.tag) for $RuntimeIdentifier (sha256 $actualHash): $($artifact.FullName)"
    }
    if (-not [OperatingSystem]::IsWindows() -and
        -not $RuntimeIdentifier.StartsWith('win-', [System.StringComparison]::Ordinal)) {
        try {
            $mode = [System.IO.File]::GetUnixFileMode($artifact.FullName)
        }
        catch {
            throw "Cannot prepare Unix PanGloss artifact '$($artifact.FullName)' on this operating system."
        }
        $ownerExecute = [System.IO.UnixFileMode]::UserExecute
        if (($mode -band $ownerExecute) -eq 0) {
            [System.IO.File]::SetUnixFileMode($artifact.FullName, $mode -bor $ownerExecute)
        }
    }

    return [pscustomobject]@{
        Path = $artifact.FullName
        Version = [string] $pin.version
        Tag = [string] $pin.tag
        RuntimeIdentifier = $RuntimeIdentifier
        AssetName = [System.IO.Path]::GetFileName($assetUri.AbsolutePath)
        Url = [string] $asset.url
        Sha256 = [string] $asset.sha256
    }
}

Export-ModuleMember -Function Invoke-PanGlossDownload, Get-CurrentPanGlossRuntimeIdentifier, Get-PinnedPanGlossArtifact, Test-PanGlossPinnedForRuntime
