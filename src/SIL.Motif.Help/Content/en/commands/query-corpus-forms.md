# Query corpus forms

`motif query --corpus <words.tsv|weights.json|folder>[,<more>] forms where <expression>` (also `forms --where <expression>` or `forms --query-json <file|->`) lists the words of a plain word list that satisfy a query expression, with no Trial or parse. `--corpus` may be left out when `--project <fwdata>` names a project with corpus or word-list Sources, and `--corpus source:<id>` reads one; the output then says `corpus: <path> (from Sources: <ids>)`, and with neither the command is refused with `corpus.no-source`, which names `source add`. The corpus is read as for `query pairs`; the expression is the text form of `motif.query.v2`, over the columns `form`, `tokens`, `parse.state`, `shape`, `syllables`, `fold`, `initial:n` and `final:n`.

```powershell
motif query --corpus words.tsv forms where 'phon(Stop V Stop V)' --at file:project.fwdata
motif query --corpus texts/ forms --where 'env([V] / # _ Stop) and tokens > 2' --at file:project.fwdata --json
```

`phon` and `env` need `--at file:<path>` (or `--at baseline` with `--project`), the grammar `pangloss serve` loads; PanGloss segments the words with its surface character table and names the natural classes. Without it they are refused with `query.phon-needs-grammar`. Rows come by token count then form, `--limit` (default 100) keeps the first. A cut says so in both forms: the text ends with a `TRUNCATED: showing n of m words` line, and the JSON carries `truncated` (`rows` left out, `shown`, `total`, `nextCursor`) and `nextCursor`; `matched` is always the true total, so never count `rows`. `--cursor <nextCursor>` reads the next page with the same flags. `--limit` has no all spelling: page with `--cursor`, or write every match with `--out <file>`: one JSON row per line for every matched word, including `--at X --vs baseline` changes, whatever `--limit` shows (`--force` overwrites; with `--at draft:` it keeps its structural-words file). `--write-words <file>` writes the forms alone. The `whatIf`, `whatIfDraft` and `morphSeqs` lists carry the same `truncated` when `--limit` cut them. The header counts the words the grammar cannot segment and lists a sample; `--json` writes `motif.query.corpus-forms.v1` with each row's `matches`. See `query forms` for the pattern language.

## Find the words that carry a morpheme: `realizes`

`realizes(<morpheme>, <tier>)` finds the words that carry a morpheme in any surface form the grammar gives it. The tier says how Motif looks: `attested`, `possible` or `generated`. The tiers `possible` and `generated` are described below.

### `realizes(<morpheme>, attested)`

With `--at file:<path>`, PanGloss parses every word type of the corpus once with `batch --analyses --morph-spans`. This needs PanGloss v0.34.0 or later. An older PanGloss is refused as `query.realizes-index-failed` with `needs-pangloss-v0.34.0`.

