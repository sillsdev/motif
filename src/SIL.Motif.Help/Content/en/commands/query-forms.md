# Query forms

`query forms`, `query stems`, `query uses` and `query objects` read the sources below. `query forms` reads forms and their bases from the latest available Parsimony evidence for a Trial. It does not change the FieldWorks project. Run a Trial and wait for its evidence job. If the project changes or a newer Trial completes, the result marks the older evidence as stale.

Use repeated `--where` selectors to combine conditions. The operators are `=`, `in`, `not`, `has`, `~`, `<` and `>`; regular expressions use the non-backtracking engine. For example:

```powershell
motif query forms --project "project.fwdata" --where kind=alternate --where 'change=d>r'
motif query forms --project "project.fwdata" --where kind=alternate --group letters.dropped --json
```

A `--where` can also be a boolean expression: predicates `column op value` joined by `and`, `or` and `not`, with parentheses. `not` binds tighter than `and`, which binds tighter than `or`. The text ops are `is`, `not`, `in`, `not in`, `has`, `<`, `>`, `~` (unanchored regular expression), `matches` (a regular expression that must match the whole value), `exists` and `missing`. A value is a bare word or a double-quoted string, and `in`, `not in` and `has` take comma-separated values. A `--where` that starts with `(` or `not `, or that holds the words `and` or `or` and parses as an expression, is read as an expression; every other `--where` is read as a v1 selector first, so a v1 line keeps its meaning unless it uses an unquoted `and`, `or` or `not` as an operator; words inside double quotes never count. Wrap a single predicate in parentheses to force the expression reading, for example `--where "(kind not in a,b)"`.

```powershell
motif query forms --project "project.fwdata" --where "kind is variant or (kind is alternate and tokens > 5)" --limit 20
```

`--limit` keeps at most that many rows, groups or ids. An `--at` run takes a conjunction of `is`, `not`, `in`, `has`, `<`, `>` and `~` selectors only.

## The JSON form: `--query-json` and `--schema`

`motif query --project "project.fwdata" --query-json <file|->` runs one `motif.query.v2` document, from a file or from standard input with `-`, and takes no other query flag. `motif query --schema` prints its JSON Schema, which is generated from the same records the engine reads; it lists every op, source and column with its type, and the reserved kinds. The MCP tool `motif_query` takes the same document as its `query` argument, and `motif_query_schema` returns the schema. Every response carries `schemaVersion`.

```json
{ "version": "motif.query.v2", "from": "forms",
  "where": { "and": [ { "field": "kind", "op": "in", "value": ["alternate", "variant"] },
                      { "not": { "field": "form", "op": "regex", "value": "sa.*" } } ] },
  "limit": 50 }
```

A predicate is `{field, op, value}` with op `eq`, `ne`, `in`, `nin`, `lt`, `gt`, `has`, `regex`, `contains` or `exists`. `regex` must match the whole value and `contains` matches anywhere; both use the non-backtracking engine and are limited to 4096 characters. An op that does not fit its column (`lt` on text, `has` on a single value, `regex` on a number) is refused with `query.op-type-mismatch`. `morph`, `seq` and `realizes` are reserved: a document that uses one is refused with `query.not-yet-available`. `phon` and `env` are real; see the next section. A malformed document is refused with `query.document-invalid`, naming the path.

`--group` accepts comma-separated columns, `--min-count` filters groups, and `--examples` selects examples ordered by form. `--ids` includes ids for use by other commands. `--at trial:<jobId>` selects the Trial whose evidence is available; only one evidence bundle has query rows. Token frequency is not available in this phase. Forms use the project's graphemes; `--raw-letters` uses individual characters instead.

## Reading the Baseline or a Proposal: `--at` and `--vs`

