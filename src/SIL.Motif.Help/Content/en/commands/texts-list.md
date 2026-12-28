# List project Texts

`texts list` reads Text records from the project's current Baseline and returns their GUIDs, titles, and interlinearization data.

## When to use it

Use this to find Text GUIDs before choosing them for a Default Selection or an Assessment. The command reads the Baseline, so capture one after saving project changes if you need to see newly added Texts. Titles help a person recognize a Text; the GUID is the stable selector.

## Example

```powershell
motif texts list --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --json
```

## What it prints

Human output lists each Text's title, interlinearization percentage, and GUID. JSON returns those details. A Text of the Genre "Motif" is one Motif wrote itself: no count includes it, so it is listed apart under `notCounted`, with its total and at most 20 titles and GUIDs. A project with no Baseline is refused with `baseline.missing`, and the refusal names `baseline capture`.

## Paging

A page holds as many Texts as fit the 8 KB read budget, or exactly `--limit` (from 1 to 200) when given. `total` says how many there are, and `nextCursor` (human output: `--cursor`) continues the read; pass it back unchanged.

## Related commands

- [Choose a Default Selection](cmd:selection%20set-default) stores Text GUIDs for later runs.
- [Measure a Selection](cmd:assess) can measure words from named Texts.
