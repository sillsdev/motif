# Read Parsimony expectations

```sh
motif parsimony expectations --project language.fwdata [--limit <n>] [--cursor <cursor>] [--out <file> [--force]] [--json]
```

Reads the saved project's `parsimony-expectations/v1` projection. It lists human-confirmed [reviewed negatives](term:reviewed-negative) by case and revision, then reports FieldWorks' default-human Approved and Disapproved readings in separate sections. Native Disapproved Opinions reject one exact reading and do not become whole-word negatives.

Conflicts and unavailable identities are included in `issues`; callers must not count them as qualified evidence. This command reads the FieldWorks project and does not run PanGloss or change it.

## Paging

The four lists (`reviewedNegatives`, `approvedReadings`, `disapprovedReadings`, `issues`) are read as one run of rows, in that order. The answer holds as many rows as fit the 8 KB read budget, at least one; `contract`, `projectId` and `digest` always describe the whole projection, and `totals` says how many rows each list holds. When more remain, `nextCursor` and `nextStep` say how to read them; follow `nextCursor` until it is absent. `--limit <1-200>` sets the page size exactly and `--cursor <nextCursor>` picks the page (MCP `limit` and `cursor`). `--out <file>` writes every row to that file as JSON (`--force` replaces one) and adds an `out` receipt with `path`, `format`, `rows` and `sha256`. A cursor this command did not return, or a limit outside that range, is refused with `paging.invalid`.

An MCP caller may write `--out` only inside the worker root (`MOTIF_WORKER_ROOT`) or the `motif-out` folder of the system temp folder, after symlinks are followed; any other path is refused with `read.out-outside-allowed-roots`, which names those folders. A command-line agent (`--autonomous`) or person may write wherever the operating system permits; a refused write returns `read.out-unwritable`. For every agent (MCP or `--autonomous`), an existing file is kept unless `--force` is given, and `--force` replaces only a file Motif wrote that is unchanged since (`read.out-not-motif-file` otherwise); `.motif-out-receipts.json` is Motif's own ledger and no `--out` may name it (`read.out-reserved-name`), and no call replaces a directory (`read.out-is-directory`).
