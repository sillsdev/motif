# Review grammar parsimony

`parsimony` queues an advisory review of the project's current Baseline. Select a registered check with `--measure` (it defaults to `P-adhoc-duplicate`), or pass `--measure all` to run every check this build supports in one job, which stores one Report per measure; each Report records the measure's findings and full eligibility counts. Pass a completed Dry Run job id with `--dry-run` to compare the same measure before and after an exact Proposal on a private project copy.

## When to use it

A Grammar-group check (or `--measure all`) captures a Baseline first when none is current, as `--group` does; it never refreshes an existing one. Text and Parser-tier checks need a Baseline already. Creating the Report requires PanGloss to import the Baseline and write grammar facts; `--wait` answers with the Report.

## Minimal CLI path

Capture the saved project state, then create a Parsimony Report from that Baseline. Replace `<fwdata>` with the project file path.

```powershell
motif baseline capture --project "<fwdata>" --json
motif parsimony --project "<fwdata>" --measure P-adhoc-duplicate --evidence-scope project-approved --wait --json
```

To compare a Proposal, run `dry-run --wait` first, then pass its job id:

```powershell
motif parsimony --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --dry-run <job-id> --wait --json
```

The candidate Report records the same frozen Baseline source, Proposal revision, prerequisite revisions, and published Dry Run effects. Motif rebuilds the before and after evidence from their own project states and saves only the private candidate copy. A Dry Run without the required frozen evidence is refused with instructions to rerun it.

For a Baseline Report the default evidence scope is the project's saved Default Selection; add `--evidence-scope project-approved` to use every wordform with an Approved or Disapproved analysis. With `--dry-run` the default is `project-approved`, and `--evidence-scope default-selection` needs the Dry Run's own Baseline to be current. Typed words in a Default Selection keep no FieldWorks identity. Omit `--wait` to receive the queued job id, or use `--wait-timeout-ms` to set the wait bound.

Parser-tier measures use only Coverage Assessments you name with `--assessment <id>`. Repeat the flag to supply more than one. Each Assessment must name the exact source and PanGloss executable used for the Report. Without an Assessment, a parser-tier measure reports `not-run`; a missing morphology sidecar reports `not-available`. A capped, timed-out, invalid, or unattributable case cannot establish a completed result.

For example, after `assess --json`, select its Coverage Assessment id and name it on the report:

```powershell
motif parsimony --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --measure R-word-disapproved-produced --assessment <Coverage-assessment-id> --wait --json
```

## What it reports

An answer over the 8 KB read budget lists only the findings that fit and ends with `nextStep`. Add `--out <file>` to a `--wait`, `--group` or `--measure all` run to write every finding to that file; the answer then holds the header and an `out` receipt (`--force` replaces a file). Each CLI run measures again. The MCP tool `motif_run_parsimony_measure` takes `out` with the `job` of a finished run and writes the stored Report without a new run.

Each finding is advisory and remains tied to its exact evidence. Use `parsimony measures` to inspect registered checks. An incomplete parser case cannot produce a completed parser finding or enter a completed-case denominator. The Report also names project and selected-scope counts for wordforms, readings and lexemes; it does not recommend an edit or change the project.

## Related commands

- [Run every Parsimony measure](cmd:parsimony%20--measure%20all%20--wait) waits for one Report per measure.
- [List Parsimony measures](cmd:parsimony%20measures) shows registered checks.
- [Capture a Baseline](cmd:baseline%20capture) records the saved project state used by this review.
