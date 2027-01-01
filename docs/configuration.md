# Configuration

The call log (see [call-log.md](call-log.md)) keeps 30 days of daily files. `MOTIF_CALL_LOG` sets its folder, `off` or `full`.

The newest three Trial copies per project are retained for inspection and tracing; older copies and copies of
applied or discarded Proposals are removed, and a runner start removes orphan copies older than 24 hours. Active Trials
are protected.

Pruning removes this project's unreferenced invocation directories when their Assessments are removed or the
directories are older than 30 days. Directories whose ownership cannot be proven are kept, and prune reports their count, total size and parent path. Project grammar checks keep the two most recent Baselines, and Trial grammar checks keep the newest five rows per Proposal. Responses are compressed.

The worker root's retained Assessment sources (`assessment-sources`), runs (`assessment-runs`) and published Baselines (`baselines`) target 5 GiB together (with no configurable per-project cap; see Retention below), and `UserDataSweep` prunes unreferenced regular files (including transient `.tmp-` entries) as well as directories in `assessment-sources`. Each Assess, Trial, Apply and Baseline capture removes what it supersedes once its rows commit, and a release that a busy lease or a crash left pending is finished by the next Assess or Trial, and for Baselines also by a runner start; a pending Assessment-row release waits for the project's next Assess, Trial or Apply. A runner start also removes orphan run and source folders. `store prune` repairs anything else.

## Retention

A project's `.motif.toml` sets how many backups of each kind Motif keeps, oldest removed first:

```toml
[retention]
backups = 2
```

The default is 2 and the least is 1. It caps the `pre-upgrade-*` folders in `<project>.motif-backups` (the newest verified one is never removed, and `manual` and pre-restore folders are never touched). The machine store keeps the default. The worker root's runs, sources and Baselines target 5 GiB together; `store prune` reports the bytes kept and sets `userDataOverBudget` when they exceed it, and never refuses on size.

The optional `MOTIF_TRACE=1` JSONL trace rotates at 10 MiB, keeping the current file and one previous file
with a `.1` suffix. `MOTIF_TRACE_MAX_BYTES` selects another positive limit for each file; an individual line larger
than the limit is dropped. `MOTIF_TRACE_FILE` selects the path; otherwise the trace uses a per-user file in the
temporary folder. Multiple processes coordinate writes to the same path.

Motif stages the parser pinned in [`pangloss-release.json`](../pangloss-release.json). Set `MOTIF_PANGLOSS_EXE` to use a different executable. Evaluation data is pinned separately; fetch it with `pwsh ./evals/Get-TestGrammars.ps1` or set `MOTIF_TEST_GRAMMARS` to a checkout at the pin.

The documentation site consumes the Help export. With Node 22.12 or later, export it with `motif help --all --json`, set `MOTIF_HELP_EXPORT` to the export, then run `npm ci`, `npm test` and `npm run build` in `site/`.

## Motif settings

Every `MOTIF_*` variable that Motif reads through its settings registry. The table is generated from it and a test keeps the two in step; other variables are described where they apply.

