# Open a project

`open` reads a saved FieldWorks language project file and reports its name, its lexical entry count and the ids of its current vernacular and analysis writing systems, and it upgrades an older Motif store beside it. It reads the file in place without building the full project, so it takes seconds, works before a Baseline exists, including while FieldWorks holds the project, and does not change the project. Writing-system names, fonts and style sizes are in `writing-systems`. A writing-system tag with no definition on disk is listed here and refused by the verbs that load the project.

## When to use it

Use `open` to check that a `.fwdata` path names a readable project before you capture a Baseline or inspect its stored evidence.

## Example

```powershell
motif open "C:\FieldWorks\Projects\Koro\Koro.fwdata"
```

## What it prints

Human output summarizes the project. Add `--json` to get the structured project summary for a script or an AI agent.

## Related commands

- [Capture a Baseline](cmd:baseline%20capture) records the saved project state for later measurements.
- [Measure a Selection](cmd:assess) runs PanGloss over chosen words.
