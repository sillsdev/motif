Set-StrictMode -Version Latest

<#
  .SYNOPSIS
  One key for a check, over everything it reads, so a pass can be reused only for identical inputs.

  .DESCRIPTION
  The key is motif:<check>:<sha256>, and holds no path or value in clear text. A keyed check runs in the cleaned
  environment of Get-MotifCheckEnvironment, all of which is hashed. An input that cannot be read, or a variable the
  cleaned environment would drop although something acts on it, means no key, and the check runs. Linux only.
#>

# Global and unforced: the scripts that import this also import the gate stamps, and neither may unload the other.
Import-Module (Join-Path $PSScriptRoot 'MotifGateStamp.psm1') -Global
Import-Module (Join-Path $PSScriptRoot 'MotifParallelSteps.psm1') -Global

# What a keyed check gets to see. Every MSBuild property can come from the environment, so nothing else passes.
$script:Passed = '^(HOME|USER|LOGNAME|PATH|LANG|LANGUAGE|LC_[A-Z_]+|TZ|DOTNET_ROOT|DOTNET_CLI_TELEMETRY_OPTOUT|' +
    'NUGET_PACKAGES|MOTIF_SIL_ICU_STAGE|MOTIF_TEST_SLOTS|MOTIF_TEST_SLOT_DIR)$'

# Dropping one of these would change what the caller asked for: golden updates, another test runner, other compiler
# or package settings. So would dropping a property a project file names.
$script:ActedOn = '^(MOTIF_|TEXTEDITING_|DOTNET|NUGET_|MSBUILD|COMPlus_|CORECLR_|VSTEST|XUNIT|TESTINGPLATFORM_|LD_|DYLD_|' +
    'LOCAL_NUGET_REPO$|LIBPALASO_PATH$|ICU_DATA$|SharedCompilationId$|UseSharedCompilation$|TreatWarningsAsErrors|' +
    'Warnings|NoWarn$|Analysis|EnableNETAnalyzers$|CodeAnalysis|PathMap$|Custom(Before|After)|ImportDirectory|' +
    'BaseOutputPath$|OutDir$|OutputPath$|BaseIntermediateOutputPath$|UseArtifactsOutput$)'

# What the scripts set when the caller did not, and a shell that ran one keeps: the child sets them again.
$script:ScriptDefaults = @{ MSBUILDDISABLENODEREUSE = '1'; UseSharedCompilation = 'false'; DOTNET_CLI_USE_MSBUILD_SERVER = '0'
    DOTNET_TieredPGO = '0'; DOTNET_NOLOGO = '1'; DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'; MSBUILDTELEMETRYOPTOUT = '1'
    DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'; DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = '1'
    DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'; TESTINGPLATFORM_TELEMETRY_OPTOUT = '1'; MOTIF_SKIP_PREPUSH = '0' }

function Get-MotifProcessEnvironment {
    $environment = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
    foreach ($entry in [Environment]::GetEnvironmentVariables().GetEnumerator()) { $environment[[string] $entry.Key] = [string] $entry.Value }
    return , $environment
}

# The environment a keyed check runs in, sorted; throws when a variable outside it would be acted on.
function Get-MotifCheckEnvironment {
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)] $Environment, [Parameter(Mandatory)] $PropertyNames)

    $names = [string[]] @($Environment.Keys)
    [Array]::Sort($names, [StringComparer]::Ordinal)
    $clean = [ordered]@{}
    foreach ($name in $names) {
        $value = $Environment[$name]
        if ($name -cmatch $script:Passed) { $clean[$name] = $value; continue }
        # The folder a run counts its compiles in (MotifCompileCount.psm1): no input, and new in every run.
        if ($name -ceq 'MOTIF_GATE_COMPILED_DIR') { continue }
        if ($script:ScriptDefaults.ContainsKey($name) -and $script:ScriptDefaults[$name] -ceq $value) { continue }
        # A cache under this checkout, or named after it, is the scripts' own default.
        if ($value.StartsWith("$RepoRoot/bin/.cache/") -or $value -match 'motif-(xdg-cache|tools)-[0-9a-f]{12}') { continue }
        if ($name -match $script:ActedOn -or $PropertyNames.Contains($name)) { throw "$name is set, which a keyed check would not see." }
    }
    # git puts its own programs on a hook's PATH and PowerShell its folder on a child's, so neither counts.
    $own = @("$(& git --exec-path)".Trim(), $PSHOME)
    $clean['PATH'] = @($clean['PATH'] -split ':' | Where-Object { $_ -and $_ -cnotin $own } | Select-Object -Unique) -join ':'
    return $clean
}

