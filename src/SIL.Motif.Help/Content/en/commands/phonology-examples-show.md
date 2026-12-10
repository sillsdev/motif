# Show phonology examples

`phonology-examples show` reads one exact saved revision and returns its examples in authored order, including source context and any citations. Example Sets are advisory evidence and do not affect Readiness or Apply.

## When to use it

Use this to inspect a current or historical revision. The command reads Motif's stored rows and does not capture the project or run PanGloss.

## Example

```powershell
motif phonology-examples show --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" <revisionId> --json
```

## What it prints

Each example includes its underlying form, expected forms, generation context, and optional citation. A `nextCursor` marks another page; pass it back with `--cursor`, and a page holds as many examples as fit the 8 KB read budget, or exactly `--limit <n>` (from 1 to 100) when given; the header names the example count.

## Related commands

- [List phonology examples](cmd:phonology-examples%20list) finds the current revision of each set.
- [Save phonology examples](cmd:phonology-examples%20save) records a new immutable revision.
