# Build, test, and CI reference

This document holds the detailed build, test, CI, locking, cache, and output-layout reference referenced from [AGENTS.md](../AGENTS.md).

## Build and test scripts

```
./build.ps1              # hygiene gates, then compile
./build.ps1 -HygieneOnly # grammar-data, comment, test, and docs hygiene without compiling
./test.ps1               # the above, then the changed-files guard set (all levels)
./test.ps1 -All          # the above, then every test project at every level; CI runs this for you
```

`./build.ps1` runs the comment, test, docs, and grammar-data gates before it compiles, so a violation fails in seconds rather than surviving until someone remembers to look. A bare `dotnet build` skips those gates entirely. `./test.ps1` runs the build gate first, so one green run means clean hygiene, a compile without errors, and passing tests. A local Debug build runs no analyzers; CI's `linux-build` job runs all of them as errors, and `MOTIF_ANALYZERS=1` runs them locally.

## Pull requests, CI, slow-scale and package runs

The default `./test.ps1` run is not a merge gate: it runs only the changed-files guard set. The gate is CI: green pull request checks, then the merge queue's full run.

CI and release validation use `-All`; pull requests and the merge queue run Ubuntu 22.04 only, while Windows and macOS run once nightly (`schedule`) and on manual `workflow_dispatch` (Intel macOS on manual dispatch only; failures on `main` file issues).

- **Permanent CI cost rule (2026-12-17):** macOS CI runners cost money and must only run once per night (`schedule`) and on manual `workflow_dispatch` — never on `pull_request`, `merge_group`, or `push` (enforced by `CiMacOsScheduleTests`).

In CI the Ubuntu gate builds once (`linux-build`), then deals the suite's test runs among up to six `linux-test` shards (`test.ps1 -RunShard K/N`; `-PlanShards N` prints the deal), and the required check `build-and-test (ubuntu-22.04, linux-x64)` is the aggregate that fails unless every shard passed and together they ran every test run once. A draft pull request runs the changed-files guard set instead (`test.ps1 -PullRequestBase`, one or two shards): the test classes the diff changes or adds, `FooTests` and core-stem sibling `*<Core>*Tests` for a changed `Foo.cs`, `SIL.Motif.Tests.Contract` when `src/SIL.Motif.Contract/` changes, the smoke and cross-cutting guard set (`tests/test-smoke-classes.txt`), and the tooling tests when a tool, script or workflow changed. High-blast-radius changes (`Get-MotifFullSuiteReason` in `tools/MotifChangedTests.psm1`) and the label `full-tests` escalate a draft pull request to the full suite. Ready-for-review (non-draft) pull requests run the full 6-shard Linux suite so cross-shard failures are caught before entering the merge queue (`ready_for_review` re-triggers CI). It fails on any failed test; `tools/Invoke-TestsClassifyingFailures.ps1` reruns each failed test once only to report it as flaky (passed on rerun) or broken (failed again). The merge queue runs the full suite, the one full run of each change. Code reaches `main` only through the merge queue.

See [docs/testing-changed-files.md](testing-changed-files.md) for the exact selection rules.

**Slow-scale tests run only in the scheduled slow run, and landing does not prove them.** `.github/workflows/slow.yml` (daily and by manual dispatch) sets `MOTIF_SLOW_SCALE=1` and runs them; `tools/Assert-SlowScaleRan.ps1` names the ones it must prove, and `-All` reports them as skipped. This is the one deliberate exception to landing whole projects: do not filter in or out to cover it, and a green `-All` does not mean those tests passed. See [docs/testing-slow-run.md](testing-slow-run.md).

A `-All` run also leaves out `PortableWorkerPackageTests`, which needs a complete package built first. The package workflow (`.github/workflows/package.yml`) runs it nightly, before a release, and on a pull request that changes a packaging file listed there. The run prints the command to run it locally.

