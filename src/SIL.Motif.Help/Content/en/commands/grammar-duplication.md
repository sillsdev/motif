# Show pattern duplication

`grammar duplication` counts the doubled words of the project's stored parse and gives one row per applied ambiguity pattern. It reads the stored parse of the default Selection and the current Baseline's Guide, runs no parser and writes nothing. It is also the MCP tool `motif_grammar_duplication`.

```powershell
motif grammar duplication --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --json
```

## What it says

`words` has the doubled-word counts, the same as `doubledWords` in measure 9 of [grammar progress](cmd:grammar%20progress) when the project declares no corpus Source (a project that does has measure 9 read the corpus parse index, which holds no readings for a pattern to match, so this command still reads the default Selection): `total` doubled words, `accountedFor`, `unaccounted`, and `patternOnly`. A doubled word is accounted for when every reading is approved, or when an applied pattern covers it. A reading a person disapproved stops a pattern excusing the word; nothing else does, and no oracle is consulted: a pattern says "I know these will double up, and that is fine". A pattern-only word has one of a pattern's forms but parses only one way; it is information, never a warning. `words.note` says why no pattern could be read or matched, when that is so.

Each row of `patterns`, most-covering first, gives the pattern's `id`, `name`, `class` (person or agent) and `section`, and:

- `covers`: doubled words whose readings reduce to exactly the pattern's forms.
- `excuses`: covered words the pattern accounts for (not already all approved, no disapproved reading).
- `patternOnly`: words that parse one way and have one of its forms.
- `oneSided` and `oneSidedShare`: words with one of its forms but not covered by it, and their share of covered plus one-sided words.

The answer stays within 8 KB. A report with more patterns ends with `nextCursor` and `nextStep`; `--limit` is the most rows a page holds, never more than fit. With no stored parse the command refuses with `grammar-duplication.no-parse` and names `assess`. Agent attestations are not counted yet: an attested reading is counted as unapproved until the attestation tier exists.

## Related commands

- [Show where a grammar stands](cmd:grammar%20progress) has the counts as one measure.
- `query words --select form,pattern` lists the words a pattern covers.
