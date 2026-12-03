# Read the grammar by subject

`query entries`, `query msas`, `query senses`, `query objects`, `query uses` and `query readings` read the grammar state of a project, or a Trial's Reading changes, one row at a time. Each row is one `ILexEntry`, `IMoMorphSynAnalysis`, `ILexSense`, grammar object, reference or Reading, and its columns are that object's own fields. Every subject answers `--where`, `--group`, `--having`, `--sort`, `--select`, `--limit`, `--cursor` and `--out` the same way; `--at` names the state to read.

```powershell
motif query entries --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --where "morph-type is suffix and class has 'Class 1'" --select +senses
motif query senses --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --group gloss --having "count > 1"
motif query uses --at file:/tmp/Koro.fwdata --where "target-kind is environment and target is 5d6a..."
```

`--at` takes `baseline` (the default), a Proposal id (its Trial copy when current, else a scratch build) or `file:<fwdata>` (a project file with no Motif store; `--project` is then not needed). Other states are refused with the list of those a subject takes.

## Subjects and columns

- `entries` (one `ILexEntry`): `id`, `headword`, `morph-type`, `category`, `class`, `gloss` (the first sense's), `has-gloss`, `used-by` (how many slots and templates its inflectional analyses reach). `--where` also reads `form`, `environment`, `stem-name`, `slot`, `template`, `glosses`, `affix` and `search` (the headword, glosses and alternate forms folded to lower case without diacritics: `--where 'search ~ "abc"'`, the literal folded the same way). Presets: `+senses`, `+forms`, `+msas`, `+environments`, `+guid`.
- `msas` (one `IMoMorphSynAnalysis`): `id`, `entry`, `kind` (stem, inflectional or derivational), `category`, `class`, `slots`, `features`, `exception-features`; also `headword`, `to-category` and `to-class` for a derivation. `features` and `exception-features` are text in FieldWorks bracketed notation.
- `senses` (one `ILexSense`): `id`, `entry`, `msa`, `gloss`, `outline`; also `headword`, `category` and `search`.
- `objects` (one grammar object): `id`, `class` (phoneme, natural_class, environment, part_of_speech, inflection_feature, phonological_rule, affix_template, affix_slot, inflection_class, phonological_feature, stratum, morph_type, exception_feature or stem_name), `label`, `abbreviation`, `uses`; also `liblcm-class`, `parent`, `notation`, `whole-word`, `members`. Presets: `+detail` (the full grammar item for the object, for phonemes, natural classes, environments, categories, features, rules, templates, inflection classes, phonological features, strata and morph types; null for a slot, stem name or exception feature), `+guid`.
- `uses` (one reference to a grammar object): `target-kind`, `target`, `user-kind`, `user`, `role`, `owner`; also `target-label` and `owner-label`. `role` is the target kind, with `from-` or `to-` for a derivation's categories and classes.
- `readings` (one Reading a Trial retired, added or changed in sense resolution): `word`, `case`, `signature` (an ordered list of morph objects with entryId, msaId, allomorphId, senseId and features), `count`, `side` (`retired` or `added`), `bucket` (`retired`, `added` or `sense`), `change` (the word's classes), `mechanism`, `sense-before`, `sense-after`, `morph`, `entry` and `slot`. Read with `--in trial:<jobId> --at trial:<jobId> --vs baseline`; it needs `--project` and refuses `--batch`. `--group morph` and `--group signature` replace the by-morph and morph-sequence counts, and `bucket is sense` keeps the sense changes.

`query readings ... --out <dir> --format manifests` (or `manifests:keep-case`) writes `expect-retired.jsonl`, `expect-added.jsonl`, `remapped.jsonl` and `sense-changes.jsonl` together, each under a temporary name and renamed once all four are complete, and answers with a receipt: `dir`, `jobId`, `reportId`, `reportDigest`, `counts`, `manifests` (`kind`, `path`, `rows`, `readings`, `sha256`), `remapped` and `senseChanges` (`path`, `rows`, `pairs`, `digest`). It writes the whole delta, so `--where`, `--select`, `--group`, `--having`, `--sort` and `--cursor` are refused, as is `--format manifests` on any other subject (`query.format-subject`). A Trial whose `--vs baseline` is no longer the current Baseline is refused with `query.trial-baseline-moved`.

## Rows and JSON

`--json` returns `at`, `subject`, `total`, `glossWs` (the analysis writing system, for `entries` and `senses`) and the page: `rows`, or `groups` with `--group`. JSON keys are the column names in camelCase (`morph-type` is `morphType`). `id` and the reference columns `entry` and `msa` carry canonical ids. `category`, `class` and `morphType` are the labels the project shows, `|`-joined when an entry has several; matching uses each value, and a class also matches by its abbreviation, id and ancestors. `+senses`, `+forms` and `+msas` add `senses[]`, `forms[]` and `msas[]` to each entry. Each form carries `id`, `form`, `kind` (lexeme, alternate or variant), `morphType`, `environments[]` (`{id, name}`), `classes[]` and `stemName`. `--select +guid` adds `guid` to each row and to every nested sense, form and analysis. In text output a nested list prints its count in the row and one indented line per item with all its columns.

An answer stops at 8 KB. The header, `total` and any counts are never cut; rows fill the rest, then `truncated` names how many did not fit and `nextCursor` reads the next page. `--limit` is 25 by default and at most 200.

## Where, group and having

`--where` takes the query expression: `is`, `not`, `in`, `has`, `~` (an unanchored regular expression that cannot backtrack), `matches` (one that must match the whole value), `<`, `>`, `exists` and `missing`, combined with `and`, `or`, `not` and parentheses. `--group a,b` counts rows by up to eight scalar or list columns (a list column counts the row once per value); `--having` filters the groups by `count` and the group columns; `--examples <n>` lists n rows per group. An `id`, `entry`, `msa`, `target`, `user` or `owner` value may be a guid or a canonical id. `is` compares values in Unicode NFD, and `headword is X` with a bare X also finds the marked affix headwords `-X`, `X-`, `=X` and so on; `--fold-case` also ignores case in `is`, `not`, `in` and `has`. An exact lookup is `--where "headword is X"`, or `--where "form is X"` when alternate forms matter. `--sort <column>[:desc]` orders rows, or groups by `count` or a group column.

## Writing rows

`--out <file>` writes every matched row, never groups, as `--format tsv` (the default, with a header) or `jsonl`, and answers with `out: {path, format, rows, sha256}`; the hash is of the UTF-8 bytes with no byte-order mark and a newline after each row. An existing file is refused unless `--force` is given. A page holds at most 200 rows: to read every row, or a `--limit` above 200, write them with `--out rows.tsv`.

## Batch

`--batch <file|->` answers one JSON object per line (keys `subject`, `where`, `select`, `group`, `having`, `examples`, `sort`, `limit`, `cursor`) from one open of the state. Each answer is one JSON line holding `query` and either `result` or `refusal`; a bad line is answered in place and the batch goes on.

The MCP tool `motif_query` takes the same names in snake_case with `from` naming the subject.
