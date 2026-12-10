# List decision evidence

`evidence list` lists the decisions programs staged from cited sources through Applied Proposals. It starts with how many records each tier holds, then shows one page of records.

Narrow the list with `--tier` (for example `misspelled-typo`). Page with `--cursor` (the `nextCursor` of the previous page) and `--limit`; with no `--limit` the page holds as many records as fit the 8 KB read budget, and `total` says how many match; the most `--limit` may ask for is 500. Each record is labelled source-validated and is never a person's decision.

```powershell
motif evidence list --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --tier misspelled-typo --json
```

## Marks made through Motif

A wordform a person marked incorrect with [Decide an analysis](cmd:compose-edit-analysis-decision) (`misspelled`) carries its standard form as `intendedForm` and its `note` in tier `misspelled`; a person's later `clear-misspelled` is tier `undecided`. This list is the history of those marks, one row per staging and not per word, and it pages: follow `nextCursor`. A word marked and later cleared, or changed back in FieldWorks, still has its `misspelled` row, and the tiers `misspelled-typo` and `nonstandard-variant` are separate `--tier` values.

To list the wordforms that are incorrect now, including marks made in FieldWorks, use `motif query wordforms --where spelling-status=incorrect`; see [Query forms](cmd:query%20forms).
