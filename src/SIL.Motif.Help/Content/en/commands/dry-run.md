# Dry Run a Proposal

Queues a Dry Run of a Draft or finalized Proposal on a throwaway copy of its Baseline. Its effects are bound to that content and project state. Read the summary, revise the Draft when needed, then Trial it before Finalize. When a paragraph is edited, a word choice lost in a segment that stays is listed under `analysis/stText/lostWordChoices`, and every removed text tag, chart cell, marker and row under `removedTextTags` and `removedChartCells`, with a `dry-run.removed-word-work` warning. Tags and cells that stay but read differently are under `changedTextTags` and `changedChartCells`, without a warning. The terminal shows at most 10 of each per text; `--json` has all of them. A change that removes every sentence of a paragraph while a tag or chart cell runs across two of them is refused as `text.tag-blocks-change`.

The command does the work itself and always waits for the result, so no option is needed for that and nothing is left running. Ctrl+C, SIGTERM or a closed terminal stops it and records the Dry Run as cancelled.

Motif prints operation counts by kind, the number of effects, warnings and the Baseline's semantic project hash when available. It writes the complete effects list under the project's worker-root `artifacts/effects` folder. Add `--effects` to print that list in the terminal too. `--json` keeps the full `operations` and `effects` arrays and adds an `effectsSummary` object. When entry merges keep equal-text forms apart, `effectsSummary.keptApart` gives the `count`, `pairsOmitted` and the first 10 `pairs` (entries, shared text, form ids and the fields that `differ`), and a `dry-run.kept-apart` warning names each such merge. The baseline note names at most 5 target ids and counts the rest. When an edit of paragraph text removes segments, the effects list names each one under `analysis/stTxtPara/removedSegments`, and a `dry-run.removed-segment-work` warning says how many of them hold a translation, note or chosen analysis that the paragraph loses; segments that stay are not listed, even where a word choice in them changes.

## Usage

```text
motif dry-run --project <fwdata> <proposalId> [--effects] [--json]
```

After Motif's own Apply, the next Dry Run captures a new Baseline by itself, so no step is needed. After a save made outside Motif, such as one from FieldWorks, a Dry Run is refused with `change.refresh-required` until you capture a new Baseline with `motif baseline capture`. The evidence it would give is otherwise about a project that no longer exists.
