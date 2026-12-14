# List typed sources

`guide source list --project <fwdata> [--kind <kind>] [--section <section-id>] [--source <id-or-title>] [--limit <n>] [--cursor <c>]` lists the sources in the current Baseline's "Guide Sources" list, in list order. Each row has the id, kind, title, the typed fields that were given (citation, URL, repository, revision, author, edition, licence), who staged it and as what (`agent` or `person`), and `citedBy`: the Guide sections whose Discussion links to it, with the `at:` locator of the citation line.

A source made by hand in FieldWorks has no `motif-source` block; it is listed with a `problem` saying so and still counts as a typed source for the evidence commands. `--section` keeps the sources a section cites, `--source` names one, `--kind` keeps one kind. With no `--limit` a page holds as many rows as fit 8 KB; `--limit` gives an exact page of at most 100, and `nextCursor` continues. A source staged in a Draft shows only after it is applied and the Baseline is captured again.

```text
motif guide source list --project Koro.fwdata --section GDR-12 --json
```
