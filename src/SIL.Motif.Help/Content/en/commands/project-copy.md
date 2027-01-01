# Copy a project

`project copy` makes a scratch copy of a project that reads at once, with no further steps. Use it for a lane's or the rig's scratch work instead of copying files by hand.

```text
motif project copy --project <fwdata> --to <new-fwdata> [--with-store] [--json]
```

It copies the saved `.fwdata`, the `WritingSystemStore` folder, the `SharedSettings` files Motif reads and the `<project>.motif.toml`, then captures a Baseline from the copy. It reads the source the way `baseline capture` does, so a project FieldWorks has open can be copied. It never copies the project lock, the `.bak`, the Motif store or its files (unless `--with-store` asks for the store), or the backups.

Without `--with-store` the copy is a different project to Motif. It has its own `.motif.db`, path and tag, so it never collides with the source (`store.other-project`) and the two can run Jobs at the same time. Nothing from the source's store comes with it: no Proposal, Draft, Trial, Job or Baseline row. To get a Proposal onto the copy, compose it there again (`new`, then `compose-batch --intents`). The Baseline is captured from the copy's own bytes in the foreground; it queues no Job, so nothing commits after the command returns.

`--to` is a `.fwdata` path in a folder of its own (an MCP caller may name one only inside the worker root or the `motif-out` folder of the system temp folder: `read.out-outside-allowed-roots`; a command-line agent with `--autonomous` or a person may write wherever the operating system permits; no agent writes into a folder that already holds files Motif did not write: `read.out-not-motif-file`); the folder is created when missing. Nothing is overwritten: if the destination file, its store, its `.motif.toml` or a populated `WritingSystemStore` or `SharedSettings` is already there, the copy refuses with `project.copy-destination-exists` and writes nothing, except that a source whose language cannot be read is checked after the copy and rolled back. A destination in the source's own folder refuses with `project.copy-same-project`. A source with no `WritingSystemStore` refuses with `project.writing-system-missing`. The copy is all or nothing. Every precondition is checked before a byte is copied: the destination, the source's `WritingSystemStore`, and the copy's project tag. A copy needs a tag of its own, so a collision never stops it. Motif gives the copy the source's language code, then the folder name when the code is taken, and when both are taken the language code numbered (`swh-2`, `swh-3`). The tag is printed (`tag` in `--json`); change it with `project tag --set`. If no tag can be chosen or the machine store cannot be read, the copy refuses with `project.copy-not-registered` and writes nothing, except that a source whose language cannot be read is checked after the copy and rolled back. A failure after that point removes the files, folders, store and tag this command created, and nothing that was there before; if something cannot be removed, the refusal lists it (`leftover`) and says so.

A copy made by an older build that failed at the tag step is on disk with no tag. `project copy` to the same `--to` refuses with `project.copy-destination-exists` and prints the exact `project tag --set` line that keeps it, with a free tag and the copy's path; or delete its folder and copy again. This is a message on the retry, not a scan: no verb lists such copies.

The `.motif.toml` is copied as it is. The source's `corpora` folder is copied beside the copy as plain, independent files, so editing a file in the copy never changes the source's. A relative Source path then reads the same words in the copy. The copy refuses, and keeps nothing, when a Source's file is missing from the source's `corpora` folder (`project.copy-source-missing`), when a Source's relative path leads outside `corpora` or `corpora` holds a symbolic link (`project.copy-corpora-unsupported`), or when the Sources cannot be read to check them (`project.copy-sources-unreadable`). An absolute Source path is not copied: the copy shares that file read-only with the source.

If the Baseline capture fails, the command removes what it created (the copy's files and any partial store) and returns the capture's refusal, so the same command can be run again. The destination refuses too when `SharedSettings` or the `.motif.toml` is already there.

## Copy the store too

`--with-store` also copies the source's Motif store, to try a store upgrade or another change on real records before the live store sees it. It writes only onto a new copy and has no overwrite option, so agents may use it. The source project and store are not changed, and the store is copied with the same mechanism `store backup` uses. A store of an older schema is copied as it is; the copy upgrades when a command next opens it. No Baseline is captured (`Baseline` is null): the next command that needs one captures it. The output gives the bytes written.

In the copied store:

| Records | In the copy |
|---|---|
| Proposals, Drafts, revisions, comments, pictures, Receipts, Assessments, Reports, review marks, Proposal labels and links, Hypotheses, opinions, Corpora | carried |
| A Proposal's bound Dry Run | unbound, so an Apply to the copy needs a fresh Dry Run |
| Queued, waiting, running and infrastructure-interrupted Jobs | removed |
| Dry Run Jobs, finished or not, which name the original's Baseline files | removed |
| Other finished Jobs | carried as history |
| Baselines, retained invocations and Parsimony bundles, which name folders Motif shares between projects | removed; rebuilt when needed |
| Project path, name, workspace key, store id and tag | the copy's own |

Because queued and running Jobs are not in the copy, a change that treats them differently, such as an upgrade that refuses while Jobs are queued, cannot be tried on it.

A finished Trial in the copy keeps its record but not its private project copy or parser run records: those stay the original's, so the copy answers that the Trial's details were cleared, and nothing done in the copy deletes them. Run a Trial on the copy to get its own.

The copy drops retained invocations, which name the original's Baseline folders. Assessments the original keeps only for them may be pruned by a later save in the copy. Saved assessment run files are shared with the original and belong to it: when the original drops a run, the copy keeps its rows but loses that run's detail.

Of the folders beside the store, only the Proposal content that the copied completed Trials name is copied, from `<store>.job-inputs` into the copy's own; without it those Trials could not be compared or applied in the copy. The other files there, `<store>.trial-exports`, `.review-*`, backups and restore points are not copied, so detail or evidence that lived only there is not available in the copy.

The copy refuses, and writes nothing, when the source has no store (`store.backup-no-store`), a newer Motif wrote it (`store.other-version`), or the disk has too little room (`project.copy-failed`). The project file is placed last, so a copy stopped half way is not a project.

The command is not an MCP tool.