Motif keeps the result as a parse index under its cache folder (`SIL/Motif/cache/realizes-parse-index` in the user data folder). The index is keyed by what the parser reads of the grammar (the lexicon, rules and writing system exemplars that `pangloss import` makes of the project, not its texts, nor the file's name or place), the corpus's word types and the PanGloss build, so a remade copy of the same grammar reuses it. The first query writes "building parse index" to standard error and takes minutes on a large grammar: about 5 ms per word type on one machine, and the notice gives an estimate once a build has been measured on yours. Later queries load the index in a few seconds.

The index records, for each analysis, each morph's ids and the surface text PanGloss places it at. A matching word therefore gives the morpheme's own piece, with nothing traced.

- PanGloss may not be able to place a morph. This happens with a typed null such as `span_lost_by_rule`, `span_ambiguous_copy` or `compound_unsupported`, or when the spans do not add up to the word's surface. The morph then stands in as its whole word in the set's forms. The word is still listed, because the readings name it, not the spans.
- With `--project <fwdata>`, Motif also reads that project's stored analyses. It never writes them. Their forms join the set's forms and are labelled.
- The morpheme is `entry:msa` or one id (an analysis or form id). These need no project. A form such as `sfx:-an` needs `--project` to name the entry. It can start with `root:`, `pfx:` or `sfx:`.

With a parsed corpus (`--at` a grammar, `--at baseline`), the rows are exactly the word types whose readings use the morpheme (`morph(entry:ID)` or `morph(msa:ID)` ask the same of the readings, and give the same words). The count in the header is the count of rows, `matched`. The forms only label each row with the pieces it carries. Without a parse (`--project` alone), the rows are a search of the stored analyses' surface text, and the header says it can over-match.

The header says:

- whether the set is complete;
- how many word types the parse index answered;
- how many pieces came from spans, and how many words stand in whole.

Each row names the forms it carries.

Each of these makes the set not complete: a word the grammar cannot segment, a parse stopped at a limit, a word the batch gave no answer for. Motif then refuses `not realizes(...)` as `query.realizes-negation-incomplete`.

Motif refuses the query in these cases:

- PanGloss fails to parse the corpus, or what it wrote is malformed. The refusal is `query.realizes-index-failed`, with the error output or the line number.
- No parsed word type holds the morpheme. The refusal is `query.realizes-no-parses`.

Motif deletes an unreadable cached index and rebuilds it once, with a note on standard error. The cache keeps the most recently used indexes within 384 MiB and 48 files.

### `realizes(<id>, possible)`

This asks PanGloss which phonological rules can change the morpheme (`effects`). Motif drops the rules the morpheme's form rules out. It lists "These N rules can change M", with each rule's environment.

Motif searches the words for the written form and for every surface variant it can compute by applying the rule's replacement. For a rule it cannot apply by hand, it searches for PanGloss's own pattern for the rule's target, narrowed to the morpheme's edge.

Name the morpheme with `entry:msa` ids, and give the grammar with `--at` or `--project`. The set is not complete, and `not realizes(...)` is refused, when a rule is unknown, unprintable, non-local or a metathesis, or when the written form is only part of the morpheme.

### `realizes(<id>, generated)`

Motif picks real roots (or affixes, for a stem) from the project's lexicon whose edge satisfies each rule environment. It takes two per environment, or three with `--thorough`. It also adds a control that triggers nothing.

Motif generates the morpheme on each root with PanGloss. It reads the morpheme's own piece of each surface from the engine's morph spans. Where the engine cannot place the morpheme, the whole word stands in, labelled `whole-word`. Each surface carries the rules that fired and the test root. If no real root satisfies an environment, Motif names it as uncovered, and the set is not complete.

## Which command answers my question

A lane question usually has a command here already, so no script is needed. The grammar-discovery-loop skill keeps a table of questions with the exact command for each: `plugin/skills/grammar-discovery-loop/references/question-command-table.md`.

## Waiting for another query's parse index

Two queries that need the same parse index build it once. The second waits and prints, every 30 seconds, who holds the build (pid, command, project, start time, how long it has run), how many word types it has parsed of the total and when it last reported, and your place in the queue. A holder that died is taken over. The holder republishes its progress every second while it works. `--no-wait` refuses at once with `query.parse-index-busy`, naming the holder, so a script can pick another job instead of waiting.

## Readings, causes and retirement

With `--at file:<path>` the corpus is parsed once (the same cached parse index as `realizes`) and each word type gets its readings. Three things read them.

- `readings` is a number column: `forms where 'readings > 3'`. `parse.state` then comes from the parse, not the word list: `parsed`, `none`, `capped`, `timed-out`, `unsegmentable` or `failed`. Rows show the reading count.
- `--group-by cause` groups the matching words that have more than one reading by why they differ. It returns `{groups:[{cause, detail?, benign, words, tokens, example:{word, readings:[{morphs:[{form, msa, text, entry, kind, gloss}]}]}}]}` under `causes`.

  Each word gets its most specific cause, narrowest first. Motif first tests the structural kinds that any pair of the word's readings shows. Then it tests the kinds that every differing pair must show. Segmentation differences come last. In priority order the causes are:

  - `lexicalised-vs-derived`: one reading has a single stem over a span that another reading covers with a root plus derivational affixes.
  - `same-morphs-reordered`: the same morphs in another order.
  - `homophonous-affix`: the readings differ only in inflectional affixes that spell the same but have different analyses, such as SM and OM. This cause is `benign:true`. A stem, a derivational affix or a morph of unknown class is never benign.
  - `same-segmentation`: every reading cuts the word at the same places with the same text, and only the entry or analysis of some morphs differs. This cause is never benign. `detail` is `stems` for homograph roots, `affixes` when only affixes differ, and `mixed` when both do or a class is unknown.
  - `clitic-or-stem-split`: one reading has a single stem over a span that another reading splits into several morphs, such as a stem and a clitic.
  - `boundary-shift`: the same number of morphs cut at different places, or the same morphs at shifted spans.
  - `derivation-interaction`: the readings carry different derivational affixes, a null one included, so a derivation applies in one reading and not in another. Typical after a derivation's class list changes and it now stacks on another derivation (`kila` read as `ki + la + null`).
  - `other`.

  A word with many homograph readings and one boundary-shifted reading is `boundary-shift`, the narrower claim.

  `--group-by cause` needs `--project <fwdata>`, or a `.fwdata` as `--at`. Each morph then carries its entry, class and gloss, so a harmless homophone is told from a different root. Without a project the query is refused with `query.readings-needs-project`.
- `only-via(entry:<guid>)` (JSON `{"only-via": {"entry": "<guid>"}}`) matches words that have a reading and whose every reading uses the morpheme; `msa:` and `form:` name an analysis or a form id. PanGloss's batch gives each morph its form and analysis ids but not its entry; an analysis belongs to exactly one entry, so `entry:` needs `--project` (or a `.fwdata` as `--at`) and is refused with `query.readings-needs-project` otherwise.
- `--at retire:<id>[,<id>...]` (ids as `entry:`, `msa:`, `form:` or a bare id) lists, for the matching words, `readings`, `readingsVia`, `readingsOther`, `lost` (every reading goes) and `reduced` (some stay), with type and token totals. It is an estimate read from the cached reading sets and is labelled `estimate: true`: confirm with a Trial. Words with a finished parse are counted in `affected`, `lost` and `reduced`, and a `reduced` word lists the readings that stay as `alternative`. A word whose parse was capped or timed out goes in its own `capped` count and a word the batch gave no answer for in `failed`, so the totals add up and nothing capped is called lost. With two or more ids the joint totals stay and `whatIf.perId` adds one entry per id with that id's own `affected`, `lost`, `reduced` and `capped` counts (read with the other ids left in place), and `whatIf.shared` counts the words two or more ids affect; such a word counts under every id it touches, so the rows overlap and do not add up to the joint totals (the text output prints one line per id). An id the project holds (an entry, an analysis or an allomorph) that no corpus parse carries is answered with zero words affected and the note `carried by no corpus parse`, because retiring it loses nothing; give `--project` (or a `.fwdata` as `--at`) so the project can be asked. An id that is not in the project at all (a bare entry id with no `--project`, a misspelt guid, an entry the project does not have) is refused with `query.retire-id-unknown`, never answered with zero. A morph whose analysis the project's lexicon lacks is counted in `readingsInfo.unknownMsa` and makes the result incomplete.

A word whose parse was capped, timed out or got no answer may have more readings than the grammar gives, so the header says `Readings: INCOMPLETE` and the JSON `readingsInfo.complete` is false; the counts are then lower bounds. `--group-by` and an `--at retire:` state need no `where`; with one they cover only the matching words, and `rows` still lists the matches.

## What a Draft's structural change would lose: `--at draft:<name>`

`--at draft:<draftName|proposalId> --project <fwdata>` reads the operations of a Draft (or a finalized Proposal) from the project's Motif store and reports, over the Baseline's whole corpus parse and with no Trial parse, the words whose route runs through the objects the operations change. It needs `--project`, takes no `where` (with one it covers only the matching words), and is refused as `query.what-if-draft-unreadable` when the project holds no such Draft. It is one state of `--at`, so it is not combined with `retire:`.

The JSON `whatIfDraft` carries one row per operation, in Draft order: `operationId`, `kind`, `object`, `objectKind` (`entry`, `msa`, `form`, `slot`, `template`, `inflection-class`, `compound` or `unknown`), `precision`, `note`, `refusal` (the code, only on a refused row), and `lost`, `mayLose`, `reduced` and `candidates` as `{types, tokens}`. Then come the totals `lost`, `mayLose`, `reduced`, `capped`, `failed`, `candidates` and `refused`, `wordTypes` (every affected word, before the cap) and `words`, each `{word, tokens, outcome, operations}`, lost first, then `may-lose`, reduced, candidate, `capped` (the parse may hide readings, so the loss is unknown) and `failed` (no answer); at most `--limit` of them. A `deleteAlternateForm` whose payload names duplicate survivors is a candidate row, since a word may still parse through the survivor.

- **exact**: retiring an entry (`lexical/lexEntry/remove`), deleting an analysis (`deleteMorphoSyntaxAnalyses`), and removing or deleting an allomorph (`removeAlternateForm`, `deleteAlternateForm`). A word is `lost` when every reading uses a changed object and `reduced` when some do not. The totals combine every exact operation, so a word that loses its readings through two operations is lost once. A capped or timed-out word that uses a changed object is counted in `capped`, never as lost, and a word the batch gave no answer for in `failed`.
- **candidate (needs parse)**: `deleteAlternateForm` whose payload names duplicate survivors, since a word may still parse through the survivor. The words whose readings use the deleted allomorph are listed with their count as `candidate`, and a Trial parse gives the exact answer.
- **placement**: a class reparent (`grammar/moInflClass/moveToOwner`), an analysis retarget (`grammar/moInflAffMsa/setPartOfSpeech` and `clearPartOfSpeech`, `grammar/moStemMsa/setPartOfSpeech` and `clearPartOfSpeech`, `grammar/moStemMsa/setInflectionClass` and `clearInflectionClass`) or a slot removal (`grammar/moInflAffMsa/removeRefSlots`, `grammar/partOfSpeech/deleteAffixSlots`). It is a plain superset, with no attempt to prove that a reading survives: a word is listed whenever a stored reading touches what the operation moves, and it is never `lost`, because only a parser knows (an affix left with no slot can still apply as a partial rule, a retarget can license readings the index never stored, a derivation or compound can put a word in another class, a stem with no class takes its category's default class, a rule can depend on a class). For a reparent a reading touches the moved class when a stem's own or default class, an allomorph's class list (or a sibling allomorph of the same entry, for a circumfix), a derivational affix's from or to class, or a compound rule's output class is the class, one of its ancestors or one of its subclasses, before or after the Draft. A category retarget lists every word whose reading uses the analysis, bare stems included, and every word whose reading uses an analysis of the old or new category, a subcategory or a category above. A stem class change and a slot removal list the words that use the analysis. A word is `may-lose` when every reading is listed and a `candidate` when only some are. Over-reporting is expected; a Trial parse tells which `may-lose` words are lost.
- **refused**: every operation kind that is not listed above is refused by default, so a new operation kind is never answered with zero and never skipped (`clearOptional`, `addRefSlots`, `deleteInflectionClasses`, compound rule edits, entry and analysis edits, phonological rule edits). An operation the stored parse cannot cost soundly gets `precision: refused`, `refusal: query.what-if-draft-operation-needs-trial`, and a note that names the operation and says to run a Trial; counted in `refused` and never answered with zero. These are the derivational affix's category and class retargets (`grammar/moDerivAffMsa/setFromPartOfSpeech`, `setToPartOfSpeech`, `setFromInflectionClass`, `setToInflectionClass` and their `clear` forms), which change everything built on the affix, a placement operation whose class, category or project structure cannot be read, a class move under itself or its own subclass, a reparent or stem class change when a phonological rule requires or excludes an affected class (the note names the rule, read through its `PhPhonRuleFeat` item), and the edits that change what a class or category means to the parser: a part of speech's default inflection class (`setDefaultInflectionClass`, `clearDefaultInflectionClass`) and a rule's required, excluded or input categories and classes (`grammar/phSegRuleRHS` rule-feature and `InputPOSes` edits, `grammar/phPhonRuleFeat`). The other operations of the Draft are still answered.

`--out <file>` writes every affected word, one `outcome<TAB>word<TAB>tokens<TAB>operations` line each, and `--force` overwrites an existing file. The text form prints the rows, the totals and the capped list, then `... N more words; --limit or --out shows them`.

```text
motif query corpus forms --corpus words.tsv --at draft:reparent-c1 --project Testlang.fwdata --out affected.tsv
```

For a Draft that moves class C1 under another class, the text form lists the certain `LOST` words, the `MAY LOSE (needs parse)` words to confirm with a Trial, and the rest.

## Approved readings: `--approved <file.jsonl>`

`--approved <file>` (with `--at`, and `--project` for the glosses) compares a file of approved readings, such as a linguist's judgement of the top words, with the readings the grammar gives those words, in the one pass that already parses the corpus. It needs no `where` and lists no rows unless `--limit` asks for some; the answer is `approved` in the JSON.

The file is the linguist-oracle JSONL, one line per word: `{"rank": 2, "type": "அவர்கள்", "frequency": 4932, "status": "correct", "readings": [{"gloss": "அவர்/he.HON + கள்/PL", "class": "correct", "note": ""}]}`. The word is `type`; `readings` is an array of objects; a reading is approved when its `class` is `correct`, and every other class (`wrong`, `junk`, `missing`) and every other key (`rank`, `frequency`, `status`, `note`, `pattern`) is ignored. A word with no correct reading is not compared; `wordsWithoutApprovedReading` counts it. Blank lines are skipped. A line that is not that shape, a reading without a string `class`, a correct reading without a string `gloss`, a word twice, or a file with no word that has a correct reading is refused as `query.approved-invalid`, with the line number in the message and in the refusal's `line` fact.

A reading matches when its `gloss` equals the rendering of a produced reading: each morph as its surface text, then `/` and its gloss when the project gives one (the label `--count-by morph-seq` prints), the morphs joined by ` + ` (space, plus, space). So a reading of the stem `அவர்` glossed `he.HON` and the plural `கள்` is `அவர்/he.HON + கள்/PL`. The rendering needs the project's glosses (`--project`); without it no gloss string matches and every approved reading is missing. Text and gloss compare as NFC. A gloss string that no rendering can give (the oracle's `<absent>` pseudo-readings carry a class other than `correct`, so they never count) shows as missing, never silently.

For each word the answer lists `kept` (approved gloss strings the grammar still produces), `missing` (approved gloss strings no produced reading renders to, so a gloss the rendering cannot give shows up here and not silently), and `extra` (produced readings, rendered as above, that no approved gloss equals, once each however many copies). A word the corpus does not hold has `inCorpus: false`, `parseState` `absent`, 0 tokens and every reading missing. `totals` has `approvedWords`, `approvedWordsInCorpus`, `approvedWordsNotInCorpus`, `wordsWithoutApprovedReading`, `approvedReadings`, `kept`, `missing`, `extra`, `incompleteWords`, `incompleteTokens`, `tokens` (corpus tokens of the approved words that are in the corpus) `approvedWordsWithExtras` and `approvedTokensWithExtras` (words whose approved readings are all produced and that also have an extra reading, with their tokens; a word that misses an approved reading is not counted) and two shares, both camelCase. The token shares are over the in-corpus approved words only, so a file with words the corpus lacks does not read as a share of every word in it (the text output lists those words, up to 20, then a count). The shares: `approvedShareTokens`, the tokens of words whose approved readings are all produced and that have no extra reading, over `tokens`; and `approvedShareTokensIgnoringExtras`, the same without the no-extras condition (`tokensAllKeptNoExtras` and `tokensAllKept` are their numerators). `approved.complete` is false when a capped, timed-out or unanswered word may hide readings, and each word's `parseState` says which (`capped`, `timed-out` or `failed`). Such a word's readings are incomplete, so its `allApprovedKept` and `noExtras` are null, not true; it stays in the denominator `tokens` but is left out of both numerators, so the shares are lower bounds, and `incompleteWords` and `incompleteTokens` count it. The totals `missing` and `extra` leave such words out too, since their readings may be hidden. To measure a Proposal, run the query once with the grammar before and once after the change.

```powershell
motif query --corpus top500.weights.json forms --approved approved-top500.jsonl --at file:tam.fwdata --project tam.fwdata --json
```

## Several sources, groups, totals, samples and word files

- `--corpus` takes several sources as one corpus: repeat the flag or separate the paths with commas (a path that exists is never split). A source is a `.tsv` word list, a weights file (a `.json` file holding one object of form to whole-number count, such as `bible_h.weights.json`) or a folder of `.txt` files. The counts of a form are summed across the sources, so the corpus has each form once; with more than one source the header names each with its kind and its own type and token counts, and `corpus.sources` in the JSON carries them. `pairs` reads the same sources.
- `--group-by <column>[,<column>]` counts the types and tokens of every matching word per distinct value of one or two columns (`parse.state`, `readings`, `shape`, `syllables`, `fold`, `initial:n`, `final:n`, `tokens`, `form`) and returns `groups:{columns, groups:[{key, values, types, tokens}]}` with `totals:{types, tokens}`, groups by tokens then key. A word with no value in a column is keyed `(none)`; two columns key as `a | b`. `parse.state` and `readings` come from the grammar's parse when `--at` is given (`parsed`, `none`, `capped`, `timed-out`, `unsegmentable`, `failed`), and from the word list otherwise; `readings` needs `--at`. It needs no `where`; with one, only the matching words are counted. A grouping lists no rows unless `--limit` asks for some. `--group-by cause` is the separate readings grouping above and takes no other column.
- `--sum tokens` adds `totals:{types, tokens}` for the matching words without a grouping. Tokens are always counted in a grouping, so `--group-by parse.state --sum tokens` and `--group-by parse.state` give the same answer; `tokens` is the only sum.
- `--sample <n> [--seed <s>]` keeps n of the matching words, chosen by a hash of the seed and the form (default seed 0), so the same seed over the same matches gives the same words, whatever the corpus order or the frequencies; a smaller match set is kept whole, and a different seed draws a different set. `--limit` is a different thing: it shows the first rows by token count, the most frequent words, and is the way to see the top of the list. The sample is the rows (and the `--write-words` file) unless `--limit` is given; groups and totals still cover every match, and `matched` is the full count; the JSON says `sample:{count, seed, of}`.
- `--write-words <file> [--with-counts]` writes the matching words (or the sample), every one and not just the first `--limit`, one per line, or `form<TAB>count` with `--with-counts`, by tokens then form, in UTF-8 with no BOM. An existing file is never overwritten unless `--force` is given; without it the query is refused as `query.write-words-exists` and nothing is written. The file is written beside the target and moved into place, so a failure leaves no half-written file. The JSON says `written:{path, words, withCounts}`.

```powershell
# Tamil -க்காக, types and tokens, parsed against unparsed, in one command
motif query --corpus bible_h.weights.json --corpus bible_x.weights.json forms where 'form ~ ".*க்காக"' --group-by parse.state --sum tokens --at file:tam.fwdata
# 50 unparsed words of a pattern, chosen by seed, as a working set with counts
motif query --corpus a.tsv,b.weights.json forms where 'parse.state = none and form ~ ".*ப்பட்.*"' --at file:tam.fwdata --sample 50 --seed 7 --write-words work.tsv --with-counts
```

## Ordered morphs: `morph`, `seq`, `--count-by morph-seq`

`morph(<item>)` keeps the words with a reading that has the morph; `seq(<item>, <item>, ...)` keeps the words with a reading whose morphs match the items in that order. Both read the readings of the cached corpus parse, so they need `--at` (refused as `query.readings-needs-grammar` without it). Gaps between the matched morphs are allowed; `seq(a, b, adjacent=true)` (JSON `{"seq": {"items": ["a", "b"], "adjacent": true}}`, a single `morph` as `{"morph": "a"}`) or `--adjacent` for every `seq` of the query needs them next to each other. Each morph matches one item, so `seq(x, x)` needs two morphs. An item is one of:

- `entry:<guid>`, `msa:<guid>` or `form:<guid>`: the morph's entry, analysis or form id; a bare guid is an analysis or form id. `entry:` needs the project.
- `root:<form>`, `pfx:<form>` or `sfx:<form>`: a form in the project's lexicon, resolved to its entry exactly as `realizes` resolves it (`root:` takes a stem, the others an affix); a form of several entries or analyses is refused as ambiguous, and then `entry:` or `msa:` names the one. Needs `--project` (or a `.fwdata` as `--at`).
- `text:<surface>`: the surface text the morph occupies, ignoring case; needs no project.
- `root.class:<category>`: a stem whose analysis's part of speech (FieldWorks's MoStemMsa PartOfSpeech) is that category or lies below it. The category is a name or abbreviation, as the project shows it in its analysis language, ignoring case; write the whole item in quotes when the name has a space, as in `morph("root.class:Transitive Verb")`. A subcategory counts as its category, so `root.class:Verb` also matches a root in `Transitive Verb`, as FieldWorks lets an affix that wants a verb attach there; naming the subcategory matches only that one. A stem with no category matches no `root.class:` value, so `not morph(root.class:Verb)` keeps it; only a stem has a root class, so an affix never matches. A reading matches when any stem of the reading has the category, so in a compound `not morph(root.class:Verb)` means no stem of the reading is a verb. A value that is one category's name and another's abbreviation is refused as `query.root-class-ambiguous`, naming both. Needs `--project` (or a `.fwdata` as `--at`). A category the project does not have is refused as `query.root-class-unknown`, with the near names; a category no root of the parse has is refused as `query.seq-item-unknown`. For a Guide block, `expect: none where morph(root.class:Verb)` says no reading has a verb root.
- any other token, such as `CAUS` or `RECP`: a class token. It matches a morph whose entry gloss, class (`stem`, `derivational`, `inflectional`, `affix`) or PanGloss inflection type equals the token, ignoring case. The gloss and class come from the project's lexicon, so a class token needs `--project`; without one it is refused as `query.readings-needs-project`.

