# ADR 0046 — Motif builds grammars; PanGloss diagnoses the parser

**Status:** Accepted, 2026-12-15 (owner grill, epic below). D2 and D3 are one case of the boundary in [ADR 0049](0049-deployable-tech-lives-in-pangloss-and-grammar-building-lives-in-motif.md).

## Context

Grammar lanes are paused while Vern and grammar deployment move ahead. Over the grammar program, Motif grew a
second job: finding out why PanGloss was slow or wrong. That brought per-rule and per-morpheme timing, a stats verb,
stats sidecars, several overlapping reports, a warm session pool with slots, a step-by-step store migration engine,
and memory blow-ups (24 GB in review and Apply, about 50 GB in `query affected`) that were found only when a lane hit
them. PanGloss already answers the parser questions itself (`pangloss stats --group word|object|allomorph|morpheme`,
`ruleCosts` on parse and serve).

Motif's job is building grammars. It keeps a full grammar-building surface and drops the parser-diagnosis surface.

## Decisions

### D1. Two numbers per word, nothing more

Each parsed word keeps its **Parser work** and **Parse time**. Motif stores no other timing or cost: no per-rule,
per-morpheme or per-object cost, no engine size, no `--stats` sidecars. The `stats` verb and `query timing` are
removed.

### D2. Parser diagnosis belongs to PanGloss

To find out why the parser is slow or misbehaving, a person or agent hands PanGloss the grammar and the **Proposal**
with a short informal report. Motif builds no diagnosis bundle and keeps no deeper statistics.

### D3. Why a word does not parse is grammar-building

Explaining a failed or wrong parse (rules tried, where it stopped, which environment blocked it) stays complete. A
parse that differs between FieldWorks and PanGloss is shown as a difference; a PanGloss correctness bug goes to
PanGloss as an issue. What is cut is speed and process: timing, work breakdowns beyond the one number, serve, pool,
slot and queue state.

### D4. One Proposal report

`proposal report` is the only report, as JSON or Markdown, for people and agents. It holds the grammar change, the
latest Trial's words gained, lost and changed, the parser-work line (the total plus up to `--words N` examples before
and after), open warnings, and an optional Parsimony section. The Trial review report, `report --kind`, `compare` and
`proposal review` are removed, with no aliases.

### D5. Three Assessment kinds

Coverage (each word's parses with its two numbers; formerly ParseTime), Correctness and Phonology examples.
ObjectTiming, EngineSize, Completion and Difference are removed.

### D6. Every upgrade keeps what a person or agent wrote and drops only what Motif recomputes

An upgrade makes a fresh store and copies, by column name from one list of tables, everything a person or agent wrote:
Proposals (with their Drafts, Comments, pictures and rationale revisions), Receipts, the Backlog, the Hypothesis ledger,
word opinions, review marks, word type dispositions, Requests, named selections, phonology example sets, relocations,
the store id and the setup-skipped mark. Trials, Assessments, Baselines, jobs, caches and indexes are the CI runs: they
are dropped and rebuilt when needed. A carried row whose Trial or Assessment is gone stays, and its reader reports "no
Trial yet". A table is on the carried list or the recomputable list, and a test fails for a table on neither. A row that
cannot be carried refuses the upgrade, names the table and leaves the old store untouched. The old store is always kept: moved
aside into a `pre-upgrade` folder (ADR 0023 D7), which `motif store restore` takes, so a wrong class loses nothing for good. The step-by-step migration
engine is removed. Apply restore points are FieldWorks project copies, not store rows, and are left to the normal prune.

### D7. Memory budget

Every Motif process may use 1 GB of managed memory (a GC hard limit) on top of its first open of each project, keyed by
the project's full normalised path; native memory (SQLite, ICU, LibLCM, PanGloss children) is not counted. First opens
run one at a time, each outside the budget, and raise it by the heap they added. A project file under 4 MiB is not
measured, because measuring forces full garbage collections: it raises the budget by 4 MiB plus four times its size, and
by 32 MiB more when it is the process's first open. Opening the same project again counts
against the budget, so a copy at the same path that is never retired is caught; a copy at another path is a new project.
Going over ends the command with a refusal naming the command, the operation and the managed memory in use against the
budget: never a silent kill, except an out-of-memory failure on a background thread or swallowed by a broad catch,
which the runtime ends as it always did. Per-word data is streamed, never read as a whole set. PanGloss parses
fast enough that rerunning cached Trials beats migrating or writing redundant full-corpus SSD sidecars: Trial
publication discards unchanged ordinary words in memory, stores `Assessments` as `BaseAssessmentId` delta-overlays
and `ReviewReports` sparsely in SQLite without `*.review-evidence/`, `*.review-readings/`, or `*.trial-exports/`
sidecars, shares content-addressed `*.review-inputs/`, and applies zero migration for cached Trial tables. CI tests
run a large corpus through Trial review, the Affected Set and the parse index inside a process with a small
`MOTIF_MEMORY_BUDGET` that a whole-set read would exceed. Measured 2026-12-15 on tam: normal commands peak under 300 MB.

### D8. One warm PanGloss session per open project

A cold PanGloss start costs 4-9 s (measured on tam), so single-word work keeps one warm session per open project. It
closes after 10 minutes idle (the common default for compiler servers, VBCSCompiler and sccache). One caller uses it
at a time; others wait their turn, with no slots or queue. The parser-work limit travels with each request. Batch
work never uses it: screen first, then parse the chosen list in one cold batch. The keyed pool, its slots and its
sweep are removed.

### D9. Limits

Only the parser work limit, plus one fixed wall-clock stop for a hang.

### D10. Tests go with the code

When a feature is removed, its tests, fixtures, test helpers and test-only hooks are removed in the same change. A
test is never kept alive by recreating the removed thing in test code. Fixtures a test needs are provided by
`test.ps1`, or the test skips with a reason.

### D11. Also removed

`hypothesis` (superseding ADR 0011, once the grammar skills are rewritten), the GUI App (tagged `gui-paused-2026-12`), and help
pages that no call log ever reached, after triage. Motif bumps its PanGloss pin only when a grammar lane needs a fix
or a contract change forces it; it does not track releases.

## Consequences

- ADR 0011 is superseded when `hypothesis` goes (#1684); the Backlog ADR is deleted and its Backlog rules live on in ADR 0047 D7 to D12. ADRs 0001, 0019, 0020, 0022, 0023 and 0034 are edited by the slice that changes
  what they decide.
- Agents lose Motif's timing views; `pangloss stats` and `ruleCosts` answer the same questions from PanGloss.
- An upgrade loses Trials and Baselines but keeps everything a person or agent wrote; the first Trial after an upgrade rebuilds a Baseline.
