# AGENTS.md

## Build and test with these, not with `dotnet` directly

```
./build.ps1     # comment hygiene, then compile
./test.ps1      # the above, then only the tests the diff can affect (all levels)
./test.ps1 -All # the above, then every test project at every level; this is the merge gate
```

**Use them every time.** `./build.ps1` runs the comment gate before it compiles, so a violation fails
in seconds rather than surviving until someone remembers to look. A bare `dotnet build` skips that
gate entirely, which is how the rules below decay into suggestions. `./test.ps1` runs the build gate
first, so one green run means clean comments, a clean compile, and a passing suite.

In a seeded worktree, build only through `./build.ps1` or the stile build-env shell: a raw `dotnet build`/`dotnet restore` without `NUGET_PACKAGES` rewrites the `nuget.g.*` files and recompiles everything (docs/testing-changed-files.md, Build seeds).

The default `./test.ps1` run is not a merge gate: it runs only the tests the diff can affect. Pass `-All` to run everything.
CI and release validation use `-All`; the workflow runs on Windows, Ubuntu 22.04, and macOS, and nightly on main for Windows and macOS arm64 (failures file issues).
In CI the Ubuntu gate builds once (`linux-build`), then deals the suite's test runs among up to six `linux-test` shards (`test.ps1 -RunShard K/N`; `-PlanShards N` prints the deal), and the required check `build-and-test (ubuntu-22.04, linux-x64)` is the aggregate that fails unless every shard passed and together they ran every test run once. On a pull request the Ubuntu gate runs only the test projects the diff reaches through the project reference graph
(`tools/Select-AffectedTestProjects.ps1`; it falls back to every project for anything it cannot place), and fails on any failed
test; `tools/Invoke-TestsClassifyingFailures.ps1` reruns each failed test once only to report it as flaky (passed on rerun) or broken (failed again). The merge queue runs the full suite.

**Bare `./test.ps1` runs only the tests your diff can affect; `-All` stays the gate.** The rules, the shared map and when you
must pass `-All` (store or schema upgrades, shared test helpers, the test framework or runner, CI and tooling files) are in
[docs/testing-changed-files.md](docs/testing-changed-files.md). It never runs a partial set it cannot vouch for: with no map it
fetches one, then stops and says how to get one or to pass `-All`.

**Ten tests and two layout cells run only in the scheduled slow run, and landing does not prove them.**
`.github/workflows/slow.yml` (daily and by manual dispatch) sets `MOTIF_SLOW_SCALE=1` and runs the six slow-scale App
tests, the three 688,000-word memory tests, the 10,000-approval Apply test and the full layout grid; `-All` skips the
ten and inspects one layout cell of three. This is the one deliberate exception to landing whole projects: do not
filter in or out to cover it, and a green `-All` does not mean those tests passed. An eleventh test, the Commands
project's 688,000-word `ProposalDifferenceCommandsTests.ProducingADifferenceOverALargeWordListReportsMemoryAndRows`,
also skips without the variable and is in no run: it is hand-only until a quiet-machine run shows it fits a hosted
runner. The list, what each proves and how to run it by hand are in
[docs/testing-slow-run.md](docs/testing-slow-run.md).

**Landers run `./test.ps1 -All`.** Rebase onto the current `origin/main`, then run
`pwsh -NoProfile -File ./test.ps1 -All` with no `-SkipBuild`, so the build is fresh and the counts come from the final SHA.
It runs every test project plus the tooling regressions and process hygiene, so no lander has to work out which
projects a change reaches; a hand-picked list of projects let breaks through to `main`. Before the gate, a lander provisions the pinned test inputs: `./evals/Get-SyntheticSamples.ps1 -Download` and `./evals/Get-ConformanceFixture.ps1`.
The second downloads six pinned files from public `sillsdev/machine` and checks each one's sha256; `test.ps1` stays offline and does not run either. A lander's report lists the
passed, failed and skipped counts for each project.

**A clean rebase can land without a new gate.** A rebase with no file overlap with the new base, on a branch whose
full gate already passed, lands without a new gate. If the rebased files overlap files changed on the base, rerun
the affected projects' tests first. If the rebase had any conflict, rerun the full gate.

**Batch landing.** A queue of reviewed branches may land as one batch, so the gate runs once instead of once per branch.
Stack the branches on one integration branch cut from the current `origin/main`, by cherry-pick, with no merge commits.
Regenerate the goldens and counts (Help golden, Mcp goldens, registry counts, ADR numbers) in one separate commit
labelled as a fixup. Run one fresh `-All` on that tip and fast-forward `main` to that exact SHA. If the gate is red, find
the owning branch with targeted runs of the failing classes on each branch tip and on integration prefixes, then fix or drop it
and run the gate again. After two red runs on one batch, split the batch and land the first half. If `origin/main` moves
before the fast-forward, rebase and rerun, unless the only movement is direct-to-main documentation (ADRs, AGENTS, CLAUDE,
CONTEXT, glossaries). Batching changes nothing else: `./test.ps1 -All` with a fresh build on the rebased tip, no
`-SkipBuild`, and at most two suites at once (`MOTIF_TEST_SLOTS=2`) stay as they are. The report lists the branches with
their commit SHAs and the passed, failed and skipped counts for each project.

