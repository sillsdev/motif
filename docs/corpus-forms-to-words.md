# From `query corpus forms` to `query words`

`motif query corpus forms` and the MCP tool `motif_query_corpus_forms` are gone as of this release, replaced by `motif query words --in corpus ...` (MCP: `motif_query` with `from: words`). There is no alias: the old verb now fails as an unknown query, and a Guide `run:` line that cites it is refused with the replacement named; a Guide block now writes `motif query words --in corpus:<paths> ...`. Scripts move once, by the table below. `tools/CorpusFormsRewrite/rewrite-corpus-forms-calls.cs` does the mechanical part.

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
| `--vs <state>` | `--vs <state>` | Unchanged; adds `change.kind` and `vs{parseState, readings}`. |
| `--approved <file>` | `--vs approved:<file>` | Rows are the file's words (`inCorpus`, `kept`, `missing`, `extra`, ...); the `approved{totals}` block is the same. |
| `--segments <file>` | none | |
| `--fold-case` | `--fold-case` | |
| `--split-hyphens` | none | |
| `--limit <n>` | `--limit <n>` | Default is 25 (was 100); at most 200 (was unbounded). More rows: `--out`. |
| `--cursor <c>` | `--cursor <c>` | Same token; the next page repeats the call. |
| `--project <fwdata>` | `--project <fwdata>` | |
| `--thorough` | none | |
| `--segment-test engine\|identity` | none | |
| `--group-by <cols>` | `--group <cols>` | One or two columns. `change` is `change.kind`. `signature` is retired; group on `readings` or read `+parse`. `cause` is `--group cause,cause.detail`; `suffix:<pattern>` is not available on `words`. |
| `--sum tokens` | dropped | `words` always answers `total` and `totals{types, tokens}`. |
| `--sample <n>` | `--sample <n>` | |
| `--seed <s>` | `--sample <n>:<s>` | Same words for the same seed. |
| `--write-words <file>` | `--out <file> --format words --select form` | Every match, one form per line, byte for byte. |
| `--with-counts` | `--select form,tokens` (with the line above) | `form<TAB>count` lines. |
| `--force` | `--force` | |
| `--count-by morph-seq` | `--group morph-seq` | See "Cause, morph sequences and morphemes". |
| `--adjacent` | `adjacent=true` inside each `seq(...)` of `--where` | The flag applied it to every `seq`; write it in each. |
| `--by-morph` | `--group realizes` | See "Cause, morph sequences and morphemes". |
| `--twin <template>` | `--twin <template>` | Rows carry `twin{form, tokens, inCorpus, parseState, readings}`, a second template `twin2`; in `--where`, `twin.in-corpus`. |
| `--no-wait` | `--no-wait` | |
| `--out <file>` | `--out <file> --format jsonl` | `words` writes tsv unless told; the jsonl rows are the old rows under the renamed keys, line for line. With `--at draft:<name>`, `--out <file> --format words --select outcome,form,tokens,operations` is the old structural-words file. |
| `--format tsv\|jsonl` | `--format tsv\|jsonl\|words` | `words` is tab-joined with no header. |
| `--json` | `--json` | |

Removed earlier and still refused by the old command: `--grammar` is `--at file:<fwdata>`, `--baseline-grammar` is `--vs file:<fwdata>`, `--what-if-draft <name>` is `--at draft:<name>`, `--what-if-retire <ids>` is `--at retire:<ids>`.

## The flags lanes use, one spelling each

Each pair below is covered by a case in `WordsParityTests` (the `query words` answer against a golden recorded from the old command on one fixture): `what-if-retire`, `what-if-draft`, `rows-grammar` and `vs-rows` (grammar and baseline grammar), `write-words-counts`, `approved`, `twin`, `group-parse-state`.

