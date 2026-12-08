# Read Parsimony expectations

```sh
motif parsimony expectations --project language.fwdata [--limit <n>] [--cursor <cursor>] [--out <file> [--force]] [--json]
```

Reads the saved project's `parsimony-expectations/v1` projection. It lists human-confirmed [reviewed negatives](term:reviewed-negative) by case and revision, then reports FieldWorks' default-human Approved and Disapproved readings in separate sections. Native Disapproved Opinions reject one exact reading and do not become whole-word negatives.

Conflicts and unavailable identities are included in `issues`; callers must not count them as qualified evidence. This command reads the FieldWorks project and does not run PanGloss or change it.

## Paging

The four lists (`reviewedNegatives`, `approvedReadings`, `disapprovedReadings`, `issues`) are read as one run of rows, in that order. The answer holds as many rows as fit the 8 KB read budget, at least one; `contract`, `projectId` and `digest` always describe the whole projection, and `totals` says how many rows each list holds. When more remain, `nextCursor` and `nextStep` say how to read them; follow `nextCursor` until it is absent. `--limit <1-200>` sets the page size exactly and `--cursor <nextCursor>` picks the page (MCP `limit` and `cursor`). `--out <file>` writes every row to that file as JSON (`--force` replaces one) and adds an `out` receipt with `path`, `format`, `rows` and `sha256`. A cursor this command did not return, or a limit outside that range, is refused with `paging.invalid`.
