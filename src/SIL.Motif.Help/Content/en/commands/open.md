# Open a project

`open` reads a saved FieldWorks language project file and reports its name, its lexical entry count and the ids of its current vernacular and analysis writing systems, and it upgrades an older Motif store beside it. It reads the file in place without building the full project, so it takes seconds, works before a Baseline exists, including while FieldWorks holds the project, and does not change the project. Writing-system names, fonts and style sizes are in `writing-systems`. A writing-system tag with no definition on disk is listed here and refused by the verbs that load the project.

## Upgrading an older store

`motif open <fwdata> [--delete-saved-results] [--json]`

An upgrade keeps Proposals, decisions and Receipts, and never touches the Grammar Guide, which lives in the FieldWorks project. It cannot keep saved results: background Jobs, Assessments, word results and review reports. When the store holds any, `open` refuses with `store.upgrade-deletes-results`, says how many of each would go, and changes nothing. `--delete-saved-results` runs the upgrade; the old store is kept as a backup. Then run `motif baseline capture --project <fwdata>` and Trial again each Proposal you still need. A store with no saved results is upgraded at once. No other command upgrades a store: each refuses an older one and names `open`.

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
