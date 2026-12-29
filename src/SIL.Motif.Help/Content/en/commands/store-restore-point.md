# Restore before the last Apply

Every Apply keeps one restore point beside the project, in `<project>.motif-restore`: the project file as it was just before the Apply, and the store rows the Apply changes (the Proposals, the applied Proposal's Receipt and the progress pending-receipt pointer). A later Apply replaces it, so there is never more than one. `store restore-point` puts it back.

```powershell
motif store restore-point --project "D:\Projects\Koro\Koro.fwdata"
```

Close FieldWorks on the project first. The command refuses, changing nothing, when:

- FieldWorks holds the project (`project.in-use`), or an Apply is running on it (`apply.in-progress`);
- the project changed since the Apply the point belongs to, such as a later edit, Send/Receive or Apply (`store.restore-point-stale`): restoring would lose that work;
- the only changes since are issue writes, including a `proposal finalize` that records its issue (`store.restore-point-issue-changes`): restoring would lose them;
- there is no restore point (`store.restore-point-missing`); a point that could not be written removes the older one, so a restore never goes back past the last Apply;
- the point is damaged, was taken at another store schema, was written by another version of Motif (the refusal then names its copy of the project), or the project has no store (`store.restore-point-invalid`); nothing is changed;
- the store is open or busy in another Motif process (`project.busy`); close the runner with `motif worker stop` and repeat.

`--drop-issue-changes` restores although issues were written since the Apply. The replaced project file, with those issues, is kept in the `.motif-restore` folder, and the answer names it, also when a restore stopped partway is run again; Motif does not delete it. The flag does not get past any other change.

```powershell
motif store restore-point --project "D:\Projects\Koro\Koro.fwdata" --drop-issue-changes
```

Otherwise it takes the store's exclusive lease, swaps the project file in, then writes the rows back in one transaction. If the rows cannot be written it puts the project file back and refuses with `store.restore-point-rows-failed`. After the rows commit the restore point is deleted: it is a one-shot undo, and a second run refuses with `store.restore-point-missing`. If the rows fail the point stays. The project's LDML files (the writing system store) are not part of the point. Only what the Apply changed is put back: a Proposal drafted, edited or finalized since keeps that work. Released Trial evidence, Answers and Baselines are not brought back. Run a Trial again, and `motif baseline capture` for the restored project.

Restoring is a person's action; it is not an agent tool. To put back a whole store, use [`store restore`](cmd:store%20restore) with a `store backup`.
