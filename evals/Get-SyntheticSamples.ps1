[CmdletBinding()]
param(
    [string] $ArchivePath,
    [switch] $Download
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
Import-Module (Join-Path $repositoryRoot 'tools/SyntheticSamples.psm1') -Force
$lock = Get-SyntheticSampleLock $repositoryRoot
if ($lock.files.Count -ne 6) { throw 'Synthetic sample input lock must name exactly six files.' }
$target = Join-Path $repositoryRoot "bin/.cache/synthetic-samples/$($lock.commit)/samples"
if ($Download -and $ArchivePath) { throw 'Choose -Download or -ArchivePath, not both.' }

function Receive-Archive([string] $Path) {
    # The release asset redirects to a signed URL that can expire; retry up to four times.
    $delays = @(5, 15, 30)
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        if (Test-Path -LiteralPath $Path) { Remove-Item -LiteralPath $Path -Force }
        try {
            Receive-MotifPinnedDownload -Url $lock.asset -Path $Path -ExpectedBytes ([long] $lock.bytes) `
                -ExpectedHash ([string] $lock.sha256) -FollowRedirects
            break
        }
        catch {
            if ($attempt -eq 4 -or (Get-MotifPinnedInputSecondsLeft) -le $delays[$attempt - 1]) { throw }
            Write-Warning "Synthetic sample download attempt $attempt of 4 failed: $($_.Exception.Message). Retrying in $($delays[$attempt - 1]) seconds."
            Start-Sleep -Seconds $delays[$attempt - 1]
        }
    }
}

function Expand-SampleArchive([string] $ArchivePath, [string] $Destination) {
    $archive = [IO.Path]::GetFullPath($ArchivePath)
    if (-not (Test-Path -LiteralPath $archive -PathType Leaf)) { throw "Archive not found: $archive" }
    if ((Get-Item -LiteralPath $archive).Length -ne [long] $lock.bytes) { throw 'Synthetic sample archive has the wrong byte length.' }
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant() -ne [string] $lock.sha256) {
        throw 'Synthetic sample archive failed SHA-256 verification.'
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    $contents = [System.Collections.Generic.Dictionary[string, byte[]]]::new([StringComparer]::Ordinal)
    try {
        if ($zip.Entries.Count -ne $lock.files.Count) { throw 'Synthetic sample archive must contain exactly the six catalog files.' }
        $expectedEntries = [System.Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
        foreach ($file in $lock.files) { $expectedEntries.Add([string] $file.path, $file) }
        foreach ($entry in $zip.Entries) {
            $name = [string] $entry.FullName
            if ($name.Contains('\') -or [IO.Path]::IsPathRooted($name) -or $name.Split('/') -contains '..' -or $name.EndsWith('/')) {
                throw "Unsafe synthetic sample archive entry: $name"
            }
            $mode = ($entry.ExternalAttributes -shr 16) -band 0xF000
            if ($mode -eq 0xA000 -or (($entry.ExternalAttributes -band 0x400) -ne 0)) {
                throw "Linked entries are not allowed in the synthetic sample archive: $name"
            }
            if (-not $expectedEntries.ContainsKey($name)) { throw "Uncataloged synthetic sample archive entry: $name" }
            if ($contents.ContainsKey($name)) { throw "Duplicate synthetic sample archive entry: $name" }
            $expected = $expectedEntries[$name]
            if ($entry.Length -gt 65536 -or $entry.Length -ne [long] $expected.bytes) { throw "Invalid size for synthetic sample archive entry: $name" }
            $stream = $entry.Open()
            $memory = [IO.MemoryStream]::new()
            try {
                $buffer = [byte[]]::new(8192)
                while (($read = $stream.Read($buffer, 0, $buffer.Length)) -gt 0) {
                    if ($memory.Length + $read -gt 65536) { throw "Oversized synthetic sample archive entry: $name" }
                    $memory.Write($buffer, 0, $read)
                }
                $bytes = $memory.ToArray()
            }
            finally { $memory.Dispose(); $stream.Dispose() }
            $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
            if ($digest -ne [string] $expected.sha256) { throw "Synthetic sample archive entry failed SHA-256 verification: $name" }
            $contents.Add($name, $bytes)
        }
    }
    finally { $zip.Dispose() }
    foreach ($entry in $contents.GetEnumerator()) {
        $relative = $entry.Key.Substring('samples/'.Length).Replace('/', [IO.Path]::DirectorySeparatorChar)
        $path = Join-Path $Destination $relative
        [IO.Directory]::CreateDirectory((Split-Path $path -Parent)) | Out-Null
        [IO.File]::WriteAllBytes($path, $entry.Value)
    }
}

Import-Module (Join-Path $repositoryRoot 'tools/MotifPinnedInputs.psm1')
$key = "$($lock.commit)-$(([string] $lock.sha256).Substring(0, 12))"
$null = Install-MotifPinnedInput -Set 'synthetic-samples' -Key $key -Target $target `
    -Verify { param($root) Assert-SyntheticSampleRoot -RepositoryRoot $repositoryRoot -SampleRoot $root } `
    -Fill {
        param($root)
        if ($Download) {
            $downloaded = "$root.zip"
            try {
                Receive-Archive $downloaded
                Expand-SampleArchive $downloaded $root
            }
            finally { Remove-Item -LiteralPath $downloaded -Force -ErrorAction SilentlyContinue }
        }
        elseif ($ArchivePath) { Expand-SampleArchive $ArchivePath $root }
        else {
            throw "Synthetic sample inputs are not provisioned. Run ./evals/Get-SyntheticSamples.ps1 -Download, or pass the owner-approved archive with -ArchivePath."
        }
    }
Write-Output (Assert-SyntheticSampleRoot -RepositoryRoot $repositoryRoot -SampleRoot $target)
