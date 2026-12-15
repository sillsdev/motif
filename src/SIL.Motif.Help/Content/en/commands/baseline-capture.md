# Capture a Baseline

`baseline capture --project` reads a saved `.fwdata` file and creates or reuses a file-backed Baseline. You can name a Known project by its name or pass its `.fwdata` path. The capture represents the project as of FieldWorks' last save.

## When to use it

Use this when a later Dry Run or Assessment should be measured against the latest saved project state. FieldWorks may remain open, but unsaved in-memory edits are not part of the capture.

## After a store upgrade

Use `baseline capture` after an upgrade only when the upgrade output, or a "no Baseline yet" refusal, says the store upgrade dropped the Baseline; otherwise the upgrade kept the Baseline and its Assessments as they were, and the job runner queues the Source index again on its next start. The upgrade output lists each computed result as kept or dropped, with the command that rebuilds each dropped one.

## A copied project whose Baseline folder is gone

A project copied with its store may name a Baseline folder that the original's later capture released. A command that may write the store and needs the Baseline then captures the project again from its own saved file, raises an `info` notice in `notices[]` saying it did, and carries on. The notice says whether the project changed since the old Baseline and, if so, gives both Baseline tokens. A command that already wrote to the store before it met the missing Baseline does not recapture: it refuses with `baseline.missing`. A store that `store relocate` moved before its rows followed the path is adopted under the new path on that first write. Commands that never recapture (the Read class, Dry Run, Stats, Compare, Explain, Parsimony view, Grammar check and the job controls) do not: they refuse with `baseline.missing` and name `baseline capture`, which you run yourself.

## Example

```powershell
motif baseline capture --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --json
```

## Foreground-only capture

By default a capture also queues a Source index refresh and a Parsimony Baseline bundle job, and wakes the job runner, so work can commit after the command returns. Add `--no-background` (MCP `no_background`) to publish the same Baseline and queue nothing: no Source index job, no Parsimony job, no runner wake. Use it when a workflow holds a lock or an admission that ends when the command returns. The Source index is marked pending, not refreshed; a later `baseline capture` or Apply without the switch brings it current. A runner start does not. Assess, Dry Run, Trial and Apply take the same switch, so a gate sequence can stay foreground to its last command.

```powershell
motif baseline capture --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --no-background --json
```

## What it prints

The response identifies the project, Baseline digest, capture time, source save time, and whether the published bytes were reused. JSON returns the Baseline token and capture facts.

## Related commands

- [Measure a Selection](cmd:assess) ensures a Baseline exists before recording parser evidence.
