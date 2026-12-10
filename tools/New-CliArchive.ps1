<#
  .SYNOPSIS
  Turns a staged CLI-only payload into the release archive: Motif-cli-<version>-<rid>.zip on Windows,
  .tar.gz elsewhere, with the payload at the archive root. A VS Code extension carries the same files.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $StageDirectory,
    [Parameter(Mandatory = $true)] [string] $ProductVersion,
    [Parameter(Mandatory = $true)] [string] $RuntimeIdentifier,
    [Parameter(Mandatory = $true)] [string] $OutputDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$stage = [System.IO.Path]::GetFullPath($StageDirectory)
if (-not (Test-Path -LiteralPath (Join-Path $stage 'release-manifest.json') -PathType Leaf)) {
    throw "Not a staged payload (no release-manifest.json): $stage"
}
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$name = "Motif-cli-$ProductVersion-$RuntimeIdentifier"
if ($RuntimeIdentifier.StartsWith('win-', [System.StringComparison]::Ordinal)) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = Join-Path (Resolve-Path -LiteralPath $OutputDirectory) "$name.zip"
    if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive -Force }
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $stage, $archive, [System.IO.Compression.CompressionLevel]::Optimal, $false)
}
else {
    $archive = Join-Path (Resolve-Path -LiteralPath $OutputDirectory) "$name.tar.gz"
    if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive -Force }
    & tar -C $stage -czf $archive .
    if ($LASTEXITCODE -ne 0) { throw "tar failed for $archive." }
}
Write-Output $archive
