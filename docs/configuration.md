# Configuration

The call log (see [call-log.md](call-log.md)) keeps 30 days of daily files. `MOTIF_CALL_LOG` sets its folder, `off` or `full`.

The newest three Trial copies per project are retained for inspection and tracing; older copies and copies of
applied or discarded Proposals are removed, and a runner start removes orphan copies older than 24 hours. Active Trials
are protected.

Pruning removes this project's unreferenced invocation directories when their Assessments are removed or the
directories are older than 30 days. Directories whose ownership cannot be proven are kept, and prune reports their count, total size and parent path. Project grammar checks keep the two most recent Baselines, and Trial grammar checks keep the newest five rows per Proposal. Responses are compressed.

The worker root's retained Assessment sources (`assessment-sources`), runs (`assessment-runs`) and published Baselines (`baselines`) have no size budget and no settings. Each Assess, Trial, Apply and Baseline capture removes what it supersedes once its rows commit, and a release that a busy lease or a crash left pending is finished by the next Assess or Trial, and for Baselines also by a runner start; a pending Assessment-row release waits for the project's next Assess, Trial or Apply. A runner start also removes orphan run and source folders. `store prune` repairs anything else.

## Retention

A project's `.motif.toml` sets how many backups of each kind Motif keeps, oldest removed first:

```toml
[retention]
backups = 2
```

The default is 2 and the least is 1. It caps the `pre-upgrade-*` folders in `<project>.motif-backups` (the newest verified one is never removed, and `manual` and pre-restore folders are never touched). The machine store keeps the default. The worker root's runs, sources and Baselines target 5 GiB together; `store prune` reports the bytes kept and sets `userDataOverBudget` when they exceed it, and never refuses on size.

Each published Baseline and retained Assessment source records the projects that use it in `entry-owners/` under the worker root, so a project that is gone or unreadable keeps only its own entries; an entry with no complete record keeps the old rule, that any missing or unreadable project keeps it. A Baseline or source that a Receipt or a closed Proposal's record merely cites is released when nothing live names it: only an open Proposal, a Trial or other job still in the store, a Report, or the current Baseline holds one. An Apply, and a Baseline capture, release the Baselines the project published earlier on that rule at once. `store prune` also reports, for each folder beside the project's store (`trial-exports`, `review-evidence`, `review-inputs`, `review-before`, `review-readings` and `job-inputs`), the files and bytes it holds and the bytes nothing references that it frees (`projectFolders`).

The optional `MOTIF_TRACE=1` JSONL trace rotates at 10 MiB, keeping the current file and one previous file
with a `.1` suffix. `MOTIF_TRACE_MAX_BYTES` selects another positive limit for each file; an individual line larger
than the limit is dropped. `MOTIF_TRACE_FILE` selects the path; otherwise the trace uses a per-user file in the
temporary folder. Multiple processes coordinate writes to the same path.

With `MOTIF_DEVELOPER_COMMANDS=1` set, start the app with `--text-editor-preview` to open a developer-only window that shows the SIL.TextEditing field with sample text.

Motif stages the parser pinned in [`pangloss-release.json`](../pangloss-release.json). Set `MOTIF_PANGLOSS_EXE` to use a different executable. Evaluation data is pinned separately; fetch it with `pwsh ./evals/Get-TestGrammars.ps1` or set `MOTIF_TEST_GRAMMARS` to a checkout at the pin.

The documentation site consumes the Help export. With Node 22.12 or later, export it with `motif help --all --json`, set `MOTIF_HELP_EXPORT` to the export, then run `npm ci`, `npm test` and `npm run build` in `site/`.

## Motif settings

Every `MOTIF_*` variable that Motif reads through its settings registry. The table is generated from it and a test keeps the two in step; other variables are described where they apply.