**Landers rely on CI, not on a full local run.** Locally, run the test classes you changed, the closest related ones, and `./build.ps1 -HygieneOnly`, then push a draft pull request. It may land once it is reviewed and every check that ran on its exact head commit is green (the required check and any other such as `textediting`). Then mark it ready and land it through the merge queue only; never push code to `main`. Do not run `./test.ps1 -All` on a developer machine to land a change: it repeats CI and takes CPU other worktrees need. When a check is red, read which tests failed first; rerun the job only when every failed test is a known flake with an issue. A lander's report names the head commit and its CI run.

**DONE requires green CI on the final source:** the pull request's checks and, for landed work, the merge queue's full run. CI runs the suite in Release with the PanGloss pinned in `pangloss-release.json`. Report the tested commit, its CI run, the skipped test categories, and any Windows-only or macOS-only follow-up, because those two run nightly.

**Golden updates and quarantine traits:** after an intended CLI command/option change or MCP tool/schema change, regenerate `tests/SIL.Motif.Tests.Cli/Golden/commands/*.txt` or `tests/SIL.Motif.Tests.Mcp/Golden/tools/<profile>/*.json` by running the matching tests with `MOTIF_UPDATE_GOLDEN=1`. Tag known flakes with `[Trait("Quarantine", "#NNN")]`, or `[Trait("QuarantineOffLinux", "#NNN")]` when a test fails only on Windows and macOS so Linux continues gating on it; drop the trait when the issue closes.

## Batch landing and rebasing

**A rebase needs green CI again.** The checks must be green on the new head commit. Do not rebase only to pick up `main`: the merge queue tests the change on the current `main`. Rebase when there is a conflict, or when the change depends on newer code.

**Land small and early.** Open the draft pull request at the first commit that is useful by itself, so that CI and the review run at the same time. A change that depends on an open pull request is stacked on it and says so in its first line; once the lower one is squashed, move it with `git rebase --onto origin/main <old tip of the lower branch>`.

**Batch landing.** Combine small related changes into one pull request; take a slow part out rather than hold the rest. Reviewed branches that conflict with each other may also land as one. Stack the branches on one integration branch cut from the current `origin/main`, by cherry-pick, with no merge commits. Regenerate the goldens and counts (command list, Mcp goldens, registry counts, ADR numbers) in one separate commit labelled as a fixup; the queue squashes the whole batch into one commit. If CI is red, find the owning branch with targeted runs of the failing classes on each branch tip and on integration prefixes, then fix or drop it. After two red runs on one batch, split the batch and land the first half. The report lists the branches with their commit SHAs.

## Machine sizing, stamps, compiler server and locks

`build.ps1` passes `-m:N` to restore and build, with `N = MOTIF_BUILD_NODES` or, on a developer machine, a quarter of the processors (minimum two). CI is uncapped: no `-m`, no slot, and xUnit keeps its own thread default. Under the idle scheduling class (`chrt -i 0`, or `MOTIF_IDLE_CLASS=1`; `0` denies it) the caps rise toward the core count, bounded by memory: build nodes, xUnit threads per host, and unhalved shards.

`test.ps1` gives each xUnit host `MaxParallelThreads = MOTIF_TEST_THREADS` or its share of the processors (minimum two). `./test.ps1 -Project <name>` (with or without `-Filter`; a comma-separated list runs several in one call, and `-Filter` applies to each, printing `filter matched N tests` per project; a run that matches nothing fails unless `-AllowEmptyFilter`) builds the named test project and its references through `./build.ps1 -Project <name>`; the runtime interface gate separately builds `tools/SampleProjects` outside that reference graph to generate disposable probe projects. It skips the tooling regression scripts, which a run without `-Project` still runs.

`build.ps1` ends at once, saying so, when nothing it reads has changed since its last pass and the files it left in `bin/<Configuration>` and the restore results are as it left them: sources (a touched file counts, and so does an ignored file under the source folders), project files, tools, SDK, pins, switches, and the environment variables MSBuild and the scripts read. Otherwise it still skips each gate (grammar guard, hygiene gates, restore, compile, interface gate) whose inputs and outputs match that gate's last pass. Stamps are under `bin/.cache/gate-stamps`; a developer's build uses them by default, CI does not, `-Force` or `MOTIF_GATE_STAMPS=0` runs everything, and a failed run or a tree edited during it leaves no stamp. So a repeat `./test.ps1 -Project A,B` costs no gate time, and `./test.ps1 -SkipBuild` refuses when a source is newer than the test assemblies.