function Invoke-MotifKeyGit {
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][string[]] $Arguments)
    $output = @(& git -C $RepoRoot -c core.quotePath=false -c core.safecrlf=false @Arguments 2>&1)
    $failed = $LASTEXITCODE -ne 0
    $global:LASTEXITCODE = 0
    # A folder git cannot open is only a warning, and its files are then missing from the list.
    if ($failed -or @($output | Where-Object { $_ -is [Management.Automation.ErrorRecord] }).Count -gt 0) { throw "git $($Arguments[0]) failed." }
    return @($output | ForEach-Object { [string] $_ })
}

function Get-MotifKeyMergeBase {
    param([Parameter(Mandatory)][string] $RepoRoot)
    foreach ($ref in 'origin/main', 'main') {
        $base = "$(& git -C $RepoRoot merge-base HEAD $ref 2>$null)".Trim()
        $global:LASTEXITCODE = 0
        if ($base) { return $base }
    }
    return $null
}

# A commit id or a file hash goes into the key whole, or there is no key.
function Assert-MotifFullHash {
    param([AllowEmptyString()][string] $Value)
    if ($Value -cnotmatch '\A([0-9A-Fa-f]{40}|[0-9A-Fa-f]{64})\z') { throw "'$Value' is not a full hash." }
    return $Value
}

# A PATH entry as the key sees it. Claude Code puts an rm wrapper in a folder of its own; the child keeps it, and the
# key takes a folder holding only that file as its bytes, wherever the folder is.
function Get-MotifKeyPathEntry {
    param([Parameter(Mandatory)][string] $Entry)
    if ($Entry -cnotmatch '/rm-guard/[0-9a-f]{32}/?$' -or -not [IO.Directory]::Exists($Entry)) { return $Entry }
    $held = @([IO.Directory]::GetFileSystemEntries($Entry))
    if ($held.Count -ne 1 -or (Split-Path -Leaf $held[0]) -cne 'rm') { return $Entry }
    if ((Get-Item -LiteralPath $held[0] -Force).UnixMode[0] -cne '-') { return $Entry }
    return "<rm-guard:$(Assert-MotifFullHash (Get-FileHash -LiteralPath $held[0] -Algorithm SHA256 -ErrorAction Stop).Hash)>"
}

# "path=hash" of each file; a link is followed. A file that cannot be read throws.
function Get-MotifKeyFileLines {
    param([AllowEmptyCollection()][string[]] $Path = @())
    $files = [string[]] @($Path)
    [Array]::Sort($files, [StringComparer]::Ordinal)
    $hashed = @{} # libraries are linked under several names
    foreach ($file in $files) {
        $target = [IO.FileInfo]::new($file).ResolveLinkTarget($true)
        $real = if ($target) { $target.FullName } else { $file }
        if (-not $hashed.ContainsKey($real)) { $hashed[$real] = (Get-FileHash -LiteralPath $real -Algorithm SHA256 -ErrorAction Stop).Hash }
        "$file=$(Assert-MotifFullHash $hashed[$real])"
    }
}

