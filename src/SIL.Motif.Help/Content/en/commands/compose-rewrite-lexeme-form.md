# Rewrite lexeme forms

```sh
motif compose-rewrite-lexeme-form --project language.fwdata --draft <name> \
  --intent '{"foldStressMarks":false,"entries":[{"entryGuid":"<id>","writingSystem":"qaa","expectedForm":"pata","newForm":"pātaʔ"}]}'
```

Rewrites the lexeme forms of existing entries, many in one Draft, preserving each form's identity, references, conditions and other writing-system alternatives. Each entry names its writing system and the `expectedForm` it holds now; a different current form refuses the whole batch and stages nothing. Give an explicit `newForm` with `foldStressMarks=false` to restore an underlying distinction from selected evidence.

A parser form may carry represented segments, vowel quantity or lexical stress that running spelling omits. Keep the form nonabstract and each phoneme's representation nonempty. Morphology and sound rules use those distinctions before final ordered rules realize the unmarked written word. Marked dictionary spellings may stay in Citation Form. Restoring information requires source evidence; the command cannot infer missing stops or quantity from plain spelling.

The initial proof targets unmarked running text using simultaneous regular rules ordered on Morphology, with empty Clitics and Surface strata, `NotOnClitics=true`, empty `HC/Strata` and `HC/DelReapps=0` (the FieldWorks default). A value of 0 still permits inverse deletion. Attached clitics and multiple cycles require separately proved domains. PanGloss 0.15.2 completes the generic `patʔa` → `pat-a` proof; the reference hc.dll hangs beyond 600 seconds on `pat-a` with the full simultaneous chain, so parity for that case is unproved.

The legacy `foldStressMarks` option computes the new form from `expectedForm` and requires `newForm` to be omitted: decompose to NFD, remove only U+0300 (grave), U+0301 (acute), U+0302 (circumflex), U+0304 (macron) and U+030C (caron), recompose to NFC. Every other mark, such as the tilde of n-tilde, is kept. This is a destructive spelling fold, not a phonological realization. In Wolff's Cebuano notation acute marks length, grave marks a following glottal stop, and caron marks exceptional stress. Do not fold a distinction needed by the grammar; retaining it only in Citation Form cannot condition parsing.

`setEmptyCitationForm` copies the old lexeme spelling into an empty Citation Form in that writing system. It leaves an existing Citation Form alone and skips an entry whose lexeme form would not change. To preserve a different selected source headword, use [Edit a citation form](cmd:compose-edit-citation-form). To edit an existing ordinary alternate, use [Edit an allomorph form](cmd:compose-edit-allomorph-form).

## Rewrite by pattern

```sh
motif compose-rewrite-lexeme-form --project language.fwdata --draft <name> \
  --intent '{"where":"form@etu ~ \"\\*\\*\"","writingSystem":"etu","pattern":" \\*\\* \\(w\\)$","replacement":""}'
```

Instead of an `entries` list, give `where`, `writingSystem`, `pattern` and `replacement` (exactly one of `entries` or `where`). Motif selects the entries with the engine behind `motif query entries --where`, so the selection is the rows that read shows. For each selected entry it matches the .NET regular expression `pattern` against the stored lexeme form in `writingSystem` and replaces every match with `replacement` (`$1` groups work; an empty replacement deletes the match). The pattern sees the stored form, so an affix marker the project holds as literal text can be matched; filter the `where` by morph type when that matters. Pattern, replacement and form are all compared and written in NFC, so write a composed letter literally, not as a decomposed escape. A form that takes longer than 2 seconds refuses the whole batch.

Each entry's current form is recorded when the Draft is staged. The Dry Run lists every form before and after, and its count is the number of forms the pattern changed. An entry the pattern does not change (an NFC-only difference counts as unchanged), or that has no lexeme form in that writing system, is left out. Staging writes nothing to the project. If a form changes between the Dry Run and Apply, Apply refuses as drift and asks for a new Dry Run; a form that changed between staging and the Dry Run appears in the Dry Run as its current form, so read the pairs before you Apply.

It rewrites only the lexeme form (the `MoForm` of the entry) in the one writing system; citation forms, alternate forms and allomorphs are not touched. `setEmptyCitationForm` works with it; `foldStressMarks` does not.

Refusals, each with a code and a next step: `rewrite-lexeme-form.choose-one` (both or neither of `entries` and `where`), `rewrite-lexeme-form.pattern-invalid` (not a regular expression), `rewrite-lexeme-form.pattern-timeout` (names the form; nothing is staged), `rewrite-lexeme-form.where-invalid`, `rewrite-lexeme-form.pattern-matches-nothing` (no selected form changes) and `rewrite-lexeme-form.empty-form` (forms would be left empty; the message gives the count and the first ten).

The command stages writes in the Draft. Finish the Draft, inspect its Dry Run and Trial the actual written words; nothing touches the live project until Apply. A spelling-only result cannot prove quantity or stress erased before output.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to record the source on the operations this command produces.