A local Debug build carries no commit SHA in its version (a new HEAD would otherwise recompile every project); Release builds and CI keep it, and `MOTIF_DEBUG_SOURCE_SHA=1` restores it for a Debug build.

Work in a few long-lived worktrees and switch branches: a switch recompiles only what differs. A new worktree builds cold once.

A test project's `SIL.Motif.Tests.Support` reference builds the `motif` and `SIL.Motif.Worker` apphosts; a project that starts another apphost by path needs its own `ProjectReference` to it.

**Build and test process hygiene.** `build.ps1` and `test.ps1` take an exclusive per-worktree lock at `bin/.cache/run.lock`; `run.lock.json` records its owner PID, start time, and context. A concurrent run in the same worktree fails with the owner details. `test.ps1` hands its lock to the nested `build.ps1` so the build does not contend with its caller.

Both scripts keep caller-selected values and otherwise set `MSBUILDDISABLENODEREUSE=1`, `UseSharedCompilation=false`, and `DOTNET_CLI_USE_MSBUILD_SERVER=0`. `build.ps1`, and so a `test.ps1` that builds, compiles through a compiler server instead. A developer's Debug build leaves it running: one per user, compiler, and CPU priority (so a `stile run` class has its own), shared by every worktree, gone after ten idle minutes, with workstation GC that conserves memory (`DOTNET_gcServer=0`, `DOTNET_GCConserveMemory=9`; a caller's values win). Only a run that compiles starts one. The server lives under the memory cap of the run that started it, also while it compiles for other runs, and ends when that run is stopped; a build that loses it compiles without it. CI, a Release build, and a machine with under 6 GiB available and no such server use a server per build, on a pipe named for the worktree and the build, stopped when the build ends; the next build in the worktree stops one a killed build left. A caller who sets `UseSharedCompilation` or `SharedCompilationId` decides instead.

While holding the lock, the scripts clean up stale build and test processes only when their command line, executable, or working directory proves ownership by this checkout. The root must end at a path separator, so a neighboring worktree such as `motif.worktrees/x` survives a sweep for `motif`. Comparisons ignore case on Windows and macOS and preserve case on Linux. The sweep skips this process, its ancestors, IDE processes, and processes it cannot inspect, and checks start time before stopping a PID. Pass `-NoProcessSweep` to skip both cleanup scans while keeping the lock and process policy.

## Pinned inputs and the grammar-data ban

The pinned test inputs (the synthetic samples and the conformance fixture) come from one checksum-verified cache per user: the fixture is read there, the samples are copied into each new worktree, and `test.ps1` provisions any that are missing before it builds; `pwsh ./evals/Get-PinnedInputs.ps1` does the same by hand.

**`./test.ps1` needs no FieldWorks project or sibling FieldWorks checkout.** Every LibLCM project the suite exercises is a real, blank `LcmCache` built at run time by `NewLangProjFixture`; `SeededProject` (`tests/SIL.Motif.Tests.Support/TestFixtures/`) is executable fixture code, not a committed project payload. Synthetic evaluation sets live in the separate `sillsdev/motif-test-grammars` repository and are pinned by tag and commit in `evals/test-grammars.lock.json`. `pwsh ./evals/Get-TestGrammars.ps1` fetches them into the ignored `bin/.cache/test-grammars` directory; alternatively, set `MOTIF_TEST_GRAMMARS` to an external checkout at that pin. `EvaluationSetVerificationTests` skips with a clear reason when the sets are absent, and CI fetches them before testing. PanGloss owns grammar conformance and parser-scale benchmarks. The released `pangloss` executable is also pinned by version, runtime identifier, and SHA-256 in `pangloss-release.json`. Tests needing it use `RealParserFactAttribute`, which skips when the parser is absent on an ordinary developer machine. Release integration validation requires both pinned dependencies and treats any parser- or evaluation-set-dependent skips as incomplete validation.

