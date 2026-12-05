# List expected-ambiguity evidence

`wordform expect list --project <fwdata> [--guide <GDR-n>] [--limit <n>] [--cursor <c>]` lists the words the current Baseline's Grammar Guide says legitimately have more than one Reading, in word type order. A word that two batches name shows its newest batch.

Each row carries the form, the word type key, the FieldWorks wordform id when the project has one, the Guide sections that say so, the note, who staged it and as what (`agent` or `person`), when, and the evidence sub-item that holds it. The index is rebuilt from the Guide on every read, so a deleted and rebuilt Motif store lists the same rows.

`--guide` keeps only rows citing that section. With no `--limit` a page holds as many rows as fit 8 KB; `--limit` gives an exact page of at most 100, and `nextCursor` continues. Evidence sub-items whose block cannot be read are named in `unreadable` and their rows are left out. A row staged in a Draft shows only after it is applied and the Baseline is captured again.

```text
motif wordform expect list --project Koro.fwdata --guide GDR-12 --json
```
