# Which tests `./test.ps1` runs

A bare `./test.ps1` builds, then runs only the test classes the diff can affect. `./test.ps1 -All` is the full gate: CI, the
merge queue and release validation pass it (or shard flags) explicitly, and a developer machine does not run it (below). A map built from a
measured run decides which classes a change can affect; no static analysis is involved, because every test project references
nearly all of `src/` and any reference graph selects everything. `-Changed` is the same behaviour spelled out.

## Use

```
./test.ps1                            # affected tests only (diff against the merge-base with origin/main, plus uncommitted work)
./test.ps1 -Explain                   # print the selection and the reasons; build and run nothing
./test.ps1 -Base <ref>                # diff against another base
./test.ps1 -All                       # everything: the merge gate, run by CI (refused elsewhere)
./test.ps1 -AllHere "<reason>"        # everything on this machine anyway
./tools/Get-TestMap.ps1               # fetch the newest map by hand (test.ps1 does it for you when none is usable; needs gh)
./test.ps1 -BuildMap -AllHere "..."   # or build one yourself: one instrumented full run
```

Under a worker wrapper: `mrun <worktree> test -- pwsh ./test.ps1`, then `MRUN_STRICT=1 pwsh ./build.ps1` for the final strict build.

## When you must pass `-All`

On a developer machine, never without `-AllHere`: full runs belong to CI.

CI tests every pull-request push that reaches code, drafts included (a small set, see What a pull request runs), and the
merge queue runs the full suite. Locally, run the test classes you changed, the closest related ones and
`./build.ps1 -HygieneOnly`, then push a draft pull request. It may land, through the merge queue only, once it is reviewed
and every check that ran on its exact head commit is green.

Outside CI (the environment variable `CI` is not `true`, `1` or `yes`), `test.ps1` refuses `-All`, `-BuildMap`,
`-Coverage`, `-RunShard` and a `-Project` list recorded above 1000 test-seconds, before it locks or builds anything.
When `CI` lifts this it says so. These still run:

- `-AllHere "<reason>"`: the refused selection (alone, everything), with the reason printed and recorded in the run receipt;
- `-Project <names> -Filter <expression>`, with or without `-All`: a filtered run is not a full suite;
- `-Project <names>` (with `-All`, `-Coverage` or `-RunShard` too) when the named projects are recorded at 1000 test-seconds or less together
  (`tests/test-project-seconds.json`);
- `-Quarantined`, and `-PlanShards`, which runs nothing.

The selection trusts the map. When a change reaches tests through something the map cannot see (a store or schema upgrade,
a shared test helper, the test framework or runner, build or CI files), CI is what proves it: push and read it.

## What a pull request runs

CI plans a pull request with `test.ps1 -PullRequestBase <base sha>`, which reads no coverage map. It runs:

- every test class declared in a changed or added test file;
- `FooTests` for a changed source file `Foo.cs` (or `Foo.Part.cs`), by name alone;
- the smoke set, `tests/test-smoke-classes.txt`;
- the tooling tests, when a file under `tools/`, `.stile/` or `.github/workflows/`, or any PowerShell or shell script, changed.

It takes one shard, or two for a large selection, one process per test project. The label `full-tests` asks for the full
suite instead: use it for a risky change such as the store schema or shared test code. Nothing selects the full suite by
itself. A label added after the push takes effect on the next push or "Re-run all jobs".

The set is small on purpose and misses failures: the merge queue's full suite, once per change, is the gate. When a
merge-queue shard fails a class the pull-request set leaves out, the shard's step summary has one line,
`Pull-request selection miss: <classes> ...`, so the miss rate can be counted.

## The local cap

Outside CI, a selection above 1000 recorded test-seconds, the full-suite fallback included, is cut. Every test class
declared in a changed or added test file runs, with its nested classes, even above the cap; a helper with no test
costs nothing. Then the others are taken, each one that still fits,
closest first: closest means the largest share of the files a class covers are files this diff changed, and ties
(including no share) go to the classes the selection rules named, then to the cheapest. A class's seconds come from
`tests/test-shard-weights.json`, else the map; a class in neither counts 10.

A capped run is not a full check. It says `NOT A FULL CHECK` with the number of classes and seconds left out, after the
selection and again with the result, lists the left-out names in `bin/<Configuration>/test-results/left-out-classes.txt`,
and records `capped` with `fullCheck: false` in its run receipt. Its exit code says only that what ran passed; the merge
gate is CI on the pull request and the merge queue. A capped full-suite selection still runs the tooling regressions.

## The map

Only local runs read the map; CI's pull requests and merge queue do not. Its nightly build costs about 4 job-hours of CI.

