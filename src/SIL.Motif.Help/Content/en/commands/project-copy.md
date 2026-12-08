# Copy a project

`project copy` makes a scratch copy of a project that reads at once, with no further steps. Use it for a lane's or the rig's scratch work instead of copying files by hand.

```text
motif project copy --project <fwdata> --to <new-fwdata> [--json]
```

It copies the saved `.fwdata`, the `WritingSystemStore` folder, the `SharedSettings` files Motif reads and the `<project>.motif.toml`, then captures a Baseline from the copy. It reads the source the way `baseline capture` does, so a project FieldWorks has open can be copied. It never copies the project lock, the `.bak`, the Motif store or its files, the backups or the Trial exports.

The copy is a different project to Motif. It has its own `.motif.db`, path and tag, so it never collides with the source (`store.other-project`) and the two can run Jobs at the same time. Nothing from the source's store comes with it: no Proposal, Draft, Trial, Job or Baseline row. To get a Proposal onto the copy, compose it there again (`new`, then `compose-batch --intents`). The Baseline is captured from the copy's own bytes in the foreground; it queues no Job, so nothing commits after the command returns.

`--to` is a `.fwdata` path in a folder of its own; the folder is created when missing. Nothing is overwritten: if the destination file, its store, its `.motif.toml` or a populated `WritingSystemStore` or `SharedSettings` is already there, the copy refuses with `project.copy-destination-exists` and writes nothing, except that a source whose language cannot be read is checked after the copy and rolled back. A destination in the source's own folder refuses with `project.copy-same-project`. A source with no `WritingSystemStore` refuses with `project.writing-system-missing`. The copy is all or nothing. Every precondition is checked before a byte is copied: the destination, the source's `WritingSystemStore`, and the copy's project tag. A copy needs a tag of its own, so a collision never stops it. Motif gives the copy the source's language code, then the folder name when the code is taken, and when both are taken the language code numbered (`swh-2`, `swh-3`). The tag is printed (`tag` in `--json`); change it with `project tag --set`. If no tag can be chosen or the machine store cannot be read, the copy refuses with `project.copy-not-registered` and writes nothing, except that a source whose language cannot be read is checked after the copy and rolled back. A failure after that point removes the files, folders, store and tag this command created, and nothing that was there before; if something cannot be removed, the refusal lists it (`leftover`) and says so.

A copy made by an older build that failed at the tag step is on disk with no tag. `project copy` to the same `--to` refuses with `project.copy-destination-exists` and prints the exact `project tag --set` line that keeps it, with a free tag and the copy's path; or delete its folder and copy again. This is a message on the retry, not a scan: no verb lists such copies.

The `.motif.toml` is copied as it is. The source's `corpora` folder is copied beside the copy as plain, independent files, so editing a file in the copy never changes the source's. A relative Source path then reads the same words in the copy. The copy refuses, and keeps nothing, when a Source's file is missing from the source's `corpora` folder (`project.copy-source-missing`), when a Source's relative path leads outside `corpora` or `corpora` holds a symbolic link (`project.copy-corpora-unsupported`), or when the Sources cannot be read to check them (`project.copy-sources-unreadable`). An absolute Source path is not copied: the copy shares that file read-only with the source.

If the Baseline capture fails, the command removes what it created (the copy's files and any partial store) and returns the capture's refusal, so the same command can be run again. The destination refuses too when `SharedSettings` or the `.motif.toml` is already there.

The command is not an MCP tool.