A class token matches gloss, class or inflection type exactly (case-insensitive, never a substring, so `CAU` does not match `CAUS`); it shares its namespace with the stem glosses, so prefer `root:` or `entry:` to name a stem. An item that matches no morph of any reading of the parse is refused as `query.seq-item-unknown`, never answered with zero (a misspelt `CUAS` is caught that way). `not morph(...)` and `not seq(...)` are refused as `query.seq-negation-incomplete` unless the corpus parse is complete (no capped, timed-out or unanswered word), because a capped word may hide the reading. `readingsInfo.complete` says whether it is.

`--count-by morph-seq` counts the distinct morph sequences of the readings that satisfy the query's `morph` and `seq` predicates (every reading when there are none; a `not`, a field or another predicate says nothing about a single reading, so it never removes one: `not seq(A, B) --count-by morph-seq` lists the sequences of every reading of the words without the sequence, including readings of other words that contain it, and `seq(A) or form = x` keeps every reading of a word that matches only the second branch). A sequence is written by its morphs in surface order, each as its text, then `/` and the entry gloss when the project gives one (`fany/do`, `ish/CAUS`, `an/RECP`). A word counts once per distinct sequence, however many readings give it. The JSON adds `morphSeqs:{complete, words, tokens, distinct, sequences:[{seq:[...], types, tokens, examples:[word]}]}`, by tokens; `--limit` (default 100) caps how many sequences are listed, `distinct` is how many there are, and `complete` is false when a capped or unanswered word may hide readings, so the counts are lower bounds. It needs no `where` and lists no rows unless `--limit` is given.