| Old | New |
|---|---|
| `--what-if-retire <ids>` | `--at retire:<ids>` (needs `--project <fwdata>`) |
| `--what-if-draft <name>` | `--at draft:<name>` (needs `--project <fwdata>`) |
| `--grammar F`, `--baseline-grammar F` | `--at file:F`, `--vs file:F` |
| `--write-words F --with-counts` | `--out F --format words --select form,tokens` |
| `--approved F` | `--vs approved:F` |
| `--twin T` | `--twin T` |
| `--group-by parse.state --sum tokens` | `--group parse.state` (`totals` is always present, so `--sum` is dropped) |
| `--group-by readings --sum tokens` | `--group readings`: one group per reading count, with `types` and `tokens`, and `total` and `totals{types, tokens}` for the words kept. Case `group-readings`. |
| `--where 'morph(VOC)' --group-by readings --sum tokens` | `--where 'morph(VOC)' --group readings`: the `--where` keeps the words with a reading that passes `morph()` or `seq()`, and the groups count those words, with every reading each has. Cases `group-readings-morph` and `group-readings-seq` (`seq(..., adjacent=true)`). |
| `--where 'morph(VOC)' --count-by morph-seq` | `--where 'morph(VOC)' --group morph-seq`: the sequences listed are those of the readings that pass the `morph()` or `seq()`, as before. Cases `morph-seq-morph` and `morph-seq-seq`. |
| `--limit N` | `--limit N`: a page of at most 200 rows or groups (default 25 for rows and for groups, and 8 KB), then `nextCursor` and `--cursor <c>` for the next page. `--out F` writes every matched row unless `--limit` or `--cursor` is given, then it writes that page and prints `# wrote N of TOTAL` (#1337, PR #1370). The old `--limit N --out F` wrote the whole file, so the rewriter drops the `--limit` and says so. |
| `--out F --force` | `--out F --force`: without `--force` an existing `F` is refused (`F exists; add --force to replace it.`, nothing written); with it, `F` is replaced. `--force` is unchanged from the old command. |

## `change.kind` values

`query words --at <p> --vs baseline` gives each word one `changeKind` (`--where` and `--group` spell it `change.kind`), the first that applies, from `BaselineSet.Kinds`:

`gained`, `lost`, `doubled`, `more-readings`, `fewer-readings`, `msa-retarget`, `features-changed`, `readings-changed`, `same`, `unpaired`, `unknown`.

`gained`: no reading before, one now. `lost`: a reading before, none now. `doubled`: every old reading kept and more now. Equal readings are one reading on each side, so a copy of a reading changes nothing. A replaced guess, or a repeated ending that one side lacks, is `readings-changed`; each counts only when both sides recorded it. `more-readings` and `fewer-readings`: the count changed and the old readings were not all kept. With the count equal: `same`, `features-changed` (same morphology, different MSA feature values), `msa-retarget` (same entries, a different MSA) and `readings-changed` (morphs differ in form or inflection type). `unpaired`: the word has no wordform on both sides, so its change is not known. `unknown`: a parse was capped, timed out or got no answer. Undeclared changes are the words that are neither `same` nor `unknown` nor `unpaired`: `--where 'change.kind not "same" and change.kind not "unknown" and change.kind not "unpaired"'`.

## Names in the answer and in `--where`

| Old | New |
|---|---|
| `matched` | `total` |
| `where`, `schema` echoed | not echoed; `subject` and `in` are |
| row `signature`; `--where`, `--group`, `--select` `signature`; `vs.signature` | retired: `+parse` lists each reading's morphs at one `--at` state, and the refusal says so |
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

For each rewritten call that uses `--json`, the rewriter reports one note line naming these standard-output renames; it does not change the call.

The text output is not the old text: it is `# words at <state>: <n> matched`, a `# column<TAB>column` line and one tab-separated line per row. A script that reads the text should read `--json`, or write the rows with `--out`.

## MCP

`motif_query_corpus_forms` becomes `motif_query` with `from: words`. snake_case names follow the table: `corpus` is `in` (`corpus:<paths>`), `group_by` is `group`, `write_words` is `out` with `format: words` and `select`, `approved` is `vs: approved:<file>`, `seed` goes into `sample` as `n:seed`.

## Cause, morph sequences and morphemes

Three corpus-forms options moved to columns of `words`. Each needs `--at` (a grammar), and `cause` also needs the project's lexicon (`--project <fwdata>` or `--at file:<fwdata>`) for each morph's class. `CorpusFormsSwitchTests` runs the old command and `words` on one recorded corpus and compares the counts.

| Old | New | Notes |
|---|---|---|
| `--group-by cause` | `--where 'readings > 1' --group cause,cause.detail` | One group per cause, with `causeDetail` (`stems`, `affixes` or `mixed`) for `same-segmentation` and null otherwise, and the same `types` (was `words`) and `tokens`. The old command counted only words with two or more readings; `cause` is absent for the others, so without the `--where` they group under null. |
| `--count-by morph-seq` | `--where 'readings > 0' --group morph-seq` | One group per distinct morph sequence, written `text/gloss` per morph joined by ` + `, with the same `types` and `tokens`. A word with two readings of different sequences is counted in both groups, so the group types add up to more than `total`. Words with no reading group under null; `readings > 0` leaves them out as the old count did. The old `--limit` (up to 3000) cut the list of sequences; groups page 25 at a time by default, and `--limit N` raises that to at most 200, in the same order (tokens, most first): read the next page with `--cursor <nextCursor>` until none is returned. |
| `--by-morph` | `--where 'realizes(<morpheme>, attested)' --group realizes` | One group per morpheme the `realizes` predicates name, keyed by its form and `entry:msa` id as the old `morpheme` was, with the same `types` and `tokens`. A morpheme no word carries is a group with 0, as before. The five example words are not listed; read them with `--where` and `--select form`. |

`ambiguity` and `ambiguity.ids` are new columns with no old verb: for a word with two or more readings they give what is left of each reading after the shared morphs are removed (`form.gloss`, alternatives joined by ` | `) and the ids behind each alternative; both need `--at` and the project, and `--group ambiguity` counts the doubles by pattern. The alternatives are ordered by their ids, so a gloss edit does not reorder them.

`stem`, `stem-allomorph`, `stem-next` and `stem-prev` are new where and group columns with no old verb (they replace a lane's own script over `--select +parse`): the stem of each reading as `headword/gloss`, the stem allomorph it used as `headword/gloss:form` (`:~text` when the project lists no form), and that allomorph with the morph after or before it. A word counts once per distinct value among its readings, and a word with no stem reading groups under `(none)`; they need `--at` and the project, so `--group stem-allomorph` counts the words per stem allomorph.

`cause`, `cause.detail` and `morph-seq` also work in `--select` (rows carry `cause`, `causeDetail` and the list `morphSeq`) and in `--where` (`cause = boundary-shift`, `morph-seq = "tofaut/root + i/der"`; a multi-valued `morph-seq` matches when any of the word's sequences does). `--group realizes` is a group column only, and is refused when `--where` has no `realizes(...)`. Every `realizes` call takes its tier as the second argument, `realizes(<morpheme>, <tier>)`, with `<tier>` one of `attested` (the surface forms in the stored analyses, the one the table uses), `possible` (a superset from the rules that may change the morpheme) or `generated` (the forms PanGloss generates over chosen contexts); any other tier is refused with `query.not-yet-available`. A bare `realizes(<morpheme>)` is not a call the parser accepts.

Two readings of one word whose morphs differ only in entry or analysis ids, with the same text and gloss at every morph, have the same `morph-seq` value, so they count once in one group; the old command counted them as two sequences with the same label.

`--count-by morph-seq` with `seq(...)` or `morph(...)` in `--where` counted only the readings that satisfy the test, and `--group morph-seq` does the same: a word with a reading that passes is in the group of that reading's sequence only, as before. `--group readings`, `--group parse.state` and the other columns count each kept word once, whatever its readings.

## Deliberate differences

- `--by-morph` counts by parse readings, not by surface match. The old `realizes` pattern was a surface regex, so on the test fixture the old answer was 8 types and 130 tokens and `--group realizes` gives 7 types and 126 tokens: the old one also matched `kadilirunthu` (4 tokens), whose reading has `ilirunthu` as the object marker, not the morpheme asked for. Case `GroupRealizesCountsTheMorphemeTheOldVerbRecorded` pins the one word.

## Not carried over

`--query-json`, `--segments`, `--split-hyphens`, `--thorough`, `--segment-test` and the grouping `suffix:<pattern>` have no `query words` form. Re-adding one takes a named caller. 
A call that prints more than 200 rows to a file (`--limit 300000 > file`) is rewritten to `--out file --format jsonl --force`: `words` pages at most 200 rows and the text table is gone, so the reader of that file reads jsonl rows.

## Calls the rewriter leaves, and the fix

| Left because | Fix by hand |
|---|---|
| The script passes its own `"$@"` on | Rewrite the head and fixed flags as above, and give callers the new spellings. |
| A variable or template holds flags | Change the variable's content to new spellings (`--baseline-grammar F` to `--vs file:F`), then the call. |
| `--limit N` above 200 with rows to standard output, not redirected to a file in the same call | Add `--out <file> --format jsonl --force` and read the file. |
| `suffix:<pattern>` and the other dropped flags | Dropped, no replacement. |
| `--group-by cause`, `--count-by morph-seq`, `--by-morph` | `--group cause,cause.detail`, `--group morph-seq`, `--group realizes`, with the `--where` named in "Cause, morph sequences and morphemes". |
| Prose, comments and Guide templates | Change `query corpus forms` to `query words` and the flags by the table; a script that reads `--out` rows reads the renamed keys. |
| A `where` that names `base.` columns | `base.` is not a column of either command; use `vs.`. |
