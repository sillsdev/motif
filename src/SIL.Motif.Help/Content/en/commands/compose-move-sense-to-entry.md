# Move a sense to an entry

Move one sense of an entry, with its glosses, definitions, examples, sub-senses and import residue, into either a new entry of its own or an existing target entry. Use new-entry mode when an import folded a derived word into its root as a sense, such as `kaayu` inside `ayu`: the word gets its own lexeme form and analysis, and the root keeps its other senses. Use existing-entry mode (`targetEntry`) when the target entry already exists and you want to move only this sense without merging unrelated senses.

```sh
motif compose-move-sense-to-entry --project language.fwdata --draft ceb-d002 \
  --intent '{"sense":"<sense-id>","form":"kaayu","formWs":"ceb","morphType":"<stem-morph-type-id>"}'

motif compose-move-sense-to-entry --project language.fwdata --draft ceb-d002 \
  --intent '{"sense":"<sense-id>","targetEntry":"<entry-id>","targetAnalysis":"<analysis-id>"}'
```

`sense` is required, and the intent is closed. Give either:

- **new-entry mode:** `form`, `formWs` and `morphType`, plus optional `msa` (same shape as `compose-author-lexical-entry`: `kind` of `stem`, `inflectional`, `derivational` or `unclassified` with its `category`, and `toCategory`, `slots` or `inflectionClass` where the kind has them). Without `msa` the new entry gets a copy of the sense's own analysis, which is what FieldWorks' "move sense to a copy of its entry" does. A copy is refused when the analysis has no category, or carries anything a copy would drop, such as features; give `msa` then.
- **existing-entry mode:** `targetEntry` and optional `targetAnalysis` (an analysis owned by `targetEntry`). Without `targetAnalysis`, Motif uses the target entry's only analysis and refuses if the target entry has none or several.

The two modes are mutually exclusive.

The sense keeps its identity, glosses, definitions, examples, sub-senses and import residue. In new-entry mode it becomes the only sense of the new entry; in existing-entry mode it is appended to `targetEntry`'s senses. It and its sub-senses point at the target entry's analysis. The old entry's analysis is removed only when no remaining sense uses it and nothing else refers to it, so the root stays valid.

The command refuses, and changes nothing, when:

- the sense is the only sense of its entry, unless the entry stays a variant of an entry or sense that has a stem analysis (see `compose-delete-sense`);
- the sense is a sub-sense; only a top-level sense moves;
- a sub-sense has an analysis different from the sense's own;
- a parser analysis (morph bundle) still refers to the sense, because its morph and analysis would no longer match; retarget it first;
- in new-entry mode, the morph type and the analysis disagree, for example a stem analysis on a suffix;
- in existing-entry mode, `targetEntry` does not exist, equals the sense's current entry, has no analysis, has several analyses without `targetAnalysis`, or `targetAnalysis` does not belong to `targetEntry` or disagrees with its lexeme form.

A Draft may move several senses out of one root. Each move is composed against the Draft's earlier steps, so the second move sees the first one's result. The Dry Run lists the old entry's senses, the new entry's senses and the sense's analysis; each operation carries a rationale, and the Draft still needs its own (`proposal rationale`) before Finalize.

Use this editor through the CLI. Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to cite every operation this command produces. Review the Dry Run effects before Finalize; nothing touches the live project until Apply.
