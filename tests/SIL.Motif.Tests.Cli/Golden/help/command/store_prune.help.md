# Prune the project store

`store prune` removes older Assessments that are not needed by retained evidence and reclaims available store space.

Motif keeps the newest 20 standalone Assessments of each kind by default (5 for Object Timing, whose per-object tables are large), along with pinned, current, and cited evidence. Set `standalone-assessments-per-kind` in the `[retention]` section of the project configuration to change the count. Unneeded standalone and decided Proposal Assessments older than 90 days are removed, as are all but the newest 30 Assessments of each kind on a decided Proposal. The store targets 100 MB: when it holds more, the oldest evidence that nothing needs goes next, including evidence of Proposals already decided, and never evidence of an open Proposal. Authored and protected evidence may keep a store above the target. A decided Proposal keeps its summary and loses its word detail. When deleted rows leave a large share of the file free, this command rewrites the file to give the space back; the worker does the same once a day for the stores it has open. Motif also prunes after a successful Assessment, without the rewrite.

```powershell
motif store prune --project "C:\FieldWorks\Projects\Koro\Koro.fwdata"
```

A completed Trial holds its Before and After Assessments only while its Proposal is undecided; once the Proposal is applied, withdrawn, declined or superseded, its Trial evidence may go like the rest of that Proposal's evidence. After pruning the store, the command removes this project's run directories that the store no longer names once they are an hour old, and sweeps the per-user data folder with no size limit: every run, project source copy and Baseline that no project store names and that is an hour old goes, unless a parse is reading it.

A run whose owner marker names a Motif file that has been deleted counts as unowned: it goes on the same age rule and its marker goes with it, and the marker no longer stops source copies from being removed. A marker whose Motif file exists but cannot be read still keeps the run and every source copy. The kept per-user entries are counted by reason: `referenced`, `recent`, `withinBudget`, `newest`, `inUse` (a parse is reading it), `failed`, and the refusals `projectFolderMissing` (a registered project's folder is gone, such as an unmounted drive, within the 30-day grace), `storeUnreadable` (a live Motif file cannot be read), `ownerStoreUnreadable` (a run's owner file exists but cannot be read), `markerUnreadable`, `markerInvalid` and `markerLink` (a run's owner marker cannot be read, names no valid path, or is a link).

To see what a prune would do first, add `--dry-run` (MCP: `dryRun`). It runs the same reference walk and reports what would be removed and what would stay, with bytes: the Assessments and their store bytes, then the per-user runs, sources and Baselines counted by family and reason. For the largest kept entries it also lists their retainers, the stores and records (Assessment, Assessment run, ReviewReport, Trial job, Baseline, Proposal) that name them, so you can find what pins gigabytes in `assessment-sources`.

A dry run writes nothing: it opens the project store and the machine store read-only, walks an in-memory copy of the project store, and creates, upgrades, backs up and deletes nothing. If either store is missing or needs an upgrade it refuses with `store.prune-dry-run-no-store` and names the store; run `store prune` without `--dry-run` or any writing command first, then repeat. It takes no parse lease, so it runs while a parse is running, and it keeps a run or source that a live parse is reading as `inUse`, as a real prune does at that moment. It does not cover the sidecar files, old schema backups or the store rewrite, so a real prune can still differ.

```powershell
motif store prune --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --dry-run
```

The result reports the number of Assessments and invocation directories removed and the store file size before and after reclamation. It also reports the store's byte budget and the bytes in use, the kept Assessments counted by reason (such as `openProposal`, `current`, `pinned`, `report`, `openTrial`, `lineage` or `withinLimits`), the kept run directories by reason, and what the per-user data sweep removed and kept. Directories whose ownership cannot be proven are kept; the result reports their count, total size and parent path so they can be inspected. Active readers can postpone reclaiming some space; run the command again after they finish.