<!-- motif-settings:begin -->
| Variable | For | What it does |
| --- | --- | --- |
| `MOTIF_DEVELOPER_COMMANDS` | operators | Set to 1 to enable developer-only commands. |
| `MOTIF_KEEP_AFFECTED_SCREEN` | operators | Set to 1 or true to keep each affected screen's scratch folder instead of deleting it. |
| `MOTIF_MACHINE_SCOPE` | operators | Gives a process and its children their own lock files, PanGloss slots and update gate, so unrelated runs share none. It simulates a separate machine and is not for normal use. |
| `MOTIF_MEMORY_BUDGET` | operators | Replaces the 1 GB budget for the managed memory of a Motif process, for diagnosis: a size such as 2G or a byte count. On macOS arm64 the .NET 10 runtime ignores the limit after it is set, so there the budget is not enforced and every invocation that sets this variable prints a warning saying so. |
| `MOTIF_PARSER_MEMORY_LIMIT` | operators | The memory ceiling for one parser process: a size such as 4GiB, a percentage, or none. |
| `MOTIF_RECORD_STORE_WORKERS` | operators | Overrides how many threads the verified read and the history scan use: a positive integer, 1 meaning sequential. |
| `MOTIF_RUNNER_START_LOG` | operators | The file a runner appends its start trace to; a launcher sets it, and an operator starting a runner by hand may too. |
| `MOTIF_SESSION` | operators | Names the session a CLI call is logged under. |
| `MOTIF_SLDR_ONLINE` | operators | Set to allow SLDR lookups over the network; by default a project open never goes online. |
| `MOTIF_TRIAL_SCRATCH_ROOT` | operators | Relocates the private Trial copies, so two processes or installations never share a folder. |
| `MOTIF_WARM_PARSER` | operators | Set to 0 to keep Try a Word on the cold parser path in a long-lived host. |
| `MOTIF_WORKER_ROOT` | operators | Moves everything the runner owns (jobs, invocation records, scratch); an operator running two installations sets it. |
| `MOTIF_WRITING_SYSTEM_REPOSITORY_PATH` | operators | Selects the shared writing-system repository folder in place of the one FieldWorks keeps. |
| `MOTIF_TEST_BUSY_PARSER_REFUSAL_CLEAR_FOR` | tests | A project path whose parser-refusal clear fails as a locked database does. |
| `MOTIF_TEST_BUSY_RECEIPT_WRITE_FOR` | tests | A project path whose receipt write fails as a locked database does. |
| `MOTIF_TEST_DISPOSED_IN_APPLY_FOR` | tests | A project path whose cache is disposed in the middle of Apply. |
| `MOTIF_TEST_FAIL_AFTER_RECEIPT_FOR` | tests | A project path whose Apply fails after its receipt is written. |
| `MOTIF_TEST_FAIL_BIND_FOR` | tests | A project path whose Apply bind fails. |
| `MOTIF_TEST_FAIL_CACHE_DISPOSE_FOR` | tests | A project path whose cache disposal fails after Apply. |
| `MOTIF_TEST_FAIL_LIVE_APPLY_WRITING_SYSTEM_FOR` | tests | A project path whose live Apply fails to load a writing system. |
| `MOTIF_TEST_FAIL_RECEIPT_WRITE_FOR` | tests | A project path whose receipt write fails. |
| `MOTIF_TEST_FAIL_WRITING_SYSTEM_FOR` | tests | A .fwdata file name whose every open fails as a missing writing system does. |
| `MOTIF_TEST_HOLD_APPLY_LEASE_FOR` | tests | A project path whose Apply holds the lease forever, so a test can kill it. |
| `MOTIF_TEST_HOLD_PROJECT_FILE_FOR` | tests | A project file path whose every open fails as a file another process holds does. |
| `MOTIF_TEST_SLDR_CACHE_PATH` | tests | Points a process's SLDR cache at a private folder instead of the machine-wide one. |
| `MOTIF_TEST_SOURCE_INDEX_READ_MARKER` | tests | A marker file path that holds the source-index read open until the test releases it. |
| `MOTIF_TEST_STORAGE_UNAVAILABLE_FOR` | tests | A store path whose metadata read fails as a storage outage does. |
| `MOTIF_TEST_SUPPRESS_KICK` | tests | Starts no background runner after a command; a test that starts and manages its own runner sets it. |
| `MOTIF_TEST_WORKER_EXE` | tests | The runner executable to start in place of the one beside the CLI. |
<!-- motif-settings:end -->

