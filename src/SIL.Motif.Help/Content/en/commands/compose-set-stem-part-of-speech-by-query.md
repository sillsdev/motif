# Set stem category by query

Use this command to give every stem a query selects one part of speech, as one reviewed intent instead of one per stem, for example to retag thousands of stems to a new compound head category.

```sh
motif compose-set-stem-part-of-speech-by-query --project language.fwdata --draft sme-r7c \
  --intent '{"query":{"category":"<old-category-id>","finalLetters":"d"},"partOfSpeech":"<new-category-id>","expectedCount":4414}'
```

`query` takes `category`, `finalLetters`, `hasFeature`, `lacksFeature` and `glossContains`, the same as `compose-tag-stems-by-query`. Give at least one; every one given must hold. The query reads each stem once. It selects stems of lexical entries; the member analyses of a compound rule are not stems, so retarget those with `compose-edit-compound-rule`.

`expectedCount` is optional and guards the set: read the stems first (for example `motif query entries --select id,headword,part-of-speech --where '<conditions>'`), then give their number. A different number stops the whole intent. A stem already in the new category counts toward it and contributes no operation, so the command can be repeated.

Every stem that changes is one operation of the Draft, guarded by the category it holds now, so the Dry Run lists each stem it changes. The compose step also summarises the counts, the categories the stems leave and the first ten stems by headword. Moving a stem keeps its inflection class and features only when the new category or an ancestor carries them; the Dry Run warns for each group of stems that lose one, with a count and five examples. Moving back does not restore a dropped class or feature, so make the new category or an ancestor carry it first.

Refusals, each with a code and a next step: `set-stem-part-of-speech-by-query.needs-condition` (no condition would select every stem), `set-stem-part-of-speech-by-query.matches-nothing`, `set-stem-part-of-speech-by-query.already-there` (every selected stem already has the category) and `set-stem-part-of-speech-by-query.count-differs` (the message gives the number found).

Use this editor through the CLI. Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to cite every operation this command produces. Review the Dry Run effects before Finalize; nothing touches the live project until Apply.
