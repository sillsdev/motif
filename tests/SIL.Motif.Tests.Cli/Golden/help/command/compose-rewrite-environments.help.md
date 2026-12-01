# Rewrite environments into the default writing system

```sh
motif compose-rewrite-environments --project language.fwdata --draft <name> \
  --intent '{"from":"ta","to":"ta-Latn"}'
```

An environment is one string, so `forms transduce` cannot convert it and a script converter would damage its `[Class]`, `_` and `#`. This command reads each environment the way the parser does, phoneme by phoneme, and writes each literal as that phoneme's first code in `to`. `[Class]` references, `#`, `_` and the leading `/` are kept. The stored string and the new one are both in the Draft's effect.

Compose it in the same Draft, after the phoneme codes are filled in `to` (`motif forms transduce --write`) and `to` is made the default (`compose-set-default-vernacular`): each step sees the Draft's earlier steps, and one Apply switches the project, so the parser is never left half converted. FieldWorks keeps an environment string in the default writing system, so `to` must be the default when this step is composed. An environment with no literal in `from` is left alone, so a second run stages nothing.

Nothing is guessed. One refusal stops the whole Draft and names the environment and the substring or phoneme at fault: a literal that is no phoneme's code, a phoneme matched in `from` that has no code in `to` (no code is invented), a spelling two phonemes share, a `[Class]` that is not exactly one natural class, and optional parentheses or `+`, which a typed environment cannot hold.

FieldWorks has no bulk answer here: a person retypes each environment. This is a faster path over the same `StringRepresentation` (ADR 0003). Phonological rules and affix processes need nothing, because their contexts and inserted segments refer to phoneme objects.

The command stages one write per rewritten environment. It does not change the FieldWorks project; only a person can Apply.
