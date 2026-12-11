# The seed no-op check (stile, [build.incremental] in .stile/manifest.toml) counts CoreCompile in the binlog build.ps1 writes.
# This guards the wiring: the manifest command passes -BinaryLog, build.ps1 accepts it, and the log path agrees.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$manifest = Get-Content -LiteralPath (Join-Path $repoRoot '.stile/manifest.toml') -Raw
$section = [regex]::Match($manifest, '(?ms)^\[build\.incremental\]\s*\n(?<body>.*?)(?=^\[|\z)')
if (-not $section.Success) { throw 'The manifest has no [build.incremental] table.' }
$body = $section.Groups['body'].Value
if ($body -notmatch '(?m)^counter\s*=\s*"msbuild-corecompile"') { throw 'The no-op check must use the msbuild-corecompile counter.' }
$log = [regex]::Match($body, '(?m)^log\s*=\s*"(?<p>[^"]+)"').Groups['p'].Value
if (-not $log) { throw 'The no-op check names no log.' }
if ($body -notmatch ('(?m)^command\s*=.*"-BinaryLog",\s*"' + [regex]::Escape($log) + '"')) { throw "The command must pass -BinaryLog $log." }
$build = Get-Content -LiteralPath (Join-Path $repoRoot 'build.ps1') -Raw
if ($build -notmatch '\[string\] \$BinaryLog') { throw 'build.ps1 has no -BinaryLog parameter.' }
if ($build -notmatch '"-bl:\$binaryLogPath"') { throw 'build.ps1 does not pass -bl to the compile.' }
Write-Host 'BuildIncrementalManifest tests passed.'
