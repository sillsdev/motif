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

Motif upgrades an older store when you open the project, if this build can read its format. It carries your authored work and drops computed results, which Motif can make again. It keeps the saved Difference summary of each decided or deferred Proposal. Before it upgrades, Motif takes a verified backup in a `.motif-backups` folder beside the project. If the backup fails, the store stays as it was. There is no command to upgrade a store on request.

Motif refuses a store in an older format that this build cannot read. The message says that the format is not supported by this build, and it names the store's format and the one this build supports. Motif does not delete or reset the store, so leave it where it is and do not remove it. If you need that store, ask for help through [GitHub Issues](https://github.com/sillsdev/motif/issues).

Motif also refuses a store made by a newer version. Install the newer Motif, or restore a backup made before the upgrade.

## Prune and relocate

[`store prune`](cmd:store%20prune) first reports what it would remove, with a plan id, and changes nothing. `store prune --apply --plan` with that id then removes exactly that, old measurements that no retained evidence needs and the files beside the store, and reclaims space; if the store or those files changed since the plan, it refuses and removes nothing.

[`store relocate`](cmd:store%20relocate) points a store at a project that you copied or moved. Use it when Motif says the store belongs to a different project. It requires `--confirm "<phrase>"`; the command page gives the phrase.

## Related pages

- [Installing Motif](guide:install) says where the store lives.
- [When something goes wrong](guide:when-something-goes-wrong) covers a damaged store.
