# Set a morph bundle's sense

```sh
motif compose-set-morph-bundle-sense --project language.fwdata --draft <name> \
  --intent '{"analysis":"<analysisId>","index":0,"sense":"<senseId>"}'
```

Sets or clears `WfiMorphBundle.SenseRA` at `index` (0-based into `MorphBundlesOS`) on an existing `WfiAnalysis` so FieldWorks' interlinear view shows the morph's gloss. Pass `"sense": null` to clear the link.

Refuses cleanly when the analysis does not exist or `index` is out of range (`morph-bundle.invalid-target`), when the sense is missing or not a `LexSense` (`morph-bundle.sense-invalid`), or when the sense belongs to a different `LexEntry` than the bundle's form or MSA (`morph-bundle.sense-wrong-entry`).

This command never changes human approvals. It is idempotent: if the bundle already holds that sense, nothing is staged. When adding a new reading with `compose-edit-analysis-decision`, pass optional `sense` directly on each morph.
