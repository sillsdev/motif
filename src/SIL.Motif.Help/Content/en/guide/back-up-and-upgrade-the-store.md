# Back up the store, and what happens with an older store

Motif keeps its own records for each project in a store beside the `.fwdata` file. The store holds your pending changes, Proposals, selections and measurements. It is not a copy of the FieldWorks project. The commands below protect the store.

## Back up

[`store backup`](cmd:store%20backup) writes a consistent copy of the store and the files Motif owns for the project into a new folder.

```powershell
motif store backup --project "D:\Projects\Koro\Koro.fwdata"
motif store backup --project "D:\Projects\Koro\Koro.fwdata" --to "D:\Backups\koro-before-switch"
```

Without `--to`, the backup goes into a folder named `<project>.motif-backup-<time>` beside the store. A folder you name with `--to` must be missing or empty. The backup does not include the FieldWorks project. Back that up in FieldWorks.

Take a backup before you switch to another version of Motif, and before anything else you may want to undo.

## Restore

[`store restore`](cmd:store%20restore) puts a backup back.

```powershell
motif store restore "D:\Backups\koro-before-switch" --project "D:\Projects\Koro\Koro.fwdata"
```

Motif checks the backup before it changes anything. It refuses a backup of another project, a damaged backup, and a backup made by a newer Motif. It moves the store it replaces into a `.motif-backups` folder, so the restore itself can be undone. Motif does not touch the FieldWorks project.

## An older or newer store

Only `motif open <fwdata>` upgrades an older store (and `motif status --repair`, when nothing would be deleted). Every other command changes nothing: it says that the store needs an upgrade and names `motif open`. When the upgrade would delete saved results (background Jobs, Assessments, word results or review reports), `open` says how many, changes nothing and names `motif open <fwdata> --delete-saved-results`. The upgrade builds a new store that keeps everything you or an agent wrote (Proposals with their Drafts and Comments, Receipts, labels and links on Proposals, word opinions, review marks, read marks, selections and more), keeps the screen counts and coverage measured over earlier grammars, and drops what Motif computes again: Trials, Baselines and Assessments, which it makes again when a command needs them. Hypotheses are no longer part of Motif; they stay in the backup. What you declared on a Trial of a Proposal that is still open (expected losses, second readings, stopped words and gains, whether given when the Trial started or later on its review page) is written onto that Proposal as a Motif note. Nothing is declared again: give the lists to the next Trial. The note says when a Trial's lists could not be recovered in full or could not be read, and a very long list is cut with the number of lines left out; the upgrade never refuses over them. The upgrade says what it kept and what it dropped. If any row cannot be carried, it refuses, names the table and leaves the store as it was. The old store is replaced only after the new one is complete, so an interrupted upgrade leaves the old one in place. The old store is moved aside, not deleted, into a `pre-upgrade` folder under `<project>.motif-backups`, and the upgrade's message names it. `motif store restore` takes that folder. Motif keeps the last two, never deletes the newest automatically, and never touches backups you made. If Motif cannot keep the old store, it refuses the upgrade and changes nothing. It also refuses, before it starts, when the disk has less free space than the size of the old store plus a margin; free some space and run `motif open <fwdata>` again.

A read mark on a word that had been measured shows again once a Trial or Baseline has measured the word with the same result.

Motif also refuses a store made by a newer version. Install the newer Motif, or restore a backup you made with `motif store backup`.

## Prune and relocate

[`store prune`](cmd:store%20prune) first reports what it would remove, with a plan id, and changes nothing. `store prune --apply --plan` with that id then removes exactly that, old measurements that no retained evidence needs and the files beside the store, and reclaims space; if the store or those files changed since the plan, it refuses and removes nothing.

[`store relocate`](cmd:store%20relocate) points a store at a project that you copied or moved. Use it when Motif says the store belongs to a different project. It requires `--confirm "<phrase>"`; the command page gives the phrase.

## Related pages

- [Installing Motif](guide:install) says where the store lives.
- [When something goes wrong](guide:when-something-goes-wrong) covers a damaged store.
