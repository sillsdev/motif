<#
  .SYNOPSIS
  Compares two Motif builds on the same fixed jobs: same results first, then counted work,
  then interleaved time and peak memory (RSS) (ADR 0050, ADR 0053 D6).

  .DESCRIPTION
  Runs each selected job on -OldBuild and -NewBuild taking turns across -Rounds interleaved
  rounds (old/new, new/old, ...). Reports one verdict: better, same, worse, or cannot tell.

  Priority order:
  1. Results first (words, readings, Trial verdict, normalized payload). Any difference is
     shown before work or timing numbers and yields 'worse' unless -AllowResultChange <reason>
     explicitly marks it as intended.
  2. Counted work next, using Motif's exact counter names (ADR 0050, CostTally, TrialPhase.Counts,
     CheckResponse, ApplyTimings).
  3. Time and peak memory (RSS) last, using paired per-round differences. If run-to-run
     variation exceeds the build-to-build difference (or Rounds < 2), the verdict is 'cannot tell'.

  When -Project is supplied for a private project, strict redaction is enabled: only job names,
  verdicts, counts, times, peak RSS, and the trend line are printed (never project paths,
  words, glosses, or reading strings).

  Exit codes: 0 for better, same, or cannot tell; 1 for worse; 2 for invalid arguments or
  setup failure.
#>
[CmdletBinding()]
param(
    [string] $OldBuild,
    [string] $NewBuild,
    [string] $Project,
    [string] $SampleProject,
    [int] $Rounds = 3,
    [string[]] $Jobs = @(),
    [string] $AllowResultChange,
    [string] $HistoryFile,
    [string] $OldLabel,
    [string] $NewLabel,
    [string] $AssessmentId,
    [string] $WorkDir,
    [switch] $Json,
    [switch] $ListJobs
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'MotifCompareBuilds.psm1') -Force

$catalog = @(Get-MotifComparisonJobCatalog)
if ($ListJobs) {
    foreach ($job in $catalog) {
        Write-Output ("{0,-14} {1,-8} {2,-6} {3}" -f $job.Name, $job.Operation, $job.Size, $job.Description)
    }
    exit 0
}

if ([string]::IsNullOrWhiteSpace($OldBuild) -or [string]::IsNullOrWhiteSpace($NewBuild)) {
    throw 'Both -OldBuild and -NewBuild are required (or pass -ListJobs).'
}
if ($Rounds -lt 1) {
    throw '-Rounds must be at least 1.'
}

function Resolve-BuildCommand([string] $Spec) {
    if (Test-Path -LiteralPath $Spec -PathType Leaf) {
        return (Resolve-Path -LiteralPath $Spec).Path
    }
    $cmd = Get-Command -Name $Spec -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    throw "Build executable or command not found: $Spec"
}

