# From `query corpus forms` to `query words`

`motif query corpus forms` and the MCP tool `motif_query_corpus_forms` are being retired in favour of `motif query words --in corpus ...` (MCP: `motif_query` with `from: words`). Nothing is removed yet and no alias will exist: scripts move once, by the table below. `tools/CorpusFormsRewrite/rewrite-corpus-forms-calls.cs` does the mechanical part.

```powershell
# Dry run: prints a unified diff, edits nothing, names every call it leaves for a person.
dotnet run tools/CorpusFormsRewrite/rewrite-corpus-forms-calls.cs -- <script-folder-or-file>... [--diff changes.diff]
# The same, writing the files.
dotnet run tools/CorpusFormsRewrite/rewrite-corpus-forms-calls.cs -- <script-folder-or-file>... --apply
```

The table was checked by running both commands on one recorded corpus, two grammars, an approved file and a Draft (`CorpusFormsSwitchTests` and `WordsParityTests`), and on the command line over a word list (`--out` files byte for byte).

## Spellings of the call

The old parser takes flags anywhere and reads the words that are not flags as the call, so all of these are the same command and the rewriter handles each:

| Old spelling | New |
|---|---|
| `query corpus forms [flags]` | `query words [flags]` |
| `query --corpus C forms [flags]` (subject after flags) | `query words --in corpus:C [flags]` |
| `query forms --corpus C [flags]` (flags after the subject) | same |
| `query --corpus C forms where W [flags]` or `query corpus forms where W` | `--where W` |
| `query corpus --corpus C forms` | same |

`query forms` without `--corpus` is the Trial query, not this command, and is never rewritten. A repeated `--corpus` (the old parser joins the values with a newline) and `--corpus=C` are left for a person: write `--in corpus:a,b`. Python argument lists (`['query', '--corpus', ...]`) are reported, not rewritten.

## Flags

All 29 flags of `query corpus forms`, by name.

| Old flag | New spelling | Note |
|---|---|---|
| `--corpus <paths>` | `--in corpus:<paths>` | Paths comma-separated, as before. `--corpus source:<id>` is `--in corpus:source:<id>`; without `--corpus`, `--in` is optional and reads the project's corpus Sources. |
| `--where <expr>`, `forms where <expr>`, `where <expr>` | `--where <expr>` | Same expression language (`phon`, `env`, `realizes`, `morph`, `seq`). Column renames below. |
| `--query-json <doc>` | none | Write the expression as `--where`; `--limit` as `--limit`. |
| `--at <state>` | `--at <state>` | Unchanged: `baseline`, Proposal id, `draft:<name>`, `trial:<job>`, `file:<fwdata>`, `retire:<ids>`. |
| `--vs <state>` | `--vs <state>` | Unchanged; adds `change.kind` and `vs{parseState, readings, signatures}`. |
| `--approved <file>` | `--vs approved:<file>` | Rows are the file's words (`inCorpus`, `kept`, `missing`, `extra`, ...); the `approved{totals}` block is the same. |
| `--segments <file>` | none | |
| `--fold-case` | `--fold-case` | |
| `--split-hyphens` | none | |
| `--limit <n>` | `--limit <n>` | Default is 25 (was 100); at most 200 (was unbounded). More rows: `--out`. |
| `--cursor <c>` | `--cursor <c>` | Same token; the next page repeats the call. |
| `--project <fwdata>` | `--project <fwdata>` | |
| `--thorough` | none | |
| `--segment-test engine\|identity` | none | |
| `--group-by <cols>` | `--group <cols>` | One or two columns. `change` is `change.kind`, `signature` is `signatures`. `cause` and `suffix:<pattern>` are not available on `words`. |
| `--sum tokens` | dropped | `words` always answers `total` and `totals{types, tokens}`. |
| `--sample <n>` | `--sample <n>` | |
| `--seed <s>` | `--sample <n>:<s>` | Same words for the same seed. |
| `--write-words <file>` | `--out <file> --format words --select form` | Every match, one form per line, byte for byte. |
| `--with-counts` | `--select form,tokens` (with the line above) | `form<TAB>count` lines. |
| `--force` | `--force` | |
| `--count-by morph-seq` | none | |
| `--adjacent` | none | |
| `--by-morph` | none | |
| `--twin <template>` | `--twin <template>` | Rows carry `twin{form, tokens, inCorpus, parseState, readings}`, a second template `twin2`; in `--where`, `twin.in-corpus`. |
| `--no-wait` | `--no-wait` | |
| `--out <file>` | `--out <file> --format jsonl` | `words` writes tsv unless told; the jsonl rows are the old rows under the renamed keys, line for line. With `--at draft:<name>`, `--out <file> --format words --select outcome,form,tokens,operations` is the old structural-words file. |
| `--format tsv\|jsonl` | `--format tsv\|jsonl\|words` | `words` is tab-joined with no header. |
| `--json` | `--json` | |

