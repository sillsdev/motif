# Phonological rules

A phonological rule says how a sound changes next to other sounds, and the environment states where. When the evidence supports one rule across many forms, a rule is better than listing a separate spelling for every context.

## What the work needs

- Establish the underlying sound and the contexts where its surface form changes before writing anything.
- Describe the input, the output and the contexts with phonemes or natural classes. Keep the context narrow enough to exclude unrelated sounds.
- Record rule order, and whether the pattern applies simultaneously or iteratively, when that changes the result.

## Composers, in order

1. `compose-author-phoneme` and `compose-author-natural-class` supply the sounds and classes the rule names.
2. `compose-author-environment` states the context when the rule or an allomorph needs a reusable one.
3. `compose-author-phonological-rule` creates the rule itself, including feature changes and alpha agreement or disagreement (see `motif help guide:encoding/feature-rules --full`).
4. `compose-author-metathesis-rule` creates a rule in which two neighbouring sounds trade places.
5. `compose-relink-natural-class` moves rules and environments to a corrected class.
6. `compose-set-not-on-clitics` chooses whether the project's rules also run on a word with its clitic attached; by default they run before the clitic attaches.
7. `compose-set-active-parser` chooses whether FieldWorks parses with XAmple or HermitCrab; phonological rules only run under HermitCrab, and Motif's own Trials always use HermitCrab.

## Pitfalls

- Do not duplicate a whole affix for each place of articulation when one rule accounts for the alternation.
- Do not write a rule that changes every nasal merely because some nasals assimilate.
- Treat deletion, exceptional spellings and lexical restrictions as separate decisions. Do not hide them in an over-broad rule.
- For the rule-based parser, every phoneme in the orthography must be defined and phonological features must tell each phoneme apart (Black §6.2).
- An insertion rule whose left context ends with the morpheme boundary '+' does not apply in parsing (FieldWorks' Hermit Crab and PanGloss agree); put '+' at the right of the insertion site.
- Check with attested forms for each conditioning context, forms where the sound should stay unchanged, and words that should not become valid.
