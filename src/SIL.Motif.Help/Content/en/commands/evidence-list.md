# List decision evidence

`evidence list` lists the decisions programs staged from cited sources through Applied Proposals. It starts with how many records each tier holds, then shows one page of records.

Narrow the list with `--tier` (for example `misspelled-typo`). Page with `--cursor` (the `nextCursor` of the previous page) and `--limit`; the default page holds 50 records and the maximum is 500. Each record is labelled source-validated and is never a person's decision.

```powershell
motif evidence list --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --tier misspelled-typo --json
```

## Rejected non-standard forms and typos

A wordform marked incorrect with [Decide an analysis](cmd:compose-edit-analysis-decision) (`misspelled`) carries its standard form as `intendedForm` and its `note`, in tier `misspelled`; a later `clear-misspelled` is tier `undecided`. This is how the Grammar Guide section "Spelling variants and non-standard forms" computes its list of deliberately unparsed attested words:

```powershell
motif evidence list --project "project.fwdata" --tier misspelled --json
```

A word marked incorrect directly in FieldWorks has no record here.
