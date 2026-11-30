# Make a vernacular writing system the default

```sh
motif compose-set-default-vernacular --project language.fwdata --draft <name> \
  --intent '{"ws":"ta-Latn"}'
```

Moves one current vernacular writing system to the front of the list, keeping the others in their order. The parser and the phoneme inventory read the first one. `ws` must already be a current vernacular writing system; add it first with `compose-add-vernacular-writing-system` (in an earlier Draft, or earlier in this one).

A grapheme that stands for a consonant and a vowel together (a Tamil letter with its inherent a) cannot be a phoneme code, so a script like that is kept as a later vernacular writing system and a phonemic writing system, filled by `motif forms transduce`, is made the default.

The command stages one write in the Draft. It does not change the FieldWorks project; only a person can Apply.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to record the source on the operation this command produces.