# Files outside the tree that git, NuGet, MSBuild, the compiler, the tests or the clock read.
function Get-MotifKeyOutsideFiles {
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)] $Clean)

    $profileRoot = $Clean['HOME']
    $named = @("$profileRoot/.gitconfig", "$profileRoot/.config/git/config", '/etc/gitconfig', '/etc/localtime')
    $trees = @("$profileRoot/.nuget/NuGet", "$profileRoot/.nuget/config", "$profileRoot/.config/NuGet", '/etc/opt/NuGet',
        "$profileRoot/.local/share/Microsoft/MSBuild")
    $files = @($named | Where-Object { [IO.File]::Exists($_) })
    foreach ($tree in $trees | Where-Object { [IO.Directory]::Exists($_) }) {
        $files += @([IO.Directory]::EnumerateFiles($tree, '*', [IO.SearchOption]::AllDirectories))
    }
    for ($folder = Split-Path -Parent $RepoRoot; $folder; $folder = Split-Path -Parent $folder) {
        $files += @([IO.Directory]::EnumerateFiles($folder) | Where-Object {
            (Split-Path -Leaf $_) -match '(?i)^(\.editorconfig|\.globalconfig|nuget\.config|global\.json|Directory\..*|.*\.rsp)$' })
    }
    # The libraries the check copies beside the test hosts.
    if ($Clean['MOTIF_SIL_ICU_STAGE']) { $files += @([IO.Directory]::EnumerateFiles($Clean['MOTIF_SIL_ICU_STAGE'])) }
    Get-MotifKeyFileLines -Path $files
}

