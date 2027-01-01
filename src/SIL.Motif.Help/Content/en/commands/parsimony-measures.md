# List Parsimony measures

`parsimony measures` lists the fixed Parsimony checks registered in this build, their axes, evidence tiers, required capabilities, citations, and recipe links. It reads the catalog and does not invoke PanGloss.

## Paging

The answer holds as many rows as fit the 8 KB read budget, at least one. `measuresTotal` says how many the catalog holds and, when more remain, `nextCursor` and `nextStep` say how to read them; follow `nextCursor` until it is absent. `--limit <1-200>` sets the page size exactly and `--cursor <nextCursor>` picks the page (MCP `limit` and `cursor`). `--out <file>` writes every row to that file as JSON (`--force` replaces one) and adds an `out` receipt with `path`, `format`, `rows` and `sha256`; the MCP resource `motif://parsimony/measures` reads the whole catalog. A cursor this command did not return, or a limit outside that range, is refused with `paging.invalid`.

## Example

```powershell
motif parsimony measures --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --json
```

## Related commands

- [Review grammar parsimony](cmd:parsimony) queues a selected measure.

An MCP caller may write `--out` only inside the worker root (`MOTIF_WORKER_ROOT`) or the `motif-out` folder of the system temp folder, after symlinks are followed; any other path is refused with `read.out-outside-allowed-roots`, which names those folders. A command-line agent (`--autonomous`) or person may write wherever the operating system permits; a refused write returns `read.out-unwritable`. For every agent (MCP or `--autonomous`), an existing file is kept unless `--force` is given, and `--force` replaces only a file Motif wrote that is unchanged since (`read.out-not-motif-file` otherwise); `.motif-out-receipts.json` is Motif's own ledger and no `--out` may name it (`read.out-reserved-name`), and no call replaces a directory (`read.out-is-directory`).
