# Dispose word types from a file

`wordform dispose --from-file <path>` stages the dispositions listed in a file into a Draft's Decisions Text so many forms can be accounted for in one Proposal. It does what [wordform dispose](cmd:wordform%20dispose) does for each row: the same categories (`other-language`, `abbreviation`, `numeral`, `non-word`, `misspelling`), the same evidence rule, the same contradiction refusal and `--replace`. `name`, `loan`, `doubtful`, `duplicate` and `sense` are no longer decisions and are refused on their row.

## Example

```text
motif wordform dispose --from-file dispositions.tsv --project <fwdata> --dry-run
motif wordform dispose --from-file dispositions.tsv --project <fwdata> --draft decisions
motif wordform dispose --from-file ledger.tsv --project <fwdata> --draft decisions --format ledger
```

`--draft <name>` is required unless `--dry-run` is set. `--source <id>` names the Source whose Decisions Text receives the paragraphs; left out, it uses `project` (`Motif · Decisions · project`).

## Files

The format is detected from the first line, or set with `--format tsv|jsonl|ledger`.

- **TSV**: a header row naming `form`, `category` and `evidence`, and optionally `intended`, in any order. Without a header the columns are form, category, intended, evidence.
- **JSONL**: one object per line with the string fields `form`, `category`, `evidence` and `intended`.
- **Ledger**: a grammar lane ledger with its eight columns. Only rows whose state is `Disposition` are read, and the others are counted and left out. The `class` column is the category. A misspelling's `intended=<form> | <evidence>` prefix is split at the first " | ", as Coverage splits it; an intended form may be several words, for a run-together misspelling, but one with `;` (several candidates) is refused on its row: pick one. Rows are read less strictly than Coverage reads a ledger (blank lines skipped, tokens and revision not checked). Evidence longer than the limit is cut and counted. A class that is not a category, such as `mixed`, `name` or `loan`, is refused on its row.

## One Draft batch, with per-row results

Every row is checked before anything is staged. A row with a bad category, no evidence, a missing intended form, an empty form, or a word type that already stands with another disposition is refused with its line number. Refused rows do not stop the rest: every accepted row is staged, and each refused row is reported with its result and reason. Add `--replace` to stage a newer decision replacing a standing disposition that a row contradicts. A word type that appears twice with the same disposition counts once; with different dispositions, the later row is refused.

A word type that already stands as the row asks is left alone, and evidence it does not yet hold is staged as an updated Note.

A file over 50,000 non-blank lines or 20 MB is refused with `disposition.file-too-large` before anything is read in full; split it and run each part.

## Dry run and output

`--dry-run` reports the counts a real run would give and stages nothing. The text output gives the counts of added, replaced, unchanged and refused rows and the first refusals. `--json` gives the response as one object. `--format json` prints one JSON object per row, then a last object with the counts. Each row's result is `recorded`, `unchanged`, `contradicts` or `skipped`, with a reason. The command exits 2 when any row contradicts or is skipped, also on a dry run; the other rows are still staged (or, on a dry run, reported). The results are printed on stdout in that case too.

## Lanes and agents

An agent can call this on the command line and as the MCP tool `motif_wordform_dispose_from_file`, with the fields: `file_path` (a path the server reads, not inline rows), `draft_name`, `source`, `input_format`, `replace`, `dry_run` and `all_rows`. Every row still needs evidence. `--by <name>` sets whether the Note names an agent or a person on the command line; the tool always records the Motif assistant. Run `--dry-run` first.

## Related commands

- [Give word types a disposition](cmd:wordform%20dispose) stages a few forms given on the command line.
- [Clear word type dispositions](cmd:wordform%20undispose) stages a withdrawal.
- [List word type dispositions](cmd:disposition%20list) pages through everything recorded in the project.
