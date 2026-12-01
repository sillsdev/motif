# Fill forms by converting

```sh
motif forms transduce --project language.fwdata --from ta --to ta-Latn --converter Tamil-Latin
motif forms transduce --project language.fwdata --from ta --to ta-Latn --converter Tamil-Latin --write --draft transduce-tamil
```

FieldWorks converts once and stores the result (Bulk Edit, Transduce); the parser never converts. This does the same: for every lexeme form, allomorph, phoneme code and wordform that has a form in `--from`, it converts it with an ICU transliterator id such as `Tamil-Latin` and fills `--to`, a vernacular writing system the project already has (add it with `compose-add-vernacular-writing-system` and Apply first). The converter is forward only and gives the same output for the same input, in NFC.

Without `--write` nothing is written: it prints filled, skipped and failed counts by kind of form, and the first conversions, so you can read them before staging. A form is skipped when the target already holds text (kept unless `--overwrite`) or already equals the result. It fails when the converter gives nothing for a source form, and, for a wordform, when the result is text that another wordform already holds or another write of the run gives (two wordforms may not share a form; merge them in FieldWorks first). A failed form is not staged. A wordform with no stored `--to` form is one this fills. Examples are at most 20 of each outcome of each kind, and `--write` does not list every write either.

`--write --draft <name>` stages the writes in that Draft (the full MCP profile has the same step as `motif_transduce_forms`). It does not change the FieldWorks project. Finish the Draft, inspect its Dry Run, and Trial; only a person can Apply. Then make the new writing system the default with `compose-set-default-vernacular`.

Environments are not converted here: after the phoneme codes are filled and the default is switched, run `compose-rewrite-environments`. A phoneme code converted from a consonant with an inherent vowel (for example க gives `ka`) must be rewritten when the phoneme is the bare consonant.
