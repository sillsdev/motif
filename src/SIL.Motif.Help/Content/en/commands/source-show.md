# Show one Source

`source show <id>` reads one Source from the current Baseline: its kind, status and, for a Paratext Source, its Context as book and chapter ranges, how many chapters that is and the folder recorded for it on this machine (or none). Any other Source shows its path, origin, licence and filter; a corpus Source also shows its provenance, licence capabilities and Documents from its corpus sidecar. The id is matched ignoring case. A Removed Source can still be shown.

## Example

```text
motif source show --project Koro.fwdata WEB --json
```

The folder lives in a per-user local file and is never part of the project.

## Paging

A page holds as many corpus Documents as fit the 8 KB read budget, or exactly `--limit` (from 1 to 200) when given. `total` says how many there are, and `nextCursor` (human output: `--cursor`) continues the read; pass it back unchanged.

## Related commands

- [List Sources](cmd:source%20list) lists every Source.
- [Place a chapter](cmd:source%20where) says where a chapter sits.

A single Document, Context or corpus statement that alone would pass 8 KB is cut to fit, and `notShown` counts what was left out by field (names, paths, folders and filters are shortened too); `nextStep` names the read, with `--limit 1`, that returns the row whole.
