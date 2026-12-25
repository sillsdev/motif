# Author an environment

Stages an environment with explicitly declared left and right contexts in a Draft. Contexts use project phonemes and natural classes, plus the word boundary `#` at the outer edge. An environment cannot hold a morpheme boundary or any other boundary marker, because the parser ignores such an environment and the form would be unconstrained. To condition a change on a morpheme boundary, use a phonological rule ([author a phonological rule](cmd:compose-author-phonological-rule)). Nothing touches the live project until Apply.

The Dry Run lists a note for the environment that prints the letters of every phoneme in its contexts beside the phoneme's label. A label is a romanised name, so a dependent vowel sign and an independent vowel can share one; check the letters before you Apply. `motif query objects --where "class is phoneme"` shows the same letters in its `graphemes` column.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to record the source on every operation this command produces.