<!-- motif-settings:begin -->
| Variable | For | What it does |
| --- | --- | --- |
| `MOTIF_AGENT` | operators | Names the agent a call is logged under and a Draft or Proposal is created by; it wins over the lane. |
| `MOTIF_ALLOWED_READ_ROOTS` | operators | Extra folders an agent may read files from (separated by the platform path separator, ';' on Windows and ':' on Unix), in addition to the project folder, the working directory and the allowed --out folders. |
| `MOTIF_CALL_LOG` | operators | Where the call log goes: off, a folder, full (adds argument values) or full:<folder>; by default under the runner root. |
| `MOTIF_DEVELOPER_COMMANDS` | operators | Set to 1 to enable developer-only commands. |
| `MOTIF_HOOK_CAPTURE` | operators | Set to 1 or true to opt in to local redacted post-tool hook capture inside .motif/hook-trace.jsonl. |
| `MOTIF_KEEP_AFFECTED_SCREEN` | operators | Set to 1 or true to keep each affected screen's scratch folder instead of deleting it. |
| `MOTIF_LANE` | operators | Names the lane a call is logged under and a Draft or Proposal is created by. |
| `MOTIF_MACHINE_SCOPE` | operators | Gives a process and its children their own lock files, PanGloss slots and update gate, so unrelated runs share none. It simulates a separate machine and is not for normal use. |
| `MOTIF_MEMORY_BUDGET` | operators | Replaces the 1 GB budget for the managed memory of a Motif process, for diagnosis: a size such as 2G or a byte count. It applies when a process starts; an already-running worker keeps its starting budget until stopped with `motif worker stop`, and launching with a different `MOTIF_MEMORY_BUDGET` prints a warning. On macOS arm64 the .NET 10 runtime ignores the limit after it is set, so there the budget is not enforced and every invocation that sets this variable prints a warning saying so. |
| `MOTIF_PANGLOSS_EXE` | operators | The pangloss executable to use in place of the one found beside Motif; set it when the parser lives somewhere unusual, or in CI. |
| `MOTIF_PARSER_BATCHES` | operators | How many whole-corpus parser runs the machine allows at once: 1 (the default) or 2. With 2 each gets half the batch memory ceiling, or the whole MOTIF_PARSER_MEMORY_LIMIT when that is set. Set it for every Motif process on the machine and restart running workers (motif worker stop); a process at 1, or an older build, needs both slots and may wait a long time while others run at 2. |
| `MOTIF_PARSER_MEMORY_LIMIT` | operators | The memory ceiling for one parser process: a size such as 4GiB, a byte count, or none. |
| `MOTIF_RECORD_STORE_WORKERS` | operators | Overrides how many threads the verified read and the history scan use: a positive integer, 1 meaning sequential. |
| `MOTIF_RUNNER_IDLE_SECONDS` | operators | How long a runner stays alive with nothing to do, in seconds; a kicked runner inherits it from its caller. |
| `MOTIF_RUNNER_MAX_JOBS` | operators | How many jobs one runner works at once; raise it only on a machine with room, lower it to 1 to run one at a time. |
| `MOTIF_RUNNER_NAMESPACE` | operators | Isolates a runner's owner lock from the developer's normal one and from other runs; evals and tests set it. |
| `MOTIF_RUNNER_START_LOG` | operators | The file a runner appends its start trace to; a launcher sets it, and an operator starting a runner by hand may too. |
| `MOTIF_SESSION` | operators | Names the session a CLI call is logged under. |
| `MOTIF_SLDR_ONLINE` | operators | Set to allow SLDR lookups over the network; by default a project open never goes online. |
| `MOTIF_TEMP_ROOT` | operators | The folder Motif puts its temporary files in, overriding the operating system's temporary folder. |
| `MOTIF_TRIAL_SCRATCH_ROOT` | operators | Relocates the private Trial copies, so two processes or installations never share a folder. |
| `MOTIF_USER_DATA_HOME` | operators | Moves Motif's per-user data folder (preferences, local Scripture state, caches and the default worker root); the installed assistant package stays fixed. |
| `MOTIF_WARM_PARSER` | operators | Set to 0 to keep Try a Word on the cold parser path in a long-lived host. |
| `MOTIF_WORKER_ROOT` | operators | Moves everything the runner owns (jobs, invocation records, scratch); an operator running two installations sets it. |
| `MOTIF_WRITING_SYSTEM_REPOSITORY_PATH` | operators | Selects the shared writing-system repository folder in place of the one FieldWorks keeps. |
<!-- motif-settings:end -->

### The `.motif-scratch` folder

On Linux, Motif may make a hidden folder named `.motif-scratch` beside a project's folder. It holds temporary copies of the project while a command runs, and is used only when a copy there costs no extra disk space and neither the temporary folder nor Motif's data folder can do that. Motif removes it afterwards; after a crash, a later command may remove what was left. You can delete it when Motif is not running. Do not edit the files in it: they are copies, and your changes are lost. Setting `MOTIF_TEMP_ROOT` stops Motif making it.

## The corpus is a Source

A project's corpus is its Sources of kind corpus or word-list (the "Motif Sources" list in the project, ADR 0024 D3), registered with `motif source add <id> --kind corpus --path <folder|file> [--origin <text>] [--licence <text>]` and applied. `grammar progress` measures them, and `query words` (also with `--pair`) and the `trial` siblings read them when `--in` (`--corpus-types` for siblings) is left out; `--in corpus:<path>` or `--in file:<words>` reads an unregistered file. A Source's path is relative to the project's `corpora` folder. With no Source and no flag, the refusal is `corpus.no-source` and its next step is `source add`. A `[corpus]` table in `<project>.motif.toml` is refused as unknown, with the same advice. Progress reads the saved measurements of their words on the current grammar, PanGloss build and work limit, and parses nothing. Its gold and negatives are the review word sets of `[gate] word-sets`, below.


## Parser word limit

`[parser] max-words` sets how many words a normal `query words`, `query entries --in` or `assess` run parses before leaving the rest marked `not-parsed`. It accepts a positive whole number or `"all"` (also written `all`) to parse every word; when unset it defaults to `1000` for `query words` and `assess`, while `trial` stays unlimited unless `[parser] max-words` or `--max-words` is set. `--max-words <N|all>` on `query words`, `query entries --in`, `assess` or `trial` overrides it for one run.