```powershell
# how many words carry root fanya + CAUS + RECP in that order, and in what exact chains
motif query --corpus swh.weights.json forms where 'seq(root:fanya, CAUS, RECP)' --count-by morph-seq --at file:swh.fwdata --project swh.fwdata --json
# the same chain with the morphs next to each other
motif query --corpus swh.weights.json forms where 'seq(root:fanya, CAUS, RECP, adjacent=true)' --at file:swh.fwdata
```

## A stem list: `realizes(@file, attested)` and `--by-morph`

`realizes(@stems.txt, attested)` reads one morpheme spec per line (the same syntax as the single argument: `entry:msa`, `entry:<guid>` or a bare entry id, which means any analysis of the entry as `morph(entry:)` does and needs `--project`, an analysis or form id, or `root:`, `pfx:`, `sfx:` and a form with `--project`; blank lines and lines starting `#` are skipped) and means any of them. One index parse serves the whole list, from the parse's spans; nothing is traced. A line whose morpheme no parsed word carries stands for no word and is listed in `realizes` with the reason `no-parses`, where a lone `realizes(M, attested)` would be refused; `not realizes(@file, ...)` over such a list is refused as `query.realizes-negation-incomplete`. A guid that no morph of the parse and no entry of the project carries is refused as `query.realizes-id-unknown`, never answered as `no-parses`; a refusal about one line names the file and the line number. A line is not trimmed of an inline `# comment`. An unreadable file is refused as `query.corpus-unreadable`, and a file with no spec as `query.corpus-invalid`.

