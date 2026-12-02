# Screen the corpus

Run `motif query corpus screen --project <fwdata>` to see, for every word type in a project's Texts, whether the grammar **may parse** it, **cannot parse** it, or the screen could not decide (**undecided**). It is a once-over of the whole corpus that you can read beside the smaller set a lane parses, so you can watch the grammar's progress over the corpus without parsing it again each time. The MCP tool `motif_query_corpus_screen` takes the same arguments and returns the same document.

```text
motif query corpus screen --project <fwdata>
motif query corpus screen --project <fwdata> --words-out screen.tsv --json
```

The answer reads "may parse X, cannot parse Y, undecided Z (by reason)", counted twice: by word types and by tokens, where a token is one occurrence in the Texts. The same counts come again by frequency band, 1, 2-4, 5-19, 20-99 and 100+ tokens, so you can see whether the words the grammar cannot parse are the common ones or the rare ones.

The screen names its **backend**, the **grammar identity** and the **corpus digest**. The backend today is `interim: full parse`: the whole corpus is parsed once by `pangloss batch` and the result is kept by grammar, corpus and parser build, in the same cache the readings queries use. A later run on an unchanged grammar and corpus reads that cache and parses nothing. A new backend, `pangloss screen`, replaces the full parse when PanGloss ships it (PanGloss #635); the screen's words and counts keep this shape.

How a word is screened by the interim backend:

- A finished parse with at least one reading is **may parse**.
- A finished parse with no reading is **cannot parse**.
- A parse that stopped at the work limit (`capped`) or the word timeout (`timed-out`), a word the grammar's characters cannot segment (`unsegmentable`) and a word the batch did not answer (`failed`) are **undecided**, with that status as the reason. Undecided words are never counted as parsed or as unparsed, so each figure is a lower bound.

The grammar identity is the parse-input digest: the SHA-256 of the project file and its writing-system (LDML) files, so a change to an exemplar character is a different grammar. The corpus is the word types of the project's Texts with their token counts, unless `--corpus <words.tsv|folder>` names a word list or the project declares `[corpus] source`, which the screen then reads (a `.motif.toml` that cannot be read is refused with its problem, and the Texts are not screened in its place) and states as `corpus: <path> (from [corpus] source)`; indexed corpora are not read yet.

A screen is not a parse figure. It stands beside the real parser's results (the parse state of Texts, Assessment and Trial results), is never added to them, and is never called coverage.

- `--corpus <words.tsv|folder>` screens that word list in place of the Texts and in place of `[corpus] source`.
- `--words-out <words.tsv>` writes one line per word type, `word`, tokens, outcome and reason separated by tabs, after a header line.
- `--no-wait` refuses at once, with `query.parse-index-busy`, when another query is already building the same parse. Without it the command waits and says who holds the build.
- `--json` returns `{backend, grammar: {kind, digest}, corpusDigest, parserIdentity, baselineDigest, takenUtc, types: {mayParse, cannotParse, undecided}, tokens, undecidedByReason, bands, reused, seconds, statement, notes}`.

Each run records its summary in the project's Motif store, keyed by grammar identity, corpus digest, backend and parser build, with the semantic digest of the current Baseline, so a figure can be read over the Baselines it was taken against. It changes nothing in the FieldWorks project.

A project whose Texts hold no word type is refused with `screen.corpus-empty`. A missing PanGloss or a failed parse is refused with the code of the parse index (`query.realizes-index-failed`).

## Related commands

- [Query forms of a word list](cmd:query%20corpus%20forms) reads the same parse for the words that carry a morpheme.
- [Show progress](cmd:progress) reports the Texts' progress from the project's saved judgements.