## The corpus is a Source

A project's corpus is its Sources of kind corpus or word-list (the "Motif Sources" list in the project, ADR 0024 D3), registered with `motif source add <id> --kind corpus --path <folder|file> [--origin <text>] [--licence <text>]` and applied. `grammar progress` measures them, and `query words` (also with `--pair`) and the `trial` siblings read them when `--in` (`--corpus-types` for siblings) is left out; `--in corpus:<path>` or `--in file:<words>` reads an unregistered file. A Source's path is relative to the project's `corpora` folder. With no Source and no flag, the refusal is `corpus.no-source` and its next step is `source add`. A `[corpus]` table in `<project>.motif.toml` is refused as unknown, with the same advice. Progress reads the parse index that `query corpus forms` stored for the current grammar and builds none. Its gold and negatives are the review word sets of `[gate] word-sets`, below.


## Trial canary

`[trial] canary = 200` sets how many words from outside the Affected Set a Trial also parses, chosen by a seed from the Proposal's revision and the Baseline. Any change in one is a `canary-changed` Alert, shown in the receipt and the Trial's alerts; it blocks an autonomous Apply only once the autonomous gate reads the alert table. `0` measures none; a negative value is refused.

```toml
[trial]
canary = 200
```

## Project-declared Autonomous Apply gate

`<project>.motif.toml` beside the project declares the word sets that must be completely measured by a Trial before Autonomous Apply:

```toml
[gate]
word-sets = ["gold"]

[[review-word-set]]
id = "gold"
name = "Gold words"
role = "regression"
selection = "Gold words"
```

Save the named Selection first. A review word-set JSONL manifest is an alternative: replace `selection` with `manifest = "gold.jsonl"`, resolved relative to the TOML file. A gate needs at least one distinct declared set. No declaration means `apply.gate-undeclared`, with the exact TOML to add in the refusal. 

This reuses the existing `[gain-gate] mode` (`off`, `advisory`, `hold`) and `min-attested-per-object` (default 1.5), plus `[parsimony] block-on` (default empty). These policies are frozen alongside the declaration and required sets' membership, expectation and source digests. A held gain, opted-in Parsimony hold, new second reading on an approved word, missing required evidence, or unexpected loss prevents green. A fresh Trial after independent approval resolves a second-reading hold; `--expect-loss` only excuses named intended losses. Ordinary Readiness and a person's Apply retain their separate contracts (ADR 0021 and ADR 0022).

Autonomous Apply checks the current declaration and source digests, the newest Trial's revision and Baseline, and the loaded live semantic project state and writing-system file contents under the Apply lease. Changed external state refuses with `apply.trial-gate`; capture a new Baseline and Trial before retrying. Reports without retained compact gate facts are unmeasured; `proposal trial --refresh-report` rebuilds from exact retained inputs when available, otherwise rerun the Trial.

## Agents

`<project>.motif.toml` may grant agents one thing a person decides:

```toml
[agents]
may-remove-unknown-author = true
```

An unknown-author change is a pending change whose author Motif cannot tell. By default an agent removes only a pending change an agent staged. With this grant on, an agent may also remove unknown-author changes; a change a person staged still needs a person. Agents never edit the `[agents]` section; only a person does. Each time an agent uses the grant, the Proposal's Conversation gets a Motif-written note naming the grant, its value and the removed change ids. See `config show` and `remove-pending-change`.
