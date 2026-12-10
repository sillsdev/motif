# Import a lexicon document

`motif import lexicon-document --project <fwdata> --file <path> [--draft <name>] [--json]` reads a PanGloss lexicon document of the stems a speller added and stages one new lexical entry for each, in one Draft. Without `--draft` it is a dry run that writes nothing. It never applies: a person reviews the Draft and applies it. Staging a Draft is open to an agent.

Only `schemaVersion` 2 is read, with camelCase keys and no unknown field at any level. Any other version is refused with `lexicon-document.schema-unsupported`, and a file of the wrong shape with `lexicon-document.invalid`.

Each stem becomes an entry with a stem lexeme form in the default vernacular writing system, one sense whose gloss is in the document's `glossLanguage` (the default analysis language when it has none) and one stem analysis. The entry takes the GUID its `pgl_` id encodes, so after Apply PanGloss finds the official entry and marks the stem superseded. The stem's one class signature gives the analysis: its part of speech, its inflection class and its exception features. The grammar fingerprint is not checked.

A stem is not staged, and is counted, when:

- the project already has an entry with its GUID, or one with the same form, part of speech and gloss (`skippedIdentical`);
- the document marks it superseded (`skippedSuperseded`).

A stem that cannot be mapped is never dropped: it is listed in `unmapped` (up to 50, with `unmappedCount` for all) with its id, stem and reason. The reasons are an inactive stem, no gloss, a gloss language that is not an analysis language of the project, no or several class signatures, a part of speech or MPR feature that is not an object of the project, an inflection class of another part of speech, an MPR feature that is neither an inflection class nor an exception feature, and a syntactic feature, which a stem analysis cannot hold.

A call that leaves nothing to stage is refused with `lexicon-document.nothing-to-stage`, and no Draft is made.
