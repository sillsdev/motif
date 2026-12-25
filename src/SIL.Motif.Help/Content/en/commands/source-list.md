# List Sources

`source list` reads the project's "Motif Sources" list from the current Baseline and prints one row per Source: its id, name, status, kind, Context or path, and the reason when the item cannot be used. A bad item never hides the others.

## Example

```text
motif source list --project Koro.fwdata --json
```

Removed Sources are hidden; `--all` shows them. The list does not open the live FieldWorks project, so `isStale` says whether FieldWorks has saved since the Baseline. A project with no Baseline yet or no such list has no Sources. A list named "Motif Sources" or that name followed by digits counts as the Sources list.

## Warnings

FieldWorks Send/Receive renames a second list of the same name by adding digits ("Motif Sources1"). `source list` reads every such list and merges their Sources; when there is more than one, the result carries `warnings` (in text, `warning:` lines). Each warning names the extra list and its guid and says which list new Sources go to: the earliest-created one, ties broken by guid. To merge them, open FieldWorks, move the items of the extra list into the first (cut and paste in the list editor, keeping each item's links), then delete the empty list. An edit stays in the list that holds the Source. An id held by both lists marks both items unusable until one is renamed.

## Paging

A page holds as many Sources as fit the 8 KB read budget, or exactly `--limit` (from 1 to 200) when given. `total` says how many there are, and `nextCursor` (human output: `--cursor`) continues the read; pass it back unchanged.

## Related commands

- [Show one Source](cmd:source%20show) reads a Source's Context ranges and folder.
- [Place a chapter](cmd:source%20where) says where a chapter sits.

A single Source whose Context ranges or text alone would pass 8 KB is cut to fit, and `notShown` counts what was left out by field (names, paths, folders and filters are shortened too); `nextStep` names the read, with `--limit 1`, that returns the row whole.