`--by-morph` groups the matches per morpheme of a `realizes` query as `byMorph:[{morpheme, types, tokens, examples}]`, by tokens; every line of the file has a group, with zero for one no word carries. It needs a `realizes` predicate in the query.

```powershell
# the corpus forms of eleven Tamil stems, per stem
motif query --corpus tam.weights.json forms where 'realizes(@stems.txt, attested)' --by-morph --at file:tam.fwdata --project tam.fwdata --json
```

## A paradigm twin: `--twin`

`--twin <template>` rewrites each word the where's `form ~ "regex"` (or `form matches`) predicate matches, from the regex's capture groups, and describes the rewritten form, its twin. The template writes `$1` or `${name}` for a group, `$0` for the whole match and `$$` for a dollar sign (use `${1}2` before a digit). The first match is replaced where it stands and the rest of the word stays, as a substitution does, so `~` rewrites the matched span and `matches` the whole word. The where must have exactly one such regex, not under `not`; several different ones, or one under `or`, are refused as `query.twin-regex-ambiguous`. Twin forms are normalised as corpus forms are (NFC, and lower case with `--fold-case`) before the corpus lookup. The regex uses the same engine as the query: non-backtracking, which supports groups and named groups but not lookarounds or back-references. A template that names a group the regex lacks is refused as `query.twin-group-unknown`, and `--twin` with no such regex as `query.twin-needs-regex`.