`test.ps1` never silently runs less than it should. It reads the newest map for an ancestor of HEAD, no more than
`-MaxMapAge` commits (default 200) behind, from `motif-test-map/` inside the clone's common git directory
(`git rev-parse --git-common-dir`), so every worktree of the clone shares it with no setup. Files are named
`coverage-map-<sha>.json`; the newest eight are kept, and `-MapPath` names one file instead. With no usable map it runs
`tools/Get-TestMap.ps1` once (needs `gh`, signed in). If there is still none it prints how to get one, or to read CI, and
exits 1.

The `test-map.yml` workflow builds the map from main every day (and on `workflow_dispatch`) and uploads it as the artifact
`test-map-<sha>` (14 days; after the workflow first lands, run it once by hand: `gh workflow run test-map.yml`); `Get-TestMap.ps1` downloads the newest whose commit is an ancestor of HEAD. `-BuildMap` builds one
locally into the same folder and takes about as long as the full gate plus instrumentation. `-Changed` prints the sha it used.

## What -Changed runs

The diff is `git diff <base>` (committed and uncommitted changes) plus untracked files. A run is the union of:

- every class whose covered files include a changed file (the reason line names the file);
- every class declared in a changed or added test file, including ones the map has never seen;
- a fixed smoke set, `tests/test-smoke-classes.txt`.

Each selected class is printed with its recorded seconds and why it was selected, then the class count, the
test-seconds and a wall-clock estimate. The selected classes reach each test host through
`MOTIF_TEST_CLASS_SELECTION`, a file of class names, so no long `--filter` is built. Levels are all of them, as in
`-All`; only the classes differ. The tooling regression scripts are skipped, because a change to `tools/`,
a build file or `test.ps1` selects the full suite anyway.

A selection above 1000 test-seconds is cut outside CI; see The local cap.

## When it runs everything

No map, a map whose commit is not an ancestor of HEAD, or one more than `-MaxMapAge` commits old is not a full-suite
fallback: the run prints the reason and exits 1, so a quick check never turns into a 25-minute run unannounced (see The map).
Anything else the map cannot vouch for selects the full suite (capped outside CI), and
the reason is printed:

- store schema and upgrade code (`src/SIL.Motif.Host/Store/{MachineSchema,MotifSchema,MotifStoreUpgrade,MotifStoreVersion,StoreUpgrade}*`, `RecordSqlite*.cs`);
- `build.ps1`, `test.ps1`, `Motif.sln`, `Directory.Build.*`, `*.csproj`, `*.props`, `*.targets`, `.config/`,
  `.github/workflows/`, and any script, JSON or other non-C# file under `tools/`;
- a new or drifted file in `tests/SIL.Motif.Tests.Support` or `tests/Shared`, which every test project compiles;
- a source file outside `src/` and `tests/` that the map does not know;
- a non-code input no source names (see below).

A new source file under `src/<Project>/`, or one that changed after the map was built, runs every class that covers
anything in that project instead. A project nothing covers runs everything.

## Non-code inputs

A changed `.resx` selects the classes that cover any C# file naming its stem. Any other changed file selects the classes that
cover a C# file whose string literals name the file or its directory (`"samples/..."`, `"walkthroughs"`). Files
under `docs/`, `site/`, `plugin/`, `licenses/`, and Markdown files that no literal names are ignored. A data file
nothing names runs everything, except two cases: a non-`.cs` file under `src/<Project>/` (Help content, resx, json) selects the
classes that cover that project and any project whose `.csproj` names `..\<Project>\`, and one under `tests/<Project>/` selects that
test project's classes; neither can select zero.

## How the map is built

`-BuildMap` runs the whole suite under coverlet (restored on demand, as for `-Coverage`; no project references it)
with `tools/coverage/map.runsettings`: the product and the test assemblies are instrumented, theories are enumerated
while the class runs (so the code that produces theory data is the class's own), and classes run one at a time in
each process. `CoverageMapRecorder` (in `SIL.Motif.Tests.Support`, enabled by `MOTIF_TEST_COVERAGE_MAP_DIR`) reads and
clears the hit counters coverlet injects into every instrumented module when each class finishes, so each class gets
exactly the code it ran, with no per-class run. Hits in a collection fixture belong to every class of the collection,
and hits outside any collection to every class of the process. Indices become source files through each method's
portable PDB. `tools/MotifChangedTests.psm1` merges the per-process files.

The workflow deals the runs among five jobs (`-BuildMap -RunShard K/5 -MapPath ...`, the CI shards' rule and weights), each
writing a partial map stamped with its shard (K/5), the projects it ran and any run that crashed, reported no results or never
started. `-AllowFailedTests` lets failing tests pass the shard (their classes are flagged and always selected) but never an
incomplete run. A final job runs only when every shard job succeeded and folds the partials with `Merge-MotifCoverageMapFiles`,
which refuses unless all five distinct, non-empty shards are present, measured the commit and report no incomplete run, and
together ran every test project of the commit. `Get-TestMap.ps1` rejects a downloaded map that lacks any of them. A class that starts a child process and has no `src/` file recorded (the child's coverage
was lost) is selected on any code change.

A class that starts a child process (the CLI, the worker) is followed into it: each map-build process runs from a
private copy of the test output (`bin/map-run-<label>/`, removed afterwards) whose product folder links the
instrumented Motif assemblies, so a child loads the same instrumented files and adds its hits to the file coverlet
keeps for each module when it exits. The recorder reads and clears that file at every class boundary, which
attributes the child's code to the class that started it. This needs symbolic links, so `-BuildMap` is for Linux, macOS
and Windows with developer mode.

## Limits

- The map holds what ran on the machine that built it. A class whose tests were all skipped there (no parser, no
  display), or in which any test failed, has partial coverage, so any code change selects it.
- Any code change also selects every test class the map does not know (found from the Fact and Theory classes in the test
  projects' sources, so a partial map or a new class never skips tests) and every mapped class with no `src/` file
  recorded and no failed or child-process flag. Running those always is the cheap sound choice: no source change can
  select them. The selection prints `selected N classes the map doesn't cover`.