function Get-MotifKeyToolchain {
    param([Parameter(Mandatory)][string] $RepoRoot)

    "powershell=$($PSVersionTable.PSVersion)"
    "os=$([Runtime.InteropServices.RuntimeInformation]::OSDescription)"
    "architecture=$([Runtime.InteropServices.RuntimeInformation]::OSArchitecture)"
    "processors=$([Environment]::ProcessorCount)"
    $dotnet = (Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    $manifests = Join-Path (Split-Path -Parent $dotnet) 'sdk-manifests'
    "dotnet=$dotnet"
    if ([IO.Directory]::Exists($manifests)) { [IO.Directory]::GetFiles($manifests, '*', [IO.SearchOption]::AllDirectories) | Sort-Object }
    $commands = @(@($dotnet, '--list-sdks'), @($dotnet, '--list-runtimes'), @('git', '--version'), @('python3', '--version'),
        @('dpkg-query', '-W')) # the system ICU, OpenSSL and the other native libraries
    foreach ($command in $commands) {
        $tool, $argument = $command
        if (-not (Get-Command $tool -CommandType Application -ErrorAction SilentlyContinue)) { "$tool=absent"; continue }
        $output = @(& $tool $argument 2>$null)
        if ($LASTEXITCODE -ne 0 -or -not "$output".Trim()) { throw "$tool $argument failed." }
        "$tool $argument=$($output -join ';')"
    }
    $global:LASTEXITCODE = 0
}

# Write marks of what the tree snapshot does not hold: every folder outside build output, which a file made and removed
# again writes, and every ignored file the key reads. $null when they cannot be read.
function Get-MotifCheckMarks {
    param([Parameter(Mandatory)][string] $RepoRoot)
    $folders = @(& find $RepoRoot '(' -name .git -o -name bin -o -name obj -o -name node_modules -o -name __pycache__ `
            -o -name .tmp -o -path "$RepoRoot/evals/results" ')' -prune -o -type d -printf '%P|%T@|%C@\n' 2>$null)
    $failed = $LASTEXITCODE -ne 0
    $global:LASTEXITCODE = 0
    $files = Get-MotifWriteMarks -RepoRoot $RepoRoot -Name @(Get-MotifIgnoredInputNames -RepoRoot $RepoRoot -Strict)
    if ($failed -or $null -eq $files) { return $null }
    return (@($folders | Sort-Object -CaseSensitive) + $files) -join "`n"
}

<#
  .SYNOPSIS
  The key of one check over the working tree, or $null when there is none. -Reason says why.

  .PARAMETER Option
  Every option the check was given.

  .PARAMETER Snapshot
  A Get-MotifTreeSnapshot just taken, so it is not taken twice.

  .PARAMETER Environment
  The environment the check was asked in; by default this process's.

  .PARAMETER PartList
  Receives what the key is the hash of.
#>
function Get-MotifCheckKey {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][ValidatePattern('\A[a-z0-9-]+\z')][string] $Check,
        [AllowEmptyCollection()][string[]] $Option = @(),
        $Snapshot,
        $Environment,
        [ref] $Reason,
        [ref] $PartList
    )

    $ErrorActionPreference = 'Stop'
    try {
        if ($null -eq $Environment) { $Environment = Get-MotifProcessEnvironment }
        if (-not $IsLinux) { throw 'Only Linux has keys.' }
        if ($Environment['CI'] -or $Environment['GITHUB_ACTIONS']) { throw 'CI is set.' }
        $RepoRoot = [IO.Path]::GetFullPath($RepoRoot).TrimEnd('/')
        if ([IO.File]::Exists("$RepoRoot/.gitmodules")) { throw 'The key does not cover submodules.' }
        $null = Invoke-MotifKeyGit -RepoRoot $RepoRoot -Arguments @('ls-files', '-o', '--exclude-standard', '--directory')
        $ignored = @(Get-MotifIgnoredInputNames -RepoRoot $RepoRoot -Strict)
        $code = @($ignored | Where-Object { $_ -match '\.cs$' })
        if ($code.Count -gt 0) { throw "git ignores a source the build compiles: $($code[0])" }
        if ($null -eq $Snapshot) { $Snapshot = Get-MotifTreeSnapshot -RepoRoot $RepoRoot }
        if ($null -eq $Snapshot) { throw 'The working tree cannot be read.' }
        $clean = Get-MotifCheckEnvironment -RepoRoot $RepoRoot -Environment $Environment `
            -PropertyNames (Get-MotifBuildPropertyNames -Snapshot $Snapshot)
        # A function gives a lone line back as a string, whose [0] is one character.
        $head = Assert-MotifFullHash @(Invoke-MotifKeyGit -RepoRoot $RepoRoot -Arguments @('rev-parse', '--verify', 'HEAD'))[0]
        $base = Get-MotifKeyMergeBase -RepoRoot $RepoRoot
        if (-not $base) { throw 'There is no merge base with main.' }
        $null = Assert-MotifFullHash $base
        # The tree hash is of the files as git would store them, which differs from their bytes only where git converts
        # line endings (.gitattributes), so a file with a carriage return adds its own bytes. Modes are not in it either.
        $returns = @(& git -C $RepoRoot -c core.quotePath=false grep -I -l --untracked -e "`r" 2>$null)
        if ($LASTEXITCODE -gt 1) { throw 'git grep failed.' }
        $global:LASTEXITCODE = 0
        $modes = Invoke-MotifKeyGit -RepoRoot $RepoRoot -Arguments @('diff', '--raw', '--no-renames', 'HEAD')
        # The check picks what to build from the staged changes too.
        $staged = Invoke-MotifKeyGit -RepoRoot $RepoRoot -Arguments @('diff', '--cached', '--raw', '--no-renames', '--no-abbrev', 'HEAD')

        $parts = [Collections.Generic.List[string]]::new()
        $parts.Add("check=$Check")
        foreach ($value in $Option) { $parts.Add("option=$value") }
        $parts.Add("root=$RepoRoot")
        $parts.Add("tree=$(Assert-MotifFullHash $Snapshot.Hash)")
        $parts.AddRange([string[]] @(Get-MotifKeyFileLines -Path @($returns | ForEach-Object { "$RepoRoot/$_" })))
        $parts.Add("modes=$($modes -replace '^(:\d+ \d+) [^\t]*', '$1' -join ';')")
        $parts.Add("index=$($staged -join ';')")
        $parts.Add("head=$head")
        $parts.Add("base=$base")
        foreach ($entry in $clean.GetEnumerator()) {
            $value = if ($entry.Key -ceq 'PATH') { @($entry.Value -split ':' | ForEach-Object { Get-MotifKeyPathEntry $_ }) -join ':' }
                else { $entry.Value }
            $parts.Add("env $($entry.Key)=$value")
        }
        $parts.AddRange([string[]] @(Get-MotifKeyToolchain -RepoRoot $RepoRoot))
        $parts.AddRange([string[]] @(Get-MotifKeyFileLines -Path @($ignored | ForEach-Object { "$RepoRoot/$_" })))
        $parts.AddRange([string[]] @(Get-MotifKeyOutsideFiles -RepoRoot $RepoRoot -Clean $clean))
        if ($PartList) { $PartList.Value = $parts.ToArray() }
        return "motif:${Check}:$(Get-MotifSha256 ($parts -join "`0"))"
    }
    catch {
        if ($Reason) { $Reason.Value = $_.Exception.Message }
        return $null
    }
}

# The tree and merge base a receipt records, so runs that differ only in HEAD can be counted. Never throws.
function Get-MotifReceiptSource {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $RepoRoot, $Snapshot)

    try {
        if ($null -eq $Snapshot) { $Snapshot = Get-MotifTreeSnapshot -RepoRoot $RepoRoot }
        return @{ tree = $(if ($Snapshot) { $Snapshot.Hash }); mergeBase = (Get-MotifKeyMergeBase -RepoRoot $RepoRoot) }
    }
    catch { return @{ tree = $null; mergeBase = $null } }
}

# Runs a check script through stile under its key; called once outside stile and once inside it.
function Invoke-MotifKeyedRun {
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][ValidatePattern('\A[a-z0-9-]+\z')][string] $Check,
        [Parameter(Mandatory)][string] $ScriptName,
        [Parameter(Mandatory)][string] $KeyVariable,
        [Parameter(Mandatory)][string] $UnkeyedVariable,
        [Parameter(Mandatory)][string[]] $Option,
        [Parameter(Mandatory)][string[]] $ScriptArgument,
        [Parameter(Mandatory)][string[]] $InnerAssignment,
        [switch] $CheckGuardResults,
        [switch] $Force
    )

    $script = Join-Path $RepoRoot $ScriptName
    $expected = [Environment]::GetEnvironmentVariable($KeyVariable)
    if (-not $expected) {
        if ([Environment]::GetEnvironmentVariable($UnkeyedVariable)) { return $null }
        if (-not (Get-Command stile -CommandType Application -ErrorAction Ignore)) { return $null }
        $help = "$(& stile run --help 2>&1)"
        $global:LASTEXITCODE = 0
        if ($help -notmatch '--key\b' -or $help -notmatch '--reuse-pass\b') { return $null }
        $key = Get-MotifCheckKey -RepoRoot $RepoRoot -Check $Check -Option $Option
        if (-not $key) { return $null }
        [Environment]::SetEnvironmentVariable($KeyVariable, $key)
        # stile is Python, which adds LC_CTYPE where no locale is set, and the key inside would then differ.
        $coerce = $env:PYTHONCOERCECLOCALE
        $env:PYTHONCOERCECLOCALE = '0'
        $reuse = @(if (-not $Force) { '--reuse-pass', '24h' })
        try {
            # sh writes the void file before PowerShell starts, and refuses an exit 0 without the proof file.
            $guarded = 'echo "the check did not finish" > "$STILE_RUN_VOID" || exit 1; ' +
                'proof="$0.$$"; shell=$1; wrapper=$2; shift 2; rm -f "$proof"; ' +
                '"$shell" -NoProfile -File "$wrapper" "$proof" "$@"; code=$?; ' +
                'if [ "$code" -eq 0 ] && [ ! -e "$proof" ]; then code=1; ' +
                "echo `"${Check}: the check did not finish, so this is not a pass.`"; fi; rm -f `"`$proof`"; exit `"`$code`""
            $null = [IO.Directory]::CreateDirectory("$RepoRoot/bin/.cache")
            $wrapper = Join-Path $PSScriptRoot 'Invoke-MotifScript.ps1'
            & stile run --class normal --name $Check --key $key @reuse -- sh -c $guarded "$RepoRoot/bin/.cache/$Check-reached" pwsh $wrapper $script @ScriptArgument | Out-Host
            return $LASTEXITCODE
        }
        finally {
            $env:PYTHONCOERCECLOCALE = $coerce
            Remove-Item -LiteralPath "Env:$KeyVariable" -ErrorAction Ignore
        }
    }

    Remove-Item -LiteralPath "Env:$KeyVariable" -ErrorAction Ignore
    $started = [DateTime]::UtcNow
    $environment = Get-MotifProcessEnvironment
    # A first build makes obj folders, which would write the folders of their projects.
    foreach ($project in Invoke-MotifKeyGit -RepoRoot $RepoRoot -Arguments @('ls-files', '--', '*.csproj')) {
        $null = [IO.Directory]::CreateDirectory([IO.Path]::Combine($RepoRoot, [IO.Path]::GetDirectoryName($project), 'obj'))
    }
    $null = [IO.Directory]::CreateDirectory("$RepoRoot/bin/.cache")
    $marks = Get-MotifCheckMarks -RepoRoot $RepoRoot
    $snapshot = Get-MotifTreeSnapshot -RepoRoot $RepoRoot
    $asked = @{ RepoRoot = $RepoRoot; Check = $Check; Option = $Option; Environment = $environment }
    $void = if ((Get-MotifCheckKey @asked -Snapshot $snapshot) -cne $expected) { 'the inputs are not the ones the key was made from' }
    $code = $null
    if (-not $void) {
        $clean = Get-MotifCheckEnvironment -RepoRoot $RepoRoot -Environment $environment `
            -PropertyNames (Get-MotifBuildPropertyNames -Snapshot $snapshot)
        $assignments = @($clean.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" })
        # UNKEYED keeps the child from asking for a key again.
        $assignments += $InnerAssignment
        $start = Get-MotifScriptStart -Script $script -Argument $ScriptArgument
        $arguments = $start.Arguments
        & env -i @assignments "$PSHOME/pwsh" @arguments | Out-Host
        $code = Get-MotifScriptExit -ExitCode $LASTEXITCODE -Proof $start.Proof -What "${Check}: the check"
        $skipped = @(if ($CheckGuardResults) {
            Get-ChildItem -Path "$RepoRoot/bin/.cache/guard-results/*.trx" -ErrorAction Ignore |
                Where-Object { $_.LastWriteTimeUtc -ge $started } |
                Select-String -SimpleMatch 'outcome="NotExecuted"'
        })
        if ($skipped.Count -gt 0) { $void = 'a guard test did not run' }
        elseif (-not (Test-MotifSnapshotCurrent -RepoRoot $RepoRoot -Snapshot $snapshot) -or
            $null -eq $marks -or (Get-MotifCheckMarks -RepoRoot $RepoRoot) -cne $marks -or
            (Get-MotifCheckKey @asked) -cne $expected) { $void = 'an input was written during the check' }
    }
    if ($void -and $env:STILE_RUN_VOID) {
        Write-Host "${Check}: this pass is not kept for reuse, because $void."
        [IO.File]::WriteAllText($env:STILE_RUN_VOID, "$void`n")
    }
    elseif ($code -eq 0 -and $env:STILE_RUN_VOID) { [IO.File]::Delete($env:STILE_RUN_VOID) }
    return $code
}

