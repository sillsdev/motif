# Author a stem-name paradigm

Make a stem name with its regions, put it on stem allomorphs and set the matching Inflection Features on several inflectional affixes, in one call. This is FieldWorks' way to give a pronoun an oblique stem used only with its case suffixes.

```sh
motif compose-author-stem-name-paradigm --project language.fwdata --draft pron-case \
  --intent '{"category":"<pronoun-id>","name":"OBL","ws":"en",
    "regions":[{"choices":[{"feature":"<case-id>","value":"<gen-id>"}]},{"choices":[{"feature":"<case-id>","value":"<dat-id>"}]}],
    "allomorphs":["<oblique-allomorph-id>"],
    "affixes":[{"msa":"<gen-suffix-msa-id>","inflFeats":[{"feature":"<case-id>","value":"<gen-id>"}]},
               {"msa":"<dat-suffix-msa-id>","inflFeats":[{"feature":"<case-id>","value":"<dat-id>"}]}]}'
```

Give `stemName` to reuse an existing stem name, or `category`, `name`, `ws` and `regions` (and optionally `abbreviation`) to author one; not both. Each region is a `choices` list of closed feature and value ids. `allomorphs` and `affixes` are required lists. An allomorph must be a stem allomorph of an entry whose stem category is, or sits under, the stem name's category. An affix is an inflectional affix analysis (its MSA id).

Each affix's existing Inflection Features are kept. A feature it already requires with the same value is left alone; with a different value the call is refused, naming the affix and feature. An allomorph that already has the same stem name is left alone; one with another stem name is refused. An affix is refused only when its values, together with the values the stem's own analysis supplies, give the word nothing any region of the stem name accepts, because the allomorph would never take it. FieldWorks drops a stem name whose regions are all empty and loads an unvalued or complex spec as a structure this check does not follow, so a reused stem name like that restricts nothing here and no affix is refused for it. An affix that requires a value of a feature which the stem analysis holds with another value is refused with `inflection.affix-conflicts-with-stem`, because HermitCrab unifies the two and the word never parses. A region with several features can still pass this check when another affix or the stem supplies the other values. A stem allomorph listed twice, or a feature listed twice on one affix, is refused with `inflection.repeated-allomorph` or `inflection.repeated-feature`. Every unknown id is refused with an `inflection.*` code naming it. A refused call writes nothing to the Draft.

The check is structural. Dry Run does not parse words, so run a Trial with declared words: the stem plus each suffix must parse, and the plain stem plus a suffix and the bare oblique stem must not.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to cite every operation this command produces. Nothing touches the live project until Apply.

## When not to use this

- For one stem allomorph and no affix edits, use `compose-author-stem-name` and `compose-edit-stem-allomorph-stem-name`.
- For a form that depends on sound, use environments, not a stem name.
