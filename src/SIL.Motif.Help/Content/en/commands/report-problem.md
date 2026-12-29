# Build a redacted diagnostic bundle

`report-problem` builds a local, redacted diagnostic bundle for troubleshooting. It never sends anything or opens an issue automatically.

## When to use it

Use `report-problem --preview` when a command behaves unexpectedly and you want a safe summary to inspect before sharing anything yourself.

## Example

```powershell
motif report-problem --preview --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --json
motif report-problem --preview --json
```

## What it strips

Vernacular words, glosses, Scripture text, speaker names, OS usernames, and local absolute paths are removed or replaced with `<project>`, `<user>`, and `<redacted>`. Diagnostic log lines keep only timestamps, refusal codes, and exception type names.

## Related commands

- [Read project status](cmd:status) checks live locks, cache health, and active jobs.