<#
  .SYNOPSIS
  Runs build.ps1 -PrePush through stile under its key, so an identical check that passed within a day is not repeated.
  Returns the exit code, or $null when the caller runs the check itself.

  .DESCRIPTION
  -Force runs under the same key without --reuse-pass, so stile records its result and a failure revokes an earlier pass.

  Called twice: first to ask stile for the run, then inside that run, where the check runs in the cleaned environment
  with gate stamps off and MOTIF_PREPUSH_REBUILD set. STILE_RUN_VOID's file exists from before PowerShell starts and
  is removed only for a pass that may be reused. It stays when the inputs are not the key's, something was written
  during the check, a test did not run, or the check did not finish. A stopped PowerShell can exit 0, so both child
  PowerShells must show that they reached their end.
#>
function Invoke-MotifKeyedPrePush {
    param([Parameter(Mandatory)][string] $RepoRoot, [Parameter(Mandatory)][string] $Configuration,
        [switch] $FullGrammarScan, [switch] $NoProcessSweep, [switch] $Force)

    $switches = @('-Configuration', $Configuration)
    if ($FullGrammarScan) { $switches += '-FullGrammarScan' }
    if ($NoProcessSweep) { $switches += '-NoProcessSweep' }
    return Invoke-MotifKeyedRun -RepoRoot $RepoRoot -Check 'pre-push' -ScriptName 'build.ps1' `
        -KeyVariable 'MOTIF_PREPUSH_KEY' -UnkeyedVariable 'MOTIF_PREPUSH_UNKEYED' `
        -Option $switches -ScriptArgument (@('-PrePush') + $switches) `
        -InnerAssignment @('MOTIF_GATE_STAMPS=0', 'MOTIF_PREPUSH_REBUILD=1', 'MOTIF_PREPUSH_UNKEYED=1') `
        -CheckGuardResults -Force:$Force
}