**Never commit grammar or FieldWorks project data to Motif** ([ADR 0002](adr/0002-grammar-data-never-belongs-in-motif.md)). This ban includes real, synthetic, self-authored, self-generated, agent-generated, converted, benchmark, conformance, and test-fixture payloads, regardless of provenance, licence, size, or regression-test need. It covers grammar XML/JSON/YAML, project files and SQLite stores, snapshots, backups, exports, archives, and serialized payload embedded or encoded in source, resources, or goldens. Commit schemas, contracts, lock references, retrieval tools, and generic fixture-builder code only when they do not carry serialized grammar content. Tests may create disposable project outputs at runtime only under ignored or private temporary roots; never stage those outputs. Private owner data may be supplied externally for local work, but must not be copied to a public external repository. Existing tracked payloads are not grandfathered. The previously tracked `tools/fixtures/pangloss-interface-smoke.xml` and files under `tests/SIL.Motif.Tests.Support/TestFixtures/Conformance/deep-optional-affix-nesting/` were removed from this source. Conformance tests provision pinned external inputs with `evals/Get-ConformanceFixture.ps1`; the runtime interface gate uses `tools/SampleProjects` to generate disposable probe projects. These path-specific facts do not claim an exhaustive semantic scan or guarantee that every possible payload has been found; apply the ban to every change and never commit serialized inputs.

## Test levels, sharding, isolation and results

`./test.ps1` gives each test class exactly one level from its project's `MotifTestDefaultLevel`, with System overrides for real-parser tests. With no switch it selects Unit and Integration; `-All` selects all three levels. A bare `dotnet test` leaves `MOTIF_TEST_LEVELS` unset and runs every test.

It runs each selected test project as one or more processes, with concurrency capped at 0.6 of the available processor count (rounded down, one per 2 GiB of memory, minimum two, maximum twelve; on CI one fewer than the processors, at most eight; `MOTIF_TEST_PROCESSES=N` sets it). A run of one project never uses more shards than that cap, because a shard past it only waits and runs as a short second wave. It discovers test projects listed in `Motif.sln` under `tests/`, so adding a project includes it automatically. The cap leaves processor capacity for each test host's CLI, worker, and parser child processes. More than four worktrees testing at once oversubscribe the machine, so on a developer machine each run waits for one of a fifth of the processors' worth of machine-wide slots (rounded down, minimum two; `tools/MotifTestSlot.psm1`, slot files in `MOTIF_TEST_SLOT_DIR`) before its tests start, and frees it when it exits. `MOTIF_TEST_SLOTS=N` sets the count, `MOTIF_TEST_SLOTS=0` takes no slot (an outside scheduler already admitted the run), and on CI (the `CI` variable true, 1 or yes) an unset value means no slot.

LibLCM cache startup goes through a process-wide gate in `FwDataProjectLoader`; cache-using test classes occupy four parallel collections, while tests that inspect process-wide writing-system state stay in `LcmCacheTestCollection`. Separate test processes cannot race, so a project that declares `<MotifTestShards>N</MotifTestShards>` in its `.csproj` is split by test class into N processes (`ShardedTestFramework`, driven by `MOTIF_TEST_SHARD=index/count`), and its LibLCM tests run N at a time. Classes go to shards by the seconds `tests/test-shard-weights.json` records (`MOTIF_TEST_SHARD_WEIGHTS`), heaviest first; after a full run that leaves one shard far behind the others, renew it with `tools/Update-TestShardWeights.ps1` and commit it. The tool merges: the classes in the last run take their new seconds and every other entry stays, so a run of one project keeps the others' timings (`-Replace` rewrites the file from a whole-suite run; never run it after a `-Filter` run).