The columns of a lone `--twin` are `twin.form`, `twin.tokens` (0 when the corpus lacks the form), `twin.inCorpus` (`true` or `false`), `twin.parse.state` and `twin.readings`. With several `--twin` the templates are `twin1`, `twin2` in the order given (`twin1.form`, `twin2.parse.state`). A word the regex does not match has no twin values. The columns work in `where` (`twin.inCorpus is false`, `twin.tokens > 10`), in `--group-by` (`parse.state,twin.parse.state`) and in the JSON rows as `twins:[{label, form, tokens, inCorpus, parseState, readings}]`. The parse columns need `--at`: the parse state of a twin that is a corpus word comes from the corpus parse index, and the forms the corpus lacks are parsed by one more batch over just those forms, cached like the corpus (more than 100,000 such forms is refused; the batches are kept in their own `twins` cache folder, so they never evict the corpus index). A twin that is capped, timed out or gets no answer counts in `readingsInfo` and makes the report incomplete. Without `--at` the rows carry the form, tokens and `inCorpus` only.

```powershell
# which -ிலிருந்து words are stem gaps and which only lack the -ில் suffix form
motif query --corpus a.weights.json,b.weights.json forms where 'form ~ "(.*)ிலிருந்து$"' --twin '$1ில்' --group-by parse.state,twin.parse.state --at file:tam.fwdata
```