`--at` names the grammar state a read is made at and `--vs` the state it is compared with. A state is `baseline`, a Proposal id, `trial:<jobId>`, `file:<fwdata>` or (for `--at` only) `retire:<ids>`; the same states mean the same everywhere, resolved by one resolver shared with `trace`, `proposal why-lost` and `query corpus forms`. `draft:<name>` is an estimate over the Baseline's parse with no parse per form, so `query forms` refuses it with `query.state-invalid`: read it with `query corpus forms --at draft:<name>`. `motif query forms --at baseline` reads the lexicon's forms from the current Baseline and needs no Trial. `--at <proposalId>` reads that Proposal's grammar: the latest Trial copy when it still describes the Proposal, otherwise a scratch build of the Proposal on a copy of the Baseline. `--at trial:<jobId>` always reads that Trial's frozen copy, with or without `--sort` or `--vs`. `--at retire:<ids>` reads the Baseline with the readings that use the retired morphemes taken out. The answer labels each state `exact`, `trial-copy`, `scratch` or `estimate`. Every state is parsed the same way `query corpus forms` parses it: Motif builds (or reads from its cache) the parse index of that state's grammar over the words of the project, and a scratch build costs a Dry Run of the Proposal as well (the answer's note says how long the index took). The parse carries no human approvals. Nothing is saved; a run is always read afresh. These runs print JSON. They read only the forms source. An unknown Proposal, no Baseline, a Trial that kept no copy, or a Proposal that does not apply to the Baseline is refused with `query.state-unavailable`. `--at` takes a grammar state, never a morph position: a value such as `2`, `final` or `initial` is refused with `query.state-invalid`.

Each row carries its form's columns and, under `parse`, the parse of the word of the Texts whose spelling is the form: `state` is one of `query corpus forms`' parse states (`parsed`, `none`, `capped`, `timed-out`, `unsegmentable`, `failed`; `failed` also covers a word the parse index has no answer for) or `absent` (the form is not a word of the Texts); `tokens` counts its occurrences in the Texts (the form's `tokens` column); `signature` is its readings' signatures, sorted and joined by ` | `; `readings` lists each reading's `signature` and morph cut, each `morphs` entry having `form`, `gloss`, `category` (the morph's class) and the lexicon `entry` id. A `capped` or `timed-out` word may have more readings than listed.

`--where` selectors work as above and also on `parse.state` (`=`, `in`, `not`), `signature` (`=`, `in`, `not`), `parse.tokens` and `readings` (`=`, `not`, `<`, `>`, where `readings` is the number of readings). An unprefixed column reads the `--at` side; with `--vs`, a `vs.` column reads the `--vs` side, for example `--where vs.parse.state=none`. A row stays only if it passes every selector of each side. `--sort [vs.]<column>[:desc]` orders the rows by `form`, `base`, `kind`, `entry`, `id`, `morph-type`, `variant-type`, `environments`, `category`, `tokens`, `parse.state`, `parse.tokens`, `readings` or `signature`; the default is `form` on the `--at` side, and rows lacking the sorted side come last. A `vs.` column without `--vs` is refused with `query.invalid`. A single state may also use `--group`; the groups then appear under `result` and `sides.rows` is empty.

```powershell
motif query forms --project "project.fwdata" --at baseline --where kind=alternate --sort form --json
motif query forms --project "project.fwdata" --at <proposalId> --vs baseline --where parse.state=parsed --where vs.parse.state=none --sort form:desc --json
```