**The text editor library is the sealed folder `textediting/` (ADR 0006).** It has its own build, solution, rules (`textediting/AGENTS.md`) and ADRs, and its own CI job (`.github/workflows/textediting.yml`); `build.ps1` and `test.ps1` build only the textediting projects Motif references, at net10.0: `SIL.Motif.App` uses the core library and `SIL.TextEditing.Avalonia`; `SIL.Motif.Host` uses `SIL.TextEditing.Project` (with `.LCModel` and `.Markdown`) for the `gdr` read verbs; `SIL.Motif.Runner` uses `SIL.TextEditing.LCModel` for liblcm's load-back rules on rich-text edits (ADR 0006); `SIL.Motif.RecordStore` uses `SIL.TextEditing.Markdown` to resolve native project links. Reference them with `SetTargetFramework="TargetFramework=net10.0"`, never `AdditionalProperties`: a global property reaches only some paths to a shared textediting project, and MSBuild then builds it twice into one `obj` folder at once. Nothing in it may reference Motif except `Directory.Build.Common.props` and `SilVersions.props`, and Motif projects are never added to its solution nor its projects to `Motif.sln`. Raising `SilVersions.props` re-tests its .NET Framework 4.8 line.

**One machine, many worktrees: the scripts size themselves.** `build.ps1` passes `-m:N` to restore and build, with
`N = MOTIF_BUILD_NODES` or, on a developer machine, a quarter of the processors (minimum two). CI is uncapped: no `-m`, no slot, and xUnit keeps its own thread default.
Under the idle scheduling class (`chrt -i 0`, or `MOTIF_IDLE_CLASS=1`; `0` denies it) the caps rise toward the core count, bounded by memory: build nodes, xUnit threads per host, and unhalved shards.
`test.ps1` gives each xUnit host `MaxParallelThreads = MOTIF_TEST_THREADS` or its share of the processors (minimum
two). `./test.ps1 -Project <name>` (with or without `-Filter`; a comma-separated list runs several in one call, and `-Filter` applies to each, printing `matched N of M` per project; a run that matches nothing fails unless `-AllowEmptyFilter`) builds the named test project and its
references through `./build.ps1 -Project <name>`; the runtime interface gate separately builds
`tools/SampleProjects` outside that reference graph to generate disposable probe projects. It skips the
tooling regression scripts, which a run without `-Project` still runs.
`build.ps1` skips a gate (grammar guard, the hygiene gates, restore, compile, interface gate, Help golden) only when a hash of all its inputs and the outputs it ran against match its last pass, kept under `bin/.cache/gate-stamps` (opt-in: `build.ps1 -EnableGateStamps` marks the worktree, or set `MOTIF_GATE_STAMPS=1`; rig, lane and CI runs are strict by default; `-Force` or `MOTIF_GATE_STAMPS=0` runs everything; a failed gate, or a tree edited during the run, leaves no stamp). So after one `./build.ps1 -Project A,B`, repeat filtered runs cost no gate time, and `./test.ps1 -SkipBuild` refuses when a source is newer than the test assemblies.
A local Debug build carries no commit sha in its version (a new HEAD would otherwise recompile every project); Release builds and CI keep it, and `MOTIF_DEBUG_SOURCE_SHA=1` restores it for a Debug build.
A new worktree's first build starts from a saved build seed when one fits (`.stile/on-worktree-new`); see [docs/testing-changed-files.md](docs/testing-changed-files.md#build-seeds).
A test project's `SIL.Motif.Tests.Support` reference builds the `motif` and `SIL.Motif.Worker` apphosts; a project
that starts another apphost by path needs its own `ProjectReference` to it.

**`./test.ps1` needs no FieldWorks project or sibling FieldWorks checkout.** Every LibLCM project the suite
exercises is a real, blank `LcmCache` built at run time by `NewLangProjFixture`; `SeededProject`
(`tests/SIL.Motif.Tests.Support/TestFixtures/`) is executable fixture code, not a committed project
payload. Synthetic evaluation sets live in the separate `sillsdev/motif-test-grammars` repository and
are pinned by tag and commit in `evals/test-grammars.lock.json`. `pwsh ./evals/Get-TestGrammars.ps1`
fetches them into the ignored `bin/.cache/test-grammars` directory; alternatively, set
`MOTIF_TEST_GRAMMARS` to an external checkout at that pin. `EvaluationSetVerificationTests` skips with
a clear reason when the sets are absent, and CI fetches them before testing. PanGloss owns grammar
conformance and parser-scale benchmarks. The released `pangloss` executable is also pinned by version,
runtime identifier and SHA-256 in `pangloss-release.json`. Tests needing it use `RealParserFactAttribute`,
which skips when the parser is absent on an ordinary developer machine. Release integration validation
requires both pinned dependencies and treats any parser- or evaluation-set-dependent skips as incomplete
validation.

**Never commit grammar or FieldWorks project data to Motif** ([ADR 0002](docs/adr/0002-grammar-data-never-belongs-in-motif.md)).
This ban includes real, synthetic, self-authored, self-generated, agent-generated, converted, benchmark, conformance and
test-fixture payloads, regardless of provenance, licence, size or regression-test need. It covers grammar
XML/JSON/YAML, project files and SQLite stores, snapshots, backups, exports, archives, and serialized
payload embedded or encoded in source, resources or goldens. Commit schemas, contracts, lock references,
retrieval tools and generic fixture-builder code only when they do not carry serialized grammar content.
Tests may create disposable project outputs at runtime only under ignored or private temporary roots; never
stage those outputs. Private owner data may be supplied externally for local work, but must not be copied
to a public external repository. Existing tracked payloads are not grandfathered. The previously tracked
`tools/fixtures/pangloss-interface-smoke.xml` and files under
`tests/SIL.Motif.Tests.Support/TestFixtures/Conformance/deep-optional-affix-nesting/` were removed from
this source. Conformance tests provision pinned external inputs with `evals/Get-ConformanceFixture.ps1`;
the runtime interface gate uses `tools/SampleProjects` to generate disposable probe projects. These
path-specific facts do not claim an exhaustive semantic scan or guarantee that every possible payload
has been found; apply the ban to every change and never commit serialized inputs.

