# Give word types a disposition

`wordform dispose` stages a decision paragraph into a Draft's Decisions Text saying that a corpus word type is not a word to analyse: a word of another language, an abbreviation, a numeral, a non-word, or a misspelling of another word. After Apply, Coverage and word queries read the disposition back from the saved FieldWorks project. `name`, `loan`, `doubtful`, `duplicate` and `sense` are no longer decisions.

## Example

```text
motif wordform dispose okay --project <fwdata> --draft decisions --as other-language --evidence "English loan quotation"
motif wordform dispose recieve --project <fwdata> --draft decisions --as misspelling --intended receive --evidence "typo for receive in the 1998 print"
motif wordform dispose okay --project <fwdata> --draft decisions --as abbreviation --evidence "acronym" --replace
```

`--draft <name>` is required. `--source <id>` names the Source whose Decisions Text receives the paragraphs; left out, it uses `project` (`Motif · Decisions · project`). `--as` is one of `other-language`, `abbreviation`, `numeral`, `non-word` or `misspelling` (`artifact` is accepted for `non-word`). `--evidence` is required. A `misspelling` also needs `--intended <form>`, and no other category accepts it. The intended form may be several words, for a run-together misspelling such as `newyork` for "New York"; a form with `;` is refused, so pick one candidate.

- A disposition belongs to a word type, not to one occurrence: it holds for every use of the word in the corpus. Spellings that differ only in Unicode composition are one type. Case is not folded, so give the form as the corpus word list spells it.
- A type that already stands with the same category and intended form is left alone and reported as `already-recorded` (or `evidence-added` when the evidence is new).
- A type that stands with a different category or intended form is refused with `disposition.contradiction`, and nothing in the call is staged. Add `--replace` to stage a newer decision replacing it, or [clear it](cmd:wordform%20undispose) first. Either way the earlier Note stays in the type's history.
- A call stages every form or none. `--by <name>` sets whether the Note names an agent or a person; over MCP the tool `motif_wordform_dispose` (`draft_name`, `forms`, `category`, `evidence`, `intended`, `replace`, `source`) always records the Motif assistant as the recorder. A person's decision always stands over an agent's.
- Apply the Draft before `disposition show`, `disposition list`, `coverage`, word queries or Trial Alerts see the change.

## Many forms from a file

`wordform dispose --from-file <path> --project <fwdata> [--draft <name>] [--source <id>] [--format tsv|jsonl|ledger|json] [--replace] [--dry-run] [--by <name>] [--json]` stages every row of a file in one call. `--draft <name>` is required unless `--dry-run` is set. The details are on [wordform dispose --from-file](cmd:wordform%20dispose%20--from-file).

## Related commands

- [Dispose word types from a file](cmd:wordform%20dispose%20--from-file) stages many forms from a TSV, JSONL or ledger file.
- [Clear word type dispositions](cmd:wordform%20undispose) stages a withdrawal.
- [Show a word type's disposition](cmd:disposition%20show) shows what stands and what stood before.
- [List word type dispositions](cmd:disposition%20list) pages through everything recorded in the project.
