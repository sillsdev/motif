# Restore the project before its last Apply

Every Apply keeps one restore point beside the project, in `<project>.motif-restore`: the project file as it was just before the Apply, and the store rows the Apply changes (the Proposals, the applied Proposal's Receipt and the progress pending-receipt pointer). A later Apply replaces it, so there is never more than one. `store restore-point` puts it back.

```powershell
motif store restore-point --project "D:\Projects\Koro\Koro.fwdata"
```

Close FieldWorks on the project first. The command refuses when:

- there is no restore point (`store.restore-point-missing`);
- the point is damaged, was taken at another store schema, or the project has no store (`store.restore-point-invalid`); nothing is changed;
- the store is open or busy in another Motif process (`project.busy`); close the runner with `motif worker stop` and repeat.

Otherwise it takes the store's exclusive lease, writes the rows back in one transaction, then replaces the project file with the copy. The restore point stays, so an interrupted restore can be run again. The rows replaced are only those Apply changed: released Trial evidence, Answers and Baselines are not brought back. Run a Trial again, and `motif baseline capture` for the restored project.

Restoring is a person's action; it is not an agent tool. To put back a whole store, use [`store restore`](cmd:store%20restore) with a `store backup`.
