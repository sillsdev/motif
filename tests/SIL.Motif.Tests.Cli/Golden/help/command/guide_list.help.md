# List the Grammar Guide sections

`guide list --project <fwdata> [--json]` lists the sections of the Grammar Guide in the current Baseline, each with its `GDR-n` number, title and parent. It reads the Baseline only, so a project with no captured Baseline says "No Baseline yet" and lists nothing. Capture one with `motif baseline capture --project <fwdata>` after the first Guide is applied.

```text
motif guide list --project Koro.fwdata
```

Over MCP, call `motif_guide_show` with no `id`: it returns the same list. Give an `id` to read one section; `format` and `as_of` apply only then and are refused without it.
