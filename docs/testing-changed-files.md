# Which tests `./test.ps1` runs

A bare `./test.ps1` builds, then runs a small set of test classes picked from the diff by name; `-Changed` is the same
behaviour spelled out, and a CI pull request runs the same set. `./test.ps1 -All` is the full gate: CI, the merge queue and
release validation pass it (or shard flags) explicitly, and a developer machine does not run it (below).

## Use

```
./test.ps1                            # the selection (diff from the merge-base with origin/main to the working tree)
./test.ps1 -Explain                   # print the selection and the reasons; build and run nothing
./test.ps1 -Base <ref>                # diff from the merge-base with another ref
./test.ps1 -All                       # everything: the merge gate, run by CI (refused elsewhere)
./test.ps1 -AllHere "<reason>"        # everything on this machine anyway
```

Under a worker wrapper: `mrun <worktree> test -- pwsh ./test.ps1`, then `MRUN_STRICT=1 pwsh ./build.ps1` for the final strict build.

## What is selected

- every test class declared in a changed or added test file, untracked files included;
- `FooTests` for a changed source file `Foo.cs` (or `Foo.Part.cs`), by name alone;
- the smoke set, `tests/test-smoke-classes.txt`;
- the tooling tests, when a file under `tools/`, `.stile/` or `.github/workflows/`, or any PowerShell or shell script, changed.

Each selected class is printed with its recorded seconds and why it was selected. The selected classes reach each test host
through `MOTIF_TEST_CLASS_SELECTION`, a file of class names, so no long `--filter` is built. Levels are all of them, as in
`-All`; only the classes differ.

The set is small on purpose and misses failures, among them everything a change reaches under another name: the merge
queue's full suite, once per change, is the gate.

## When you must pass `-All`

On a developer machine, never without `-AllHere`: full runs belong to CI.

CI tests every pull-request push that reaches code, drafts included, and the merge queue runs the full suite. Locally, run
the test classes you changed, the closest related ones and `./build.ps1 -HygieneOnly`, then push a draft pull request. It
may land, through the merge queue only, once it is reviewed and every check that ran on its exact head commit is green.

Outside CI (the environment variable `CI` is not `true`, `1` or `yes`), `test.ps1` refuses `-All`,
`-RunShard` and a `-Project` list recorded above 1000 test-seconds, before it locks or builds anything.
When `CI` lifts this it says so. These still run:

- `-AllHere "<reason>"`: the refused selection (alone, everything), with the reason printed and recorded in the run receipt;
- `-Project <names> -Filter <expression>`, with or without `-All`: a filtered run is not a full suite;
- `-Project <names>` (with `-All` or `-RunShard` too) when the named projects are recorded at 1000 test-seconds or less together
  (`tests/test-project-seconds.json`);
- `-Quarantined`, and `-PlanShards`, which runs nothing.

## What a pull request runs

CI plans a pull request with `test.ps1 -PullRequestBase <base sha>`: the selection above, uncapped. It takes one shard, or
two for a large selection, one process per test project. The label `full-tests` asks for the full suite instead: use it for
a risky change such as the store schema, a shared test helper or the test framework. Nothing selects the full suite by
itself. A label added after the push takes effect on the next push or "Re-run all jobs".

When a merge-queue shard fails a class the pull-request set leaves out, the shard's step summary has one line,
`Pull-request selection miss: <classes> ...`, so the miss rate can be counted.

## The local cap

Outside CI, a selection above 1000 recorded test-seconds is cut. Every test class declared in a changed or added test file
runs, with its nested classes, even above the cap. Then the classes named after changed sources, then the smoke set, each
one that still fits. A class's seconds come from `tests/test-shard-weights.json`; a class not in it counts 10.

A capped run is not a full check. It says `NOT A FULL CHECK` with the number of classes and seconds left out, after the
selection and again with the result, lists the left-out names in `bin/<Configuration>/test-results/left-out-classes.txt`,
and records `capped` with `fullCheck: false` in its run receipt. Its exit code says only that what ran passed; the merge
gate is CI on the pull request and the merge queue.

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