## Comparing two grammars: `--vs`

`--vs <state>` (`baseline`, a Proposal id, `trial:<jobId>` or `file:<path>`) parses the corpus with a second grammar (the baseline) and compares it, word by word, with `--at` (the target). It needs `--at`, and naming the same file for both is refused as `query.baseline-same-grammar`. Each grammar has its own cached parse index, keyed by the grammar, so a baseline is parsed once however many variants are compared with it. To compare several variants with one baseline, run the query once per variant with a different `--at` and the same `--vs`: one table per variant, and every run after the first reads the baseline from its cache.

`--at` is the after side and `--vs` the before side; `change.kind` is computed from `--vs` to `--at`, so `--at <proposalId> --vs baseline` says what the Proposal gained and lost. An unprefixed column (`parse.state`, `readings`, `signature`) reads the `--at` side and a `vs.` column (`vs.parse.state`, `vs.readings`, `vs.signature`) reads the `--vs` side; `signature` is a word's sorted reading signatures. The columns are those and `change.kind`.

`change.kind` is one closed set, and each word has exactly one kind, the first that applies in this order. A reading's morphology is its morphs in order by form, MSA and inflection type, the parts a Trial's `SameMorphology` compares; its identity is the signature digest a Trial compares, which also holds the MSA's feature values. A word's readings are compared as a multiset by morphology.

