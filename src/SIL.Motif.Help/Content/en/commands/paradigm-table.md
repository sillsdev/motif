# Build a paradigm table for a lemma

`paradigm table` groups the attested or parsed surface forms of one lexical entry into inflection paradigm cells, keyed by sorted inflectional features (or affix labels when no features are set, or `bare` for an uninflected stem). It is read-only and never modifies the project or its store.

## Example

```text
motif paradigm table --lemma <id> --project <fwdata> --json
motif paradigm table --lemma <id> --at file:<fwdata> --analysis approved
motif paradigm table --lemma <id> --project <fwdata> --analysis assessment:<id> --expected expected.tsv --json
```

- `--lemma <id>` accepts a canonical id, GUID, or unambiguous headword (falling back to lexeme or citation form). An unknown lemma refuses with `paradigm.lemma-not-found`; a selector shared by multiple entries refuses with `paradigm.lemma-ambiguous`.
- `--analysis <set>` selects `stored` (default, every FieldWorks wordform analysis referencing the lemma), `approved` (human-approved stored analyses only), or a saved Assessment id (with optional `assessment:` prefix).
- `--at` selects `baseline` (default), a Proposal id, or `file:<fwdata>` (reads the file in place without a project store).
- `--expected <file>` compares observed readings against a TSV (`lemma`, `cell`, `form`) or JSONL file (`{"lemma", "cell", "form"}`) and returns `matched`, `mismatched` (readings whose form differs from the expected form for that lemma and cell), `unexpected` (readings whose lemma and cell are absent from the table), and `missing` (expected cells with no observed reading). Refuses with `paradigm.expected-invalid` when no rows match the lemma.
- `--out <file> [--force]` writes the full JSON response to a file and attaches its receipt.

## Related commands

- [Query lexical entries and analyses](cmd:query%20subject) finds entry ids and headwords.
- [Query forms and readings](cmd:query%20forms) inspects forms across a Trial or Baseline.