<#
  .SYNOPSIS
  Runs a filtered test.ps1 check through stile under its key, so an identical check that passed within a day is not repeated.
  Returns the exit code, or $null when the caller runs the check itself.

  .DESCRIPTION
  -Force runs under the same key without --reuse-pass, so stile records its result and a failure revokes an earlier pass.
  -SkipBuild runs unkeyed because Get-MotifCheckKey excludes bin/ and obj/. Inner runs set MOTIF_GATE_STAMPS=0 so
  gate stamps cannot double-cache or drift.
#>
function Invoke-MotifKeyedTest {
    param(
        [Parameter(Mandatory)][string] $RepoRoot,
        [Parameter(Mandatory)][string] $Configuration,
        [Parameter(Mandatory)][string[]] $Project,
        [Parameter(Mandatory)][string] $Filter,
        [switch] $SkipBuild,
        [switch] $All,
        [switch] $System,
        [switch] $AllowEmptyFilter,
        [switch] $NoProcessSweep,
        [switch] $Force
    )

    if (($All -and $System) -or $SkipBuild) { return $null }
    $projects = @($Project | ForEach-Object { $_ -split '[,\s]+' } | Where-Object { $_ } | Sort-Object -CaseSensitive -Unique)
    if ($projects.Count -eq 0 -or [string]::IsNullOrWhiteSpace($Filter)) { return $null }
    $switches = @('-Configuration', $Configuration, '-Project', ($projects -join ','), '-Filter', $Filter)
    if ($All) { $switches += '-All' }
    if ($System) { $switches += '-System' }
    if ($AllowEmptyFilter) { $switches += '-AllowEmptyFilter' }
    if ($NoProcessSweep) { $switches += '-NoProcessSweep' }
    return Invoke-MotifKeyedRun -RepoRoot $RepoRoot -Check 'test-filter' -ScriptName 'test.ps1' `
        -KeyVariable 'MOTIF_TEST_KEY' -UnkeyedVariable 'MOTIF_TEST_UNKEYED' `
        -Option $switches -ScriptArgument $switches `
        -InnerAssignment @('MOTIF_GATE_STAMPS=0', 'MOTIF_TEST_UNKEYED=1') `
        -Force:$Force
}

Export-ModuleMember -Function Get-MotifCheckKey, Get-MotifReceiptSource, Invoke-MotifKeyedPrePush, Invoke-MotifKeyedTest