`test.ps1` appends every failed test's name and first message line to `test-failures.tsv` in the machine-wide slot folder (`MOTIF_TEST_FAILURE_LOG` names another file), which no run wipes, so a flake rate is a count of lines. Each process writes its console log to `<results>/<run>.log` and its TRX to `<results>/<run>/<run>.trx`, where `<run>` is the project name, or `<project>.shard<i>` for a sharded project. `<results>` is `$MOTIF_TEST_RESULTS_ROOT/test-results` when that variable is set, and then stays. Otherwise it is `bin/<Configuration>/test-results` on Windows and macOS, and on Linux a folder in the run's RAM scratch that is removed when the run ends. A failed or interrupted Linux run leaves `bin/<Configuration>/test-results/failure-report.txt` (failed tests, messages, log tails); to keep the logs and TRX, set `MOTIF_TEST_RESULTS_ROOT`.

Every test process gets a private writing-system repository (`ProcessWritingSystemRepository`). Tests set `MOTIF_WRITING_SYSTEM_REPOSITORY_PATH` at module load, and child processes inherit it. In production, Motif serializes access to the shared writing-system repository across processes with a lock keyed to its resolved path; tests keep their own repository so they do not change developer data or depend on other programs using the same lock.

The same module initializer points SLDR at a private, empty cache (`MOTIF_TEST_SLDR_CACHE_PATH`): the machine-wide SLDR cache holds whatever earlier runs downloaded, about 1.4 MB of LDML per writing system, and a project whose writing systems carry it takes several hundred milliseconds longer to open, every time. SLDR makes no network request in any Motif process unless `MOTIF_SLDR_ONLINE` is set (the initializer clears it); offline still reads a local SLDR cache.

**Nothing a test process touches may be shared with another test process**, because four suites in four worktrees must run at once: each process also gets its own runner namespace (`MOTIF_RUNNER_NAMESPACE`) and worker root (`MOTIF_WORKER_ROOT`), and the writing-system repository's default location follows its private one. A test about the shared default sets its own value, and a new per-user or machine-wide resource gets a per-process test value too.

Test processes also sweep their temporary roots of directories older runs left behind (`StaleTestDirectories`). Each test process reads private standard input, not the caller's: a file on Windows, a finite pipe on Unix. On Windows git and python block at startup on an inherited pipe that another process is reading, which once hung two suites for ten minutes; `PrivateStandardInputTests` checks it, and a test that runs git or python uses `ToolProcess`.

No test run may show a Windows crash dialog: `test.ps1` suppresses it for its whole process tree, every test assembly does so again at load (`tests/Shared/NoCrashDialogs.cs`), and the runner and CLI do so at startup. `CrashDialogsTests` checks Windows suppression and requires a crashing child to exit promptly on every OS.

## Where tests and builds write

**The build and tests write only inside the checkout.** A sandboxed agent may write only in its own worktree, and two worktrees must never race on one per-user folder. So `build.ps1` and `test.ps1` point every per-user cache their tools keep at `bin/.cache/` in this checkout (`tools/MotifToolEnvironment.psm1`): the .NET CLI's first-run, telemetry, and workload files, the compiled hygiene tools, NuGet's HTTP and plugin caches, and on Linux the XDG data folder. A value you set yourself is kept. Three things stay outside, by design:

- On Linux and macOS `XDG_CACHE_HOME` defaults to `<temp>/motif-xdg-cache-<checkout hash>`, because a child `pwsh`'s exit-time startup-profile write takes tens of seconds on a drvfs checkout.
- NuGet's global packages folder (`NUGET_PACKAGES`, default `$USERPROFILE/.nuget/packages`, an explicit value is preserved) is shared. Restore fills it, and a build only reads it, so restore before you hand a worktree to a sandboxed agent. It is a cache, not a package source.
- The system temporary folder, which every sandbox allows. On Windows `test.ps1` moves the test process tree's `TEMP` and `TMP` to `bin/t` in the checkout (or `MOTIF_TEST_TEMP`), because Windows Defender scans every file the suite churns through the user's Temp folder: the Worker, Commands, and LibLcm suites took two to three times as long there as in a checkout excluded from scanning. On Linux `test.ps1` puts the run's `TMPDIR` (and a per-run `XDG_CACHE_HOME`) under `/dev/shm/motif-run-<pid>`, chosen after the build. One run needs 1.5 GB plus 0.125 GB for each test process after the first (measured: 1.18 GB in one process, 1.59 GB over 4), plus 1 GB and what other live runs claim and have not yet written; `MemAvailable` must also cover that plus 6 GB. Short of room it waits up to three minutes (holding no test slot), then runs the test processes that fit, and fails with the figures when not even one fits, the claim lock stays taken, or `/dev/shm` is missing or cannot be written. It never moves scratch to the disk; `MOTIF_TEST_NO_TMPFS=1` asks for that. The run receipt records the folder and the reason under `scratch`. A run holds a lock in its folder, so the sweep never removes a live run.