A query takes each word it can from the stored parse of earlier queries under the same grammar, parser build, parse limits and writing system, whatever their word lists were, and parses only the rest. Those words do not count against the limit, and `maxWords.reused` says how many there were. A later page (`--cursor`) parses nothing. Its cursor remembers the words the first page read, and the page is refused when they have changed since: start again without `--cursor`. A grammar read only in part stores nothing, so it has no later page; raise `--limit` or write the rows with `--out`. A word the work limit stopped is reused and stays `capped`; a word stopped by time or memory, or left unanswered, is parsed again. Under `--vs` the words compared are chosen as before.

A word list the call names with `--in file:<words>` is parsed completely, whatever the project sets; only the call's own `--max-words` cuts it. A Guide claim (`guide check --claims`) also parses every word of its block.

A query answer that was cut starts with `partial` (in text, the first line), such as `1,000 of 15,627 words parsed; no totals. For all: --max-words all`. It holds no `total`, `totals` or other count of types and tokens over the whole list, and `query entries --in` leaves out each allomorph's `attested` counts. With `--group`, `partial` also says that group counts may cover parsed words only; an expectations block says its counts cover parsed words only. Over MCP, `partial` names `max_words`. `query entries --max-words` without `--in` is refused.

```toml
[parser]
max-words = 1000
```

Explicitly named words (`--words`, `--where form is/in ...`, declared gate words, negatives) are always parsed even when there are more of them than the limit. Words settled without a full parse (such as screen `no` or valid cached rows) cost nothing. A limited `assess` run leaves unparsed words as `not-parsed` and never replaces a full Coverage Assessment. A limited `trial` is never green (`unmeasured`) and is refused by Apply (`apply.trial-limited`).

## Refuse a guess spelled like a listed stem

With this setting on, PanGloss does not guess an unknown root that is spelled like a stem the lexicon already lists, so a wrong form of a known word is not taken for a name. A word left with no other reading then has none. The match is case-sensitive: with only `lumi` listed, a guess `Lumi` is not refused, so a name spelled like a common word but capitalised still gets through. FieldWorks itself does not refuse these guesses, so its own parser can show readings that Motif does not.

```toml
[parser]
refuse-listed-stem-guesses = true
```

It is off by default. A person turns it on or off by editing `<project>.motif.toml`; no Motif command writes it, Motif never writes it into the FieldWorks project, and agents never edit it. `config show` reports it. It has no effect when the project's root guessing is off.

Every parse Motif starts uses it, and answers saved with one value are never used with the other: after a change the words are parsed again, and a Trial made before the change does not stand for an Apply after it. While it is on, an Affected Set is the whole word list, because no screen applies the setting, and `why-not` runs without it and says so. When a guess is refused, `query words` (`+parse`) and `check` show the refused guessed stem form(s) (`refusedListedStemGuesses`), and `trace` includes the full `refusedListedStemGuesses` record with the matched listed stem.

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

This reuses the existing `[gain-gate] mode` (`off`, `advisory`, `hold`) and `min-attested-per-object` (default 1.5), plus `[parsimony] block-on` (default empty). These policies are frozen alongside the declaration and required sets' membership, expectation and source digests. A held gain, opted-in Parsimony hold, new second reading on an approved word, missing required evidence, or unexpected loss prevents green. A second-reading hold is resolved by declaring the word with `--expect-gold-doubled`, on the Trial or afterwards with `proposal trial --refresh-report`, or by a fresh Trial after independent approval. `--expect-loss`, `--expect-gold-doubled` and `--expect-capped` each excuse only the words named. Ordinary Readiness and a person's Apply retain their separate contracts (ADR 0021 and ADR 0022).

Autonomous Apply checks the current declaration and source digests, the newest Trial's revision and Baseline, and the loaded live semantic project state and writing-system file contents under the Apply lease. Changed external state refuses with `apply.trial-gate`; capture a new Baseline and Trial before retrying. Reports without retained compact gate facts are unmeasured; `proposal trial --refresh-report` rebuilds from retained SQLite delta-overlay Assessments and shared inputs when available, otherwise rerun the Trial.

## Agents

`<project>.motif.toml` may grant agents one thing a person decides:

```toml
[agents]
may-remove-unknown-author = true
```

An unknown-author change is a pending change whose author Motif cannot tell. By default an agent removes only a pending change an agent staged. With this grant on, an agent may also remove unknown-author changes; a change a person staged still needs a person. Agents never edit the `[agents]` section; only a person does. Each time an agent uses the grant, the Proposal's Conversation gets a Motif-written note naming the grant, its value and the removed change ids. See `config show` and `remove-pending-change`.