**`./test.ps1` gives each test class exactly one level from its project's `MotifTestDefaultLevel`, with
System overrides for walkthroughs and real-parser tests. With no switch it selects Unit and Integration;
`-All` selects all three levels. A bare `dotnet test` leaves `MOTIF_TEST_LEVELS` unset and runs every test.
It runs each selected test project as one or more processes, with concurrency capped at 0.6 of the
available processor count (rounded down, one per 2 GiB of memory, minimum two, maximum twelve; on CI one fewer than the processors, at most eight; `MOTIF_TEST_PROCESSES=N` sets it). App tests run
one at a time per process, so the App project is split into 20 shards (`MotifTestShards`) that run side by side; a run of one project never uses more shards than that cap, because a shard past it only waits and runs as a short second wave.** It discovers test projects listed in `Motif.sln` under `tests/`, so
adding a project includes it automatically. The cap leaves processor capacity for each test host's CLI,
worker, and parser child processes. More than four worktrees testing at once oversubscribe the machine,
so on a developer machine each run waits for one of a fifth of the processors' worth of machine-wide
slots (rounded down, minimum two; `tools/MotifTestSlot.psm1`, slot files in `MOTIF_TEST_SLOT_DIR`) before its
tests start, and frees it when it exits. `MOTIF_TEST_SLOTS=N` sets the count, `MOTIF_TEST_SLOTS=0` takes no
slot (an outside scheduler already admitted the run), and on CI (the `CI` variable true, 1 or yes) an unset
value means no slot. LibLCM cache startup goes through a process-wide gate in
`FwDataProjectLoader`; cache-using test classes occupy four parallel collections, while tests that inspect
process-wide writing-system state stay in `LcmCacheTestCollection`. Separate test processes cannot race,
so a project that declares `<MotifTestShards>N</MotifTestShards>` in its `.csproj` is
split by test class into N processes (`ShardedTestFramework`, driven by `MOTIF_TEST_SHARD=index/count`), and its
LibLCM tests run N at a time. Classes go to shards by the seconds `tests/test-shard-weights.json` records
(`MOTIF_TEST_SHARD_WEIGHTS`), heaviest first; after a full run that leaves one shard far behind the others,
renew it with `tools/Update-TestShardWeights.ps1` and commit it. The tool merges: the classes in the last run take their new seconds and every other entry stays, so a run of one project keeps the others' timings (`-Replace` rewrites the file from a whole-suite run; never run it after a `-Filter` run). A bare `dotnet test` leaves the variables unset and
runs every test.
`test.ps1` appends every failed test's name and first message line to `test-failures.tsv` in the machine-wide slot folder
(`MOTIF_TEST_FAILURE_LOG` names another file), which no run wipes, so a flake rate is a count of lines.
Each process writes its console log to `bin/<Configuration>/test-results/<run>.log` and its TRX to
`bin/<Configuration>/test-results/<run>/<run>.trx`, where `<run>` is the project name, or
`<project>.shard<i>` for a sharded project. When a run fails, open that process's log first.
Every test process gets a private writing-system repository (`ProcessWritingSystemRepository`). Tests set
`MOTIF_WRITING_SYSTEM_REPOSITORY_PATH` at module load, and child processes inherit it. In production,
Motif serializes access to the shared writing-system repository across processes with a lock keyed to its
resolved path; tests keep their own repository so they do not change developer data or depend on other
programs using the same lock.
The same module initializer points SLDR at a private, empty cache (`MOTIF_TEST_SLDR_CACHE_PATH`): the
machine-wide SLDR cache holds whatever earlier runs downloaded, about 1.4 MB of LDML per writing system, and a
project whose writing systems carry it takes several hundred milliseconds longer to open, every time.
SLDR makes no network request in any Motif process unless `MOTIF_SLDR_ONLINE` is set (the initializer clears it); offline
still reads a local SLDR cache.
**Nothing a test process touches may be shared with another test process**, because four suites in four
worktrees must run at once: each process also gets its own runner namespace (`MOTIF_RUNNER_NAMESPACE`) and
worker root (`MOTIF_WORKER_ROOT`), and the writing-system repository's default location follows its private
one. Each of these was once machine-wide, and each serialized every suite on the machine behind one lock; the
worker root also put test projects into the developer's real machine database. A test about the shared
default sets its own value, and a new per-user or machine-wide resource gets a per-process test value too.
Test processes also sweep their temporary roots of directories older runs left behind
(`StaleTestDirectories`). Each test process reads private standard input, not the caller's: a file on Windows, a finite pipe on Unix.
On Windows git and python block at startup on an inherited pipe that another process is reading, which once hung two suites
for ten minutes; `PrivateStandardInputTests` checks it, and a test that runs git or python uses `ToolProcess`.
No test run may show a Windows crash dialog: `test.ps1` suppresses it for its whole process tree, every
test assembly does so again at load (`tests/Shared/NoCrashDialogs.cs`), and the runner and CLI do so at
startup. `CrashDialogsTests` checks Windows suppression and requires a crashing child to exit promptly on
every OS.

**The build and tests write only inside the checkout.** A sandboxed agent may write only in its own
worktree, and two worktrees must never race on one per-user folder. So `build.ps1` and `test.ps1` point
every per-user cache their tools keep at `bin/.cache/` in this checkout (`tools/MotifToolEnvironment.psm1`):
the .NET CLI's first-run, telemetry and workload files, the compiled hygiene tools, NuGet's HTTP and
plugin caches, Avalonia's build statistics, and on Linux the XDG data folder. A value you set
yourself is kept. Three things stay outside, by design:
- On Linux and macOS `XDG_CACHE_HOME` defaults to `<temp>/motif-xdg-cache-<checkout hash>`, because a child
  pwsh's exit-time startup-profile write takes tens of seconds on a drvfs checkout.
