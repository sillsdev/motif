# Rewrite environments into the default writing system

```sh
motif compose-rewrite-environments --project language.fwdata --draft <name> \
  --intent '{"from":"ta","to":"ta-Latn"}'
```

An environment is one string, so `forms transduce` cannot convert it and a script converter would damage its `[Class]`, `_` and `#`. This command reads each environment the way the parser does, phoneme by phoneme, and writes each literal as that phoneme's first code in `to`. `[Class]` references, `#`, `_` and the leading `/` are kept. The stored string and the new one are both in the Draft's effect.

`drop` lists literal codes of `from` to delete while rewriting, for a code that has no phonemic segment in `to`, such as the Tamil pulli:

```sh
motif compose-rewrite-environments --project language.fwdata --draft <name> \
  --intent '{"from":"ta","to":"ta-Latn","drop":["்"]}'
```

`/ க ள ் _` becomes `/ k ḷ _` and `/ [Cw] ் _` becomes `/ [Cw] _`. Each dropped code must be a code of some phoneme in `from`, or the composer refuses. If dropping leaves one side of an environment with nothing but boundaries (`/ ் _`), that environment is refused as "dropping leaves an empty context", and nothing is guessed. The reply lists each environment a drop changed, with the number of codes removed. `drop` removes a code that has no phonemic segment even when the phoneme's `to` code is spelled the same as its `from` code. A literal that is spelled the same in both writing systems but is not in the script of `to` (a Tamil vowel sign or pulli left in `ta-Latn` unchanged) is refused with the environment id, text and reason, never skipped: give the phoneme a different `to` code, list it in `drop`, or retire it. `drop` is how a code with no phonemic segment is handled in environments; the phoneme itself is then removed with `compose-retire-phoneme`.

The whole switch, in order, is in [writing systems](cmd:writing-systems). Compose it in the same Draft, after the phoneme codes are filled in `to` (`motif forms transduce --write`) and `to` is made the default (`compose-set-default-vernacular`): each step sees the Draft's earlier steps, and one Apply switches the project, so the parser is never left half converted. FieldWorks keeps an environment string in the default writing system, so `to` must be the default when this step is composed. An environment with no literal in `from` is left alone, so a second run stages nothing.

Nothing is guessed. One refusal stops the whole Draft. Its message gives the count and the first three; every refused environment is in `detail.environments[]` of the `--json` failure, each with `id`, `text` and `reason`. Each reason names the environment and the substring or phoneme at fault: a literal that is no phoneme's code, a phoneme matched in `from` that has no code in `to` (no code is invented), a spelling two phonemes share, a `[Class]` that is not exactly one natural class, and optional parentheses or `+`, which a typed environment cannot hold.

FieldWorks has no bulk answer here: a person retypes each environment. This is a faster path over the same `StringRepresentation` (ADR 0003). Phonological rules and affix processes need nothing, because their contexts and inserted segments refer to phoneme objects.

The command stages one write per rewritten environment. It does not change the FieldWorks project; nothing touches the live project until Apply.
