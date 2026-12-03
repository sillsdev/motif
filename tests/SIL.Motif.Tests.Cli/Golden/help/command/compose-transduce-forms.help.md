# Fill forms by converting

This is the composer behind `motif forms transduce --write --draft <name>`, which is the one CLI route. An agent in the full MCP profile reaches the same write as `motif_transduce_forms`; it is not in the default profile.

```json
{"draft": "transduce-tamil", "from": "ta", "to": "ta-Latn", "converter": "Tamil-Latin"}
```

Stages one write for every lexeme form, allomorph, phoneme code and wordform that has a form in `from` and an empty (or, with `"overwrite":true`, different) form in `to`, converted with the ICU transliterator `converter`, or with custom ICU transform `rules` text (give one of the two; `rulesSha256` is optional and must match), limited to `kinds` such as `"lexeme,wordform"` (lexeme, allomorph, phoneme-code, wordform; default all). `to` must already be a vernacular writing system of the project. The reply gives counts by kind and at most 20 examples of each outcome of each kind, never a line for every write. A wordform whose result is text another wordform already holds, or another write of the same run gives, is counted as failed and not staged: two wordforms may not share a form. Run `motif forms transduce` first to read the counts.

Environments are not covered, because an environment is one string; in the same Draft after the default is switched, rewrite them with `compose-rewrite-environments`.

The writes are staged in the Draft. They do not change the FieldWorks project; only a person can Apply.

## Move a script project to a phonemic default

This takes two Drafts, because `forms transduce` plans against the project as it is now, so a person must apply the new writing system first.

1. Draft 1 adds the writing system; a person applies it.
   ```sh
   motif new --project language.fwdata --draft add-latin --label "Add the Latin writing system"
   motif compose-add-vernacular-writing-system --project language.fwdata --draft add-latin --intent '{"ws":"ta-Latn","name":"Tamil (phonemic)"}'
   motif proposal rationale <proposalId> --project language.fwdata --text "Adds ta-Latn so the grammar can be written in a phonemic script"
   motif finalize --project language.fwdata --draft add-latin
   motif dry-run --project language.fwdata <proposalId> --wait
   # a person runs: motif apply --proposal <proposalId> --project language.fwdata
   ```
2. Draft 2 fills and switches, and a person applies it after the Trial.
   ```sh
   motif new --project language.fwdata --draft to-latin --label "Make ta-Latn the default"
   motif forms transduce --project language.fwdata --from ta --to ta-Latn --converter Tamil-Latin --write --draft to-latin
   ```
   Then rewrite the phoneme codes the converter got wrong (`compose-edit-phoneme`), stage `compose-set-default-vernacular` for `ta-Latn`, and last stage `compose-rewrite-environments` in the same Draft (`--intent '{"from":"ta","to":"ta-Latn"}'`), which needs `ta-Latn` already default. The set-default step warns, with counts by kind, of any phoneme code, lexeme form, allomorph or wordform that still has no `ta-Latn` form, and about how many environments still look spelled in the old script, because the parser then fails on them; the environment count is what the rewrite step then rewrites, and it counts the same environments by the same segmentation. Write the Rationale, finalize, run `dry-run` and `trial`, then hand the Proposal to a person to apply.

