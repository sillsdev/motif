<#
  .SYNOPSIS
  Runs a script and creates the proof file once it has returned.

  .DESCRIPTION
  A stopped PowerShell can exit 0, so a caller takes exit 0 as a pass only when the file is there. The arguments are the
  proof file, the script, and then the script's own.
#>
$motifProof = $args[0]
$motifScript = $args[1]
$motifRest = @()
if ($args.Count -gt 2) { $motifRest = $args[2..($args.Count - 1)] }
$global:LASTEXITCODE = 0
& $motifScript @motifRest
$motifCode = if ($?) { 0 } elseif ($LASTEXITCODE) { $LASTEXITCODE } else { 1 }
[IO.File]::WriteAllText($motifProof, '')
exit $motifCode
