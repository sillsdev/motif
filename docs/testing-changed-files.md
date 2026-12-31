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

Under a worker wrapper: `mrun <worktree> test -- pwsh ./test.ps1`, then `pwsh ./build.ps1 -Force` for the final build of every gate.

## What is selected

- every test class declared in a changed or added test file, untracked files included;
- `FooTests` for a changed source file `Foo.cs` (or `Foo.Part.cs`), by name alone;
- core-stem sibling `*<Core>*Tests` when stripping one trailing role suffix from `Foo` leaves 8+ characters;
- all of `SIL.Motif.Tests.Contract` when any file under `src/SIL.Motif.Contract/` changes;
- the smoke and cross-cutting guard set, `tests/test-smoke-classes.txt`;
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
`-RunShard` and a `-Project` list or `-Filter` selection recorded above 1000 test-seconds, before it locks or builds anything.
When `CI` lifts this it says so. These still run:

- `-AllHere "<reason>"`: the refused selection (alone, everything), with the reason printed and recorded in the run receipt;
- `-Project <names> -Filter <expression>` when the matched classes are recorded at 1000 test-seconds or less
  (`tests/test-shard-weights.json`), or the filter cannot be counted (the run says so);
- `-Project <names>` (with `-All` or `-RunShard` too) when the named projects are recorded at 1000 test-seconds or less together
  (`tests/test-project-seconds.json`);
- `-Quarantined`, and `-PlanShards`, which runs nothing.

## What a pull request runs

CI plans a draft pull request with `test.ps1 -PullRequestBase <base sha>`: the selection above, uncapped. It takes one shard, or
two for a large selection, one process per test project. High-blast-radius changes (`Get-MotifFullSuiteReason` in
`tools/MotifChangedTests.psm1`: `Directory.Build.*`, `pangloss-release.json`, `tests/SIL.Motif.Tests.Support/`, store
schema/carry files, and paths containing `SchemaVersion` or `StoreMigrations`) escalate to the full suite automatically.
The label `full-tests` also asks for the full suite; a label added after the push takes effect on the next push or
"Re-run all jobs".

Ready-for-review (non-draft) pull requests run the full 6-shard Linux suite instead, and marking a draft pull request ready
(`ready_for_review`) re-triggers CI so cross-shard failures are caught before entering the merge queue.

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

## Worktrees

Work in a few long-lived worktrees and switch branches: a switch recompiles only what differs. A new worktree builds cold
once.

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

## The compiler server

A build compiles through one compiler server, which halves the CPU of a build that recompiles many projects. A developer's
Debug build leaves it running for ten minutes, so the next edit does not pay the compiler's cold start again. It holds
0.7 to 1.4 GB while it runs. CI, a Release build and a machine short of memory stop it with the build.
[docs/build-and-test.md](build-and-test.md) gives the rules.

## Waits and receipts

Motif's scripts do no admission. Whoever runs them does: `stile run --class normal -- pwsh ./build.ps1` and
`stile run --class normal -- pwsh ./test.ps1 ...` (`background` for repeat loops, `urgent` only for release blockers). `test.ps1` still waits for a
machine-wide test slot (`MOTIF_TEST_SLOTS` unchanged). On Windows, wrap the same way. Every restore and every build or test run appends a JSON line under
`<git common dir>/motif-build-receipts/` (`restore.jsonl`, `runs.jsonl`, each trimmed to its newest 20,000 lines past 22,000);
`pwsh tools/Get-BuildReceipts.ps1` prints the median and p90. A `runs.jsonl` line's `compiled` is the number of projects the run compiled (per target framework; 0 when nothing needed it), and is absent when the run failed or did not get that far. It leaves out `textediting/` and the hygiene tools, which have their own `Directory.Build.targets`.
