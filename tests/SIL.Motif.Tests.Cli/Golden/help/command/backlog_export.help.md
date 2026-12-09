# Export the Backlog

Writes the labels and items as JSON lines, parents before their parts, with each item's outcome, links and the Proposals that resolve it.

## Example

```text
motif backlog export --project <fwdata> --out backlog.jsonl
```

Without --out the lines are printed when they fit the 8 KB read budget; a larger Backlog is refused with a hint to repeat with --out. Importing the file into another store keeps every id.

## Related commands

- [List items](cmd:backlog%20list) and [show one](cmd:backlog%20show).

An agent (MCP, or the CLI with `--autonomous`) may write `--out` only inside the worker root (`MOTIF_WORKER_ROOT`), the `motif-out` folder of the system temp folder or the project's trial-exports folder, after symlinks are followed; any other path is refused with `read.out-outside-allowed-roots`, which names those folders. An existing file is kept unless `--force` is given, and `--force` replaces only a file Motif wrote that is unchanged since (`read.out-not-motif-file` otherwise); `.motif-out-receipts.json` is Motif's own ledger and no `--out` may name it (`read.out-reserved-name`), and no call replaces a directory (`read.out-is-directory`). A person at the CLI may write anywhere.
