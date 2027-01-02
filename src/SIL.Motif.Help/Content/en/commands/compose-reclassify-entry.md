# Reclassify an entry

Move an existing entry's stem analysis into another inflection class while retiring named alternate stem allomorphs and clearing stem-name uses on kept stem allomorphs. The entry, its senses, and its stem analysis keep their identities, so approved Readings and cross-references stay attached.

```sh
motif compose-reclassify-entry --project language.fwdata --draft migrate-class \
  --intent '{"entry":"<entry-id>","inflectionClass":"<class-id>","retireAllomorphs":["<form-id>"]}'
```

`entry` and `inflectionClass` are required. `inflectionClass` is either a canonical id of a class belonging to the stem analysis's part of speech (or an ancestor) or `null` to clear the class. `msa` is optional when the entry has exactly one stem analysis and required when it has more than one.

Optional fields:

- `expectedInflectionClass`: canonical id or `null`; when present, Motif verifies that the stem analysis currently holds that class.
- `clearFeatures`: boolean (default `false`); when `true`, deletes the stem analysis's `MsFeatures` alongside the class edit.
- `retireAllomorphs`: array of alternate stem allomorph ids owned by the entry to remove. The lexeme form cannot be retired, and any alternate form still referenced by another object is refused naming the referrer.
- `clearStemNames`: boolean (default `true`); clears `StemNameRA` on kept stem allomorphs (the lexeme form and unretired alternate stem allomorphs). If clearing a stem name leaves a kept alternate form with no stem name and no phonological environment, the compose output warns about it.

Run this command through the CLI or inside `compose-batch` (CLI or MCP `motif_compose_batch`); it is not exposed as a standalone MCP tool. Use an inflection class id returned by an earlier step in the same Draft directly in `inflectionClass`.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to cite every operation this command produces. Review the Dry Run effects and run a Trial on affected words before Finalize; nothing touches the live project until Apply.