- NuGet's global packages folder (`NUGET_PACKAGES`, default `$USERPROFILE/.nuget/packages`, an explicit
  value is preserved) is shared. Restore fills it, and a build only reads it, so restore before you hand
  a worktree to a sandboxed agent. It is a cache, not a package source.
- The system temporary folder, which every sandbox allows. On Windows `test.ps1` moves the test process
  tree's TEMP and TMP to `bin/t` in the checkout (or `MOTIF_TEST_TEMP`), because Windows Defender scans
  every file the suite churns through the user's Temp folder: the Worker, Commands and LibLcm suites took
  two to three times as long there as in a checkout excluded from scanning.
  On Linux `test.ps1` puts the run's TMPDIR (and a per-run XDG_CACHE_HOME) under `/dev/shm/motif-run-<pid>` when
  /dev/shm has room for the test slots x 1.5 GB (measured peak 1.01 GB) plus 1 GB, prints which root it chose, and
  removes the folder at the end; otherwise it keeps /tmp. MemAvailable must also cover that plus 6 GB. A run holds a lock in its folder, so the sweep never removes a live run.

`tools/Test-HermeticBuild.ps1` enforces this on CI's Ubuntu jobs: linux-build runs the build, and
linux-hermetic-test runs one test project against it, each with `HOME` read-only, so a tool that starts writing a new per-user cache fails there and
names the path.

**Build and test process hygiene.** `build.ps1` and `test.ps1` take an exclusive per-worktree lock at
`bin/.cache/run.lock`; `run.lock.json` records its owner PID, start time and context. A concurrent run
in the same worktree fails with the owner details. `test.ps1` hands its lock to the nested `build.ps1`
so the build does not contend with its caller.

Both scripts keep caller-selected values and otherwise set `MSBUILDDISABLENODEREUSE=1`,
`UseSharedCompilation=false` and `DOTNET_CLI_USE_MSBUILD_SERVER=0`. While holding the lock, they
clean up stale build and test processes only when their command line, executable or
working directory proves ownership by this checkout. The root must end at a path separator, so a
neighboring worktree such as `motif.worktrees/x` survives a sweep for `motif`. Comparisons ignore case
on Windows and macOS and preserve case on Linux. The sweep skips this process, its ancestors, IDE
processes and processes it cannot inspect, and checks start time before stopping a PID.

Pass `-NoProcessSweep` to skip both cleanup scans while keeping the lock and process policy.

**Linux and macOS need SIL ICU staged once.** Motif opens no FieldWorks project without SIL ICU 70,
and off Windows it comes from a folder named by `MOTIF_SIL_ICU_STAGE`. `build.ps1` copies it beside the
product and the test hosts. On Linux, `bash tools/stage-sil-icu.sh` downloads and checks the pinned
packages, needs no root, and prints the folder to export. CI's Ubuntu job runs the same script.
Without a complete stage, `build.ps1` stops before hygiene and the compile (Linux and macOS; Windows and
`-HygieneOnly` do not need it) and says how to fix it: it names `MOTIF_SIL_ICU_STAGE`, and reports a folder that is
missing or lacks the libraries `tools/icu-payload.json` lists. On a stile machine, add the variable to the stile build env
(`[placements.<name>.build].env` in `machine.toml`) so service and agent builds see it; an `~/.profile` export reaches
login shells only.

## Where the build lands

One directory per configuration at the repository root, not a `bin` tree under every project:

```
bin/Debug/motif                     the CLI apphost (.exe on Windows)
bin/Debug/SIL.Motif.App             the window apphost (.exe on Windows)
bin/Debug/SIL.Motif.Worker          the job runner apphost (.exe on Windows)
bin/Debug/pangloss                  the pinned PanGloss, staged by build.ps1 (.exe on Windows)
bin/Debug/tests/SIL.Motif.Tests.Support.dll
bin/Debug/tests/SIL.Motif.Tests.Contract.dll
bin/Debug/tests/SIL.Motif.Tests.LibLcm.dll
bin/Debug/tests/SIL.Motif.Tests.Commands.dll
bin/Debug/tests/SIL.Motif.Tests.Cli.dll
bin/Debug/tests/SIL.Motif.Tests.Mcp.dll
bin/Debug/tests/SIL.Motif.Tests.Worker.dll
bin/Debug/tests/SIL.Motif.Tests.App.dll
bin/Debug/tests/SIL.Motif.Tests.App.Lifetime.dll
bin/Debug/tests/fake-pangloss/      the suite's fake parser
bin/Debug/spikes/                   the throwaway harnesses
```

`Release` reads the same with `Release` in place of `Debug`. The three apphosts sit together on
purpose: the CLI finds its worker, and either front end finds a bundled parser, by looking beside
itself, so a development build takes the same branch a published one does. Windows apphosts use `.exe`;
Linux and macOS apphosts have no extension. The suite gets a
subdirectory because a test host that outlives its run holds a lock on the directory it was launched
from, and that must not be the product's; the fake parser gets one below that because parser discovery
prefers an executable sitting beside the application, and the fake must never be that executable.

**A build is for one runtime.** Without `-r`, `Directory.Build.props` builds for the machine's own 64-bit
runtime (`win-x64`, `linux-x64`, `osx-arm64` or `osx-x64`), so each package's native libraries for that runtime
sit flat beside the apphosts and there is no `runtimes/` tree; native package `.pdb` files are not copied. A
runtime-agnostic build copied every runtime's natives, about 600 MB per output directory. Other runtimes are
built by CI, one job per runtime, and packaging passes `-r` explicitly. A 32-bit runtime fails the build.

