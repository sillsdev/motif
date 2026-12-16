# Import a lexicon document

`motif import lexicon-document --project <fwdata> --file <path> [--draft <name>] [--cursor <c>] [--limit <n>] [--json]` reads a PanGloss lexicon document of the stems a speller added and stages one new lexical entry for each, in one Draft. Without `--draft` it is a dry run that writes nothing. It never applies: a person reviews the Draft and applies it. Staging a Draft is open to an agent.

Only `schemaVersion` 2 is read, with camelCase keys and no unknown field at any level. Any other version is refused with `lexicon-document.schema-unsupported`, and a file of the wrong shape with `lexicon-document.invalid`.

Each stem becomes an entry with a stem lexeme form in the default vernacular writing system, one sense whose gloss is in the document's `glossLanguage` (the default analysis language when it has none) and one stem analysis. The entry takes the GUID its `pgl_` id encodes, so after Apply PanGloss finds the official entry and marks the stem superseded. The stem's one class signature gives the analysis: its part of speech, its inflection class and its exception features. The response carries the document's `sourceGrammarFingerprint` so you can compare it with the grammar you use; Motif has no comparable fingerprint of the project, so it does not check it. A stem whose part of speech or classes are not in the project is reported as unmapped, never staged wrongly. A stem with the same form, part of speech and gloss as an existing entry counts as identical whatever its inflection class and exception features, and the gloss is read in the document's gloss language.

A stem is not staged, and is counted, when:

- the project already has an entry with its GUID, or one with the whole analysis: the same form, part of speech, gloss, inflection class and exception features (`skippedIdentical`);
- the document marks it superseded (`skippedSuperseded`).

A stem that shares an existing entry's form, part of speech and gloss but differs in its inflection class or exception features is staged all the same and listed in `nearMatches` (the first 25, `nearMatchCount` the total), each naming the entry it nearly repeats, where that entry is and what differs; the dry run lists them too.

A stem that cannot be mapped is never dropped: it is listed in `unmapped` with its id, stem and reason. `unmappedCount` is the total; a page holds 25 (`--limit`, at most 200), and `nextCursor` names the next page, passed back as `--cursor`. The reasons are an inactive stem, no gloss, a gloss language that is not an analysis language of the project, no or several class signatures, a part of speech or MPR feature that is not an object of the project, an inflection class of another part of speech, an MPR feature that is neither an inflection class nor an exception feature, an empty stem, and a syntactic feature, which Motif does not import yet.

An entry id that is already the id of an object that is not a lexical entry refuses the whole call with `lexicon-document.guid-taken`. If the project changes between the preview and the stage, nothing is staged, the empty Draft is discarded and the refusal is `lexicon-document.changed-since-preview`. The reader holds the document to what PanGloss's own reader accepts: dates of the form `yyyy-MM-dd HH:mm:ss.fff`, unique signature ids and entry ids, no repeated JSON key, string diagnostics and official entry ids.

A call that leaves nothing to stage is refused with `lexicon-document.nothing-to-stage`, and no Draft is made.
