# Counts the projects whose CoreCompile really ran: Directory.Build.targets leaves one file per project and framework.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Start-MotifCompileCount {
    $count = [pscustomobject]@{ Directory = $null; Parent = $env:MOTIF_GATE_COMPILED_DIR }
    try {
        $path = Join-Path ([IO.Path]::GetTempPath()) ('motif-compiled-' + [guid]::NewGuid().ToString('N'))
        $count.Directory = [IO.Directory]::CreateDirectory($path).FullName
    }
    catch { }
    $env:MOTIF_GATE_COMPILED_DIR = $count.Directory
    return $count
}

# What a receipt line takes: `compiled`, or nothing at all when the builds of this run cannot say.
function Stop-MotifCompileCount {
    param([Parameter(Mandatory)] $Count, [Parameter(Mandatory)][bool] $Known)
    $env:MOTIF_GATE_COMPILED_DIR = $Count.Parent
    $entry = [ordered]@{}
    try {
        if (-not $Count.Directory -or -not [IO.Directory]::Exists($Count.Directory)) { return $entry }
        $files = @([IO.Directory]::GetFiles($Count.Directory))
        # A script that ran this one counts these projects too.
        if ($Count.Parent -and [IO.Directory]::Exists($Count.Parent)) {
            foreach ($file in $files) { [IO.File]::Copy($file, (Join-Path $Count.Parent ([IO.Path]::GetFileName($file))), $true) }
        }
        [IO.Directory]::Delete($Count.Directory, $true)
        if ($Known) { $entry.compiled = $files.Count }
    }
    catch { }
    return $entry
}

Export-ModuleMember -Function Start-MotifCompileCount, Stop-MotifCompileCount