A test names an executable through `BuildOutput` (`tests/SIL.Motif.Tests.Support/TestFixtures/`), which
resolves from the test binaries' own directory. Do not spell a configuration into a test path: a
hard-coded `Debug` makes a `Release` run drive the wrong build, or none at all.

## Building against a local libpalaso (opt-in, off by default)

`SIL.Core`, `SIL.WritingSystems`, `SIL.Core.Desktop`, and `SIL.Lexicon` are pinned directly
(`SilVersions.props`) above the 17.0.0 versions `SIL.LCModel` requests. `SIL.Core` and
`SIL.WritingSystems` use 18.0.0-beta0043 to recover abandoned machine-wide SLDR mutexes. The
`SIL.Core.Desktop` pin selects L10NSharp 10.0.0-beta0004, which ships a `netstandard2.0` asset and
removes NU1701. The `SIL.Lexicon` pin keeps that dependency on the same LibPalaso release. The local
library script still overrides only Core and WritingSystems.
To build against a local libpalaso checkout instead — e.g. to pick up a fix before it ships in a
package — pack it and point motif at the result:

```
$env:LOCAL_NUGET_REPO = '/path/to/local-nuget-packages'
./tools/Manage-LocalLibraries.ps1 -PalasoPath /path/to/libpalaso
./build.ps1
```

`Manage-LocalLibraries.ps1` packs only `SIL.Core` and `SIL.WritingSystems` (not the whole libpalaso
solution), writes the produced version into `SilVersions.props`, and clears any stale copy from the
NuGet cache. `./build.ps1` prints a line when `LOCAL_NUGET_REPO` is active. With it unset (the
default), nothing changes — CI never sets it, and neither does an unconfigured dev machine. To
revert: `git checkout SilVersions.props` and unset `LOCAL_NUGET_REPO`.

Read `CONTEXT.md` first — it is the canonical glossary, and its terms are binding in code, comments,
CLI verbs, and prose. Then `README.md` and the documents in `docs/`.

## Development workflow guidance

For PR review, PR copy, review-comment responses, or Jira bug work, read
[`docs/development-workflow.md`](docs/development-workflow.md) and then the matching skill:
[`pr-preflight`](.claude/skills/pr-preflight/SKILL.md),
[`pr-pitch`](.claude/skills/pr-pitch/SKILL.md),
[`respond-to-review-comments`](.claude/skills/respond-to-review-comments/SKILL.md), or
[`jira-bugfix`](.claude/skills/jira-bugfix/SKILL.md). These are software-development workflows;
they do not replace Motif's Proposal, Dry Run, or Assessment contracts.
A known flake is quarantined when its issue is filed: `[Trait("Quarantine", "#NNN")]` (see the development workflow), or `[Trait("QuarantineOffLinux", "#NNN")]` when it fails only on Windows and macOS: Linux keeps gating on it.

Before you add, change, rename or remove a CLI verb, MCP tool, option or output shape, read
[`agent-api-design`](.claude/skills/agent-api-design/SKILL.md): first check the call log (what are agents
actually calling, and is that what was expected?), keep skills and Help in the same PR, no migrations, no legacy.