- A child that is killed instead of exiting writes no hits, and one that outlives its class is attributed to the class
  running when it exits.
- Coverage is by file. A class that runs one method of a file depends on the whole file.
- A file changed between the map's commit and the base is treated as unmapped, but a file a class newly reaches
  through such a change is not detected; the age limit and rebuilding the map on request bound that.
- Reflection or a source generator that reaches code no test calls directly is covered only if a test executes it.

## Build seeds

In a seeded worktree, build only through `./build.ps1` or the stile build-env shell. A raw `dotnet build` or `dotnet restore` without
`NUGET_PACKAGES` set writes the package path with a trailing slash, which rewrites every `nuget.g.*` file that imports package
targets and recompiles all 37 projects.

A new worktree starts with no `bin/` or `obj/`, so its first build compiles all 37 projects (about 3 minutes cold). A build seed
removes that. After a successful full Debug `./build.ps1` of a clean commit that is on `origin/main`, `tools/Save-BuildSeed.ps1`
saves `bin/Debug` and every project's `obj/` to `<git common dir>/motif-build-seed/<sha>/` (about 400 MB each, at most 6, least
recently used evicted on save; `MOTIF_BUILD_SEED_CAP` changes the cap). `stile worktree new` runs `.stile/on-worktree-new`, which
runs `tools/Restore-BuildSeed.ps1` in the new worktree: it copies the seed for HEAD, or for the nearest ancestor within 50 commits.

- The seed is used only when the key matches: the .NET SDK version plus the content of `SilVersions.props`, every
  `Directory.Build.*`, `Directory.Packages.props`, `nuget.config` and `global.json`.
- For an ancestor seed, every file that differs from the seed's commit is touched so MSBuild recompiles what it reaches; if that
  diff touches a `.csproj`, `.props`, `.targets`, `.sln`, `nuget.config` or `global.json`, the worktree stays cold.
- A miss is normal: no seed for the commit or its last 50 ancestors, a changed key, a refused ancestor, a worktree that already has
  `bin/Debug` or `obj/`. It prints one `build seed: cold (...)` line, exits 0 and leaves a cold worktree. A seed that is attempted
  and fails is an error: it removes what it copied, prints `build seed: restore FAILED (cause; fix)` and exits 1, so the hook fails
  and `stile worktree new` exits non-zero with the worktree kept. `MOTIF_BUILD_SEED=0` is the explicit opt-out for saving and
  restoring (exit 0). A corrupt `MANIFEST.json` in the seed store, or a failing `git rev-list` or `git status`, is a failure, not a
  miss. Linux and macOS only (Windows is always off). A missing `pwsh` fails the hook the same way.
- Copies are reflinks (`cp --reflink=always`, `cp -c` on macOS), so a worktree costs only what it rewrites. The seed store (the
  git common dir) and the worktree must be on the same reflink-capable filesystem (btrfs or XFS on Linux, APFS on macOS). On
  ext4 or tmpfs, or across filesystems, saving and restoring fail with a hint naming that requirement and `MOTIF_BUILD_SEED=0`;
  there is no full-copy fallback. A failed save probes for reflinks before evicting, so it deletes no seed.
