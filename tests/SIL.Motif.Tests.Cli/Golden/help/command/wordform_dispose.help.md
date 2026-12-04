# Give word types a disposition

`wordform dispose` records that a corpus word type is not a word to analyse: a name, a loan, a word of another language, an abbreviation, a numeral, a non-word, or a misspelling of another word. Each disposition carries the evidence for it, so Coverage can count the type as accounted for instead of leaving it open. It writes Motif's own store beside the project and never the FieldWorks project, so it needs no Proposal and no Apply.

## Example

```text
motif wordform dispose Nairobi Mombasa Kisumu --project <fwdata> --as name --evidence "place names in the Gazetteer"
motif wordform dispose recieve --project <fwdata> --as misspelling --intended receive --evidence "typo for receive in the 1998 print"
motif wordform dispose Kenya --project <fwdata> --as loan --evidence "English toponym" --replace
```

`--as` is one of `name`, `loan`, `other-language`, `abbreviation`, `numeral`, `non-word` or `misspelling` (`artifact` is accepted for `non-word`). `--evidence` is required. A `misspelling` also needs `--intended <form>`, and no other category accepts it. The intended form may be several words, for a run-together misspelling such as `newyork` for "New York"; a form with `;` is refused, so pick one candidate.

- A disposition belongs to a word type, not to one occurrence: it holds for every use of the word in the corpus. Spellings that differ only in Unicode composition are one type. Case is not folded, so give the form as the corpus word list spells it.
- A type that already stands with the same category and intended form is left alone and reported as `already-recorded`.
- A type that stands with a different category or intended form is refused with `disposition.contradiction`, and nothing in the call is written. Add `--replace` to end the standing disposition and record the new one, or [clear it](cmd:wordform%20undispose) first. Either way the earlier disposition stays in the type's history.
- A call writes every form or none. `--by <name>` records who made the call, so give the lane or agent name; the recorder is recorded in the history and it defaults to the signed-in user.
- An agent can call this on the command line and as the MCP tool `motif_wordform_dispose` (`forms`, `category`, `evidence`, `intended`, `replace`); the tool always records the Motif assistant as the recorder. Evidence is required on every call. It changes no grammar, and [wordform undispose](cmd:wordform%20undispose) reverses it. Read dispositions with [disposition show](cmd:disposition%20show) and [disposition list](cmd:disposition%20list).

## Many forms from a file

`wordform dispose --from-file <path> --project <fwdata> [--format tsv|jsonl|ledger|json] [--replace] [--dry-run] [--by <name>] [--json]` records every row of a file in one call, so a lane does not run the command once per word. It is a second form of this command: the same categories, evidence rule, contradiction refusal and `--replace`. The details are on [wordform dispose --from-file](cmd:wordform%20dispose%20--from-file); in short:

- **Formats**: `tsv` (a header naming `form`, `category`, `evidence` and optionally `intended`), `jsonl` (one object per line with those fields) or `ledger` (a grammar lane ledger; only its `Disposition` rows are read). The format is detected from the first line unless `--format` sets it. `--format json` prints the results as one JSON object per row.
- **Per-row refusals**: every row is checked before anything is written. A row with a bad category, no evidence, a missing intended form, an empty form or a contradiction is refused with its line number and a reason, and the other rows are still recorded. The command exits 2 if any row was refused.
- **`--dry-run`**: reports the counts of added, replaced, unchanged and refused rows and the refusals, and writes nothing. Run it first.

## Related commands

- [Dispose word types from a file](cmd:wordform%20dispose%20--from-file) records many forms from a TSV, JSONL or ledger file.
- [Clear word type dispositions](cmd:wordform%20undispose) removes one.
- [Show a word type's disposition](cmd:disposition%20show) shows what stands and what stood before.
- [List word type dispositions](cmd:disposition%20list) pages through everything recorded.
