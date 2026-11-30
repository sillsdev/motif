# Fill a writing system by converting another

```sh
motif compose-transduce-forms --project language.fwdata --draft <name> \
  --intent '{"from":"ta","to":"ta-Latn","converter":"Tamil-Latin"}'
```

Stages one write for every lexeme form, allomorph, phoneme code and wordform that has a form in `from` and an empty (or, with `"overwrite":true`, different) form in `to`, converted with the ICU transliterator `converter`. `to` must already be a vernacular writing system of the project. `motif forms transduce` counts the same writes first and stages them with `--write`.

The command stages the writes in the Draft. It does not change the FieldWorks project; only a person can Apply.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to record the source on the operations this command produces.