- Saving runs at the end of a full Debug `./build.ps1` of a clean commit on `origin/main`. Those skips are normal and print
  `build seed: not saved (reason)` with exit 0: not Debug, not on `origin/main`, a dirty tree, another save running, and CI. A
  save that is attempted and fails (no reflinks, a copy error, under 5 GB free) fails `./build.ps1` with exit 1 after the step times, saying the build itself succeeded. CI is not
  affected: GitHub Actions sets `CI=true`, which skips the save, and CI builds Release; `MOTIF_BUILD_SEED=0` is the opt-out for
  any other runner on a filesystem without reflinks.
- The seed tests need `MOTIF_BUILD_SEED_TEST_DIR` on a reflink filesystem to run in full; elsewhere only the loud-failure and
  opt-out tests run, with a warning that the file-handling tests were skipped.
- No project may bake the worktree root into an assembly (a `[CallerFilePath]` default would); the restore does not look for one. `tools/Test-BuildSeed.ps1` Part 2 enforces it: the first build after an exact restore must compile 0 projects.
- A deleted file marks its project, since nothing newer is left behind. A restore killed halfway leaves `bin/.seed-incomplete`;
  `build.ps1` and the next restore remove the partial copy and build cold.
- `tools/MotifBuildSeed.Tests.ps1` tests the file handling (part of `./test.ps1`). `tools/Test-BuildSeed.ps1` (about 35 minutes,
  run by hand) proves a seeded tree builds byte-identical assemblies to a cold one and that a seeded test reads its own worktree's files.

### Seed mode compiles with a warm compiler server

`STILE_SEED_PRODUCER=1 ./build.ps1` (stile's follow-main) builds with a shared Roslyn compiler server, `UseSharedCompilation=true`,
on a pipe private to the worktree: `SharedCompilationId` is `motif-seed-` plus a hash of the worktree path, so a seed build never
joins another agent's server. That joining is what failed with MSB3101/MSB3491 when sandboxes shared one. MSBuild node reuse stays off
(`MSBUILDDISABLENODEREUSE=1`), so no MSBuild node is left behind. A build that bumps Contract and Commands used about 600 CPU-s and a
130 s build step with the server, against about 1060 CPU-s and 256 s without it. The server alone gave the whole saving; node reuse
added nothing measurable. `build.ps1` ends the server on that pipe in a `finally`, so none stays resident after a success or a failure
(`Stop-MotifSeedCompiler` kills only the `VBCSCompiler` whose command line names that pipe). Every other build keeps the sandbox policy:
`Set-MotifBuildProcessPolicy` sets no compiler server and no node reuse. A caller-set `UseSharedCompilation` or `SharedCompilationId` wins in both; a caller-set `SharedCompilationId` names a server the caller owns, so `build.ps1` does not shut it down.

## Analyzers and generated documentation

A developer's Debug build runs the compiler and its source generators but no analyzers
(`Directory.Build.Analyzers.props`). CI's `linux-build` job runs every analyzer as an error on each pull request, and Release
builds always run them. `MOTIF_ANALYZERS=1` runs them locally and compiles again whatever was built without them.

The MCP assembly embeds the Contract and Commands documentation files through a staged copy under its `obj` directory
(`src/SIL.Motif.Mcp/RequestFieldDocs.targets`), so it compiles again only when their text or a public surface changes.

## What a filtered build runs

`build.ps1 -Project <names>` restores each named test project and `tools/SampleProjects`, then builds those that no compile stamp
covers in one `dotnet build`, through a solution filter over `Motif.sln` (`bin/.cache/build-targets.slnf`; the per-worktree lock
keeps two builds from writing it at once). If that build fails, none of its targets is stamped; the next build asks MSBuild about
all of them again. On a developer machine it uses two MSBuild nodes (`MOTIF_BUILD_NODES` wins; CI has no cap). Every build runs
with `DOTNET_TieredPGO=0` unless the caller set it.

## Waits and receipts

Motif's scripts do no admission. Whoever runs them does: `stile run --class normal -- pwsh ./build.ps1` and
`stile run --class normal -- pwsh ./test.ps1 ...` (`background` for repeat loops, `urgent` only for release blockers). `test.ps1` still waits for a
machine-wide test slot (`MOTIF_TEST_SLOTS` unchanged). On Windows, wrap the same way. Every restore and every build or test run appends a JSON line under
`<git common dir>/motif-build-receipts/` (`restore.jsonl`, `runs.jsonl`, each trimmed to its newest 1000 lines past 2000);
`pwsh tools/Get-BuildReceipts.ps1` prints the median and p90.