Removed earlier and still refused by the old command: `--grammar` is `--at file:<fwdata>`, `--baseline-grammar` is `--vs file:<fwdata>`, `--what-if-draft <name>` is `--at draft:<name>`, `--what-if-retire <ids>` is `--at retire:<ids>`.

## Names in the answer and in `--where`

| Old | New |
|---|---|
| `matched` | `total` |
| `where`, `schema` echoed | not echoed; `subject` and `in` are |
| row `signature`; `--where`, `--group`, `--select` `signature` | `signatures` |
| `vs.signature` | `vs.signatures` |
| row `vs.change`; `--where`, `--group` `change` or `vs.change` | row key `changeKind`; `change.kind` in expressions |
| `--where` `inCorpus` (`twin.inCorpus`) | `in-corpus` (`twin.in-corpus`); the JSON key stays `inCorpus` |
| `baselineInfo` | `vsInfo` |
| `totals{types, tokens}`, present only on some calls | always present, with `total` |
| `groups{columns, groups[]{key, values[], types, tokens}}` | `groups[]{<column>, count, types, tokens}` and `groupCount`; `count` equals `types`; a word with no value groups under null; the group key in each group object is the camelCase form of its column name (`--group parse.state` gives `parseState`, `change.kind` gives `changeKind`) |
| `approved.words[].word`, `whatIfDraft.words[].word` | rows with `form` |
| `whatIf.words[]` | merged into the rows, with `outcome`, `readingsVia`, `readingsOther`, `alternative` |
| `written` | `out{path, format, rows, sha256}`; no rows are returned beside it |
| `rowsWritten` | `out{path, format, rows, sha256}` (`words` is `rows`; no `withCounts` or `wholeCorpus`); with `--out`, no rows page on standard output. Capture standard output to keep the summary: `--json --out F > F.summary.json` |
| `truncated{rows, shown, total, nextCursor}` | `nextCursor` at the top level whenever another page exists; `truncated{rows, nextCursor}` only when the 8 KB budget cut a page |

`signatures` appears in rows only when the parse is read (`--vs`, or `readings` or `parse` in `--where` or `--group`), the same as before; `--select signatures` adds it and reads the parse. For each rewritten call that uses `--json`, the rewriter reports one note line naming these standard-output renames; it does not change the call.

The text output is not the old text: it is `# words at <state>: <n> matched`, a `# column<TAB>column` line and one tab-separated line per row. A script that reads the text should read `--json`, or write the rows with `--out`.

## MCP

`motif_query_corpus_forms` becomes `motif_query` with `from: words`. snake_case names follow the table: `corpus` is `in` (`corpus:<paths>`), `group_by` is `group`, `write_words` is `out` with `format: words` and `select`, `approved` is `vs: approved:<file>`, `seed` goes into `sample` as `n:seed`.

## Not carried over

`--query-json`, `--segments`, `--split-hyphens`, `--thorough`, `--segment-test`, `--count-by`, `--adjacent`, `--by-morph`, and the groupings `cause` and `suffix:<pattern>` have no `query words` form. Re-adding one takes a named caller. `--count-by morph-seq` counts each reading's morph sequence (text/gloss per morph) with types, tokens and examples, so a word with two readings is counted under both; `--group signatures` groups words by the whole joined set of their readings' signatures and names ids, not morph texts, and `query readings --group signature` reads a Trial's changes, not the corpus parse, so none of them gives the same counts. `--group-by cause` classifies why a word has more than one reading (lexicalised-vs-derived, homophonous affix, same segmentation, boundary shift, and so on) from the readings and the project's morph kinds; `words` has `readings` and `signatures` columns but no cause column. These are dropped with no replacement.

A call that prints more than 200 rows to a file (`--limit 300000 > file`) is rewritten to `--out file --format jsonl --force`: `words` pages at most 200 rows and the text table is gone, so the reader of that file reads jsonl rows.

## Calls the rewriter leaves, and the fix

| Left because | Fix by hand |
|---|---|
| The script passes its own `"$@"` on | Rewrite the head and fixed flags as above, and give callers the new spellings. |
| A variable or template holds flags | Change the variable's content to new spellings (`--baseline-grammar F` to `--vs file:F`), then the call. |
| `--limit N` above 200 with rows to standard output, not redirected to a file in the same call | Add `--out <file> --format jsonl --force` and read the file. |
| `--group-by cause`, `suffix:<pattern>`, `--count-by` and the other dropped flags | Dropped, no replacement. For morph-sequence doubling use `query readings --group signature` (per morph: `morph`); it reads a Trial's retired and added readings, not the corpus parse. |
| Prose, comments and Guide templates | Change `query corpus forms` to `query words` and the flags by the table; a script that reads `--out` rows reads the renamed keys. |
| A `where` that names `base.` columns | `base.` is not a column of either command; use `vs.`. |