0. `unpaired`: only when the sides are paired by wordform (below); a word with no wordform on both sides. It is checked before the rest and is never `gained` or `lost`.
1. `unknown`: a word that either grammar's parse stopped at the work limit, stopped at the word timeout or got no answer for. It is never `gained` or `lost`, and it makes the header say `Readings: INCOMPLETE` and `readingsInfo.complete` false, with the number of such words in the note. `baselineInfo` is the baseline parse's own report.
2. `gained`: no reading in the baseline, at least one now (a Trial's `gained`).
3. `lost`: at least one reading in the baseline, none now (a Trial's `lost`).
4. `doubled`: more readings now, and every reading the word had is still there by identity (by morphology where a reading has no identity), copies counted: a new second reading (a Trial's `doubled`). A reading whose MSA features changed is not kept, so a word with that and a new reading is `more-readings`. A sense-only change cannot be told from a feature change here.
5. `more-readings`: more readings now, but a reading the word had is gone.
6. `fewer-readings`: fewer readings now.
7. With the same number of readings, the first of: `same` (the same readings by morphology and identity); `features-changed` (the same readings by morphology, but a reading's identity differs: an MSA's inflection-feature values, or the senses or derivation it carries, changed, as a Trial's alert of that name; the `signature` columns then end each reading with `#` and the start of that identity); `msa-retarget` (each changed reading has a counterpart with the same entries (the same form where no entry is known) and a different MSA on some morph; the allomorph and inflection type may differ too, as a Trial's mechanism of that name); `readings-changed` (a reading's form or inflection type differs, so the readings are not the same ones: a swap).

A Proposal that transduces wordforms into another writing system, or changes the default vernacular writing system, gives every word a new spelling, so pairing by spelling would show every word as new or gone. When a wordform's spelling differs between the two projects, or their default vernacular writing systems do, `--vs` pairs the sides by wordform object (guid) instead, and `change.kind` is computed per real word. A corpus word is paired when exactly one wordform holds it and that wordform is in both projects. The wordform is found by its main spelling on either side, else by any spelling it holds, which is where a Transduce leaves the source form (counted as `viaTransduction`). A word with no such wordform, several, or one on one side only is `unpaired`: it is counted, with its tokens, and never reported as gained or lost. Each row then shows both forms: `form` is the word as the corpus spells it, `atForm` its spelling on the `--at` side and `vs.form` on the `--vs` side. The header says which pairing was used, `Pairing: by wordform (<what changed>); N word types paired, M unpaired (T tokens)`, and the JSON carries `pairing:{by, reason, paired, unpaired, unpairedTokens, viaTransduction}`; `by` is `form` when nothing changed or a side is not a FieldWorks project file (a `file:` grammar), and the `reason` says which.

With `--vs` and `--group-by`, every group also carries `changes:[{kind, types, tokens}]`, the group's words counted per `change.kind` in a fixed order (`gained`, `lost`, `doubled`, `more-readings`, `fewer-readings`, `msa-retarget`, `features-changed`, `readings-changed`, `same`, `unpaired`, `unknown`); a kind no word of the group has is left out, so a missing kind is zero. The text output adds them after the group's tokens as `kind types/tokens`. `--group-by parse.state --at <proposal> --vs baseline` therefore shows the gained, lost and more-readings counts of each parse state, and `--group-by tokens`, `form` or any other column does the same.

The column works in `where` (`change.kind = doubled`), in `--group-by` (`--group-by change.kind --sum tokens`, or `change.kind,vs.parse.state`) and in the JSON rows: `signature` is the `--at` side's sorted reading signatures beside `parseState` and `readings`, and `vs:{parseState, readings, signature, changeKind}` is the `--vs` side with the change; the columns without `--vs` are refused as `query.corpus-invalid`. A comparison may omit the `where`: `--group-by change.kind --sum tokens` alone counts every word, and `--where 'change.kind = doubled'` lists the new second readings with no script. The predicates `morph`, `seq`, `realizes` and `only-via` read the `--at` side; written `vs.morph(...)`, `vs.seq(...)`, `vs.realizes(...)` and `vs.only-via(...)` they read the `--vs` side, and a `vs.` term without `--vs` is refused as `query.corpus-invalid`.

```powershell
# what the variant gained and lost against the original, in types and tokens
motif query --corpus swh.weights.json forms --at file:variant-b/swh.fwdata --vs file:base/swh.fwdata --group-by change.kind --sum tokens
# the words it lost, most frequent first
motif query --corpus swh.weights.json forms where 'change.kind = lost' --at file:variant-b/swh.fwdata --vs file:base/swh.fwdata --limit 50
```

The MCP tool `motif_query_corpus_forms` takes each flag as an argument in snake_case and returns the `--json` document. `query_json` is the document itself, as an object or text, where the flag names a file; `twin` is a list. `write_words` and `out` write the file they name, as the flags do.

## Grammar states: `--at` and `--vs`

`--at` names the grammar the corpus is parsed with, and `--vs` the grammar it is compared with. A state is `baseline` (the project's current Baseline), a Proposal id, `draft:<name>`, `trial:<jobId>`, `file:<fwdata>` or `retire:<ids>`; `--vs` takes `baseline`, a Proposal id, `trial:<jobId>` or `file:<fwdata>`. Every state except `file:` needs `--project`. A `draft:` or `retire:` state is an estimate over the Baseline's parse and builds no grammar. A Proposal reads its current Trial copy, or, with none, a scratch build of the Proposal on a copy of the Baseline: Motif then builds the corpus parse index of that grammar, which costs a parse of every word type, and the answer's `states` says `scratch` and the build time. A value that is a morph position, such as `--at 2`, is refused with `query.state-invalid`; a removed flag (`--grammar`, `--baseline-grammar`, `--what-if-draft`, `--what-if-retire`) is refused naming the state it became.
