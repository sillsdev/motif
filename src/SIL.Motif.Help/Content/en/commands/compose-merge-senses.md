# Merge senses

Merge one sense into another sense of the same owner so the two become one sense. Use it when an entry merge left two senses that say the same thing. It runs LibLCM's own sense merge, `LexSense.MergeObject`, which FieldWorks runs when it merges senses.

```sh
motif compose-merge-senses --project language.fwdata --draft duplicates \
  --intent '{"sense":"<sense-to-merge-id>","into":"<sense-that-stays-id>"}'
```

`sense` and `into` are required, `force` is optional, and the intent is closed. The sense named by `sense` ceases to exist; the sense named by `into` stays. Both are senses of the same entry, or sub-senses of the same parent sense.

What the merge does, with no text lost: the merged sense's sub-senses, examples and pictures are added to the sense that stays, every reference to the merged sense (a morph bundle of a parser analysis, a lexical relation, a variant reference) points at the sense that stays, and other text fields that differ are joined.

The command refuses, and changes nothing, unless the senses are true duplicates: the same analysis (equal by LibLCM's `EqualsMsa`), the same gloss and the same definition in every writing system. The refusal names each field that differs, for example `MorphoSyntaxAnalysis`, `Gloss [en]` or `Definition [en]`, with both values. It also refuses a sense merged into itself, senses of different owners, and an id that is not a sense.

With `"force":true` senses that are not true duplicates merge anyway. The Dry Run lists every difference under `differs`, and `forced` is true. Use it only when the two senses are one meaning whose wording differs, and put the wording you keep on the sense that stays first.

The Dry Run lists both senses with their gloss and definition in every writing system, their analysis, and the other text fields that the merge joins. Text in every writing system is bound to the Dry Run; editing it afterward requires a fresh Dry Run.

A Trial records the pair of a merge of true duplicates (a forced merge records none, so every Reading it changes stays visible), so Readings that only name the merged sense are renamed to the sense that stays and are counted as an entry merge, not shown as a change. To merge two entries and their duplicate senses in one Draft, use `compose-merge-lexical-entries` with `mergeDuplicateSenses`.

Use this editor through the CLI or the matching MCP tool, which only stages. Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to cite every operation this command produces. Review the Dry Run effects before Finalize; nothing touches the live project until Apply.
