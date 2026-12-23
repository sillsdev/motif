# Opening a project

Name the project by its FieldWorks `.fwdata` file. [`open`](cmd:open) reads the saved project, reports its identity and key counts, and upgrades an older Motif store beside it after a backup.

```powershell
motif open "C:\FieldWorks\Projects\Koro\Koro.fwdata"
motif baseline capture --project "C:\FieldWorks\Projects\Koro\Koro.fwdata"
```

`open` captures no [Baseline](term:baseline) and starts no background work. [`baseline capture`](cmd:baseline%20capture) reads the project as FieldWorks last saved it. Save your latest edits in FieldWorks first if you want them included: unsaved edits are not part of the file Motif reads. You do not have to close FieldWorks to read a project.

Each command names its project, so work on one project never moves its pending changes into another. Next, [choose what to measure](guide:default-selection).
