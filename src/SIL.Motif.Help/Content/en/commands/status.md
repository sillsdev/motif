# Read project status

`status` reports a project's live state for people, assistants, and host hooks directly from `Project.motif.db` and fast `(size, mtime)` metadata on `.fwdata` without hashing `.fwdata` or changing any file.

## When to use it

Use `status` before drafting or applying changes to check whether FieldWorks currently holds the project open, whether the project file changed outside Motif, whether the Motif store is healthy, stale, needs resync, or is missing a baseline, whether a job is active, and how many restore points exist.

## Example

```powershell
motif status --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --json
motif status --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --repair
```

## What it prints

JSON returns `projectPath`, `flexOpen`, `externalChangeDetected`, `cacheState` (`healthy`, `stale`, `needs-resync`, or `missing-baseline`; `rebuilt` only after `--repair` actually upgraded and verified the store), `activeJob` (`id`, `step`, `totalSteps`, `etaSeconds`, `safeToClose`, or `null`), `lastSavedChange` (`name`, `timestamp`, `applied`, or `null`), `pendingUndoCount`, `reconciliationNeeded`, `staleLocksCleared`, `nextCommand`, `repaired`, and `repairSummary`.

Read-only `status` never deletes locks or writes sidecar files. Passing `--repair` explicitly clears stale Trial locks left by dead processes, finishes or upgrades an older Motif store while keeping authored data, and verifies SQLite integrity. An interrupted Apply marker or Apply lock is never auto-cleared.

## Related commands

- [Undo the last Apply](cmd:undo) reverts the most recent Apply using the existing pre-Apply restore point.
- [Read the project Overview](cmd:overview) displays stored grammar counts and parser evidence.
- [Build diagnostic bundle](cmd:report-problem) builds a local redacted summary when something goes wrong.
