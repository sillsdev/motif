# Fill forms by converting

This is the composer behind `motif forms transduce --write --draft <name>`, which is the one CLI route. An agent in the full MCP profile reaches the same write as `motif_transduce_forms`; it is not in the default profile.

```json
{"draft": "transduce-tamil", "from": "ta", "to": "ta-Latn", "converter": "Tamil-Latin"}
```

Stages one write for every lexeme form, allomorph, phoneme code and wordform that has a form in `from` and an empty (or, with `"overwrite":true`, different) form in `to`, converted with the ICU transliterator `converter`, or with custom ICU transform `rules` text (give one of the two; `rulesSha256` is optional and must match), limited to `kinds` such as `"lexeme,wordform"` (lexeme, allomorph, phoneme-code, wordform; default all). `to` must already be a vernacular writing system of the project. The reply gives counts by kind and at most 20 examples of each outcome of each kind, never a line for every write. A wordform whose result is text another wordform already holds, or another write of the same run gives, is counted as failed and not staged: two wordforms may not share a form. Run `motif forms transduce` first to read the counts.

Environments are not covered, because an environment is one string; in the same Draft after the default is switched, rewrite them with `compose-rewrite-environments`.

The writes are staged in the Draft. They do not change the FieldWorks project; nothing touches the live project until Apply.

The whole switch, in order, is in [writing systems](cmd:writing-systems).
