# Stage expected-ambiguity evidence from a file

`wordform expect stage --from-file <path> --project <fwdata> [--from-trial <proposalId>] [--out <file> [--force]] [--dry-run] [--draft <name>]` stages the rows of a file as [wordform expect stage](cmd:wordform%20expect%20stage) does, so a lane can record hundreds of words in one call.

- **TSV**: optional header `form`, `guides`, `note`; `guides` is comma-separated.
- **JSONL**: one object per line, `{"form": "kitabu", "guides": ["GDR-12"], "note": "..."}`.

Blank lines and lines starting with `#` are skipped. A row that cannot be staged, for a missing or unknown section, a section with no typed source or a bad form, is reported with its line number and code, and the rest are still staged; the command exits 2 when any row was refused. With `--from-trial <proposalId>` every row also records the Readings the Proposal's newest completed Trial parsed for its word, listed as headword and gloss in the answer for the first rows that fit the 8 KB budget (`resultsOmitted` counts the rest; `--out <file>` writes all of them); see [wordform expect stage](cmd:wordform%20expect%20stage). A file over 8 MB is refused (`evidence.file-invalid`).

```text
motif wordform expect stage --from-file expected.tsv --project Koro.fwdata --dry-run
```
