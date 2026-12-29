# List word type dispositions

`disposition list` lists the word types that have a standing disposition in the saved FieldWorks project (from Motif's decision Notes and FieldWorks' spelling status), in word type key order, with the category and evidence of each and how many types stand in every category. The MCP tool `motif_disposition_list` takes `category`, `limit` and `cursor`.

## Example

```text
motif disposition list --project <fwdata> --as other-language --limit 100 --cursor <nextCursor>
motif disposition list --project <fwdata> --format json
```

- `--as <category>` keeps one category: `other-language`, `abbreviation`, `numeral`, `non-word` or `misspelling`. The counts by category always cover the whole project.
- `--limit N` is the number per page, at most 200; without it the page holds as many rows as fit the 8 KB read budget and `total` says how many match. `--cursor <c>` reads the next page (the `nextCursor` of the previous one); the output says when more pages exist.
- `--format table|json` (or `--json`) chooses the output.

## Related commands

- [Show a word type's disposition](cmd:disposition%20show) shows one type with its history.
- [Give word types a disposition](cmd:wordform%20dispose) stages one.