function Resolve-JobSelection([object[]] $Catalog, [string[]] $Requested) {
    $tokens = @($Requested | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    if ($tokens.Count -eq 0 -or ($tokens.Count -eq 1 -and $tokens[0].Equals('all', [StringComparison]::OrdinalIgnoreCase))) {
        return $Catalog
    }
    $selected = [System.Collections.Generic.List[object]]::new()
    $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($token in $tokens) {
        $matches = @($Catalog | Where-Object {
            $_.Name.Equals($token, [StringComparison]::OrdinalIgnoreCase) -or
            $_.Operation.Equals($token, [StringComparison]::OrdinalIgnoreCase)
        })
        if ($matches.Count -eq 0) {
            $valid = ($Catalog | ForEach-Object { $_.Name }) -join ', '
            throw "Unknown job '$token'. Valid jobs: $valid (or operation names: compose, check, trial, apply, report; or 'all')."
        }
        foreach ($m in $matches) {
            if ($seen.Add($m.Name)) { $selected.Add($m) }
        }
    }
    return $selected.ToArray()
}

function Resolve-DefaultSampleProject([string] $RepoRoot) {
    foreach ($config in @('Release', 'Debug')) {
        $samplesDir = Join-Path $RepoRoot "bin/$config/samples"
        if (Test-Path -LiteralPath $samplesDir -PathType Container) {
            $fwdata = Get-ChildItem -LiteralPath $samplesDir -Filter '*.fwdata' -File -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($fwdata) { return $fwdata.FullName }
        }
    }
    throw ('No synthetic sample project (.fwdata) was found under bin/Release/samples or bin/Debug/samples. ' +
        'Pass -SampleProject <path>, or -Project <path> (redacted private mode), or build samples with tools/Build-Samples.ps1.')
}

function Get-ProjectSeedInfo([string] $FwDataPath) {
    $seed = [ordered]@{
        FormWs = 'qaa-x-syn'
        AnalysisWs = 'en'
        Category = '00000000-0000-0000-0000-000000000001'
        Words = @()
    }
    try {
        $text = [IO.File]::ReadAllText($FwDataPath)
        $posMatch = [regex]::Match($text, '<rt\s+class="PartOfSpeech"[^>]*guid="([0-9a-fA-F-]{36})"')
        if ($posMatch.Success) { $seed.Category = $posMatch.Groups[1].Value }
        $wsMatch = [regex]::Match($text, '<AnalysisWss>\s*<Uni>([^<]+)</Uni>')
        if ($wsMatch.Success) { $seed.AnalysisWs = ($wsMatch.Groups[1].Value.Trim() -split '\s+')[0] }
        $vernMatch = [regex]::Match($text, '<CurVernWss>\s*<Uni>([^<]+)</Uni>')
        if ($vernMatch.Success) { $seed.FormWs = ($vernMatch.Groups[1].Value.Trim() -split '\s+')[0] }
        $wordMatches = [regex]::Matches($text, '<rt\s+class="WfiWordform"[\s\S]*?<Form>\s*<AUni[^>]*>([^<]+)</AUni>')
        $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $found = [System.Collections.Generic.List[string]]::new()
        foreach ($m in $wordMatches) {
            $w = $m.Groups[1].Value.Trim()
            if ($w -and $seen.Add($w)) { $found.Add($w) }
            if ($found.Count -ge 200) { break }
        }
        $seed.Words = $found.ToArray()
    }
    catch {
        # Minimal/mock project files fall back to deterministic synthetic defaults.
    }
    return $seed
}

function Copy-ProjectToScratch([string] $SourceFwData, [string] $DestinationDir) {
    New-Item -ItemType Directory -Force -Path $DestinationDir | Out-Null
    $sourceDir = Split-Path -Parent $SourceFwData
    $leaf = Split-Path -Leaf $SourceFwData
    $destFwData = Join-Path $DestinationDir $leaf
    Copy-Item -LiteralPath $SourceFwData -Destination $destFwData -Force
    $baseName = [IO.Path]::GetFileNameWithoutExtension($leaf)
    foreach ($sibling in @("$baseName.motif.db", "$baseName.motif.db-wal", "$baseName.motif.db-shm", '.motif.toml', 'motif.toml')) {
        $sibPath = Join-Path $sourceDir $sibling
        if (Test-Path -LiteralPath $sibPath -PathType Leaf) {
            Copy-Item -LiteralPath $sibPath -Destination (Join-Path $DestinationDir $sibling) -Force
        }
    }
    $motifDir = Join-Path $sourceDir '.motif'
    if (Test-Path -LiteralPath $motifDir -PathType Container) {
        Copy-Item -LiteralPath $motifDir -Destination (Join-Path $DestinationDir '.motif') -Recurse -Force
    }
    return $destFwData
}

function New-SyntheticIntentsFile([string] $Path, [int] $Count, $Seed) {
    $intents = [System.Collections.Generic.List[object]]::new()
    for ($i = 1; $i -le $Count; $i++) {
        $form = 'synentry{0:D4}' -f $i
        $intents.Add([ordered]@{
            verb = 'compose-author-lexical-entry'
            intent = [ordered]@{
                form = $form
                formWs = $Seed.FormWs
                morphType = 'd7f713e8-e8cf-11d3-9764-00c04f186933'
                gloss = "synthetic meaning $i"
                analysisWs = $Seed.AnalysisWs
                msa = [ordered]@{ kind = 'stem'; category = $Seed.Category }
            }
        })
    }
    @{ intents = $intents.ToArray() } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $Path -Encoding utf8
}

function New-WordsFile([string] $Path, [int] $Count, $Seed) {
    $words = [System.Collections.Generic.List[string]]::new()
    if (@($Seed.Words).Count -gt 0) {
        for ($i = 0; $i -lt $Count; $i++) {
            $words.Add($Seed.Words[$i % @($Seed.Words).Count])
        }
    }
    else {
        for ($i = 1; $i -le $Count; $i++) {
            $words.Add(('synword{0:D4}' -f $i))
        }
    }
    Set-Content -LiteralPath $Path -Value ($words.ToArray() -join "`n") -Encoding utf8
}

function Invoke-MeasuredCommand {
    param(
        [Parameter(Mandatory)][string] $Executable,
        [Parameter(Mandatory)][string[]] $Arguments,
        [Parameter(Mandatory)][string] $RunDir
    )
    New-Item -ItemType Directory -Force -Path $RunDir | Out-Null
    $stdoutFile = Join-Path $RunDir 'stdout.txt'
    $stderrFile = Join-Path $RunDir 'stderr.txt'
    $metaFile = Join-Path $RunDir 'measure.json'

    $exitCode = 0
    $seconds = 0.0
    $peakRssBytes = $null

    if (-not $IsWindows -and (Get-Command -Name 'python3' -ErrorAction SilentlyContinue)) {
        # Zero-polling measurement using child resource usage (ru_maxrss) on Linux/macOS.
        $py = @'
import json, resource, subprocess, sys, time
meta_path, out_path, err_path, exe = sys.argv[1:5]
cmd = [exe] + sys.argv[5:]
t0 = time.perf_counter()
with open(out_path, 'wb') as out, open(err_path, 'wb') as err:
    proc = subprocess.run(cmd, stdout=out, stderr=err)
elapsed = time.perf_counter() - t0
ru = resource.getrusage(resource.RUSAGE_CHILDREN)
# Linux reports ru_maxrss in KiB; macOS reports bytes.
rss_bytes = ru.ru_maxrss if sys.platform == 'darwin' else ru.ru_maxrss * 1024
with open(meta_path, 'w', encoding='utf-8') as f:
    json.dump({'exitCode': proc.returncode, 'seconds': elapsed, 'peakRssBytes': rss_bytes}, f)
'@
        & python3 -I -S -c $py $metaFile $stdoutFile $stderrFile $Executable @Arguments
        if (Test-Path -LiteralPath $metaFile -PathType Leaf) {
            $meta = Get-Content -LiteralPath $metaFile -Raw | ConvertFrom-Json
            $exitCode = [int] $meta.exitCode
            $seconds = [double] $meta.seconds
            $peakRssBytes = [double] $meta.peakRssBytes
        }
        else {
            throw "Measurement wrapper failed to write metadata for executable '$Executable'."
        }
    }
    else {
        $psi = [System.Diagnostics.ProcessStartInfo]::new()
        $psi.FileName = $Executable
        $psi.UseShellExecute = $false
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        foreach ($arg in $Arguments) { [void] $psi.ArgumentList.Add($arg) }

        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $proc = [System.Diagnostics.Process]::Start($psi)
        $outTask = $proc.StandardOutput.ReadToEndAsync()
        $errTask = $proc.StandardError.ReadToEndAsync()
        $proc.WaitForExit()
        $sw.Stop()
        $exitCode = $proc.ExitCode
        $seconds = $sw.Elapsed.TotalSeconds
        try { $peakRssBytes = [double] $proc.PeakWorkingSet64 } catch { $peakRssBytes = $null }
        [IO.File]::WriteAllText($stdoutFile, $outTask.GetAwaiter().GetResult())
        [IO.File]::WriteAllText($stderrFile, $errTask.GetAwaiter().GetResult())
    }

    $stdoutText = if (Test-Path -LiteralPath $stdoutFile) { [IO.File]::ReadAllText($stdoutFile) } else { '' }
    $stderrText = if (Test-Path -LiteralPath $stderrFile) { [IO.File]::ReadAllText($stderrFile) } else { '' }

    $parsed = $null
    $trimmed = $stdoutText.Trim()
    if ($trimmed) {
        try {
            $parsed = $trimmed | ConvertFrom-Json -AsHashtable -Depth 40
        }
        catch {
            # Fall back to extracting the outer JSON object when diagnostic lines wrap stdout.
            $jsonStart = $trimmed.IndexOf('{')
            $jsonEnd = $trimmed.LastIndexOf('}')
            if ($jsonStart -ge 0 -and $jsonEnd -gt $jsonStart) {
                try {
                    $parsed = $trimmed.Substring($jsonStart, $jsonEnd - $jsonStart + 1) | ConvertFrom-Json -AsHashtable -Depth 40
                }
                catch { $parsed = $null }
            }
        }
    }

    return [ordered]@{
        exitCode = $exitCode
        seconds = $seconds
        peakRssBytes = $peakRssBytes
        stdout = $stdoutText
        stderr = $stderrText
        json = $parsed
    }
}

function Get-JobCommandArguments {
    param(
        [Parameter(Mandatory)] $Job,
        [Parameter(Mandatory)][string] $FwDataPath,
        [Parameter(Mandatory)][string] $InputDir,
        [Parameter(Mandatory)] $Seed,
        [string] $ReportAssessmentId
    )
    $draftName = "cmp-$($Job.Name)"
    switch ($Job.Operation) {
        'compose' {
            $intentsFile = Join-Path $InputDir "$($Job.Name)-intents.json"
            if (-not (Test-Path -LiteralPath $intentsFile)) {
                New-SyntheticIntentsFile -Path $intentsFile -Count $Job.EntryCount -Seed $Seed
            }
            return @('compose-batch', '--draft', $draftName, '--project', $FwDataPath, '--intents', $intentsFile, '--json')
        }
        'check' {
            $wordsFile = Join-Path $InputDir "$($Job.Name)-words.txt"
            if (-not (Test-Path -LiteralPath $wordsFile)) {
                New-WordsFile -Path $wordsFile -Count $Job.WordCount -Seed $Seed
            }
            return @('check', $draftName, '--project', $FwDataPath, '--words-file', $wordsFile, '--json')
        }
        'trial' {
            return @('trial', '--project', $FwDataPath, $draftName, '--max-words', [string] $Job.WordCount, '--json')
        }
        'apply' {
            return @('apply', '--project', $FwDataPath, '--proposal', $draftName, '--no-trial', '--no-background', '--json')
        }
        'report' {
            if (-not [string]::IsNullOrWhiteSpace($ReportAssessmentId)) {
                return @('report', '--project', $FwDataPath, '--assessment', $ReportAssessmentId, '--kind', 'coverage', '--json')
            }
            return @('overview', '--project', $FwDataPath, '--json')
        }
        default {
            throw "Unsupported job operation '$($Job.Operation)'."
        }
    }
}

function Merge-RoundCounters([object[]] $CounterMaps) {
    $allKeys = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($map in $CounterMaps) {
        foreach ($k in $map.Keys) { [void] $allKeys.Add([string] $k) }
    }
    $merged = [ordered]@{}
    foreach ($k in $allKeys) {
        $vals = [System.Collections.Generic.List[double]]::new()
        foreach ($map in $CounterMaps) {
            if ($map.Contains($k)) { $vals.Add([double] $map[$k]) }
        }
        if ($vals.Count -gt 0) {
            $sorted = $vals.ToArray()
            [Array]::Sort($sorted)
            $merged[$k] = ($sorted[($sorted.Length - 1) -shr 1] + $sorted[$sorted.Length -shr 1]) / 2.0
        }
    }
    return $merged
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$oldExe = Resolve-BuildCommand $OldBuild
$newExe = Resolve-BuildCommand $NewBuild
$selectedJobs = @(Resolve-JobSelection -Catalog $catalog -Requested $Jobs)

$redact = -not [string]::IsNullOrWhiteSpace($Project)
if ($redact) {
    if (-not (Test-Path -LiteralPath $Project -PathType Leaf)) {
        throw 'The specified private -Project file does not exist.'
    }
    $sourceProject = (Resolve-Path -LiteralPath $Project).Path
}
elseif (-not [string]::IsNullOrWhiteSpace($SampleProject)) {
    if (-not (Test-Path -LiteralPath $SampleProject -PathType Leaf)) {
        throw "Sample project file not found: $SampleProject"
    }
    $sourceProject = (Resolve-Path -LiteralPath $SampleProject).Path
}
else {
    $sourceProject = Resolve-DefaultSampleProject -RepoRoot $repoRoot
}

$resolvedOldLabel = if ($OldLabel) { $OldLabel } else { Split-Path -Leaf $oldExe }
$resolvedNewLabel = if ($NewLabel) { $NewLabel } else { Split-Path -Leaf $newExe }

$autoWorkDir = [string]::IsNullOrWhiteSpace($WorkDir)
$scratchRoot = if ($autoWorkDir) {
    Join-Path ([IO.Path]::GetTempPath()) ("motif-compare-builds-" + [guid]::NewGuid().ToString('N'))
}
else {
    [IO.Path]::GetFullPath($WorkDir)
}

try {
    New-Item -ItemType Directory -Force -Path $scratchRoot | Out-Null
    $inputsDir = Join-Path $scratchRoot 'inputs'
    New-Item -ItemType Directory -Force -Path $inputsDir | Out-Null
    $seed = Get-ProjectSeedInfo -FwDataPath $sourceProject
    $knownPaths = @($sourceProject, (Split-Path -Parent $sourceProject), $scratchRoot)
    $schedule = @(Get-MotifInterleavedSchedule -Rounds $Rounds)

    $jobComparisons = [System.Collections.Generic.List[object]]::new()

    foreach ($job in $selectedJobs) {
        $oldRuns = [System.Collections.Generic.List[object]]::new()
        $newRuns = [System.Collections.Generic.List[object]]::new()

        foreach ($slot in $schedule) {
            foreach ($side in $slot.Order) {
                $exe = if ($side -eq 'old') { $oldExe } else { $newExe }
                $runDir = Join-Path $scratchRoot "$($job.Name)/round-$($slot.Round)-$side"
                $projCopy = Copy-ProjectToScratch -SourceFwData $sourceProject -DestinationDir (Join-Path $runDir 'project')
                $args = Get-JobCommandArguments -Job $job -FwDataPath $projCopy -InputDir $inputsDir -Seed $seed -ReportAssessmentId $AssessmentId
                $run = Invoke-MeasuredCommand -Executable $exe -Arguments $args -RunDir $runDir
                if ($run.exitCode -ne 0) {
                    if ($redact) {
                        throw "Job '$($job.Name)' failed on '$side' build (round $($slot.Round), exit code $($run.exitCode)). Output suppressed in private project mode."
                    }
                    $errSnippet = ($run.stderr.Trim() -split '\r?\n' | Select-Object -Last 5) -join ' '
                    throw "Job '$($job.Name)' failed on '$side' build (round $($slot.Round), exit code $($run.exitCode)): $errSnippet"
                }
                if ($side -eq 'old') { $oldRuns.Add($run) } else { $newRuns.Add($run) }
            }
        }

        $resultCmp = Compare-MotifJobResults `
            -OldResult $oldRuns[0].json `
            -NewResult $newRuns[0].json `
            -KnownPaths $knownPaths `
            -AllowResultChange $AllowResultChange `
            -Redact:$redact

        $oldCounterMaps = @($oldRuns | ForEach-Object { Get-MotifWorkCounters -Result $_.json -StdOut $_.stdout })
        $newCounterMaps = @($newRuns | ForEach-Object { Get-MotifWorkCounters -Result $_.json -StdOut $_.stdout })
        $oldCounters = Merge-RoundCounters $oldCounterMaps
        $newCounters = Merge-RoundCounters $newCounterMaps
        $workCmp = Compare-MotifWorkCounters -OldCounters $oldCounters -NewCounters $newCounters

        $oldTimes = [double[]] @($oldRuns | ForEach-Object { [double] $_.seconds })
        $newTimes = [double[]] @($newRuns | ForEach-Object { [double] $_.seconds })
        $timeCmp = Get-MotifPairedTimingVerdict -OldValues $oldTimes -NewValues $newTimes -Metric 'seconds'

        $oldHasRss = @($oldRuns | Where-Object { $null -ne $_.peakRssBytes }).Count -eq $oldRuns.Count
        $newHasRss = @($newRuns | Where-Object { $null -ne $_.peakRssBytes }).Count -eq $newRuns.Count
        $rssCmp = if ($oldHasRss -and $newHasRss) {
            $oldRss = [double[]] @($oldRuns | ForEach-Object { [double] $_.peakRssBytes })
            $newRss = [double[]] @($newRuns | ForEach-Object { [double] $_.peakRssBytes })
            Get-MotifPairedTimingVerdict -OldValues $oldRss -NewValues $newRss -Metric 'peakRssBytes'
        }
        else {
            [ordered]@{
                metric = 'peakRssBytes'
                rounds = 0
                oldMedian = $null
                newMedian = $null
                deltaMedian = $null
                noise = $null
                diffStdDev = $null
                diffRange = $null
                verdict = 'cannot tell'
                reason = 'peak RSS was not available for all runs'
            }
        }

        $jobComparisons.Add([ordered]@{
            name = $job.Name
            operation = $job.Operation
            size = $job.Size
            results = $resultCmp
            work = $workCmp
            time = $timeCmp
            rss = $rssCmp
        })
    }

    $overall = Get-MotifOverallVerdict -JobComparisons $jobComparisons.ToArray() -AllowResultChange $AllowResultChange
    $timestampUtc = [DateTimeOffset]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ', [cultureinfo]::InvariantCulture)

    $report = [ordered]@{
        timestampUtc = $timestampUtc
        oldLabel = $resolvedOldLabel
        newLabel = $resolvedNewLabel
        privateProject = $redact
        rounds = $Rounds
        verdict = $overall.verdict
        results = $overall.results
        work = $overall.work
        time = $overall.time
        rss = $overall.rss
        resultChangeAllowed = $overall.resultChangeAllowed
        allowReason = $overall.allowReason
        trendLine = $null
        jobs = $jobComparisons.ToArray()
    }
    $report.trendLine = Format-MotifTrendLine -Report $report -Redact:$redact

    if (-not [string]::IsNullOrWhiteSpace($HistoryFile)) {
        $historyDir = Split-Path -Parent ([IO.Path]::GetFullPath($HistoryFile))
        if ($historyDir -and -not (Test-Path -LiteralPath $historyDir -PathType Container)) {
            New-Item -ItemType Directory -Force -Path $historyDir | Out-Null
        }
        Add-Content -LiteralPath $HistoryFile -Value $report.trendLine -Encoding utf8
    }

    if ($Json) {
        $report | ConvertTo-Json -Depth 12
    }
    else {
        Format-MotifComparisonReport -Report $report -Redact:$redact
    }

    if ($overall.verdict -eq 'worse') { exit 1 }
    exit 0
}
finally {
    if ($autoWorkDir -and (Test-Path -LiteralPath $scratchRoot)) {
        Remove-Item -LiteralPath $scratchRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
