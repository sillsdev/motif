<#
  .SYNOPSIS
  Runs a script and creates the proof file once it has returned.

  .DESCRIPTION
  A stopped PowerShell can exit 0, so a caller takes exit 0 as a pass only when the file is there. The arguments are the
  proof file, the script, and then the script's own.
#>
$motifProof = $args[0]
$motifScript = $args[1]
$motifNamed = @{}
$motifRest = @()
if ($args.Count -gt 2) {
    $motifSkip = $false
    $motifSlice = $args[2..($args.Count - 1)]
    $motifRest = @(for ($i = 0; $i -lt $motifSlice.Count; $i++) {
        if ($motifSkip) { $motifSkip = $false; continue }
        $motifArg = $motifSlice[$i]
        if ($motifArg -is [string] -and $motifArg -cmatch '\A-([A-Za-z_][A-Za-z0-9_]*)\z' -and
            $i + 1 -lt $motifSlice.Count -and $motifSlice[$i + 1] -is [bool]) {
            $motifNamed[$Matches[1]] = $motifSlice[$i + 1]
            $motifSkip = $true
        }
        elseif ($motifArg -is [string] -and $motifArg -cmatch '\A-([A-Za-z_][A-Za-z0-9_]*):(\$(?:true|false))\z') {
            $motifNamed[$Matches[1]] = ($Matches[2] -ceq '$true')
        }
        else { $motifArg }
    })
}
$global:LASTEXITCODE = 0
if ($motifNamed.Count -gt 0) { & $motifScript @motifNamed @motifRest }
else { & $motifScript @motifRest }
$motifCode = if ($?) { 0 } elseif ($LASTEXITCODE) { $LASTEXITCODE } else { 1 }
[IO.File]::WriteAllText($motifProof, '')
exit $motifCode
