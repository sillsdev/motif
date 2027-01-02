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
     On Unix, peak RSS measures the largest terminated child (ru_maxrss); on Windows, it measures
     the top-level CLI process PeakWorkingSet64.

  When -Project is supplied for a private project, strict redaction is enabled: only job names,
  verdicts, counts, times, peak RSS, and the trend line are printed (never project paths,
  words, glosses, or reading strings).

  Exit codes: 0 by default (non-blocking, ADR 0050); 1 only when -FailOnWorse is passed and
  the verdict is worse; 2 for invalid arguments, setup failure, or unparseable JSON output.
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
    [string] $SmallAssessmentId,
    [string] $LargeAssessmentId,
    [string] $WorkDir,
    [switch] $FailOnWorse,
    [switch] $Json,
    [switch] $ListJobs
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'MotifCompareBuilds.psm1') -Force

$redact = -not [string]::IsNullOrWhiteSpace($Project)

function Write-CompareError([string] $Message) {
    [Console]::Error.WriteLine("compare-builds: $Message")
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
    $foundWords = [System.Collections.Generic.List[string]]::new()
    $seenWords = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $foundPos = $false
    $foundAnalysisWs = $false
    $foundVernWs = $false
    $settings = [System.Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
    $settings.IgnoreComments = $true
    $settings.IgnoreWhitespace = $true
    $reader = $null
    try {
        $reader = [System.Xml.XmlReader]::Create($FwDataPath, $settings)
        $inWordform = $false
        $wordformDepth = -1
        $inForm = $false
        $formDepth = -1
        $inAnalysisWss = $false
        $inCurVernWss = $false
        while ($reader.Read()) {
            if ($reader.NodeType -eq [System.Xml.XmlNodeType]::Element) {
                $localName = $reader.LocalName
                if (-not $foundPos -and $localName -eq 'rt' -and $reader.GetAttribute('class') -eq 'PartOfSpeech') {
                    $guidAttr = $reader.GetAttribute('guid')
                    if ($guidAttr) { $seed.Category = $guidAttr; $foundPos = $true }
                }
                if ($localName -eq 'rt' -and $reader.GetAttribute('class') -eq 'WfiWordform' -and $foundWords.Count -lt 200) {
                    $inWordform = $true
                    $wordformDepth = $reader.Depth
                }
                elseif ($inWordform -and $localName -eq 'Form' -and $reader.Depth -eq ($wordformDepth + 1)) {
                    $inForm = $true
                    $formDepth = $reader.Depth
                }
                elseif ($inForm -and $localName -eq 'AUni' -and $reader.Depth -eq ($formDepth + 1)) {
                    $text = $reader.ReadElementContentAsString().Trim()
                    if ($text -and $seenWords.Add($text)) { $foundWords.Add($text) }
                }
                elseif (-not $foundAnalysisWs -and $localName -eq 'AnalysisWss') {
                    $inAnalysisWss = $true
                }
                elseif ($inAnalysisWss -and $localName -eq 'Uni') {
                    $ws = ($reader.ReadElementContentAsString().Trim() -split '\s+')[0]
                    if ($ws) { $seed.AnalysisWs = $ws; $foundAnalysisWs = $true }
                    $inAnalysisWss = $false
                }
                elseif (-not $foundVernWs -and $localName -eq 'CurVernWss') {
                    $inCurVernWss = $true
                }
                elseif ($inCurVernWss -and $localName -eq 'Uni') {
                    $ws = ($reader.ReadElementContentAsString().Trim() -split '\s+')[0]
                    if ($ws) { $seed.FormWs = $ws; $foundVernWs = $true }
                    $inCurVernWss = $false
                }
            }
            elseif ($reader.NodeType -eq [System.Xml.XmlNodeType]::EndElement) {
                if ($inForm -and $reader.Depth -eq $formDepth) { $inForm = $false; $formDepth = -1 }
                if ($inWordform -and $reader.Depth -eq $wordformDepth) {
                    $inWordform = $false
                    $wordformDepth = -1
                    $inForm = $false
                    $formDepth = -1
                }
                if ($inAnalysisWss -and $reader.LocalName -eq 'AnalysisWss') { $inAnalysisWss = $false }
                if ($inCurVernWss -and $reader.LocalName -eq 'CurVernWss') { $inCurVernWss = $false }
            }
            if ($foundPos -and $foundAnalysisWs -and $foundVernWs -and $foundWords.Count -ge 200) { break }
        }
        $seed.Words = $foundWords.ToArray()
    }
    catch {
        # Minimal or mock project files fall back to deterministic synthetic defaults.
    }
    finally {
        if ($null -ne $reader) { $reader.Dispose() }
    }
    return $seed
}

function Copy-ProjectToScratch([string] $SourceFwData, [string] $DestinationDir, [switch] $IsPrivate) {
    try {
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
    catch {
        if ($IsPrivate) {
            throw 'Failed to copy the private project to scratch storage (details suppressed in private mode).'
        }
        throw
    }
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
            throw 'Measurement wrapper failed to write run metadata.'
        }
    }
    else {
        $psi = [System.Diagnostics.ProcessStartInfo]::new()
        $psi.FileName = $Executable
        $psi.UseShellExecute = $false
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
        $psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8
        foreach ($argItem in $Arguments) { [void] $psi.ArgumentList.Add($argItem) }

        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $proc = [System.Diagnostics.Process]::Start($psi)
        $outTask = $proc.StandardOutput.ReadToEndAsync()
        $errTask = $proc.StandardError.ReadToEndAsync()
        $proc.WaitForExit()
        $sw.Stop()
        $exitCode = $proc.ExitCode
        $seconds = $sw.Elapsed.TotalSeconds
        try { $peakRssBytes = [double] $proc.PeakWorkingSet64 } catch { $peakRssBytes = $null }
        [IO.File]::WriteAllText($stdoutFile, $outTask.GetAwaiter().GetResult(), [System.Text.Encoding]::UTF8)
        [IO.File]::WriteAllText($stderrFile, $errTask.GetAwaiter().GetResult(), [System.Text.Encoding]::UTF8)
    }

    $stdoutText = if (Test-Path -LiteralPath $stdoutFile) { [IO.File]::ReadAllText($stdoutFile, [System.Text.Encoding]::UTF8) } else { '' }
    $stderrText = if (Test-Path -LiteralPath $stderrFile) { [IO.File]::ReadAllText($stderrFile, [System.Text.Encoding]::UTF8) } else { '' }

    $parsed = $null
    $trimmed = $stdoutText.Trim()
    if ($trimmed) {
        try {
            $candidate = $trimmed | ConvertFrom-Json -AsHashtable -Depth 40
            if ($candidate -is [System.Collections.IDictionary]) { $parsed = $candidate }
        }
        catch {
            # Fall back to extracting the outer JSON object when diagnostic lines wrap stdout.
            $jsonStart = $trimmed.IndexOf('{')
            $jsonEnd = $trimmed.LastIndexOf('}')
            if ($jsonStart -ge 0 -and $jsonEnd -gt $jsonStart) {
                try {
                    $candidate = $trimmed.Substring($jsonStart, $jsonEnd - $jsonStart + 1) | ConvertFrom-Json -AsHashtable -Depth 40
                    if ($candidate -is [System.Collections.IDictionary]) { $parsed = $candidate }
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

function Test-VerdictResultJson {
    param([Parameter(Mandatory)][string] $Operation, [AllowNull()] $Doc)
    if ($null -eq $Doc -or -not ($Doc -is [System.Collections.IDictionary])) { return $false }
    if ($Doc.Contains('ok') -and $Doc['ok'] -eq $false) { return $false }
    if ($Operation -eq 'check') {
        return ($Doc.Contains('stoppedParsing') -or $Doc.Contains('lostApproved') -or $Doc.Contains('never') -or $Doc.Contains('verdict'))
    }
    if ($Operation -eq 'trial') {
        return ($Doc.Contains('report') -or $Doc.Contains('gate') -or $Doc.Contains('verdict') -or $Doc.Contains('wordResults'))
    }
    return $true
}

function Invoke-SetupStep {
    param(
        [Parameter(Mandatory)][string] $Executable,
        [Parameter(Mandatory)][string[]] $Arguments,
        [Parameter(Mandatory)][string] $StepDir,
        [Parameter(Mandatory)][string] $StepName,
        [Parameter(Mandatory)][string] $JobName,
        [switch] $IsPrivate
    )
    $setupRun = Invoke-MeasuredCommand -Executable $Executable -Arguments $Arguments -RunDir $StepDir
    if ($setupRun.exitCode -ne 0) {
        if ($IsPrivate) {
            throw "Setup step '$StepName' failed for job '$JobName' (exit code $($setupRun.exitCode)). Output suppressed in private mode."
        }
        $errSnippet = ($setupRun.stderr.Trim() -split '\r?\n' | Select-Object -Last 5) -join ' '
        throw "Setup step '$StepName' failed for job '$JobName' (exit code $($setupRun.exitCode)): $errSnippet"
    }
    return $setupRun
}

function Initialize-JobSnapshot {
    param(
        [Parameter(Mandatory)] $Job,
        [Parameter(Mandatory)][string] $SourceFwData,
        [Parameter(Mandatory)][string] $SetupExecutable,
        [Parameter(Mandatory)][string] $JobRoot,
        [Parameter(Mandatory)][string] $InputDir,
        [Parameter(Mandatory)] $Seed,
        [switch] $IsPrivate
    )
    $draftName = "cmp-$($Job.Name)"
    $snapDir = Join-Path $JobRoot 'snapshot'
    $snapFwData = Copy-ProjectToScratch -SourceFwData $SourceFwData -DestinationDir $snapDir -IsPrivate:$IsPrivate
    $proposalId = $draftName
    $setupLogDir = Join-Path $JobRoot 'setup'

    if ($Job.Operation -eq 'compose') {
        $null = Invoke-SetupStep -Executable $SetupExecutable -StepName 'new' -JobName $Job.Name `
            -StepDir (Join-Path $setupLogDir 'new') -IsPrivate:$IsPrivate `
            -Arguments @('new', '--project', $snapFwData, '--draft', $draftName, '--label', "compare-$($Job.Name)", '--json')
    }
    elseif ($Job.Operation -in @('check', 'trial', 'apply')) {
        $intentsFile = Join-Path $InputDir "$($Job.Name)-setup-intents.json"
        if (-not (Test-Path -LiteralPath $intentsFile)) {
            New-SyntheticIntentsFile -Path $intentsFile -Count $Job.EntryCount -Seed $Seed
        }
        $null = Invoke-SetupStep -Executable $SetupExecutable -StepName 'new' -JobName $Job.Name `
            -StepDir (Join-Path $setupLogDir 'new') -IsPrivate:$IsPrivate `
            -Arguments @('new', '--project', $snapFwData, '--draft', $draftName, '--label', "compare-$($Job.Name)", '--json')
        $null = Invoke-SetupStep -Executable $SetupExecutable -StepName 'compose-batch' -JobName $Job.Name `
            -StepDir (Join-Path $setupLogDir 'compose-batch') -IsPrivate:$IsPrivate `
            -Arguments @('compose-batch', '--draft', $draftName, '--project', $snapFwData, '--intents', $intentsFile, '--json')

        if ($Job.Operation -in @('trial', 'apply')) {
            $finRun = Invoke-SetupStep -Executable $SetupExecutable -StepName 'finalize' -JobName $Job.Name `
                -StepDir (Join-Path $setupLogDir 'finalize') -IsPrivate:$IsPrivate `
                -Arguments @('finalize', '--project', $snapFwData, '--draft', $draftName, '--json')
            if ($null -ne $finRun.json) {
                foreach ($key in @('proposalId', 'id')) {
                    if ($finRun.json.Contains($key) -and -not [string]::IsNullOrWhiteSpace([string] $finRun.json[$key])) {
                        $proposalId = [string] $finRun.json[$key]
                        break
                    }
                }
            }
        }

        if ($Job.Operation -eq 'apply') {
            $null = Invoke-SetupStep -Executable $SetupExecutable -StepName 'dry-run' -JobName $Job.Name `
                -StepDir (Join-Path $setupLogDir 'dry-run') -IsPrivate:$IsPrivate `
                -Arguments @('dry-run', '--project', $snapFwData, $proposalId, '--json')
        }
    }

    return [ordered]@{
        FwDataPath = $snapFwData
        DraftName = $draftName
        ProposalId = $proposalId
    }
}

function Get-JobCommandArguments {
    param(
        [Parameter(Mandatory)] $Job,
        [Parameter(Mandatory)][string] $FwDataPath,
        [Parameter(Mandatory)][string] $InputDir,
        [Parameter(Mandatory)] $Seed,
        [Parameter(Mandatory)][string] $DraftName,
        [Parameter(Mandatory)][string] $ProposalId,
        [string] $ReportAssessmentId,
        [string] $SmallReportAssessmentId,
        [string] $LargeReportAssessmentId
    )
    switch ($Job.Operation) {
        'compose' {
            $intentsFile = Join-Path $InputDir "$($Job.Name)-intents.json"
            if (-not (Test-Path -LiteralPath $intentsFile)) {
                New-SyntheticIntentsFile -Path $intentsFile -Count $Job.EntryCount -Seed $Seed
            }
            return @('compose-batch', '--draft', $DraftName, '--project', $FwDataPath, '--intents', $intentsFile, '--json')
        }
        'check' {
            $wordsFile = Join-Path $InputDir "$($Job.Name)-words.txt"
            if (-not (Test-Path -LiteralPath $wordsFile)) {
                New-WordsFile -Path $wordsFile -Count $Job.WordCount -Seed $Seed
            }
            return @('check', $DraftName, '--project', $FwDataPath, '--words-file', $wordsFile, '--json')
        }
        'trial' {
            return @('trial', '--project', $FwDataPath, $ProposalId, '--max-words', [string] $Job.WordCount, '--json')
        }
        'apply' {
            return @('apply', '--project', $FwDataPath, '--proposal', $ProposalId, '--no-trial', '--no-background', '--json')
        }
        'report' {
            if ($Job.Size -eq 'small') {
                if (-not [string]::IsNullOrWhiteSpace($SmallReportAssessmentId)) {
                    return @('report', '--project', $FwDataPath, '--assessment', $SmallReportAssessmentId, '--kind', 'coverage', '--json')
                }
                if (-not [string]::IsNullOrWhiteSpace($ReportAssessmentId)) {
                    return @('overview', '--project', $FwDataPath, '--json')
                }
                return @('query', 'forms', '--project', $FwDataPath, '--limit', [string] $Job.WordCount, '--json')
            }
            else {
                $targetId = if (-not [string]::IsNullOrWhiteSpace($LargeReportAssessmentId)) { $LargeReportAssessmentId } else { $ReportAssessmentId }
                if (-not [string]::IsNullOrWhiteSpace($targetId)) {
                    return @('report', '--project', $FwDataPath, '--assessment', $targetId, '--kind', 'coverage', '--json')
                }
                return @('query', 'forms', '--project', $FwDataPath, '--limit', [string] $Job.WordCount, '--json')
            }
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

$autoWorkDir = $false
$scratchRoot = $null
try {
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

    $repoRoot = Split-Path -Parent $PSScriptRoot
    $oldExe = Resolve-BuildCommand $OldBuild
    $newExe = Resolve-BuildCommand $NewBuild
    $selectedJobs = @(Resolve-JobSelection -Catalog $catalog -Requested $Jobs)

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

    New-Item -ItemType Directory -Force -Path $scratchRoot | Out-Null
    $inputsDir = Join-Path $scratchRoot 'inputs'
    New-Item -ItemType Directory -Force -Path $inputsDir | Out-Null
    $seed = Get-ProjectSeedInfo -FwDataPath $sourceProject
    $knownPaths = @($sourceProject, (Split-Path -Parent $sourceProject), $scratchRoot)
    $schedule = @(Get-MotifInterleavedSchedule -Rounds $Rounds)

    $jobComparisons = [System.Collections.Generic.List[object]]::new()

    foreach ($job in $selectedJobs) {
        $jobRoot = Join-Path $scratchRoot $job.Name
        $snapshot = Initialize-JobSnapshot `
            -Job $job `
            -SourceFwData $sourceProject `
            -SetupExecutable $oldExe `
            -JobRoot $jobRoot `
            -InputDir $inputsDir `
            -Seed $seed `
            -IsPrivate:$redact

        $oldRuns = [System.Collections.Generic.List[object]]::new()
        $newRuns = [System.Collections.Generic.List[object]]::new()

        foreach ($slot in $schedule) {
            foreach ($side in $slot.Order) {
                $exe = if ($side -eq 'old') { $oldExe } else { $newExe }
                $runDir = Join-Path $jobRoot "round-$($slot.Round)-$side"
                $projCopy = Copy-ProjectToScratch -SourceFwData $snapshot.FwDataPath -DestinationDir (Join-Path $runDir 'project') -IsPrivate:$redact
                $cmdArgs = Get-JobCommandArguments `
                    -Job $job `
                    -FwDataPath $projCopy `
                    -InputDir $inputsDir `
                    -Seed $seed `
                    -DraftName $snapshot.DraftName `
                    -ProposalId $snapshot.ProposalId `
                    -ReportAssessmentId $AssessmentId `
                    -SmallReportAssessmentId $SmallAssessmentId `
                    -LargeReportAssessmentId $LargeAssessmentId
                $run = Invoke-MeasuredCommand -Executable $exe -Arguments $cmdArgs -RunDir $runDir

                $isVerdictExit = ($job.Operation -in @('check', 'trial')) -and ($run.exitCode -in @(0, 2, 6)) -and (Test-VerdictResultJson -Operation $job.Operation -Doc $run.json)
                if ($run.exitCode -ne 0 -and -not $isVerdictExit) {
                    if ($redact) {
                        throw "Job '$($job.Name)' failed on '$side' build (round $($slot.Round), exit code $($run.exitCode)). Output suppressed in private project mode."
                    }
                    $errSnippet = ($run.stderr.Trim() -split '\r?\n' | Select-Object -Last 5) -join ' '
                    throw "Job '$($job.Name)' failed on '$side' build (round $($slot.Round), exit code $($run.exitCode)): $errSnippet"
                }
                if ($null -eq $run.json) {
                    if ($redact) {
                        throw "Job '$($job.Name)' on '$side' build (round $($slot.Round)) did not emit parseable JSON output. Output suppressed in private project mode."
                    }
                    throw "Job '$($job.Name)' on '$side' build (round $($slot.Round)) did not emit parseable JSON output."
                }
                if ($side -eq 'old') { $oldRuns.Add($run) } else { $newRuns.Add($run) }
            }
        }

        # Compare every round's normalized results so non-determinism across rounds is caught.
        $resultCmp = Compare-MotifJobResults `
            -OldResult $oldRuns[0].json `
            -NewResult $newRuns[0].json `
            -KnownPaths $knownPaths `
            -AllowResultChange $AllowResultChange `
            -Redact:$redact
        for ($i = 1; $i -lt $oldRuns.Count; $i++) {
            $roundCmp = Compare-MotifJobResults `
                -OldResult $oldRuns[$i].json `
                -NewResult $newRuns[$i].json `
                -KnownPaths $knownPaths `
                -AllowResultChange $AllowResultChange `
                -Redact:$redact
            if ($roundCmp.hasDifference -and -not $resultCmp.hasDifference) {
                $resultCmp = $roundCmp
                $resultCmp.summary = "round $($i + 1) " + $resultCmp.summary
            }
        }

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
        $jsonReport = $report
        if ($redact) {
            $knownCounters = @(
                'projectLoads', 'grammarExports', 'keptBytes', 'parserProcesses',
                'wordsParsed', 'wordsParsedBefore', 'wordsParsedAfter', 'wordsReusedBefore',
                'wordsScreened', 'screenQueries', 'parserWorkBefore', 'parserWorkAfter',
                'recordsRead', 'recordsWritten', 'bytesWritten', 'queries',
                'rows', 'statements', 'casesRead', 'readingsBuilt', 'megabytesWritten'
            )
            $sanitizedJobs = @($report.jobs | ForEach-Object {
                $knownItems = @($_.work.counters | Where-Object { $_.counter -in $knownCounters })
                $unknownCount = @($_.work.counters).Count - $knownItems.Count
                $knownNc = @($_.work.notCompared | Where-Object { ($_ -split ' ')[0] -in $knownCounters })
                $unknownNcCount = @($_.work.notCompared).Count - $knownNc.Count
                if ($unknownNcCount -gt 0) { $knownNc += "$unknownNcCount unknown counter(s)" }
                [ordered]@{
                    name = $_.name
                    operation = $_.operation
                    size = $_.size
                    results = $_.results
                    work = [ordered]@{
                        verdict = $_.work.verdict
                        comparedCount = $_.work.comparedCount
                        counters = $knownItems
                        redactedCounterCount = $unknownCount
                        notCompared = $knownNc
                    }
                    time = $_.time
                    rss = $_.rss
                }
            })
            $jsonReport = [ordered]@{
                timestampUtc = $report.timestampUtc
                oldLabel = $report.oldLabel
                newLabel = $report.newLabel
                privateProject = $true
                rounds = $report.rounds
                verdict = $report.verdict
                results = $report.results
                work = $report.work
                time = $report.time
                rss = $report.rss
                resultChangeAllowed = $report.resultChangeAllowed
                allowReason = $report.allowReason
                trendLine = $report.trendLine
                jobs = $sanitizedJobs
            }
        }
        $jsonReport | ConvertTo-Json -Depth 12
    }
    else {
        Format-MotifComparisonReport -Report $report -Redact:$redact
    }

    if ($FailOnWorse -and $overall.verdict -eq 'worse') { exit 1 }
    exit 0
}
catch {
    Write-CompareError $_.Exception.Message
    exit 2
}
finally {
    if ($autoWorkDir -and $scratchRoot -and (Test-Path -LiteralPath $scratchRoot)) {
        Remove-Item -LiteralPath $scratchRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