`tools/Test-HermeticBuild.ps1` enforces this on CI's Ubuntu jobs: `linux-build` runs the build with `HOME` read-only on every run, and `linux-hermetic-test` runs one test project against it the same way, nightly and on dispatch, so a tool that starts writing a new per-user cache fails there and names the path.

## Linux and macOS need SIL ICU staged once

Motif opens no FieldWorks project without SIL ICU 70, and off Windows it comes from a folder named by `MOTIF_SIL_ICU_STAGE`. `build.ps1` copies it beside the product and the test hosts. On Linux, `bash tools/stage-sil-icu.sh` downloads and checks the pinned packages, needs no root, and prints the folder to export. CI's Ubuntu job runs the same script. Without a complete stage, `build.ps1` stops before hygiene and the compile (Linux and macOS; Windows and `-HygieneOnly` do not need it) and says how to fix it: it names `MOTIF_SIL_ICU_STAGE`, and reports a folder that is missing or lacks the libraries `tools/icu-payload.json` lists. On a stile machine, add the variable to the stile build env (`[placements.<name>.build].env` in `machine.toml`) so service and agent builds see it; an `~/.profile` export reaches login shells only.

## Where the build lands

One directory per configuration at the repository root, not a `bin` tree under every project:

```
bin/Debug/motif                     the CLI apphost (.exe on Windows)
bin/Debug/SIL.Motif.Worker          the job runner apphost (.exe on Windows)
bin/Debug/pangloss                  the pinned PanGloss, staged by build.ps1 (.exe on Windows)
bin/Debug/tests/SIL.Motif.Tests.Support.dll
bin/Debug/tests/SIL.Motif.Tests.Contract.dll
bin/Debug/tests/SIL.Motif.Tests.LibLcm.dll
bin/Debug/tests/SIL.Motif.Tests.Commands.dll
bin/Debug/tests/SIL.Motif.Tests.Cli.dll
bin/Debug/tests/SIL.Motif.Tests.Mcp.dll
bin/Debug/tests/SIL.Motif.Tests.Worker.dll
bin/Debug/tests/fake-pangloss/      the suite's fake parser
```

`Release` reads the same with `Release` in place of `Debug`. The three apphosts sit together on purpose: the CLI finds its worker, and either front end finds a bundled parser, by looking beside itself, so a development build takes the same branch a published one does. Windows apphosts use `.exe`; Linux and macOS apphosts have no extension. The suite gets a subdirectory because a test host that outlives its run holds a lock on the directory it was launched from, and that must not be the product's; the fake parser gets one below that because parser discovery prefers an executable sitting beside the application, and the fake must never be that executable.

**A build is for one runtime.** Without `-r`, `Directory.Build.props` builds for the machine's own 64-bit runtime (`win-x64`, `linux-x64`, `osx-arm64`, or `osx-x64`), so each package's native libraries for that runtime sit flat beside the apphosts and there is no `runtimes/` tree; native package `.pdb` files are not copied. A runtime-agnostic build copied every runtime's natives, about 600 MB per output directory. Other runtimes are built by CI, one job per runtime, and packaging passes `-r` explicitly. A 32-bit runtime fails the build.

A test names an executable through `BuildOutput` (`tests/SIL.Motif.Tests.Support/TestFixtures/`), which resolves from the test binaries' own directory. Do not spell a configuration into a test path: a hard-coded `Debug` makes a `Release` run drive the wrong build, or none at all.
