# Undo the last Apply

`undo` reverts the most recent Apply using the single pre-Apply restore point Apply already keeps beside the project in `<project>.motif-restore`. It stores no extra snapshots.

## When to use it

A person runs `undo` right after an Apply when they want to put the project file and the Proposal/Receipt rows back to how they were just before that Apply.

## Example

```powershell
motif undo --project "C:\FieldWorks\Projects\Koro\Koro.fwdata"
```

## Notes

- Human-only: assistants cannot run `undo` and must ask the person to run it.
- Refuses when no restore point exists, when FieldWorks holds the project open, or when the project changed after the Apply.
- After `undo` succeeds, run `motif status` or `motif baseline capture` for the restored project.

## Related commands

- [Read project status](cmd:status) checks pending undo count and project health.
- [Restore before the last Apply](cmd:store%20restore-point) offers `--drop-issue-changes` when issue edits were made after Apply.