**Landing:** before you enqueue, requeue or cancel anything in the merge queue, read
[Landing through the merge queue](docs/development-workflow.md#landing-through-the-merge-queue). It holds the
owner's standing orders, including that a Windows-only failure does not stop merging.

To interpret a Parsimony finding for a linguist, or to stage its fix, keep, ask or defer, read the
[`parsimony-review`](plugin/skills/parsimony-review/SKILL.md) skill first.

**Linux and macOS:** before changing code that touches child processes, environment variables, file
locks, paths, native libraries, stored timestamps or the Avalonia dispatcher, or when a test fails only on
CI's Ubuntu or macOS jobs, read [`cross-platform`](.claude/skills/cross-platform/SKILL.md).

**The vocabulary changed on 2026-07-31** ([ADR 0020](docs/adr/0020-a-job-produces-assessments-and-scope-decides-comparability.md)).
`Proposal` replaces *change set*; `Dry Run` is the LibLCM-side evaluation; `Assessment` means a PanGloss
run and nothing else. Documents written before that date use the old words — they are historical
records, not counter-examples.

**DONE for UI, layout, progress, shared-control, or window-copy work requires final-source validation.**
Run `pwsh ./test.ps1 -All -Configuration Release` with `MOTIF_PANGLOSS_EXE` set to the pinned executable
from `pangloss-release.json`. Headless layout invariants are the layout gate: the quick tier runs in the
default developer loop, and the full grid runs at System level.

Screenshots are optional and default off, and never gate READY, DONE or landing ([ADR
0030](docs/adr/0030-all-automated-testing-is-headless.md)). Leave
`MOTIF_SCREENSHOTS` unset for batch gates and READY validation. Keep the capture harness, matrix and
walkthrough infrastructure; set `MOTIF_SCREENSHOTS` when making a new design, publishing website media
or recording walkthrough video, and use `pwsh ./tools/Capture-Screens.ps1` to regenerate, review, and
diff the captures.

Report the tested source SHA, parser path/version, all skipped test categories and any Windows-only
follow-up. When captures are requested, also report the completed capture states. A missing parser,
failed gate or missing final result means validation is incomplete.

## Comments

**Authoritative rules: `.claude/skills/code-comments/SKILL.md`. Enforced by
`tools/CommentHygiene/comment-hygiene.cs`.** Ported from PanGloss, where the same rot was measured and corrected;
the intent is identical and the mechanics are adapted for C#.

A comment explains what the code cannot: why this, why not the obvious alternative, what breaks if you
change it. Code says what it does, git says when, and GitHub issues track open work — a comment duplicating any of those three will eventually contradict it.

| Check | Standard |
|---|---|
| Implementation comment (`//`, or `///` on a `private` member) | **one line, at most 110 characters** — reflowing a paragraph onto one long line is not compliance |
| API doc (`///` on a `public`/`internal` type or member, an interface member, or an enum member) | long form as appropriate, and **complete**: no repo-relative `…md` path — `manifest/README.md` no more than `docs/…` — because a tooltip cannot open one. Cite an ADR by number, name a contract in prose, inline the fact — or give a URL |
| Plan and issue references — `MOT-22`, `docs/issues.md D8`, and the bare `D8`, `A1`, `J44` | **banned**, in string literals as well as comments; state the constraint instead |
| ADR citations | **allowed** — an ADR number is immutable; cite it for a decision, never for a status |
| Dates, slice/wiring status, history narrative, agent attribution | **banned** |
| A claim about another entity's behaviour | cite the pinning test — ``pinned by `TestName` `` — or reword |
| A `//` inside an emitter's raw-string template | scanned for banned references; exempt from the length rule, being a generated file's banner |
| A `///` inside an emitter's raw-string template | length-exempt, but **completeness still applies**: it lands in a public class and is read from a tooltip |
| A trailing `// note` sharing a line with code | scanned like any implementation comment — one line by construction, so **at most 110 characters** |
| Comment text assembled in a literal — `$"/// …"` | scanned as the comment it becomes. Only the interpolated *value* is beyond a static pass |
| `<see cref="X"/>` | keep; the C# compiler resolves it (CS1574), unlike Rust's intra-doc links |
| `<!-- -->` in `.csproj`/`.props`/`.targets` | line-level bans apply (plan/issue, dates, slice status, history, attribution); length cap and api-doc completeness do not — see SKILL.md |

Zero tolerance, no baseline: a baseline records the current count as acceptable, and re-baselining
after a rule change relabels old debt as the new normal. `src/`, `tests/`, `spikes/` and `tools/` are
all scanned on the same terms — exempting a directory is a baseline wearing a different hat. So are
`.csproj`, `.props` and `.targets` files there and at the repo root, alongside `.cs` and `.ps1`.

Run `tools/verify-comment-only.ps1` after a comment sweep. It requires every line the diff **adds and
removes** to be a comment — the symmetric check, because a pure deletion satisfies the obvious
one-sided version while removing the `using` block along with the comment above it.

## Test hygiene

**Tests wait on signals and assert on structure. Enforced by `tools/TestHygiene/test-hygiene.cs`, which `./build.ps1` runs after the design-token gate.**

Zero tolerance, like the comment gate: the only exceptions are the allowlist entries in the tool, each with a reason, and an entry that matches nothing fails. The rules:

- `test-raw-wait`: a literal wait of 5 s or less (`WaitAsync`, `.Wait`, `WaitForExit`) goes through `Wait.Bound(task, why, timeout)`, `Wait.Bound(signal, ...)` or `Wait.Exited(process, timeout)`, which scale with `MOTIF_TEST_DEADLINE_SCALE` and name what was awaited.
- `test-hex-needle`, `test-short-needle`: `Assert.DoesNotContain` with a needle of up to 8 hex digits, or up to 4 letters and digits, can match inside a random id. Assert on a parsed field, a collection element or a longer anchored needle.
- `test-silent-os-guard`: `if (OperatingSystem.IsX()) return;` reports a pass without running. Use `RequiresNonWindowsFact`, `RequiresLinuxFact`, `RequiresUnixFact`, `RequiresWindowsFact` or their `Theory` forms from `Tests.Support`.
- `quarantine-needs-issue`: a `Quarantine` trait names an issue number like `#123`; drop the trait when its issue closes.

`tests/SIL.Motif.Tests.App` is excluded because the GUI is paused.

## Design tokens

**The App's look is changed in one place, so no view spells a colour or a size. Enforced by
`tools/TokenHygiene/token-hygiene.cs`, which `./build.ps1` runs after the comment gate.**

The tokens come in three layers, each built only from the layers below it:

| Layer | File | May name |
|---|---|---|
| Primitive | `src/SIL.Motif.App/Tokens/Primitives.axaml` | raw values, named by value (`Primitive.Space.8`, `Primitive.Color.Blue500`) — the only file that may |
| Intent | `src/SIL.Motif.App/Tokens/Intent.axaml` | a `Primitive.*` key or a Semi role; colours per theme, used through `DynamicResource` |
| Component | `src/SIL.Motif.App/Tokens/Components/*.axaml` | colours from `{DynamicResource Intent.*}` only; sizes from Intent, its own `Component.<File>.*` keys, or Primitives |

A view (`src/SIL.Motif.App/Views/**`, the `.axaml` and the `.cs` beside it) names Intent and Component
keys only, never a Primitive or Semi key, and takes a colour through `DynamicResource` so it follows a theme
change.

In a view or a component the gate fails on a literal colour (hex, or a name such as `White` or
`Transparent`) and on a literal Margin, Padding, Spacing, FontSize, CornerRadius, BorderThickness,
StrokeThickness, or fixed Width/Height/Min*/Max*, whether it is an attribute, a style setter, a resource,
or a value a control sets in code. What is not styling passes: path data, a zero, `Auto` and star grid
sizes, bindings. A code-built control wears component classes rather than setting values itself.

The same rule as comments applies: zero tolerance, no baseline. The only exceptions are the named
entries in the tool's `Allowlist`, each with a one-line reason. An entry that no longer matches
anything fails the run, so an entry cannot outlive the value it excuses. A new value goes in
`Primitives.axaml`. A new shared meaning goes in `Intent.axaml`, and its header lists it. A new
component file gets a `StyleInclude` in `App.axaml` and a case in `ComponentStyleTests`.
Page-only styles go in `Tokens/Components/<Page>Scoped.axaml` instead, included by the owning view
(and by pane DataTemplate roots), never in `App.axaml`; `DesignTokenTests` enforces this.

## Help text and the documentation site

**Every Released command ships with its Help text** ([ADR 0029](docs/adr/0029-help-walkthroughs-and-the-docs-site-come-from-one-source.md)):
a Title of at most 30 characters and a one-to-three-sentence Description in `src/SIL.Motif.Help/Content/en/commands.json`, and a
Help page at `src/SIL.Motif.Help/Content/en/commands/<slug>.md`. `HelpCatalogTests.EnglishCatalogCoversEveryReleasedCommandAndRequiredTerms`
fails the suite when a Released command lacks any of them, so adding or promoting a command means writing them.
Glossary terms live the same way in `terms.json` and `terms/`; the Guide lives in `src/SIL.Motif.Help/Content/en/guide/`.
`./build.ps1` ends by running the built CLI's `help --all --json` in off mode and comparing it with
the golden folder `tests/SIL.Motif.Tests.Cli/Golden/help/` (`_envelope.json` plus, per Help entry, `<kind>/<code>.json` without its page; the page's source file under `src/SIL.Motif.Help/Content/` is its only copy, so a page edit never touches the golden), so a Help edit that leaves the golden stale fails the build in
seconds; after an intended edit, run `pwsh ./tools/Update-HelpGolden.ps1 -Configuration <Configuration>` and commit the diff. The xunit test `OffModeHelpAndReleasedCatalogMatchCurrentGolden` is the slower backstop for the same comparison.
The MCP tool-list golden is one file per tool per profile, `tests/SIL.Motif.Tests.Mcp/Golden/tools/<profile>/<tool>.json`, plus `_index.json` naming the profile's tools in server order;
after an intended tool or schema change run the Mcp tests with `MOTIF_UPDATE_GOLDEN=1` to rewrite it. Keep the entries of `commands.json` sorted by command name (`CommandsJsonKeepsItsEntriesSortedByOrdinalCommandName` fails otherwise).

Help pages and Guide pages are plain CommonMark read by three readers — `motif help`, the window and the site —
so they carry no front matter, MDX or HTML. Cross-links name codes, not URLs: `[text](cmd:assess)`,
`[text](term:proposal)`, with multi-word codes percent-encoded (`cmd:baseline%20capture`) and Released commands
only. Every statement about the window or the CLI must match the code; the window's words (ADR 0028) on Guide
pages, the CLI's on command and agent pages. English is the source; other languages arrive through Crowdin as
sibling folders, so never hard-code English text where a Title or Description would do.

The site in `site/` is built from those files (see `README.md`, "Documentation"); `cd site; npm test` covers its
sync script. Website validation runs in CI only when `publish_website` is enabled.

## Media assets

Run ./tools/Build-Media.ps1 to rebuild media outputs. Website generation is excluded by default;
the CI workflow's explicit `publish_website` flag enables release documentation validation and site upload.
Every committed image, video, and diagram belongs in media.json as generated, source, or record; regenerate generated assets
from their source with the named Build-Media step. The walkthroughs step replays the App walkthrough tests
into bin/<Configuration>/media/walkthroughs, which the site sync consumes. The media workflow skips the
site step and uploads bin/Release/media.

## Non-negotiable design rules

1. The canonical input is semantic CRUD+ intent, never a low-level property script or reflection
   plan.
2. A generated LibLCM Mutation Plan is output-only. It may be previewed and recorded, but never
   accepted as canonical input.
3. The caller supplies an already-loaded `LcmCache` and owns project lifecycle and persistence. If
   the caller does not own the project and intend to persist it, `FwDataProjectLoader.LoadScratchCache`
   is the one to call, not `LoadCache`.
4. One complete Proposal is one atomic LibLCM unit of work. Individual operation methods never
   commit or open independent transactions.
5. **Order is authoritative only where it is declared.** The runner honours declared dependencies
   (`requires`, `dependsOn`) and never infers one from array position. **No two operations in a finalized
   Proposal may address the same slot** — `(target, field, discriminator)`, where the discriminator is the
   writing system for `Multi*` fields and the member id for collections — so there is nothing else for
   position to mean. Amended by [ADR 0012](docs/adr/0012-a-proposal-is-an-ordered-list-of-operations-with-a-canonical-digest.md); previously
   read "operation array order is authoritative, never silently reorder."
6. Rebase may refresh baseline-relative evidence or unambiguous placement anchors. It may not
   alter target, verb, value, identity, create/delete intent, or operation order.
7. Unknown operation kinds and semantic properties are rejected. Tool metadata belongs only in
   explicit non-semantic `extensions`.
8. Portable entity IDs use a 22-character unpadded base64url suffix encoding exactly 128 bits.
   Prefix and provenance are optional and unenforced.
9. Never use `Guid.ToByteArray()` or `new Guid(byte[])` for canonical ID conversion. Use textual
   GUID/network byte order as specified in `docs/proposal-contract.md`.
10. Same-type GUID collisions always warn about overwrite/reuse. Wrong-type collisions are genuine
    semantic conflicts unless an explicit storage-GUID override is authored.
11. Custom-field `flid` values are cache-local implementation details, never portable identity.
12. Diff is mechanical and linguistically unaware. Match entities only by exact canonical
    identity/GUID. Do not infer matches by forms, glosses, labels, fingerprints, or similarity.
13. Every LibLCM model member must be classified by a generated coverage inventory. Unclassified
    model changes fail CI.
14. Semantic snapshots must follow LibLCM normalization conventions, including NFD for plain
    Unicode and NFSC for rich strings. Text is NFD inside Motif (matching, keys, the parser, as in FieldWorks'
    `ParserWorker`) and NFC at every boundary a person or agent sees (JSON, files Motif writes, display, as
    FieldWorks saves `.fwdata`); input in either form is accepted and normalized before comparison. The one
    output step is `OutputText` (`ProjectionJson`, `ReviewJson` and the CLI writer use it); never write a word
    to a person or agent without it, and never change an internal key to NFC.
15. The runner is storage-agnostic. Do not add Git, database, review, permission, or hosting logic.
16. Do not vendor or submodule LibLCM. Use pinned packages with a documented local-package override.
17. **Every ADR opens with one or two sentences a non-specialist can read**,
    before any internal detail. Say what changes for someone using the product and why it matters;
    then use the internal vocabulary freely for the rest. The identifiers, cross-references, and
    class names below that opener are the point of these documents and must stay. This is a
    two-register rule, not a simplification pass: the opener is for the owner deciding whether to
    read on, the body is for whoever implements or audits it. A status line like "Slice A built;
    the poisoning guard now fires for real" fails the rule — it names machinery only.
18. **Linguistic decisions follow Andy Black's paper and guidance, and a judgement call belongs to whoever
    makes it** ([ADR 0004](docs/adr/0004-linguistic-decisions-follow-black-and-judgement-calls-are-the-linguists.md)).
    Derivational versus inflectional, and the same choice for reduplication, is a judgement a person or an
    agent may make and record with a rationale. Whatever LibLCM can hold, Motif allows: refuse only an invalid
    model, never a preferred analysis, and let Grammar Health and Parsimony advise without blocking.
19. **ADRs, `AGENTS.md`, `CLAUDE.md` and `CONTEXT.md` changes are committed straight to `main`**, fast-forward
    only, with no pull request or branch review: that is how the project makes decisions visible. `CLAUDE.md` points to this file for the agent instructions.

20. **Project store upgrades preserve authored data.** Opening an older project store carries Proposals and
    other authored data into a fresh current-schema store, retains the old store as a backup, and discards
    computed results for recomputation, except the Baseline group and the Assessments with no Proposal: those are copied
    as they are when no crossed step lists them in its required `Changes`, their table definitions are unchanged and the
    Baseline's projection version is the current one. Every step must state `Changes`, `[]` included. The upgrade output
    lists each computed result as kept or dropped with the command that rebuilds it. Newer schemas are refused. The machine store retains its own policy.

## Compatibility targets

**One runtime, one target: `net10.0`, everywhere.** Every Motif project — `SIL.Motif.Contract` included —
targets `net10.0` and nothing else ([ADR 0018](docs/adr/0018-one-command-catalog-behind-the-cli-window-and-mcp.md)). A separate FieldWorks invokes `motif` and reads JSON; it does not load a Motif assembly. The textediting library has its own target frameworks and rules.

The machine database is the coordination boundary between Motif processes; one shipped artifact has one version, and processes do not peer through shared XML.

All LibLCM-dependent projects pin `SIL.LCModel 11.0.0-beta0182` through `SilVersions.props`.

No product `.csproj` in this repository mentions `netstandard2.0`, and
`CompatibilityTargetTests.EveryProductProjectTargetsOnlyNet10` fails the build if one starts to. Contract
carries no explicit `System.Text.Json` pin either: `net10.0` supplies it, and the old pin tracked the last
release line that still built for `netstandard2.0`.

**FieldWorks integration contract:** At its save boundary, FieldWorks releases the project and calls
`motif apply --all-pending`. It reads the exit code and the JSON fields `ok`, `applied`, `summary`, and failure
`code`; it reloads after a confirmed Apply or an ambiguous reconciliation result. It references no Motif
assembly and reads the command's JSON rather than Motif's internal stores. On success the JSON is on standard
output; on failure the FailureEnvelope (`ok: false`, `code`, `reason`, `message`, and `detail` when there is one) is
on standard error and standard output is empty. A project with an unresolved reconciliation warning is refused with
`apply.reconciliation-needed` (exit 4) until it is reconciled in Motif. A saved but unrecorded single Apply is
recovered by running `motif apply --proposal <id> --project <p>` again: it records the Receipt only when the project's applied
log holds the Proposal with a matching intent digest. While the warning stands, an Apply whose Proposal the log
does not hold is refused with `apply.reconciliation-needed`. A command clears the warning only when it names Applies
that were saved but not recorded and none remains; a Save failure or an older warning with no boundary is cleared only by
Refresh in the Motif window after a person has inspected the project.

The JSON response records live in `SIL.Motif.Contract`, which has no LibLCM reference. Their
`LcmCache`-dependent builders remain in `SIL.Motif.Projection`.

## Definition of done for each operation family

An operation family is incomplete until it has:

- a closed schema;
- prose semantics;
- validation and lowering;
- preview effects;
- apply and read-back behavior;
- conflict/rebase behavior;
- semantic snapshot and diff support;
- positive, negative, rollback, round-trip, and conformance fixtures;
- a coverage-manifest mapping to the relevant LibLCM surface.

For a whole-graph owning delete, also enumerate and bind every owned object, inspect all live incoming
references, remove explicitly allowed external links before deletion, and verify that Apply removed every
bound member. Generated delete kinds name one domain scope; they do not authorize generic cascade deletion.

## Decision and inventory maintenance

Edit a changed decision in its existing ADR; git keeps the history. Reserve new ADR numbers for new topics, never create supersession chains, and keep historical numbers in the ADR index crosswalk. The docs hygiene gate checks duplicate numbers, references and links.

The raw LibLCM inventory currently lacks a committed generator. Until one exists, independently verify regenerated input and compare it with the committed inventory; classification alone does not prove raw inventory completeness.
