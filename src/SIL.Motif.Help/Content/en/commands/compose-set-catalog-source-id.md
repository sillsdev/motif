# Set catalog source id

```sh
motif compose-set-catalog-source-id --project language.fwdata --draft <name> \
  --intent '{"target":"<id>","catalogSourceId":"Verb"}'
```

Sets or clears the `CatalogSourceId` field on any supported FieldWorks grammar object:

- `PartOfSpeech` (e.g., `Verb`, `Noun`, `ProperNoun`, `Adjective`, `Adverb`, `Numeral`)
- `FsComplexFeature` (e.g., `cSubjAgr`, `cObjAgr`, `cPossessorAgr`)
- `FsFeatStrucType` (e.g., `tSubjAgr`, `tObjAgr`, `tPossessorAgr`)
- `FsClosedFeature` (e.g., `fPers`, `fNum`, `fGender`, `fClass`, `fTense`, `fAspect`, `fMood`)
- `FsSymFeatVal`

Pass a non-empty string to set `catalogSourceId`, or `null` / `""` to clear it. An unknown target id or an object of an unsupported class is refused with `catalog-source-id.invalid-target`. Asking for the value the object already holds stages nothing and reports a `compose.nothing-staged` advisory.

The command stages one write in the Draft. It does not change the FieldWorks project until Apply.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to record the source on the operation this command produces.