The JSON keeps the usual fields and adds `sides` (the usual `result.rows` is empty with `--vs`; `trialId` is the first state's Trial, and `grammarHash` and `bundleId` are empty):

```json
{
  "sides": {
    "version": 3,
    "mode": "vs",
    "states": [
      { "side": "at", "status": "ready", "source": "<proposalId>", "label": "scratch", "note": "a scratch build of the Proposal on a copy of the Baseline" },
      { "side": "vs", "status": "ready", "source": "baseline", "label": "exact" }
    ],
    "rows": [
      {
        "id": "<form id>",
        "at": { "form": { "id": "", "form": "kaonan", "base": "kaon", "kind": "alternate", "entry": "", "morphType": "suffix", "variantType": "", "environments": [], "category": [], "tokens": 3 },
                "parse": { "state": "parsed", "tokens": 3, "signature": "<signature>", "readings": [ { "signature": "<signature>", "morphs": [ { "form": "kaon", "gloss": "eat", "category": "stem", "entry": "" } ] } ] } },
        "vs": { "form": { "id": "" }, "parse": { "state": "none", "tokens": 3, "signature": "", "readings": [] } }
      }
    ]
  }
}
```

`version` is the shape version; it rises when a property changes meaning or is removed, and a consumer should tolerate unknown values in the closed sets below. `status` is `ready`; `label` is `exact`, `trial-copy`, `scratch` or `estimate`, and `note` says what a label costs or means. Read `states` first: the note says what a state's parse cost. `absent` means no data, not a failed parse: the form is matched to a word of the Texts by its exact spelling, so a lexeme stem that is not itself a word of the Texts is `absent` even when its inflected words are parsed. `parse.tokens` counts the word's occurrences in that state's own copy, and the row's `form.tokens` repeats it (omitted when 0), so it differs from the `tokens` column of a latest-Trial query; sorting or filtering on `tokens` or `parse.tokens` treats a missing count as 0. Each row's `id` is unique: a form's id, and for a variant form that varies two or more entries, the variant form's id, `@`, then the main entry's id, so one row per main entry.

A side that was not read or lacks the form is omitted from its row. `mode` is `at` when only `--at` was read and `vs` when `--vs` was read too. `query corpus forms` names the same two sides in its rows: `signature` beside `parseState` and `readings` is the `--at` side, and `vs:{parseState, readings, signature, change}` is the `--vs` side.

## Variant entries by Variant Type

A variant entry's FieldWorks Variant Types (Spelling Variant, Dialectal Variant, Free Variant) are the `variant-type` column of a `kind=variant` row when the query reads the Baseline (`--at baseline`, or a Guide `motif-query` block, which reads the Baseline itself). A variant with several types counts under each; one with none is `untyped`. `--examples 1000` is the most examples a group lists, so a type with more variants is cut there while its count stays exact:

```powershell
motif query forms --project "project.fwdata" --at baseline --where kind=variant --group variant-type --examples 1000 --json
```

## Wordforms and SpellingStatus

`motif query wordforms` lists the wordforms of the Baseline, read from the project itself, so a mark made in FieldWorks counts. Columns: `form` (default vernacular writing system), `spelling-status` (`correct`, `incorrect` or `undecided`), `intended-form` and `note` (empty unless a mark made through [Decide an analysis](cmd:compose-edit-analysis-decision) recorded them), and `tokens`, its occurrences in the Texts. It takes selectors, `--group`, `--limit` and `--examples`. Ungrouped, it lists every matching wordform, and `--limit` keeps only the first n; `--examples` does not apply there. With `--group`, `--examples` is the number of example wordforms each group lists (up to 1000) and the group count stays exact. It works as a Guide `motif-query` block:

```powershell
motif query wordforms --project "project.fwdata" --where spelling-status=incorrect --json
```

## Other sources

| Source | One row per | Columns |
|---|---|---|
| `stems` | stem MSA | `form`, `entry`, `category` (set, `none` when the MSA has no part-of-speech row), `features` (set), `gloss` (`none` when blank), `msa-count`, `alternates` |
| `uses` | reference to an environment, natural class, exception feature, category, slot or inflection class | `target-kind`, `target`, `user-kind`, `user`, `role`, `effect` |
| `objects` | environment, natural class, exception feature, category, slot or inflection class | `class`, `label`, `uses`, `applied`, `carriers`, `users`, `key` |

`stems` and `forms` also have `shape` (the consonant and vowel skeleton), `syllables`, `initial:n` and `final:n` (the first or last n segments) and `fold`. `<` and `>` compare `tokens`, `syllables`, `msa-count`, `alternates`, `uses`, `applied`, `carriers` and `users`. `fold` uses `--fold`, comma-separated from `nfc`, `case`, `iy~y`, `o~u`, `e~i`, `c~k`, a raw `from>to` and `project` (the project's `[parsimony] fold` rules); the default is `nfc,case`. `--distinct <column>` keeps only groups that hold two different values of that column.

A Trial built on light facts has no `uses` rows for exception features, categories, slots or inflection classes, and no measured `uses` or `applied` for objects of those classes (their columns are empty, not 0). A `uses` query that selects such a target kind, or an `objects` query that compares `uses` or `applied` for such a class, is refused with `query.not-measured`; otherwise the result lists what was not measured under `NotMeasured`. The same applies to target kinds left out by the 250,000-row `uses` cap.

```powershell
motif query stems --project "project.fwdata" --where 'final:2~[aiu]d' --group shape
motif query objects --project "project.fwdata" --where class=environment --where applied=0
```

## Scorers

Testing a hypothesised change, splitting a pattern, weighing its size, the one-screen evidence and the saved Measure queries are not forms of `query`. They are members of the document that [Record a hypothesis test](cmd:hypothesis%20test) reads with `--file`; a `--change`, `--score`, `--wordset` or other scorer flag, `query evidence` or `query saved` is refused with `query.invalid`, naming that command.

## Phonological patterns: `phon` and `env`

`{"phon": "Stop V Stop V"}` keeps the forms the pattern matches somewhere; `{"env": "[Voiced] / # _ V"}` keeps the forms in which the target occurs between the left and right patterns. In text they are `phon(Stop V Stop V)` and `env(Voiced / # _ V)`, usable in `--where` and anywhere a predicate goes, with `and`, `or` and `not`. A pattern is items separated by spaces: a natural class by its token (`C`, `V`; the first column of `motif query --values classes`, written in brackets when it has spaces, `[Nasal Stop]`) or by its full FieldWorks name (`[Vowels]` for `V`; the second column; case does not matter, and Motif resolves it to the token before it sends the pattern, refusing a name two classes share), a feature bundle `[+voice -nasal]`, an alpha variable `[αvoice]`, a literal segment `/p/` (a bare letter is not a segment), `( )` and `( )*`, `#` for the word edge and `+` for a morpheme boundary.

PanGloss does the matching. It segments each word with the grammar's surface character table, the one `parse` uses, so a pattern sees the word the way the parser does. Motif sends the forms left after the cheaper predicates have run, in batches, to the resident `pangloss serve` of the project's Baseline; it never starts a process per word. Each result row then carries `matches`, the spans (segment and byte offsets, and the matched text) of each predicate. A word the grammar cannot segment is `unsegmentable`: it matches no pattern and is not matched by `not` of one. The result header counts such words and lists a sample (`phon.unsegmentable`, `phon.unsegmentableSample` in JSON); a word PanGloss stopped on at a work, deadline or match cap is counted as `incomplete` the same way; if it kept matches before the stop, they are returned flagged `partial`, and a `not` over that word still excludes it. With `--ids` the counts go to standard error so the ids stay pipeable. Nothing is dropped silently.

PanGloss's `match` op needs a release that declares `interfaces.serveOps.match` and lists `engine` and `identity` under its `segmentTests` (v0.31.0); with an older one the query is refused with `query.phon-unavailable`, naming the release. Feature bundles, alpha variables and `env` run on PanGloss 0.30.0 and later, and an older parser is refused with `query.phon-unavailable`. One alpha letter on two different features (`[αvoice] _ [αson]`) is refused with `query.phon-pattern-refused` carrying PanGloss's own code (`unsupported_construct`, construct `alphaAcrossFeatures`).  `+` needs words with marked boundaries, which Motif does not send yet, so on ordinary words it is refused the same way (`boundary_needs_marked_input`).

### Segment test: `engine` or `identity`

`--segment-test engine|identity` (JSON `segmentTest`, MCP `segmentTest`; the corpus `forms` command takes the flag too) chooses how a segment is tested against a pattern. The default is `engine`, rule application's own test, because the purpose of a pattern is to find the words a rule will touch.

- Under `engine` a literal `/i/` matches every segment with `i`'s feature bundle, and a segment-list `[class]` means the union of its members' features, so it can match segments the class does not list. The spans are a superset of what a rule rewrites: they include positions a rule leaves unchanged (its output equals its input) and overlapping spans, because a rule applies leftmost and non-overlapping. Only the target is widened: the sides of an `env` are exact, as they are in a rule, so under `engine` every position a rule's environment accepts is found.
- Under `identity` a literal names exactly one segment and a `[class]` exactly its members: use it for "exactly these letters". A literal or a segment-list class then may miss a segment a rule treats as the same, so the result carries `matchMode: "identity"` and `mayUnderReport: true`, the header says so, and `not` over such a pattern warns that absence is not proven.

Every `phon` and `env` result states the mode it ran under: `segmentTest` in the JSON `phon` object and a `SEGMENT TEST:` line in the text header.

`motif query --values classes --project "project.fwdata"` (over MCP, `motif_grammar_read` with `kind` `natural_class` or `phonological_feature`) lists the natural classes and phonological features of the Baseline: for each class the token to type, its full name (`fullName` in JSON; the label when the class has none) and its kind. The names are read from PanGloss's `inventory` op.
