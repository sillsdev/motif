# Dry Run a Proposal

Queues a Dry Run of a Draft or finalized Proposal on a throwaway copy of its Baseline. Its effects are bound to that content and project state. Read the summary, revise the Draft when needed, then Trial it before Finalize. When a paragraph is edited, a word choice lost in a segment that stays is listed under `analysis/stText/lostWordChoices`, and every removed text tag, chart cell, marker and row under `removedTextTags` and `removedChartCells`, with a `dry-run.removed-word-work` warning. Tags and cells that stay but read differently are under `changedTextTags` and `changedChartCells`, without a warning. The terminal shows at most 10 of each per text; `--json` has all of them. A change that removes every sentence of a paragraph while a tag or chart cell runs across two of them is refused as `text.tag-blocks-change`.

With `--wait`, Motif prints operation counts by kind, the number of effects, warnings and the Baseline's semantic project hash when available. It writes the complete effects list under the project's worker-root `artifacts/effects` folder. Add `--effects` to print that list in the terminal too. `--json` keeps the full `operations` and `effects` arrays and adds an `effectsSummary` object. When entry merges keep equal-text forms apart, `effectsSummary.keptApart` gives the `count`, `pairsOmitted` and the first 10 `pairs` (entries, shared text, form ids and the fields that `differ`), and a `dry-run.kept-apart` warning names each such merge. The baseline note names at most 5 target ids and counts the rest. When an edit of paragraph text removes segments, the effects list names each one under `analysis/stTxtPara/removedSegments`, and a `dry-run.removed-segment-work` warning says how many of them hold a translation, note or chosen analysis that the paragraph loses; segments that stay are not listed, even where a word choice in them changes.

## Usage

```text
motif dry-run --project <fwdata> <proposalId> --wait [--wait-terminal] [--wait-timeout-ms <ms>] [--effects] [--json]
```

After Motif's own Apply, the next Dry Run captures a new Baseline by itself, so no step is needed. After a save made outside Motif, such as one from FieldWorks, a Dry Run is refused with `change.refresh-required` until you capture a new Baseline with `motif baseline capture`. The evidence it would give is otherwise about a project that no longer exists.

Add `--wait-terminal` to cancel this Dry Run at the wait limit or on Ctrl+C. Motif allows up to eight more seconds to record cancellation and confirm cleanup. The refusal includes the job ID, the last observed status and whether cleanup was confirmed.

With an ordinary wait, poll a job that is still running with `motif jobs show <jobId> --project <fwdata> --json`, using the returned job id. See [jobs show](cmd:jobs%20show).


The summary shows at most ten warnings, each limited to 240 characters, with total and omitted counts. Complete warnings remain in the effects list. Effects files expire after seven days; a per-project 64 MiB budget may remove files older than one day sooner.

## Foreground-only

`--no-background` (MCP `no_background`) needs `--wait`. The Dry Run itself runs on the job runner, and nothing commits after the command returns.

The default wait is 120 seconds (`--wait-timeout-ms 120000`). When it expires the job keeps running, and the command exits with code 3 and the `job.wait-timeout` refusal, which is not a failed Dry Run: its `jobId` fact names the job, and `motif jobs wait <jobId> --project <fwdata> --wait-timeout-ms <ms>` resumes the wait.
