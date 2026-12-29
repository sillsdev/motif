# Read project status

`status` reports a project's live state for people, assistants, and host hooks without changing the `.fwdata` file.

## When to use it

Use `status` before drafting or applying changes to check whether FieldWorks currently holds the project open, whether the project file changed outside Motif, whether the disposable SQLite cache is fresh, whether a job is active, and how many sequential restore points exist.

## Example

```powershell
motif status --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --json
```

## What it prints

JSON returns `projectPath`, `flexOpen`, `externalChangeDetected`, `cacheState` (`fresh`, `resynced`, or `rebuilt`), `activeJob` (`id`, `step`, `totalSteps`, `etaSeconds`, `safeToClose`, or `null`), `lastSavedChange` (`name`, `timestamp`, `applied`, or `null`), `pendingUndoCount`, `reconciliationNeeded`, and `staleLocksCleared`.

Stale Trial lock files left by dead processes under `.motif/` are cleared automatically. An interrupted Apply marker or lock is never auto-cleared.

## Related commands

- [Read the project Overview](cmd:overview) displays stored grammar counts and parser evidence.
- [Build a redacted diagnostic bundle](cmd:report-problem) builds a local redacted summary when something goes wrong.
