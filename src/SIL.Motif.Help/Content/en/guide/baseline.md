# Baseline

A [Baseline](term:baseline) is Motif’s saved reference copy of a FieldWorks project. Motif uses it to reproduce parser behavior and to compare later results with the project state it measured. It reads the `.fwdata` file on disk, so the Baseline reflects FieldWorks’ last save, not edits still open and unsaved there.

The Baseline is not a backup of linked media, and it is not a live view of FieldWorks. It stays in place until you capture another one with [`baseline capture`](cmd:baseline%20capture). [`assess`](cmd:assess) uses the stored Baseline, and captures one only when the project has none.

If the project has changed since the Baseline, Motif can mark its stored numbers as stale. A stale parse and a change that no longer fits are different things: one is old measurement evidence; the other is a particular pending choice that no longer matches the project. See [Drift](term:drift).
