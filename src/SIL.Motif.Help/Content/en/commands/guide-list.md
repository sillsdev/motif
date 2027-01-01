# List the Grammar Guide sections

`guide list --project <fwdata> [--limit <n>] [--cursor <cursor>] [--out <file> [--force]] [--json]` lists the sections of the Grammar Guide in the current Baseline, each with its section number, title and parent. It reads the Baseline only, so a project with no captured Baseline says "No Baseline yet" and lists nothing. Capture one with `motif baseline capture --project <fwdata>` after the first Guide is applied.

## Paging

The answer holds as many sections as fit the 8 KB read budget, at least one. `total` says how many the Guide holds and, when more remain, `nextCursor` and `nextStep` say how to read them; follow `nextCursor` until it is absent. `--limit <1-200>` sets the page size exactly and `--cursor <nextCursor>` picks the page (MCP `limit` and `cursor`). `--out <file>` writes every section to that file as JSON (`--force` replaces one) and adds an `out` receipt with `path`, `format`, `rows` and `sha256`. A cursor this command did not return, or a limit outside that range, is refused with `paging.invalid`.

```text
motif guide list --project Koro.fwdata
```

Over MCP, call `motif_guide_show` with no `id`: it returns the same list. Give an `id` to read one section; `format` and `as_of` apply only then and are refused without it.

An MCP caller may write `--out` only inside the worker root (`MOTIF_WORKER_ROOT`) or the `motif-out` folder of the system temp folder, after symlinks are followed; any other path is refused with `read.out-outside-allowed-roots`, which names those folders. A command-line agent (`--autonomous`) or person may write wherever the operating system permits; a refused write returns `read.out-unwritable`. For every agent (MCP or `--autonomous`), an existing file is kept unless `--force` is given, and `--force` replaces only a file Motif wrote that is unchanged since (`read.out-not-motif-file` otherwise); `.motif-out-receipts.json` is Motif's own ledger and no `--out` may name it (`read.out-reserved-name`), and no call replaces a directory (`read.out-is-directory`).
