# Set a text occurrence's analysis

```sh
motif compose-set-text-occurrence-analysis --project language.fwdata --draft <name> \
  --intent '{"segment":"<segmentId>","index":0,"analysis":"<analysisOrGlossId>"}'
```

Assigns `Segment.AnalysesRS[index]` in a project text to an existing `WfiAnalysis`, `WfiGloss`, or bare `WfiWordform` belonging to that occurrence's wordform. Pass `"analysis": null` to reset the slot back to its bare `WfiWordform`. Optional `text` and `paragraph` ids cross-check ownership of the `segment`.

Refuses cleanly when the text, paragraph, segment, index, or target is missing or invalid (`text-occurrence.invalid-target`), when the slot holds punctuation (`text-occurrence.punctuation`), when the target belongs to a different wordform (`text-occurrence.wrong-wordform`), or when the slot changed before Apply (`text-occurrence.stale`).

This command never changes human approvals. It is idempotent: if the slot already holds the target object, nothing is staged. For Paratext Scripture Sources, use `compose-set-occurrence-approval`.
